using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Querying;

namespace Emby.YouTubePlugin;

// Emby clears its startup HTTP gate before ordinary entrypoints run. Cached
// library rows therefore need guards in the explicit pre-startup phase.
public sealed class YouTubePersonalStartup : IServerEntryPoint, IRunBeforeStartup
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserViewManager _views;
    public YouTubePersonalStartup(IApplicationHost host, ILibraryManager library, IUserManager users, IUserViewManager views)
    {
        Plugin.InitializeApplicationHost(host);
        _library = library;
        _users = users;
        _views = views;
    }
    public void Run()
    {
        EmbeddedDependencyLoader.Register();
        if (YouTubePersonalProfiles.Current == null && Plugin.DataPath != null
            && !YouTubePersonalProfiles.TryInitialize(Plugin.DataPath))
        {
            var error = YouTubePersonalProfiles.InitializationError;
            YouTubeChannel.LogPublic("[YT] Personal settings unavailable ("
                + error?.GetType().Name + ": " + error?.Message + ").");
        }
        while (YouTubePersonalProfiles.EarlyLog.TryDequeue(out var line)) YouTubeChannel.LogPublic(line);
        RemoveOrphans();
        _users.UserDeleted += OnUserDeleted;
        YouTubePersonalCatalog.Start(_library, _users, _views);
        YouTubePersonalRequestGuard.Install(_library, _users);
        // Complete identity loading/bootstrap before Emby opens HTTP. This is
        // independent of the channel-provider cache and performs no root refresh.
        YouTubeAdminProvenance.BootstrapAsync().GetAwaiter().GetResult();
    }
    // Emby raises this inside its lock on the user list, which the catalog
    // reads when a profile changes: leave that thread first.
    private void OnUserDeleted(object? sender, GenericEventArgs<User> args)
    {
        if (args.Argument?.Id is { } id && id != Guid.Empty) _ = Task.Run(() => Remove(new[] { id }, true));
    }

    // Users deleted while the plugin was not running. Emby creates a new first
    // user when its user database is empty, so the list counts only when it is
    // older than the profiles or knows one of their owners. Otherwise a lost
    // or exchanged database would take every sign-in with it. Nothing is revoked
    // at Google: in a copied installation the original still uses the tokens.
    private void RemoveOrphans()
    {
        try
        {
            if (YouTubePersonalProfiles.Unavailable || YouTubePersonalProfiles.Current is not { } store) return;
            var owners = store.List().Select(profile => profile.UserId).ToHashSet();
            var users = _users.GetUserList(new UserQuery());
            var orphans = owners.Except(users.Select(user => user.Id)).ToArray();
            if (orphans.Length == 0) return;
            if (users.Any(user => owners.Contains(user.Id) || user.DateCreated < store.Created)) Remove(orphans, false);
            else YouTubeChannel.LogPublic("[YT] Personal settings of " + orphans.Length + " unknown user(s) kept: Emby's user list looks new.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { YouTubeChannel.LogPublic("[YT] Personal settings of deleted users not checked (" + error.GetType().Name + ")."); }
    }

    private static void Remove(Guid[] users, bool revoke)
    {
        try
        {
            if (YouTubePersonalProfiles.Unavailable || YouTubePersonalProfiles.Current is not { } store) return;
            var known = store.List().Select(profile => profile.UserId).Intersect(users).ToArray();
            // All of them: a user without stored settings can be signing in.
            foreach (var user in users) YouTubeGoogleAuth.RemoveUser(user, store, revoke);
            if (known.Length > 0) YouTubeChannel.LogPublic("[YT] Removed the personal settings of " + known.Length + " deleted user(s).");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { YouTubeChannel.LogPublic("[YT] Personal settings of a deleted user not removed (" + error.GetType().Name + "); the next start tries again."); }
    }

    public void Dispose()
    {
        _users.UserDeleted -= OnUserDeleted;
        YouTubePersonalRequestGuard.Remove();
        YouTubePersonalCatalog.Stop();
    }
}
