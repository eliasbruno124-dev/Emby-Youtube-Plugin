using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    public partial class YouTubeChannel
    {
        private static async Task<ChannelItemResult> BuildRootItemsAsync(
            string apiKey, PluginConfiguration config, CancellationToken ct)
        {
            var items = new List<ChannelItemInfo>();

            await AddWatchLaterFoldersAsync(items, apiKey, config, ct).ConfigureAwait(false);

            if (config.ShowTrending)
                items.Add(Folder("🔥 Trending", "trending_x_all", FolderIcons.Trending));

            if (config.ShowCategories)
                items.Add(Folder("📂 Categories", "categories_x_root", FolderIcons.Categories));
            else if (YouTubeMusicGenres.ShowsOwnRootFolder(config))
                items.Add(Folder("🎵 Music", YouTubeMusicGenres.RootFolderId, FolderIcons.ForCategory(YouTubeMusicGenres.MusicCategoryId)));

            await AddSavedContentFoldersAsync(items, apiKey, config, ct).ConfigureAwait(false);
            // A channel can be configured as handle and as id, a playlist twice.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            items.RemoveAll(item => !seen.Add(item.Id));
            if (apiKey.Length == 0)
            {
                // Nothing new without a key. What Emby has stays with its
                // watched marks until there is one again.
                var read = YouTubeFolderRead.Current!;
                items.RemoveAll(item => !read.Holds(item.Id));
            }
            var common = items.Count > 0;
            await AddPersonalRootsAsync(items, config, ct).ConfigureAwait(false);
            if (apiKey.Length == 0 && (common || items.Count == 0)) items.Insert(0, Message(NoApiKey));

            Log($"[YT] Root level: returning {items.Count} items");
            return ToResult(items);
        }

        private static async Task AddWatchLaterFoldersAsync(
            List<ChannelItemInfo> items, string apiKey, PluginConfiguration config, CancellationToken ct)
        {
            var playlistIds = SplitConfiguredItems(config.WatchLaterPlaylist)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            for (var index = 0; index < playlistIds.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var playlistId = playlistIds[index];
                if (IsPrivateWatchLaterPlaylistId(playlistId))
                {
                    Log($"[YT] Skipping unsupported private Watch Later playlist: {playlistId}");
                    continue;
                }
                if (!IsSupportedPublicPlaylistId(playlistId))
                {
                    Log($"[YT] Skipping unsupported auto-refreshed playlist ID: {playlistId}");
                    continue;
                }

                var details = await YouTubeApi.GetPlaylistDetailsAsync(apiKey, playlistId, ct)
                    .ConfigureAwait(false);
                if (details.lookupSucceeded && details.videoCount <= 0 && !IsLost(details.name, playlistId))
                {
                    Log($"[YT] Skipping empty auto-refreshed playlist folder: {playlistId}");
                    continue;
                }

                var displayName = playlistIds.Count == 1
                    ? "\u2B50 " + (details.name ?? "Auto-refreshed playlist")
                    : "\u2B50 " + (details.name ?? $"Auto-refreshed playlist {index + 1}");

                AddNamed(items, details.name, Folder(
                    displayName,
                    $"playlist{FolderSeparator}{playlistId}",
                    details.thumb ?? FolderIcons.WatchLater));
            }
        }

        // YouTube does not know a playlist that has a folder here: it is private
        // now, or gone. The folder stays until it is removed in the settings.
        private static bool IsLost(string? name, string playlistId) =>
            name == null && YouTubeFolderRead.Current!.Holds($"playlist{FolderSeparator}{playlistId}");

        // Without a name from YouTube a stored folder keeps the one it has.
        private static void AddNamed(List<ChannelItemInfo> items, string? name, ChannelItemInfo folder)
        {
            if (name == null) YouTubeFolderRead.Unnamed(folder);
            items.Add(folder);
        }

        // Names stored folders again whose configured handle has no channel id,
        // because a folder that is missing in the list is deleted.
        private static void KeepStored(List<ChannelItemInfo> items, string prefix)
        {
            var read = YouTubeFolderRead.Current!;
            var listed = items.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stored in read.Require())
                if (read.IdOf(stored) is var id && id.StartsWith(prefix, StringComparison.Ordinal) && listed.Add(id))
                    items.Add(Folder(stored.Name, id, null));
        }

        private static async Task AddSavedContentFoldersAsync(
            List<ChannelItemInfo> items, string apiKey, PluginConfiguration config, CancellationToken ct)
        {
            if (YouTubePersonalRequestContext.Current != null)
            {
                if (!await AddConfiguredTermsAsync(items, apiKey, SplitConfiguredItems(config.SavedItems), ct).ConfigureAwait(false))
                    KeepStored(items, "channel_x_");
                return;
            }
            var hash = PluginEntryPoint.ComputeConfigHash(config);
            var revision = Interlocked.Read(ref YouTubePersonalCatalog.Revision);
            var snapshot = YouTubeChannelProvenance.Copy(config);
            if (PluginEntryPoint.ComputeConfigHash(snapshot) != hash)
                throw new OperationCanceledException("YouTube configuration changed during snapshot capture.");
            var shared = YouTubePersonalCatalog.SharedChannels(snapshot).ToArray();
            YouTubeChannelProvenance.EnsureCurrent(hash, revision);
            var adminItems = new List<ChannelItemInfo>();
            var complete = await AddConfiguredTermsAsync(adminItems, apiKey, SplitConfiguredItems(snapshot.SavedItems), ct,
                (handle, id) => YouTubeAdminProvenance.Record(snapshot, handle, id),
                handle => YouTubeAdminProvenance.KnownChannel(snapshot, handle)).ConfigureAwait(false);
            var adminIds = adminItems.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            // Which stored channel an unknown handle belongs to cannot be told,
            // so all of them stay.
            if (!complete) KeepStored(adminItems, "channel_x_");
            items.AddRange(adminItems);
            var sharedIds = new List<string>();
            foreach (var term in shared)
            {
                var contribution = new List<ChannelItemInfo>();
                if (!await AddConfiguredTermsAsync(contribution, apiKey, new[] { term }, ct,
                    knownAdmin: handle => YouTubeAdminProvenance.KnownChannel(snapshot, handle)).ConfigureAwait(false))
                    KeepStored(items, YouTubeChannelProvenance.Wrap(YouTubeChannelProvenance.Token(term), ""));
                foreach (var item in contribution)
                {
                    sharedIds.Add(item.Id);
                    if (adminIds.Add(item.Id))
                    {
                        item.Id = YouTubeChannelProvenance.Wrap(YouTubeChannelProvenance.Token(term), item.Id);
                        items.Add(item);
                    }
                }
            }
            YouTubeChannelProvenance.Publish(hash, revision,
                adminItems.Where(item => item.Id.StartsWith("channel_x_", StringComparison.Ordinal)
                    && IsSupportedChannelId(item.Id.Substring("channel_x_".Length))).Select(item => item.Id), sharedIds, shared);
            // Includes admin-only legacy roots: a later removal must never be
            // bypassed by the visibility adapter's initial absence cache.
            if (adminItems.Any(item => item.Id.StartsWith("channel_x_", StringComparison.Ordinal)) || sharedIds.Count > 0)
                YouTubePersonalVisibility.MarkPersonalContent();
        }

        // False when a handle has no channel id: YouTube did not answer or does
        // not know it, and no earlier answer is recorded.
        private static async Task<bool> AddConfiguredTermsAsync(List<ChannelItemInfo> items, string apiKey,
            IEnumerable<string> saved, CancellationToken ct, Action<string, string>? adminResolved = null, Func<string, string?>? knownAdmin = null)
        {
            var complete = true;
            foreach (var term in saved.Distinct(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();

                if (IsSupportedHandle(term))
                {
                    Log($"[YT] Loading handle: {term}");
                    var details = await YouTubeApi.GetChannelDetailsAsync(apiKey, term, true, ct)
                        .ConfigureAwait(false);
                    Log($"[YT] Handle {term} resolved to id={details.id}, name={details.name}");
                    var channelId = details.id != null && IsSupportedChannelId(details.id) ? details.id : null;
                    if (channelId != null) adminResolved?.Invoke(term, channelId);
                    else channelId = knownAdmin?.Invoke(term);
                    if (channelId == null)
                    {
                        complete = false;
                        if (!details.answered) YouTubeFolderRead.Current!.RootIncomplete = true;
                        else Log($"[YT] {term} is not known to YouTube. Check the spelling in the plugin settings.");
                        continue;
                    }
                    AddNamed(items, details.name, Folder(
                        details.name ?? term,
                        $"channel{FolderSeparator}{channelId}",
                        details.thumb));
                }
                else if (IsSupportedChannelId(term))
                {
                    var details = await YouTubeApi.GetChannelDetailsAsync(apiKey, term, false, ct)
                        .ConfigureAwait(false);
                    AddNamed(items, details.name, Folder(
                        details.name ?? "Channel",
                        $"channel{FolderSeparator}{term}",
                        details.thumb));
                }
                else if (IsPrivateWatchLaterPlaylistId(term))
                {
                    Log($"[YT] Skipping unsupported private Watch Later playlist: {term}");
                }
                else if (IsSupportedPublicPlaylistId(term))
                {
                    var details = await YouTubeApi.GetPlaylistDetailsAsync(apiKey, term, ct)
                        .ConfigureAwait(false);
                    if (details.lookupSucceeded && details.videoCount <= 0 && !IsLost(details.name, term))
                    {
                        Log($"[YT] Skipping empty saved playlist folder: {term}");
                        continue;
                    }

                    AddNamed(items, details.name, Folder(
                        details.name ?? "Playlist",
                        $"playlist{FolderSeparator}{term}",
                        details.thumb));
                }
                else if (HasReservedResourcePrefix(term))
                {
                    Log($"[YT] Skipping malformed or unsupported configured YouTube ID: {term}");
                }
                else
                {
                    items.Add(Folder(
                        $"Search: {term}",
                        $"search{FolderSeparator}{term}",
                        FolderIcons.Search));
                }
            }
            return complete;
        }

        internal static IEnumerable<string> ConfiguredTerms(string? value) => SplitConfiguredItems(value);
        internal static bool IsCanonicalChannelId(string value) => IsSupportedChannelId(value);
        internal static bool IsCanonicalHandle(string value) => IsSupportedHandle(value);

        private static IEnumerable<string> SplitConfiguredItems(string? value) =>
            (value ?? string.Empty)
                .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0);

        internal static bool HasConfiguredSavedChannels(string? value) =>
            SplitConfiguredItems(value)
                .Any(term => IsSupportedHandle(term) || IsSupportedChannelId(term));

        internal static bool IsSavedChannelRootExternalId(string? externalId) =>
            !string.IsNullOrEmpty(externalId)
            && (externalId.StartsWith($"channel{FolderSeparator}", StringComparison.Ordinal)
                || YouTubeChannelProvenance.TryParse(externalId, out _, out var sharedInner) && sharedInner.StartsWith("channel_x_", StringComparison.Ordinal)
                || YouTubePersonalCatalog.TryParse(externalId, out _, out var inner)
                    && (inner == "root" || YouTubePersonalCatalog.TryParseOwn(inner, out _, out var ownInner) && ownInner.StartsWith("channel_x_", StringComparison.Ordinal)));

        private static ChannelItemInfo Folder(string name, string id, string? imageUrl) =>
            new()
            {
                Name = name,
                Id = id,
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
                MediaType = ChannelMediaType.Video,
                ImageUrl = imageUrl
            };

        private static async Task<ChannelItemResult> BuildChannelSubfoldersAsync(
            string apiKey, PluginConfiguration config, string term, CancellationToken ct)
        {
            var read = YouTubeFolderRead.Current!;
            string? channelId = term, channelThumb;
            if (IsSupportedChannelId(term))
                // Only for the picture of the subfolders.
                using (YouTubeFolderRead.Optional())
                    channelThumb = (await YouTubeApi.GetChannelDetailsAsync(apiKey, term, false, ct).ConfigureAwait(false)).thumb;
            else
                (channelId, _, channelThumb, _) = await YouTubeApi.GetChannelDetailsAsync(apiKey, term, true, ct).ConfigureAwait(false);
            if (channelId == null || !IsSupportedChannelId(channelId))
                return Unavailable("YouTube does not know this channel.");

            // The layout a channel got first stays. Emby cannot move a video to
            // another folder: it would delete it with its watched state and add
            // it again. A Shorts folder stays as long as it has content, because
            // the channel's Shorts page does not list every Short.
            var stored = read.Require();
            BaseItem? Stored(string type) => stored.FirstOrDefault(item => read.IdOf(item) == type + FolderSeparator + channelId);
            var folders = new List<ChannelItemInfo>();
            if (config.ShortsEnabled)
            {
                var shorts = Stored("channelshorts");
                if ((await ChannelHasShortsAsync(channelId, ct).ConfigureAwait(false) ?? shorts != null)
                    || shorts != null && YouTubeFolderRead.HasContent(shorts))
                    folders.Add(Folder("⚡ Shorts", $"channelshorts{FolderSeparator}{channelId}", channelThumb ?? FolderIcons.Shorts));
            }
            if (await ChannelHasLiveAsync(apiKey, channelId, ct).ConfigureAwait(false) ?? Stored("channellive") != null)
                folders.Add(Folder("🔴 Live & Upcoming", $"channellive{FolderSeparator}{channelId}", channelThumb ?? FolderIcons.Live));

            // A new channel with nothing but videos shows them directly, so
            // users don't have to click through a folder with a single child.
            if (stored.Length > 0 ? Stored("channelvideos") != null : folders.Count > 0)
            {
                folders.Insert(0, Folder("📺 Videos", $"channelvideos{FolderSeparator}{channelId}", channelThumb ?? FolderIcons.Videos));
                return ToResult(folders);
            }
            var videos = await LoadMediaFolderAsync(apiKey, config, "channelvideos", channelId, ct).ConfigureAwait(false);
            if (folders.Count == 0) return videos;
            folders.AddRange(videos.Items.Where(item => item.Id != MessageId));
            return ToResult(folders);
        }

        private static async Task<ChannelItemResult> LoadCategoryRootAsync(
            string apiKey, PluginConfiguration config, CancellationToken ct)
        {
            var configuredRegion = string.IsNullOrWhiteSpace(config.TrendingRegion)
                ? "US"
                : config.TrendingRegion.Trim();
            var region = await YouTubeApi.ResolveContentRegionAsync(
                apiKey,
                configuredRegion,
                "US",
                ct).ConfigureAwait(false) ?? "US";

            var candidates = await GetAssignableCategoriesAsync(apiKey, region, ct)
                .ConfigureAwait(false);
            var nonEmpty = await ProbeNonEmptyCategoriesAsync(apiKey, region, candidates, config.ShortsEnabled, ct)
                .ConfigureAwait(false);

            var items = candidates
                .Where(c => nonEmpty.ContainsKey(c.id)
                    || c.id == YouTubeMusicGenres.MusicCategoryId && config.ShowMusicGenres)
                .Select(c => Folder(c.name, $"category{FolderSeparator}{c.id}", FolderIcons.ForCategory(c.id)))
                .ToList();

            return items.Count == 0
                ? Msg("No categories available.")
                : ToResult(items);
        }

        private static async Task<List<(string id, string name)>> GetAssignableCategoriesAsync(
            string apiKey, string region, CancellationToken ct)
        {
            using var catDoc = await YouTubeApi.GetVideoCategoriesAsync(apiKey, region, ct)
                .ConfigureAwait(false);
            var candidates = new List<(string id, string name)>();
            if (catDoc == null
                || !catDoc.RootElement.TryGetProperty("items", out var catItems)
                || catItems.ValueKind != JsonValueKind.Array)
                return candidates;

            foreach (var category in catItems.EnumerateArray())
            {
                var id = YouTubeApi.GetString(category, "id");
                var name = YouTubeApi.GetNestedString(category, "snippet", "title");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                if (category.TryGetProperty("snippet", out var snippet)
                    && snippet.TryGetProperty("assignable", out var assignable)
                    && assignable.ValueKind == JsonValueKind.False) continue;
                candidates.Add((id, NormalizeCategoryName(name)));
            }

            return candidates;
        }

        private static string NormalizeCategoryName(string name)
        {
            return string.Equals(name, "Autos & Vehicles", StringComparison.OrdinalIgnoreCase)
                ? "Cars & Vehicles"
                : name;
        }

        private static async Task<ConcurrentDictionary<string, byte>> ProbeNonEmptyCategoriesAsync(
            string apiKey,
            string region,
            List<(string id, string name)> candidates,
            bool showShorts,
            CancellationToken ct)
        {
            var nonEmpty = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            var folder = YouTubeFolderRead.Current!;
            using var probeSem = new SemaphoreSlim(6, 6);
            await Task.WhenAll(candidates.Select(async category =>
            {
                await probeSem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // A category YouTube gives no answer for stays as it is,
                    // the others are updated.
                    using var probe = YouTubeFolderRead.Optional();
                    using var doc = await YouTubeApi.GetTrendingAsync(apiKey, region, category.id, ct)
                        .ConfigureAwait(false);
                    if (doc == null)
                    {
                        if (YouTubeFolderRead.Failed && folder.Holds("category" + FolderSeparator + category.id))
                            nonEmpty.TryAdd(category.id, 1);
                        return;
                    }

                    var videos = ExtractTrendingVideos(doc, region);
                    // When Shorts are off, run the same local URL probe we use
                    // when actually opening the folder. Otherwise a category
                    // that's all Shorts would show up here but be empty inside.
                    if (!showShorts)
                    {
                        await ApplyShortsProbeUpgradeAsync(videos, ct).ConfigureAwait(false);
                        videos.RemoveAll(v => v.Id.StartsWith(ReelPrefix, StringComparison.Ordinal));
                    }

                    if (videos.Count > 0)
                        nonEmpty.TryAdd(category.id, 1);
                }
                finally
                {
                    probeSem.Release();
                }
            })).ConfigureAwait(false);

            return nonEmpty;
        }
    }
}
