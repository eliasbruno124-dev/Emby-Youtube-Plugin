using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Querying;
using System.Reflection;

namespace Emby.YouTubePlugin;

public partial class YouTubeChannel
{
    private static async Task AddPersonalRootsAsync(List<ChannelItemInfo> items, PluginConfiguration config, CancellationToken ct)
    {
        if (YouTubePersonalRequestContext.Current != null) return;
        if (!YouTubePersonalVisibility.IsReady || YouTubePersonalProfiles.Unavailable)
        {
            // Whose folders these are cannot be told right now. They stay as
            // long as Emby's answers still leave them out for everyone.
            if (!YouTubePersonalVisibility.HidesItems) return;
            KeepStored(items, YouTubePersonalCatalog.Prefix);
            KeepStored(items, YouTubeChannelProvenance.Prefix);
            return;
        }
        var hash = PluginEntryPoint.ComputeConfigHash(config);
        var revision = Interlocked.Read(ref YouTubePersonalCatalog.Revision);
        var snapshot = YouTubeChannelProvenance.Copy(config);
        if (PluginEntryPoint.ComputeConfigHash(snapshot) != hash)
            throw new OperationCanceledException("YouTube configuration changed during snapshot capture.");
        var profiles = YouTubePersonalCatalog.ActiveProfiles(snapshot);
        YouTubeChannelProvenance.EnsureCurrent(hash, revision);
        void KeepOwn(YouTubePersonalProfiles.Snapshot profile, string term) =>
            KeepStored(items, YouTubePersonalCatalog.WrapOwn(profile.ScopeId, YouTubeChannelProvenance.Token(term), ""));
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!YouTubePersonalCatalog.HasPersonalRoot(profile, snapshot)) continue;
            if (snapshot.PersonalChannelVisibility == "Shared")
            {
                YouTubePersonalVisibility.MarkPersonalContent();
                items.Add(Folder("My YouTube", YouTubePersonalCatalog.Wrap(profile.ScopeId, "root"), FolderIcons.WatchLater));
                continue;
            }
            if (!snapshot.EnablePersonalSubscriptions || profile.Channels.Length == 0) continue;
            var personalKey = snapshot.EnablePersonalApiKeys && !string.IsNullOrWhiteSpace(profile.ApiKey);
            var key = personalKey ? profile.ApiKey! : snapshot.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                foreach (var term in profile.Channels) KeepOwn(profile, term);
                continue;
            }
            using var context = new YouTubePersonalRequestContext(profile.UserId, profile.Revision, key, personalKey,
                () => YouTubePersonalCatalog.IsCurrent(profile, hash, revision));
            var existing = items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var term in profile.Channels.Distinct(StringComparer.Ordinal))
            {
                var own = new List<ChannelItemInfo>();
                if (!await AddConfiguredTermsAsync(own, key, new[] { term }, ct).ConfigureAwait(false)) KeepOwn(profile, term);
                context.EnsureCurrent();
                foreach (var item in own)
                {
                    // A matching common channel is already present with the
                    // server key. Within a profile, aliases also deduplicate.
                    if (!existing.Add(item.Id)) continue;
                    item.Id = YouTubePersonalCatalog.WrapOwn(profile.ScopeId, YouTubeChannelProvenance.Token(term), item.Id);
                    item.Studios = new List<string>(); // see GetPersonalItemsAsync
                    YouTubePersonalVisibility.MarkPersonalContent();
                    items.Add(item);
                }
            }
        }
        AddAccountRoots(items, snapshot);
        // A disabled user may be enabled again. Their folders stay, hidden
        // from everyone, and nothing is asked from YouTube for them.
        foreach (var profile in YouTubePersonalCatalog.ActiveProfiles(snapshot, disabledUsers: true))
            if (snapshot.PersonalChannelVisibility == "Shared")
                KeepStored(items, YouTubePersonalCatalog.Wrap(profile.ScopeId, "root"));
            else if (snapshot.EnablePersonalSubscriptions)
                foreach (var term in profile.Channels) KeepOwn(profile, term);
        foreach (var profile in YouTubePersonalCatalog.AccountProfiles(snapshot, disabledUsers: true))
            KeepStored(items, YouTubePersonalCatalog.Wrap(profile.ScopeId, AccountMarker + "root"));
        YouTubeChannelProvenance.EnsureCurrent(hash, revision);
    }

    // The root scan decides whether a personal or shared folder still belongs
    // here and removes it with everything in it. Until then its content stays.
    private const string NoPersonalFolder = "This personal folder is not available right now.";

    private async Task<ChannelItemResult> GetPersonalItemsAsync(string id, PluginConfiguration config, CancellationToken ct)
    {
        if (!YouTubePersonalVisibility.IsReady || YouTubePersonalProfiles.Unavailable
            || !YouTubePersonalCatalog.TryParse(id, out var scope, out var inner))
            return Unavailable(NoPersonalFolder);
        if (inner.StartsWith(AccountMarker, StringComparison.Ordinal))
            return await GetAccountItemsAsync(scope, inner.Substring(AccountMarker.Length), config, ct).ConfigureAwait(false);
        var ownRoot = inner.StartsWith("own_", StringComparison.Ordinal);
        var contribution = "";
        if ((config.PersonalChannelVisibility == "OwnUser") != ownRoot
            || ownRoot && !YouTubePersonalCatalog.TryParseOwn(inner, out contribution, out inner))
            return Unavailable(NoPersonalFolder);
        var profile = YouTubePersonalCatalog.ActiveProfiles(config).SingleOrDefault(p => p.ScopeId == scope
            && YouTubePersonalCatalog.HasPersonalRoot(p, config));
        if (profile == null || ownRoot && (!config.EnablePersonalSubscriptions
            || !profile.Channels.Any(term => YouTubeChannelProvenance.Token(term) == contribution)))
            return Unavailable(NoPersonalFolder);
        var usePersonalKey = config.EnablePersonalApiKeys && !string.IsNullOrWhiteSpace(profile.ApiKey);
        var key = usePersonalKey ? profile.ApiKey! : config.ApiKey;
        if (string.IsNullOrWhiteSpace(key))
            return Unavailable("Add an API key in My YouTube or ask your administrator.");
        var configurationHash = PluginEntryPoint.ComputeConfigHash(config);
        var catalogRevision = Interlocked.Read(ref YouTubePersonalCatalog.Revision);
        using var context = new YouTubePersonalRequestContext(profile.UserId, profile.Revision, key, usePersonalKey,
            () => YouTubePersonalCatalog.IsCurrent(profile, configurationHash, catalogRevision));
        var saved = SplitConfiguredItems(config.SavedItems).ToList();
        if (config.EnablePersonalSubscriptions)
            saved.AddRange(config.PersonalChannelVisibility == "Shared"
                ? YouTubePersonalCatalog.SharedChannels(config) : profile.Channels);
        var local = new PluginConfiguration
        {
            ApiKey = key, SavedItems = string.Join("\n", saved.Distinct(StringComparer.Ordinal)),
            WatchLaterPlaylist = config.WatchLaterPlaylist, ShowTrending = config.ShowTrending,
            ShowCategories = config.ShowCategories, ShowShorts = config.ShowShorts, HideShorts = config.HideShorts,
            TrendingRegion = config.TrendingRegion, TrendingCategory = config.TrendingCategory,
            ShowLikeCount = config.ShowLikeCount, ShowCommentCount = config.ShowCommentCount,
            ChannelSortBy = config.ChannelSortBy, MaxChannelVideos = config.MaxChannelVideos,
            MaxSearchVideos = config.MaxSearchVideos
        };
        ChannelItemResult result;
        try
        {
            result = inner == "root"
                ? await BuildRootItemsAsync(key, local, ct).ConfigureAwait(false)
                : await GetStandardFolderAsync(inner, key, local, ct).ConfigureAwait(false);
            context.EnsureCurrent();
        }
        catch (Exception error) when (error is not (OperationCanceledException or YouTubeUnavailableException or OutOfMemoryException))
        {
            LogPublic("[YT] Personal channel refresh failed (" + error.GetType().Name + ").");
            return Unavailable("YouTube is temporarily unavailable. Check My YouTube settings.");
        }
        foreach (var item in result.Items)
        {
            if (item.Type == ChannelItemType.Folder)
                item.Id = ownRoot ? YouTubePersonalCatalog.WrapOwn(scope, contribution, item.Id) : YouTubePersonalCatalog.Wrap(scope, item.Id);
            // Emby turns every studio name into a library-wide Studio item
            // that no folder guard covers: another user would find the
            // channel name in search and /Studios. Videos of a user's own
            // subscriptions therefore carry no studio; the channel name stays
            // in SeriesName, which creates no item of its own.
            if (ownRoot) item.Studios = new List<string>();
        }
        return result;
    }

    private async Task<ChannelItemResult> GetSharedItemsAsync(string id, PluginConfiguration config, CancellationToken ct)
    {
        if (!YouTubePersonalVisibility.IsReady || !YouTubeChannelProvenance.TryParse(id, out var token, out var inner)
            || !YouTubeChannelProvenance.SharedAllowed(token, config))
            return Unavailable(NoPersonalFolder);
        var hash = PluginEntryPoint.ComputeConfigHash(config);
        var revision = Interlocked.Read(ref YouTubePersonalCatalog.Revision);
        var snapshot = YouTubeChannelProvenance.Copy(config);
        if (PluginEntryPoint.ComputeConfigHash(snapshot) != hash)
            throw new OperationCanceledException("YouTube configuration changed during snapshot capture.");
        YouTubeChannelProvenance.EnsureCurrent(hash, revision);
        if (!YouTubeChannelProvenance.SharedAllowed(token, snapshot))
            throw new OperationCanceledException("Shared contribution was revoked.");
        var result = await GetStandardFolderAsync(inner, snapshot.ApiKey, snapshot, ct).ConfigureAwait(false);
        YouTubeChannelProvenance.EnsureCurrent(hash, revision);
        if (!YouTubeChannelProvenance.SharedAllowed(token, Plugin.Instance!.Options))
            throw new OperationCanceledException("Shared contribution was revoked.");
        foreach (var item in result.Items)
            if (item.Type == ChannelItemType.Folder) item.Id = YouTubeChannelProvenance.Wrap(token, item.Id);
        return result;
    }

    private static async Task<ChannelItemResult> GetStandardFolderAsync(string folderId,
        string apiKey, PluginConfiguration config, CancellationToken ct)
    {
        var separator = folderId.IndexOf(FolderSeparator, StringComparison.Ordinal);
        if (separator < 1) return ToResult(new List<ChannelItemInfo>());
        var type = folderId.Substring(0, separator);
        var term = folderId.Substring(separator + FolderSeparator.Length);
        if (type == "channel") return await BuildChannelSubfoldersAsync(apiKey, config, term, ct).ConfigureAwait(false);
        if (type == "trending") return await LoadTrending(apiKey, ct,
            (config.TrendingRegion ?? "").Trim(), (config.TrendingCategory ?? "").Trim()).ConfigureAwait(false);
        if (YouTubeMusicGenres.IsMusicFolder(type, term)) return await LoadMusicFolderAsync(apiKey, config, type, term, ct).ConfigureAwait(false);
        if (type == "categories" && term == "root") return await LoadCategoryRootAsync(apiKey, config, ct).ConfigureAwait(false);
        if (type == "category") return await YouTubeMusicGenres.AddGenreFoldersAsync(term, await LoadTrending(apiKey, ct,
            string.IsNullOrWhiteSpace(config.TrendingRegion) ? "US" : config.TrendingRegion.Trim(), term).ConfigureAwait(false), config, ct).ConfigureAwait(false);
        return await LoadMediaFolderAsync(apiKey, config, type, term, ct).ConfigureAwait(false);
    }
}

internal static class YouTubePersonalCatalog
{
    internal const string Prefix = "personal_x_";
    private const string HarmonyId = "emby.youtubeplugin.personal-catalog";
    private static IUserManager? _users;
    private static YouTubePersonalProfiles.Snapshot[] _profiles = Array.Empty<YouTubePersonalProfiles.Snapshot>();
    private static object? _harmony;
    private static long _channelId;
    // Zero until the channel exists. Read inside Emby's own database calls.
    internal static long ChannelId => Interlocked.Read(ref _channelId);
    internal static bool Stopped { get; private set; }
    private static int _refreshQueued;
    private static CancellationTokenSource? _lifetime;
    internal static long Revision;

    internal static string Wrap(string scope, string inner) => Prefix + scope + "_" + inner;

    internal static string WrapOwn(string scope, string token, string inner) => Wrap(scope, "own_" + token + "_" + inner);
    internal static bool TryParseOwn(string value, out string token, out string inner)
    {
        token = inner = "";
        if (!value.StartsWith("own_", StringComparison.Ordinal) || value.Length <= 37 || value[36] != '_') return false;
        token = value.Substring(4, 32);
        if (token.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) return false;
        inner = value.Substring(37);
        return inner.Length > 0 && !inner.StartsWith("own_", StringComparison.Ordinal);
    }

    internal static bool TryParse(string? value, out string scope, out string inner)
    {
        scope = inner = string.Empty;
        if (value == null || !value.StartsWith(Prefix, StringComparison.Ordinal)
            || value.Length <= Prefix.Length + 33 || value[Prefix.Length + 32] != '_') return false;
        scope = value.Substring(Prefix.Length, 32);
        if (!Guid.TryParseExact(scope, "N", out _) || scope != scope.ToLowerInvariant()) return false;
        inner = value.Substring(Prefix.Length + 33);
        return inner.Length > 0 && !inner.StartsWith(Prefix, StringComparison.Ordinal);
    }

    private static bool TryResolveChannelId(ILibraryManager library)
    {
        if (ChannelId > 0) return true;
        try
        {
            var manager = Plugin.ResolveService<IChannelManager>();
            var providerMethod = EmbyChannelBinding.ProviderMethod(manager);
            if (manager == null || providerMethod == null) return false;
            var channels = library.GetItemList(new InternalItemsQuery
                { IncludeItemTypes = new[] { "Channel" }, Recursive = true }, CancellationToken.None).OfType<Channel>();
            foreach (var channel in channels)
            {
                if (providerMethod.Invoke(manager, new object[] { channel }) is YouTubeChannel)
                {
                    Interlocked.Exchange(ref _channelId, channel.InternalId);
                    return true;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Library not ready yet or binding unavailable: the poll retries.
        }
        return false;
    }

    private static void PollChannelId(ILibraryManager library, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Prompt while a fresh install creates its channel, relaxed
                // afterwards (plugin installed but never opened).
                var started = DateTime.UtcNow;
                while (!token.IsCancellationRequested && !TryResolveChannelId(library))
                    await Task.Delay(TimeSpan.FromSeconds(DateTime.UtcNow - started < TimeSpan.FromMinutes(5) ? 1 : 15), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    // Once per start, after the channel is known and no channel refresh
    // writes: removes studio names that older builds stored for own
    // subscriptions (YouTubePersonalVisibility.RepairPersonalStudios).
    private static void RepairStudiosLater(ILibraryManager library, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                var started = DateTime.UtcNow;
                while ((ChannelId <= 0 || ChannelRefreshInvoker.IsRefreshInProgress)
                    && DateTime.UtcNow - started < TimeSpan.FromHours(2))
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!YouTubePersonalVisibility.IsReady) return;
                YouTubePersonalVisibility.RepairPersonalStudios(library, ChannelId, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                YouTubeChannel.LogPublic("[YT] Personal studio repair failed (" + error.GetType().Name + ").");
            }
        });
    }

    internal static void Start(ILibraryManager library, IUserManager users, IUserViewManager views)
    {
        YouTubeChannelProvenance.Reset();
        Stopped = false;
        _lifetime = new CancellationTokenSource();
        _channelId = 0;
        _refreshQueued = 0;
        _users = users;
        ReloadProfiles();
        YouTubePersonalProfiles.Changed += ProfilesChanged;
        try
        {
            var dto = Plugin.ResolveService<IDtoService>();
            var assembly = EmbeddedDependencyLoader.LoadHarmonyAssembly();
            var harmonyType = assembly?.GetType("HarmonyLib.Harmony");
            var methodType = assembly?.GetType("HarmonyLib.HarmonyMethod");
            if (dto == null || harmonyType == null || methodType == null) return;
            _harmony = Activator.CreateInstance(harmonyType, HarmonyId);
            if (_harmony == null) return;
            // The visibility hooks run inside Emby's own item queries, which
            // already hold a database connection. Looking the channel up from
            // there took a second connection; with a writer queued in between
            // (first channel refresh on a fresh install) neither side could
            // continue and every library request hung until a restart. The
            // hooks therefore only read the cached id; it is resolved here and,
            // while the channel does not exist yet, by a background poll.
            YouTubePersonalVisibility.Initialize(library, views, dto, () => ChannelId, MayView);
            if (!TryResolveChannelId(library))
                PollChannelId(library, _lifetime.Token);
            YouTubeChannelDeleteGuard.Install(harmonyType, methodType);
            RepairStudiosLater(library, _lifetime.Token);
            var count = YouTubePersonalVisibility.Install(_harmony, methodType);
            YouTubeChannel.LogPublic("[YT] Personal catalog visibility " + (YouTubePersonalVisibility.IsReady
                ? "ready (" + count + " bindings)." : "unavailable; new personal folders are disabled. Check server compatibility."));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            YouTubeChannel.LogPublic("[YT] Personal catalog unavailable (" + error.GetType().Name + ").");
        }
    }

    // The profiles of the enabled users, or on request only of the disabled ones.
    private static IEnumerable<YouTubePersonalProfiles.Snapshot> Profiles(bool disabledUsers)
    {
        var users = (_users?.GetUserList(new UserQuery()) ?? Array.Empty<User>())
            .Where(user => user.Policy.IsDisabled == disabledUsers).Select(user => user.Id).ToHashSet();
        return Volatile.Read(ref _profiles).Where(profile => users.Contains(profile.UserId));
    }

    internal static YouTubePersonalProfiles.Snapshot[] ActiveProfiles(PluginConfiguration config, bool disabledUsers = false) =>
        !config.EnablePersonalApiKeys && !config.EnablePersonalSubscriptions ? Array.Empty<YouTubePersonalProfiles.Snapshot>()
            : Profiles(disabledUsers).Where(profile => IsEnabled(profile, config)).ToArray();

    // Profiles of enabled users signed in with Google. Kept apart from
    // ActiveProfiles: account folders are always private to their owner and
    // take no part in the Shared/OwnUser channel layout.
    internal static YouTubePersonalProfiles.Snapshot[] AccountProfiles(PluginConfiguration config, bool disabledUsers = false) =>
        !YouTubeGoogleAuth.IsConfigured(config) ? Array.Empty<YouTubePersonalProfiles.Snapshot>()
            : Profiles(disabledUsers).Where(profile => YouTubeGoogleAuth.HasAccount(profile, config)).ToArray();

    internal static bool IsAccountCurrent(YouTubePersonalProfiles.Snapshot original, string configurationHash, long catalogRevision)
    {
        if (_lifetime == null || _lifetime.IsCancellationRequested) return false;
        if (catalogRevision != Interlocked.Read(ref Revision)) return false;
        var config = Plugin.Instance?.Options;
        if (config == null || PluginEntryPoint.ComputeConfigHash(config) != configurationHash) return false;
        var user = _users?.GetUserList(new UserQuery()).FirstOrDefault(candidate => candidate.Id == original.UserId);
        if (user == null || user.Policy.IsDisabled) return false;
        return Volatile.Read(ref _profiles).Any(profile => profile.UserId == original.UserId
            && profile.ScopeId == original.ScopeId && profile.Revision == original.Revision
            && YouTubeGoogleAuth.HasAccount(profile, config));
    }

    internal static string[] SharedChannels(PluginConfiguration config) =>
        config.EnablePersonalSubscriptions && config.PersonalChannelVisibility == "Shared"
            ? ActiveProfiles(config).SelectMany(profile => profile.Channels).Distinct(StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    internal static bool HasContentFor(PluginConfiguration config, Guid userId) =>
        AccountProfiles(config).Any(profile => profile.UserId == userId) || ActiveProfiles(config).Any(profile => config.PersonalChannelVisibility == "OwnUser"
            ? profile.UserId == userId && config.EnablePersonalSubscriptions && profile.Channels.Length > 0
            : profile.UserId == userId && config.EnablePersonalApiKeys && !string.IsNullOrWhiteSpace(profile.ApiKey)
                || config.EnablePersonalSubscriptions && profile.Channels.Length > 0);

    private static bool MayView(string externalId, long userId)
    {
        if (userId <= 0) return false;
        var config = Plugin.Instance?.Options;
        var user = _users?.GetUserById(userId);
        if (config == null || user == null || user.Policy.IsDisabled) return false;
        if (YouTubeChannelProvenance.TryParse(externalId, out var sharedToken, out _))
            return YouTubeChannelProvenance.SharedAllowed(sharedToken, config);
        if (externalId.StartsWith("channel_x_", StringComparison.Ordinal))
            return YouTubeChannelProvenance.LegacyAllowed(externalId, config);
        if (!TryParse(externalId, out var scope, out var inner)) return false;
        if (inner.StartsWith(YouTubeChannel.AccountMarker, StringComparison.Ordinal))
            return Volatile.Read(ref _profiles).Any(profile => profile.ScopeId == scope && profile.UserId == user.Id
                && YouTubeGoogleAuth.HasAccount(profile, config));
        if ((config.PersonalChannelVisibility == "OwnUser") != inner.StartsWith("own_", StringComparison.Ordinal)) return false;
        var own = config.PersonalChannelVisibility == "OwnUser";
        var contribution = "";
        if (own && (!config.EnablePersonalSubscriptions || !TryParseOwn(inner, out contribution, out _))) return false;
        return Volatile.Read(ref _profiles).Any(profile => profile.ScopeId == scope && profile.UserId == user.Id
            && HasPersonalRoot(profile, config)
            && (!own || profile.Channels.Any(term => YouTubeChannelProvenance.Token(term) == contribution)));
    }

    internal static bool IsCurrent(YouTubePersonalProfiles.Snapshot original, string configurationHash, long catalogRevision)
    {
        if (_lifetime == null || _lifetime.IsCancellationRequested) return false;
        if (catalogRevision != Interlocked.Read(ref Revision)) return false;
        var config = Plugin.Instance?.Options;
        if (config == null || PluginEntryPoint.ComputeConfigHash(config) != configurationHash) return false;
        var user = _users?.GetUserList(new UserQuery()).FirstOrDefault(candidate => candidate.Id == original.UserId);
        if (user == null || user.Policy.IsDisabled) return false;
        return Volatile.Read(ref _profiles).Any(profile => profile.UserId == original.UserId
            && profile.ScopeId == original.ScopeId && profile.Revision == original.Revision && HasPersonalRoot(profile, config));
    }

    // Shared subscriptions already appear in the common catalog. Keep a
    // separate root only when its enabled personal key gives it a distinct scope.
    internal static bool HasPersonalRoot(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config) =>
        IsEnabled(profile, config)
        && (config.PersonalChannelVisibility != "Shared"
            || config.EnablePersonalApiKeys && !string.IsNullOrWhiteSpace(profile.ApiKey));

    private static bool IsEnabled(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config) =>
        config.EnablePersonalApiKeys && !string.IsNullOrWhiteSpace(profile.ApiKey)
        || config.EnablePersonalSubscriptions && profile.Channels.Length > 0;

    private static void ReloadProfiles()
    {
        // Unreadable is not empty: what is known stays until the files are in order.
        try
        {
            if (YouTubePersonalProfiles.Unavailable) YouTubeChannel.LogPublic("[YT] Personal profiles cannot be read; the folders stay as they are.");
            else Volatile.Write(ref _profiles, YouTubePersonalProfiles.Current?.List() ?? Array.Empty<YouTubePersonalProfiles.Snapshot>());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { YouTubeChannel.LogPublic("[YT] Personal profiles unavailable (" + error.GetType().Name + ")."); }
        Interlocked.Increment(ref Revision);
    }

    private static void ProfilesChanged()
    {
        ReloadProfiles();
        if (YouTubeRootMigration.TryRequest("personal settings changed")) return;
        var lifetime = _lifetime;
        if (lifetime == null || lifetime.IsCancellationRequested) return;
        CancellationToken token;
        try { token = lifetime.Token; }
        catch (ObjectDisposedException) { return; }
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                Interlocked.Exchange(ref _refreshQueued, 0);
                token.ThrowIfCancellationRequested();
                await ChannelRefreshInvoker.TriggerRefreshAsync(4).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                PluginEntryPoint.RequestHomeSectionSync("personal settings changed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                YouTubeChannel.LogPublic("[YT] Personal refresh unavailable (" + error.GetType().Name + ").");
            }
        });
    }

    internal static void Stop()
    {
        Stopped = true;
        YouTubeChannelProvenance.Reset();
        YouTubePersonalProfiles.Changed -= ProfilesChanged;
        YouTubeGoogleAuth.Shutdown();
        var lifetime = Interlocked.Exchange(ref _lifetime, null);
        lifetime?.Cancel();
        lifetime?.Dispose();
        try { _harmony?.GetType().GetMethod("UnpatchAll", new[] { typeof(string) })?.Invoke(_harmony, new object[] { HarmonyId }); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { YouTubeChannel.LogPublic("[YT] Personal catalog shutdown incomplete (" + error.GetType().Name + ")."); }
        finally { YouTubePersonalVisibility.Shutdown(); }
        _harmony = null;
        _users = null;
        Volatile.Write(ref _profiles, Array.Empty<YouTubePersonalProfiles.Snapshot>());
    }
}
