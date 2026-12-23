using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;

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
        YouTubePersonalCatalog.Start(_library, _users, _views);
        YouTubePersonalRequestGuard.Install(_library, _users);
        // Complete identity loading/bootstrap before Emby opens HTTP. This is
        // independent of the channel-provider cache and performs no root refresh.
        YouTubeAdminProvenance.BootstrapAsync().GetAwaiter().GetResult();
    }
    public void Dispose()
    {
        YouTubePersonalRequestGuard.Remove();
        YouTubePersonalCatalog.Stop();
    }
}
