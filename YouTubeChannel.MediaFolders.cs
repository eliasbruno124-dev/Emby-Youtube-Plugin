using MediaBrowser.Controller.Channels;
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
        private const int MaxMediaPageRequests = 10;

        // YouTube Music folders list folders, except song/video sections and
        // opened playlists, which load like any playlist.
        private static async Task<ChannelItemResult> LoadMusicFolderAsync(
            string apiKey, PluginConfiguration config, string type, string term, CancellationToken ct)
        {
            var folders = await YouTubeMusicGenres.GetFoldersAsync(type, term, config, ct).ConfigureAwait(false);
            if (folders != null) return folders;
            if (type == YouTubeMusicGenres.PlaylistType)
            {
                // A playlist the Data API does not hand out keeps what Emby
                // stored and is asked again only after a pause. The probe is
                // the first page the load below reads anyway (cached).
                if (YouTubeMusicBrowse.RecentlyFailed(term)) throw YouTubeMusicGenres.Unavailable();
                using var probe = await YouTubeApi.GetPlaylistVideosAsync(apiKey, term, null, ct, music: true).ConfigureAwait(false);
                if (probe == null)
                {
                    YouTubeMusicBrowse.NoteFailed(term);
                    throw YouTubeMusicGenres.Unavailable();
                }
            }
            var videos = await LoadMediaFolderAsync(apiKey, config, type, term, ct).ConfigureAwait(false);
            if (type == YouTubeMusicGenres.PlaylistType && !YouTubeFolderRead.Failed)
            {
                if (videos.Items.Any(item => item.Type == ChannelItemType.Media))
                    YouTubeMusicBrowse.NoteServed(term);
                else
                    YouTubeMusicBrowse.NoteEmpty(term);
            }
            return videos;
        }

        private static async Task<ChannelItemResult> LoadMediaFolderAsync(
            string apiKey,
            PluginConfiguration config,
            string type,
            string term,
            CancellationToken ct)
        {
            if (type == "channellive" && IsChannelId(term))
                return await LoadLiveFolderAsync(apiKey, config, term, ct).ConfigureAwait(false);

            var items = new List<ChannelItemInfo>();
            var limit = type == "search"
                ? ClampSearchVideos(config.MaxSearchVideos)
                : ClampVideos(config.MaxChannelVideos);
            var music = YouTubeMusicGenres.HoldsVideos(type);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
            string? pageToken = null;
            var hasMore = true;
            var reachedEnd = false;
            var observedShorts = false;
            var observedLive = false;
            var pageRequests = 0;
            var usesSearchEndpoint = type == "search"
                || ((type == "channelvideos" || type == "channelshorts")
                    && !string.Equals(config.ChannelSortBy, "date", StringComparison.OrdinalIgnoreCase));
            var maxPageRequests = type == YouTubeMusicGenres.SectionType
                ? 1 // a section is a single list
                : usesSearchEndpoint
                ? Math.Min(5, ((limit + 49) / 50) + 2)
                : MaxMediaPageRequests;

            HashSet<string>? knownShortsIds = null;
            if ((type == "channelvideos" || type == "channelshorts") && IsChannelId(term))
            {
                var shortsProbe = await GetChannelShortVideoIdsAsync(term, ct).ConfigureAwait(false);
                knownShortsIds = shortsProbe.VideoIds;
            }

            while (items.Count < limit && hasMore && pageRequests < maxPageRequests)
            {
                ct.ThrowIfCancellationRequested();

                var requestedPageToken = pageToken ?? string.Empty;
                if (!seenPageTokens.Add(requestedPageToken))
                {
                    Log($"[YT] Stopping {type} pagination for {term}: repeated page token.");
                    break;
                }
                pageRequests++;

                using var doc = await GetMediaPageAsync(apiKey, config, type, term, pageToken, ct)
                    .ConfigureAwait(false);
                if (doc == null)
                {
                    // A channel that took all its videos offline has no list.
                    if (pageToken != null || await CountAsync(apiKey, type, term, ct).ConfigureAwait(false) != 0)
                        YouTubeFolderRead.FailIfStored("YouTube does not know a list right now that still has videos here.");
                    break;
                }

                var batch = ExtractVideos(doc, IsPlaylistDocument(type));
                if (batch.Count == 0 && pageToken == null)
                    await DoubtEmptyListAsync(apiKey, type, term, TotalResults(doc), ct).ConfigureAwait(false);
                if (IsPlaylistDocument(type) && !usesSearchEndpoint) DoubtGap(doc, pageToken, pageRequests);
                pageToken = GetNextPageToken(doc);
                hasMore = !string.IsNullOrEmpty(pageToken);
                if (!hasMore)
                    reachedEnd = true;

                if (batch.Count == 0)
                    continue;

                // Keep the complete unique page until enrichment and folder
                // filtering finish. Cutting it to the requested limit here used
                // to lose valid videos later on the same page whenever an early
                // item was a Short, live, private, or otherwise unplayable.
                var videoIds = KeepUniquePageItems(batch, seenIds);

                if (videoIds.Count > 0)
                    await EnrichBatch(
                            apiKey,
                            batch,
                            videoIds,
                            ct,
                            knownShortsIds,
                            excludeUnknownShortCandidates: !config.ShortsEnabled && !music,
                            music: music)
                        .ConfigureAwait(false);

                CacheInitialThumbnails(batch);
                ApplyCachedMeta(batch);

                if (knownShortsIds != null)
                    ApplyShortsPageMatches(batch, knownShortsIds);

                observedShorts |= batch.Any(item => item.Id.StartsWith(ReelPrefix, StringComparison.Ordinal));
                observedLive |= batch.Any(item => item.Id.StartsWith(LivePrefix, StringComparison.Ordinal));

                ApplyFolderFilters(batch, type, config);
                var remaining = limit - items.Count;
                if (remaining > 0)
                    items.AddRange(batch.Take(remaining));

                if (!config.ShortsEnabled
                    && batch.Count == 0
                    && IsShortsProbeCircuitOpen())
                {
                    YouTubeFolderRead.Fail("YouTube does not answer which videos are Shorts.");
                    break;
                }
            }

            if (hasMore && pageRequests >= maxPageRequests && type != YouTubeMusicGenres.SectionType)
                Log($"[YT] Stopping {type} pagination for {term} after {maxPageRequests} pages.");

            UpdateChannelContentFlags(type, term, observedShorts, observedLive, reachedEnd);

            return items.Count == 0 ? Msg("No results found.") : ToResult(items);
        }

        // YouTube now and then answers with an empty list that is none. Where
        // Emby still has videos, its own count decides for a single unit.
        private static async Task DoubtEmptyListAsync(string apiKey, string type, string term, int listed, CancellationToken ct)
        {
            if (YouTubeFolderRead.Current is not { Stored: not { Length: 0 } }) return;
            if (type == "search")
            {
                YouTubeFolderRead.Fail("YouTube finds nothing for a search that still has videos here.");
                return;
            }
            if (listed == 0 && YouTubeMusicGenres.HoldsVideos(type)) return;
            var count = listed > 0 ? listed : await CountAsync(apiKey, type, term, ct).ConfigureAwait(false);
            if (count > 0) YouTubeFolderRead.Fail("YouTube sent an empty list although it counts videos in it.");
            else if (count == null) YouTubeFolderRead.Doubt("YouTube sent an empty list and no count for it.");
        }

        // How many videos YouTube counts in a list that has some here. Null when
        // it does not say.
        private static async Task<long?> CountAsync(string apiKey, string type, string term, CancellationToken ct) =>
            IsPlaylistDocument(type) && !YouTubeMusicGenres.HoldsVideos(type) && !YouTubeFolderRead.Failed
                && YouTubeFolderRead.Current is { Stored: not { Length: 0 } }
                ? await YouTubeApi.GetVideoCountAsync(apiKey, term, ct).ConfigureAwait(false) : null;

        // A later page without entries, or a full page that names no next one
        // although YouTube counts more.
        private static void DoubtGap(JsonDocument doc, string? pageToken, int pages)
        {
            var entries = doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                ? items.GetArrayLength() : 0;
            if (entries == 0 && pageToken != null
                || entries >= 50 && string.IsNullOrEmpty(GetNextPageToken(doc)) && TotalResults(doc) > pages * 50)
                YouTubeFolderRead.Doubt("YouTube sent a list with a gap.");
        }

        private static async Task<JsonDocument?> GetMediaPageAsync(
            string apiKey,
            PluginConfiguration config,
            string type,
            string term,
            string? pageToken,
            CancellationToken ct)
        {
            return type switch
            {
                "search" => await YouTubeApi.SearchVideosAsync(apiKey, term, pageToken, ct).ConfigureAwait(false),
                YouTubeMusicGenres.SectionType => pageToken == null
                    ? await YouTubeMusicGenres.SectionVideosAsync(term, config, ct).ConfigureAwait(false)
                    : null,
                YouTubeMusicGenres.PlaylistType => await YouTubeApi.GetPlaylistVideosAsync(apiKey, term, pageToken, ct, music: true).ConfigureAwait(false),
                "channelvideos" => await YouTubeApi.GetChannelVideosAsync(apiKey, term, pageToken, ct, config.ChannelSortBy).ConfigureAwait(false),
                "channelshorts" => await YouTubeApi.GetChannelVideosAsync(apiKey, term, pageToken, ct, config.ChannelSortBy).ConfigureAwait(false),
                "channellive" => await YouTubeApi.GetChannelVideosAsync(apiKey, term, pageToken, ct, config.ChannelSortBy).ConfigureAwait(false),
                "playlist" => await YouTubeApi.GetPlaylistVideosAsync(apiKey, term, pageToken, ct).ConfigureAwait(false),
                _ => null
            };
        }

        private static bool IsPlaylistDocument(string type) =>
            type is "playlist" or "channelvideos" or "channelshorts" or "channellive"
                or YouTubeMusicGenres.SectionType or YouTubeMusicGenres.PlaylistType;

        private static int TotalResults(JsonDocument doc) =>
            doc.RootElement.TryGetProperty("pageInfo", out var page) && page.ValueKind == JsonValueKind.Object
                && page.TryGetProperty("totalResults", out var total) && total.TryGetInt32(out var count) ? count : 0;

        private static string? GetNextPageToken(JsonDocument doc)
        {
            return doc.RootElement.TryGetProperty("nextPageToken", out var token)
                ? token.GetString()
                : null;
        }

        private static List<string> KeepUniquePageItems(
            List<ChannelItemInfo> pageItems,
            HashSet<string> seenIds)
        {
            var videoIds = new List<string>();
            var selected = new List<ChannelItemInfo>();

            foreach (var item in pageItems)
            {
                var rawId = StripPrefix(item.Id);
                if (!seenIds.Add(rawId)) continue;
                selected.Add(item);
                videoIds.Add(rawId);
            }

            pageItems.Clear();
            pageItems.AddRange(selected);
            return videoIds;
        }

        private static async Task<ChannelItemResult> LoadLiveFolderAsync(
            string apiKey,
            PluginConfiguration config,
            string channelId,
            CancellationToken ct)
        {
            var liveProbe = await GetChannelLiveAndUpcomingIdsAsync(channelId, ct).ConfigureAwait(false);
            var liveIds = liveProbe.VideoIds;
            if (liveIds.Count == 0 && !liveProbe.LookupSucceeded)
                return Unavailable("Live streams are temporarily unavailable.");

            var limit = ClampVideos(config.MaxChannelVideos);
            var result = new List<ChannelItemInfo>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var orderedIds = liveIds.OrderBy(id => id, StringComparer.Ordinal).ToList();
            var effectiveRegion = await YouTubeApi.ResolveContentRegionAsync(
                apiKey,
                config.TrendingRegion,
                null,
                ct).ConfigureAwait(false);

            for (var index = 0; index < orderedIds.Count && result.Count < limit; index += 50)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = orderedIds.Skip(index).Take(50).ToList();
                using var doc = await YouTubeApi.GetVideoDetailsBatchAsync(apiKey, chunk, ct)
                    .ConfigureAwait(false);
                if (doc == null) continue;

                var playableIds = GetPlayableLiveVideoIds(doc, liveIds);
                foreach (var item in ExtractTrendingVideos(doc, effectiveRegion))
                {
                    var rawId = StripPrefix(item.Id);
                    if (!playableIds.Contains(rawId) || !seenIds.Add(rawId))
                        continue;

                    // ExtractTrendingVideos already gave it the live id and title.
                    if (MetaCache.TryGetValue(item.Id, out var meta))
                    {
                        MetaCache[item.Id] = meta with
                        {
                            RuntimeTicks = null,
                            CachedAt = DateTime.UtcNow
                        };
                    }

                    result.Add(item);
                    if (result.Count >= limit) break;
                }
            }

            if (result.Count > 0 || !YouTubeFolderRead.Failed) ChannelContentFlags.SetHasLive(channelId, result.Count > 0);
            return result.Count > 0 ? ToResult(result) : Msg("No live or upcoming streams found.");
        }

        private static HashSet<string> GetPlayableLiveVideoIds(
            JsonDocument doc,
            HashSet<string> candidateIds)
        {
            var playable = new HashSet<string>(StringComparer.Ordinal);
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
                return playable;

            foreach (var detail in items.EnumerateArray())
            {
                var id = YouTubeApi.GetString(detail, "id");
                if (string.IsNullOrEmpty(id)
                    || !candidateIds.Contains(id)
                    || !IsLiveOrUpcomingVideo(detail))
                    continue;

                NoteBroadcast(id, detail);
                if (detail.TryGetProperty("status", out var status)
                    && status.ValueKind == JsonValueKind.Object)
                {
                    var privacy = YouTubeApi.GetString(status, "privacyStatus");
                    if (string.Equals(privacy, "private", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (status.TryGetProperty("embeddable", out var embeddable)
                        && embeddable.ValueKind == JsonValueKind.False)
                        continue;

                    var upload = YouTubeApi.GetString(status, "uploadStatus");
                    if (!string.IsNullOrEmpty(upload)
                        && !string.Equals(upload, "processed", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(upload, "uploaded", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (detail.TryGetProperty("contentDetails", out var contentDetails)
                    && contentDetails.ValueKind == JsonValueKind.Object
                    && contentDetails.TryGetProperty("contentRating", out var contentRating)
                    && contentRating.ValueKind == JsonValueKind.Object
                    && contentRating.TryGetProperty("ytRating", out var ytRating)
                    && string.Equals(
                        ytRating.GetString(),
                        "ytAgeRestricted",
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                playable.Add(id);
            }

            return playable;
        }

        private static void CacheInitialThumbnails(List<ChannelItemInfo> batch)
        {
            foreach (var item in batch)
            {
                if (string.IsNullOrEmpty(item.ImageUrl) || YouTubeLazyImage.IsLazyPath(item.ImageUrl))
                    continue;

                if (MetaCache.TryGetValue(item.Id, out var existing))
                {
                    if (string.IsNullOrEmpty(existing.ThumbUrl))
                        MetaCache[item.Id] = existing with { ThumbUrl = item.ImageUrl };
                }
                else
                {
                    MetaCache[item.Id] = new VideoMeta(null, null, null, null, item.ImageUrl, DateTime.UtcNow);
                }
            }
        }

        private static void ApplyFolderFilters(
            List<ChannelItemInfo> batch, string type, PluginConfiguration config)
        {
            if (type == "channelvideos")
            {
                batch.RemoveAll(item => item.Id.StartsWith(ReelPrefix, StringComparison.Ordinal)
                                     || item.Id.StartsWith(LivePrefix, StringComparison.Ordinal));
            }
            else if (type == "channelshorts")
            {
                batch.RemoveAll(item => !item.Id.StartsWith(ReelPrefix, StringComparison.Ordinal));
            }
            if (!config.ShortsEnabled)
                batch.RemoveAll(item => item.Id.StartsWith(ReelPrefix, StringComparison.Ordinal));
        }

        private static void UpdateChannelContentFlags(
            string type,
            string term,
            bool observedShorts,
            bool observedLive,
            bool reachedEnd)
        {
            if (!IsChannelId(term))
                return;

            if (observedShorts)
                ChannelContentFlags.SetHasShorts(term, true);
            else if (reachedEnd && !YouTubeFolderRead.Failed && (type == "channelvideos" || type == "channelshorts"))
                ChannelContentFlags.SetHasShorts(term, false);

            if (observedLive)
                ChannelContentFlags.SetHasLive(term, true);
        }

        private static bool IsChannelId(string channelId) =>
            IsSupportedChannelId(channelId);

        // Null when YouTube's page could not be read and nothing is known from
        // an earlier one.
        private static async Task<bool?> ChannelHasShortsAsync(string channelId, CancellationToken ct)
        {
            // The channel's /shorts page is by far the cheapest reliable
            // signal: zero quota and it matches what YouTube itself calls
            // a Short. We used to do heavy enrichment here, which burned
            // quota on every root refresh.
            var probe = await GetChannelShortVideoIdsAsync(channelId, ct).ConfigureAwait(false);
            if (probe.LookupSucceeded) ChannelContentFlags.SetHasShorts(channelId, probe.VideoIds.Count > 0);
            return ChannelContentFlags.Get(channelId)?.HasShorts;
        }

        // Null like above, also when the candidates could not be checked.
        private static async Task<bool?> ChannelHasLiveAsync(string apiKey, string channelId, CancellationToken ct)
        {
            if (!ShowsLiveFolders) return false;
            // First scrape the channel's /streams page without API quota,
            // then validate the small candidate set through videos.list so
            // stale or misleading page badges cannot create an empty folder.
            var probe = await GetChannelLiveAndUpcomingIdsAsync(channelId, ct).ConfigureAwait(false);
            var answered = probe.LookupSucceeded || probe.VideoIds.Count > 0;
            using var optional = YouTubeFolderRead.Optional();
            foreach (var chunk in probe.VideoIds.Chunk(50))
            {
                using var details = await YouTubeApi.GetVideoDetailsBatchAsync(apiKey, chunk, ct).ConfigureAwait(false);
                if (details == null) answered = false;
                else if (GetPlayableLiveVideoIds(details, probe.VideoIds).Count > 0)
                {
                    ChannelContentFlags.SetHasLive(channelId, true);
                    return true;
                }
            }
            if (answered) ChannelContentFlags.SetHasLive(channelId, false);
            return ChannelContentFlags.Get(channelId)?.HasLive;
        }
    }
}
