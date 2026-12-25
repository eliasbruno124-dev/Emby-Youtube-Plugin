using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using System.Text.Json;

namespace Emby.YouTubePlugin;

// "My YouTube account": folders of a user signed in with Google
// (YouTubeGoogleAuth). Ids are personal_x_<scope>_acct_<inner>, so the
// existing per-user visibility hooks hide them from every other Emby user,
// independent of PersonalChannelVisibility: account data is never shared.
public partial class YouTubeChannel
{
    internal const string AccountMarker = "acct_";
    private const int MaxSubscriptionPages = 20; // 1000 channels, 20 units
    private const int MaxPlaylistPages = 10;     // 500 playlists, 10 units

    private static void AddAccountRoots(List<ChannelItemInfo> items, PluginConfiguration snapshot)
    {
        foreach (var profile in YouTubePersonalCatalog.AccountProfiles(snapshot))
        {
            // A fixed name: the Google account name is shown only inside the
            // settings page, never as library metadata.
            YouTubePersonalVisibility.MarkPersonalContent();
            items.Add(Folder("My YouTube account", YouTubePersonalCatalog.Wrap(profile.ScopeId, AccountMarker + "root"),
                FolderIcons.Account));
        }
    }

    private async Task<ChannelItemResult> GetAccountItemsAsync(string scope, string inner, PluginConfiguration config,
        CancellationToken ct)
    {
        var profile = YouTubePersonalCatalog.AccountProfiles(config).SingleOrDefault(p => p.ScopeId == scope);
        // Signed out: the root scan removes the whole tree.
        if (profile == null || inner.Length == 0) return Unavailable("Nobody is signed in to YouTube here.");
        var accessToken = await YouTubeGoogleAuth.GetAccessTokenAsync(profile, config, ct).ConfigureAwait(false);
        if (accessToken == null)
        {
            LogPublic("[YT] Account folder " + Kind(inner) + ": no valid Google access token.");
            return Unavailable("Google sign-in expired or unavailable. Sign in again under My YouTube.");
        }
        var configurationHash = PluginEntryPoint.ComputeConfigHash(config);
        var catalogRevision = Interlocked.Read(ref YouTubePersonalCatalog.Revision);
        using var context = new YouTubePersonalRequestContext(profile.UserId, profile.Revision,
            "google|" + profile.GoogleRefreshToken, false, accessToken,
            () => YouTubePersonalCatalog.IsAccountCurrent(profile, configurationHash, catalogRevision));
        // GetJsonAsync replaces this placeholder key by the bearer token.
        const string key = "oauth";
        var local = new PluginConfiguration
        {
            ApiKey = key, ShowShorts = config.ShowShorts, HideShorts = config.HideShorts,
            ShowLikeCount = config.ShowLikeCount, ShowCommentCount = config.ShowCommentCount,
            ChannelSortBy = config.ChannelSortBy, MaxChannelVideos = config.MaxChannelVideos,
            MaxSearchVideos = config.MaxSearchVideos
        };
        ChannelItemResult result;
        try
        {
            result = inner switch
            {
                "root" => ToResult(new List<ChannelItemInfo>
                {
                    Folder("Subscriptions", AccountMarker + "subs", FolderIcons.Subscriptions),
                    Folder("Playlists", AccountMarker + "lists", FolderIcons.Playlists),
                    Folder("Liked videos", AccountMarker + "likes", FolderIcons.Liked)
                }),
                "subs" => await LoadSubscriptionsAsync(ct).ConfigureAwait(false),
                "lists" => await LoadAccountPlaylistsAsync(ct).ConfigureAwait(false),
                "likes" => await LoadLikedVideosAsync(local, ct).ConfigureAwait(false),
                _ => await GetStandardFolderAsync(inner, key, local, ct).ConfigureAwait(false)
            };
            context.EnsureCurrent();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (YouTubeUnavailableException) { throw; }
        catch (OperationCanceledException error)
        {
            // Not Emby's cancellation: the profile, sign-in or settings changed
            // during the request (EnsureCurrent). Say so instead of failing silently.
            LogPublic("[YT] Account folder " + Kind(inner) + " discarded: " + error.Message);
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LogPublic("[YT] Account folder " + Kind(inner) + " refresh failed (" + error.GetType().Name + ": " + error.Message + ").");
            return Unavailable("YouTube is temporarily unavailable. Check My YouTube settings.");
        }
        // Folder type and counts only: no channel names, IDs or tokens.
        LogPublic("[YT] Account folder " + Kind(inner) + ": " + result.Items.Count(item => item.Type == ChannelItemType.Folder && item.Id != MessageId)
            + " folders, " + result.Items.Count(item => item.Type != ChannelItemType.Folder) + " videos"
            + (result.Items.FirstOrDefault(item => item.Id == MessageId) is { } message ? ", message: " + message.Name : "") + ".");
        foreach (var item in result.Items)
        {
            if (item.Type == ChannelItemType.Folder)
                item.Id = YouTubePersonalCatalog.Wrap(scope, item.Id.StartsWith(AccountMarker, StringComparison.Ordinal)
                    ? item.Id : AccountMarker + item.Id);
            // Like own subscriptions (GetPersonalItemsAsync): a studio would
            // become a library-wide item that names the user's channels.
            item.Studios = new List<string>();
        }
        return result;
    }

    private static async Task<ChannelItemResult> LoadSubscriptionsAsync(CancellationToken ct)
    {
        var folders = new List<ChannelItemInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; page < MaxSubscriptionPages; page++)
        {
            using var doc = await YouTubeApi.GetMySubscriptionsAsync(pageToken, ct).ConfigureAwait(false);
            if (doc == null)
            {
                YouTubeFolderRead.FailIfStored("YouTube does not return the subscriptions right now.");
                break;
            }
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("snippet", out var snippet)) continue;
                    var channelId = snippet.TryGetProperty("resourceId", out var resource)
                        && resource.TryGetProperty("channelId", out var idValue) ? idValue.GetString() : null;
                    if (channelId == null || !IsCanonicalChannelId(channelId) || !seen.Add(channelId)) continue;
                    // The channel's uploads list (UU…), not the Videos/Shorts/Live
                    // split of a normal channel: Emby fills channel folders only
                    // during its refresh, to ContentRefreshDepth (4) levels, and
                    // never on browse. The split put the videos on level 5
                    // (root, account, Subscriptions, channel, Videos), so they
                    // stayed empty. Uploads include Shorts when enabled.
                    folders.Add(Folder(AccountText(snippet, "title") ?? channelId,
                        "playlist" + FolderSeparator + "UU" + channelId.Substring(2), AccountThumbnail(snippet)));
                }
            DoubtGap(doc, pageToken, page + 1);
            pageToken = GetNextPageToken(doc);
            if (string.IsNullOrEmpty(pageToken)) break;
        }
        return folders.Count == 0 ? NothingHere("No subscriptions found.") : ToResult(folders);
    }

    private static async Task<ChannelItemResult> LoadAccountPlaylistsAsync(CancellationToken ct)
    {
        var folders = new List<ChannelItemInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; page < MaxPlaylistPages; page++)
        {
            using var doc = await YouTubeApi.GetMyPlaylistsAsync(pageToken, ct).ConfigureAwait(false);
            if (doc == null)
            {
                YouTubeFolderRead.FailIfStored("YouTube does not return the playlists right now.");
                break;
            }
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
                    if (id is not { Length: > 2 and <= 64 } || !id.All(c => IsResourceIdCharacter(c))
                        || !seen.Add(id) || !item.TryGetProperty("snippet", out var snippet)) continue;
                    folders.Add(Folder(AccountText(snippet, "title") ?? id, "playlist" + FolderSeparator + id, AccountThumbnail(snippet)));
                }
            DoubtGap(doc, pageToken, page + 1);
            pageToken = GetNextPageToken(doc);
            if (string.IsNullOrEmpty(pageToken)) break;
        }
        return folders.Count == 0 ? NothingHere("No playlists found.") : ToResult(folders);
    }

    // There is no second source for these lists.
    private static ChannelItemResult NothingHere(string text)
    {
        YouTubeFolderRead.Doubt("YouTube sent an empty list for a Google account that still has content here.");
        return Msg(text);
    }

    // channels.list mine=true names the likes playlist (normally "LL"; empty
    // when the account has no channel or hides it). Watch Later and History
    // are not readable through the API since 2016, so there is no folder.
    private static async Task<ChannelItemResult> LoadLikedVideosAsync(PluginConfiguration local, CancellationToken ct)
    {
        string? likes = null;
        using (var doc = await YouTubeApi.GetMyChannelAsync(ct).ConfigureAwait(false))
        {
            if (doc != null && doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                && items.GetArrayLength() > 0 && items[0].TryGetProperty("contentDetails", out var details)
                && details.TryGetProperty("relatedPlaylists", out var related)
                && related.TryGetProperty("likes", out var likesValue))
                likes = likesValue.GetString();
        }
        if (likes is not { Length: >= 2 and <= 64 } || !likes.All(c => IsResourceIdCharacter(c)))
            return NothingHere("Liked videos are not available for this account.");
        return await LoadMediaFolderAsync(local.ApiKey, local, "playlist", likes, ct).ConfigureAwait(false);
    }

    // "channelvideos_x_UC…" -> "channelvideos": the folder kind without its ID.
    private static string Kind(string inner)
    {
        var separator = inner.IndexOf(FolderSeparator, StringComparison.Ordinal);
        return separator > 0 ? inner.Substring(0, separator) : inner;
    }

    private static bool IsResourceIdCharacter(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-';

    private static string? AccountText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text : null;

    private static string? AccountThumbnail(JsonElement snippet)
    {
        if (!snippet.TryGetProperty("thumbnails", out var thumbnails) || thumbnails.ValueKind != JsonValueKind.Object) return null;
        foreach (var size in new[] { "high", "medium", "default" })
            if (thumbnails.TryGetProperty(size, out var thumb) && AccountText(thumb, "url") is { } url
                && url.StartsWith("https://", StringComparison.Ordinal)) return url;
        return null;
    }
}
