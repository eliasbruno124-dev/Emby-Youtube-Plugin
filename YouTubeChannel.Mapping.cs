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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    public partial class YouTubeChannel
    {
        internal static string GetYouTubeWatchUrl(string videoId) =>
            $"https://www.youtube.com/watch?v={videoId}&playsinline=1&enablejsapi=1";

        // Native TV clients do not always have fonts for emoji.
        internal static string BuildEngagementStatsLine(
            long? viewCount,
            long? likeCount,
            long? commentCount,
            bool includeLikes,
            bool includeComments)
        {
            var parts = new List<string>();
            if (viewCount is >= 0)
                parts.Add($"{viewCount.Value.ToString("N0", CultureInfo.InvariantCulture)} views");
            if (includeLikes && likeCount is >= 0)
                parts.Add($"{likeCount.Value.ToString("N0", CultureInfo.InvariantCulture)} likes");
            if (includeComments && commentCount is >= 0)
                parts.Add($"{commentCount.Value.ToString("N0", CultureInfo.InvariantCulture)} comments");

            return string.Join("\n", parts);
        }

        private static string? BuildVideoOverview(string? videoId, string? description,
            long? viewCount, long? likeCount, long? commentCount)
        {
            // API responses may be cached (or stale on network failure). Prefer
            // a genuinely recent extraction, field by field, without treating
            // absent yt-dlp values as zero or erasing API fallback metadata.
            if (videoId != null && YouTubeDirectMetadata.TryGet(videoId, out var direct))
            {
                description = direct.Description ?? description;
                viewCount = direct.ViewCount ?? viewCount;
                likeCount = direct.LikeCount ?? likeCount;
                commentCount = direct.CommentCount ?? commentCount;
            }
            string stats = BuildEngagementStatsLine(viewCount, likeCount, commentCount,
                Plugin.Instance?.Options.ShowLikeCount == true,
                Plugin.Instance?.Options.ShowCommentCount == true);
            if (!string.IsNullOrWhiteSpace(description))
                return (stats.Length > 0 ? stats + "\n\n" : string.Empty) + description;
            return stats.Length > 0 ? stats : description != null ? string.Empty : null;
        }

        private static List<MediaSourceInfo> MakeMediaSources(string videoId, bool isLive = false)
        {
            // Don't set RunTimeTicks here. If we do, Emby Web treats the watch
            // page like a raw stream and the player can hang. Leaving it unset
            // lets the client fall back to YouTube's embed player.
            string url = GetYouTubeWatchUrl(videoId);
            var mediaSource = new MediaSourceInfo
            {
                Id = videoId,
                Path = url,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                Bitrate = 1_000_000,
                SupportsTranscoding = false,
                SupportsDirectStream = false,
                // In direct mode this persisted watch path is metadata identity
                // only; the dynamic callback must produce the playable source.
                SupportsDirectPlay = !YouTubeDirectPlayback.Enabled,
                IsInfiniteStream = isLive,
                RequiresOpening = false,
                RequiresClosing = false,
                RequiresLooping = false,
            };
            DisableMediaSourceProbing(mediaSource);
            return new List<MediaSourceInfo> { mediaSource };
        }

        private static void DisableMediaSourceProbing(MediaSourceInfo mediaSource)
        {
            mediaSource.GetType()
                .GetProperty("SupportsProbing")
                ?.SetValue(mediaSource, false);
        }

        private static List<ChannelItemInfo> ExtractTrendingVideos(
            JsonDocument doc,
            string? effectiveRegion = null)
        {
            var list = new List<ChannelItemInfo>();
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
                return list;

            // Use the same validated region as the request itself. Keeping the
            // effective value explicit prevents an unsupported saved code from
            // disagreeing with the API's default/US fallback.
            var serverRegion = (effectiveRegion ?? string.Empty).Trim();

            foreach (var el in items.EnumerateArray())
            {
                var videoId = YouTubeApi.GetString(el, "id");
                if (string.IsNullOrWhiteSpace(videoId)) continue;

                // Toss anything that's blocked in the selected region.
                if (!string.IsNullOrEmpty(serverRegion)
                    && el.TryGetProperty("contentDetails", out var cdRR)
                    && cdRR.ValueKind == JsonValueKind.Object
                    && cdRR.TryGetProperty("regionRestriction", out var rrEl)
                    && rrEl.ValueKind == JsonValueKind.Object)
                {
                    bool blocked = false;
                    if (rrEl.TryGetProperty("blocked", out var bl)
                        && bl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var b in bl.EnumerateArray())
                            if (string.Equals(b.GetString(), serverRegion, StringComparison.OrdinalIgnoreCase))
                            { blocked = true; break; }
                    }
                    if (!blocked
                        && rrEl.TryGetProperty("allowed", out var al)
                        && al.ValueKind == JsonValueKind.Array)
                    {
                        bool inAllowed = false;
                        foreach (var a in al.EnumerateArray())
                            if (string.Equals(a.GetString(), serverRegion, StringComparison.OrdinalIgnoreCase))
                            { inAllowed = true; break; }
                        if (!inAllowed) blocked = true;
                    }
                    if (blocked) continue;
                }

                var title = YouTubeApi.GetNestedString(el, "snippet", "title") ?? "Untitled";
                var author = YouTubeApi.GetNestedString(el, "snippet", "channelTitle") ?? "Unknown";
                var desc = YouTubeApi.GetNestedString(el, "snippet", "description");
                var pubStr = YouTubeApi.GetNestedString(el, "snippet", "publishedAt");
                var premiere = YouTubeApi.ParsePublishedAt(pubStr);
                var thumb = YouTubeApi.GetStableVideoThumbnailUrl(
                    videoId,
                    YouTubeApi.GetBestThumbnail(el));

                // Harmless language hint for the watch URL.
                var origLang = YouTubeApi.GetNestedString(el, "snippet", "defaultAudioLanguage")
                            ?? YouTubeApi.GetNestedString(el, "snippet", "defaultLanguage");

                // Runtime.
                var duration = YouTubeApi.GetNestedString(el, "contentDetails", "duration");
                var ts = YouTubeApi.ParseDuration(duration);

                // Optional engagement stats for the overview line.
                long? viewCount = null;
                long? likeCount = null;
                long? commentCount = null;
                if (el.TryGetProperty("statistics", out var stats))
                {
                    if (long.TryParse(YouTubeApi.GetString(stats, "viewCount"), out var v)) viewCount = v;
                    if (long.TryParse(YouTubeApi.GetString(stats, "likeCount"), out var l)) likeCount = l;
                    if (long.TryParse(YouTubeApi.GetString(stats, "commentCount"), out var c)) commentCount = c;
                }

                string? apiOverview = BuildVideoOverview(null, desc, viewCount, likeCount, commentCount);

                // Flag currently-live videos early so folder filters see them.
                bool isLive = false;
                if (el.TryGetProperty("liveStreamingDetails", out var lsd))
                {
                    var concurrentViewers = YouTubeApi.GetString(lsd, "concurrentViewers");
                    if (!string.IsNullOrEmpty(concurrentViewers))
                        isLive = true;
                }
                string? overview = BuildVideoOverview(isLive ? null : videoId, desc, viewCount, likeCount, commentCount);
                long? runtimeTicks = ts?.Ticks;
                if (!isLive && YouTubeDirectMetadata.TryGet(videoId, out var direct))
                    runtimeTicks = direct.DurationTicks ?? runtimeTicks;

                // Same Shorts signals we use during enrichment.
                bool isReel = !isLive && !(runtimeTicks > MaxShortTicks) && HasShortsTagOrHashtag(el);

                string itemId = isLive ? LivePrefix + videoId
                    : isReel ? ReelPrefix + videoId
                    : videoId;
                string displayTitle = isLive ? $"🔴 LIVE: {title}"
                    : isReel ? $"▶ Short: {title}"
                    : title;

                var info = new ChannelItemInfo
                {
                    Name = displayTitle,
                    SeriesName = author,
                    Studios = new List<string> { author },
                    Overview = overview,
                    ProductionYear = premiere?.Year,
                    DateCreated = premiere,
                    PremiereDate = premiere,
                    RunTimeTicks = isLive ? null : runtimeTicks,
                    ContentType = MediaBrowser.Model.Channels.ChannelMediaContentType.Episode,
                    Id = itemId,
                    Type = ChannelItemType.Media,
                    MediaType = MediaBrowser.Model.Channels.ChannelMediaType.Video,
                    ImageUrl = thumb,
                    // Use the YouTube video ID as the external ID so the same
                    // video can be recognized across multiple folders.
                    ProviderIds = new MediaBrowser.Model.Entities.ProviderIdDictionary { ["YouTube"] = videoId },
                    MediaSources = MakeMediaSources(videoId, isLive)
                };

                MetaCache[itemId] = new VideoMeta(apiOverview, premiere, premiere?.Year, ts?.Ticks, thumb,
                    DateTime.UtcNow, origLang, desc, viewCount, likeCount, commentCount, true);
                list.Add(info);
            }
            return list;
        }

        // Turns search/channel/playlist API responses into Emby items.
        private static List<ChannelItemInfo> ExtractVideos(JsonDocument doc, bool isPlaylist = false)
        {
            var list = new List<ChannelItemInfo>();
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var el in items.EnumerateArray())
            {
                string? videoId = null;

                if (isPlaylist)
                {
                    videoId = YouTubeApi.GetNestedString(el, "contentDetails", "videoId");

                    // playlistItems puts the video ID under snippet.resourceId.
                    if (string.IsNullOrEmpty(videoId)
                        && el.TryGetProperty("snippet", out var snip)
                        && snip.TryGetProperty("resourceId", out var rid))
                    {
                        videoId = YouTubeApi.GetString(rid, "videoId");
                    }
                }

                // Fall back to search.list-style id when the playlist/uploads
                // shape isn't there. Channel listings switch to search.list
                // once the user picks a non-default sort order.
                if (string.IsNullOrEmpty(videoId) && el.TryGetProperty("id", out var idProp))
                {
                    if (idProp.ValueKind == JsonValueKind.Object)
                        videoId = YouTubeApi.GetString(idProp, "videoId");
                    else if (idProp.ValueKind == JsonValueKind.String)
                        videoId = idProp.GetString();
                }

                if (string.IsNullOrWhiteSpace(videoId)) continue;

                // search.list returns HTML-escaped text ("&#39;", "&quot;");
                // playlist items do not, so only search results are decoded.
                string? Text(string field) { var v = YouTubeApi.GetNestedString(el, "snippet", field); return v == null || isPlaylist ? v : System.Net.WebUtility.HtmlDecode(v); }
                var title = Text("title") ?? "Untitled";
                var author = Text("channelTitle") ?? "Unknown";
                var desc = Text("description");
                var pubStr = YouTubeApi.GetNestedString(el, "snippet", "publishedAt");
                var premiere = YouTubeApi.ParsePublishedAt(pubStr);
                var thumb = YouTubeApi.GetStableVideoThumbnailUrl(
                    videoId,
                    YouTubeApi.GetBestThumbnail(el));

                // Live badge if the lightweight snippet already knows about it.
                var liveBroadcastContent = YouTubeApi.GetNestedString(el, "snippet", "liveBroadcastContent");
                bool isLive = liveBroadcastContent == "live" || liveBroadcastContent == "upcoming";

                string? overview = BuildVideoOverview(isLive ? null : videoId, desc, null, null, null);

                string itemId = isLive ? LivePrefix + videoId : videoId;
                string displayTitle = isLive ? $"🔴 LIVE: {title}" : title;

                var info = new ChannelItemInfo
                {
                    Name = displayTitle,
                    SeriesName = author,
                    Studios = new List<string> { author },
                    Overview = overview,
                    ProductionYear = premiere?.Year,
                    DateCreated = premiere,
                    PremiereDate = premiere,
                    ContentType = MediaBrowser.Model.Channels.ChannelMediaContentType.Episode,
                    Id = itemId,
                    Type = ChannelItemType.Media,
                    MediaType = MediaBrowser.Model.Channels.ChannelMediaType.Video,
                    ImageUrl = thumb,
                    ProviderIds = new MediaBrowser.Model.Entities.ProviderIdDictionary { ["YouTube"] = videoId },
                    MediaSources = MakeMediaSources(videoId, isLive)
                };

                list.Add(info);
            }
            return list;
        }

        private static int ClampVideos(int val) => Math.Clamp(val, 1, 150);

        private static int ClampSearchVideos(int val) => Math.Clamp(val, 1, 150);
    }
}
