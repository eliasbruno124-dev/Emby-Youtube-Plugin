using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    public partial class YouTubeChannel
    {
        // Direct playback refuses running and announced streams, so a folder
        // of them would hold nothing that plays.
        internal static bool ShowsLiveFolders => Plugin.Instance?.Options.DirectPlaybackEnabled != true;

        // Ids of the entries with a live or upcoming badge on the channel's
        // /streams page. No API calls, same idea as the Shorts page scraper.
        // Ended streams are on this page too. A badge belongs to the entry
        // around it, so the page data is read as a tree: which id stands next
        // to a badge in the text differs between entries and page versions.
        private static HashSet<string>? ReadLiveIds(string html)
        {
            if (YouTubeManagedResolver.ParseInitialData(html) is not JsonElement page) return null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            void Visit(JsonElement value, string? video)
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray()) Visit(item, video);
                    return;
                }
                if (value.ValueKind != JsonValueKind.Object) return;
                video = VideoIdOf(value, "contentId") ?? VideoIdOf(value, "videoId") ?? video;
                if (video != null && IsLiveBadge(value)) ids.Add(video);
                foreach (var property in value.EnumerateObject()) Visit(property.Value, video);
            }
            Visit(page, null);
            return ids;
        }

        private static string? VideoIdOf(JsonElement value, string name) =>
            YouTubeApi.GetString(value, name) is { Length: 11 } id && id.All(YouTubeDirectPlayback.IsVideoIdCharacter) ? id : null;

        // Today's badge is a thumbnailBadgeViewModel (seen in December 2026),
        // earlier pages had a thumbnailOverlayTimeStatusRenderer. The new one
        // has no style of its own for an announced stream, only a word where
        // others have their length. A wrong candidate is harmless, because
        // videos.list decides.
        private static bool IsLiveBadge(JsonElement value)
        {
            if (YouTubeApi.GetString(value, "style") is "LIVE" or "UPCOMING") return true;
            var badge = YouTubeApi.GetString(value, "badgeStyle");
            return badge != null && badge.StartsWith("THUMBNAIL_OVERLAY_BADGE_STYLE_", StringComparison.Ordinal)
                && (badge.EndsWith("_LIVE", StringComparison.Ordinal)
                    || YouTubeApi.GetString(value, "text") is { Length: > 0 } text && !text.Any(char.IsDigit));
        }

        // Running and announced streams the video lists have shown, with the
        // time from which a look at them pays off. Channel: where one was
        // announced. Followed: the upload watcher has taken it over.
        private sealed record Broadcast(DateTime NextLook, string? Channel, bool Followed);

        private static readonly ConcurrentDictionary<string, Broadcast> Broadcasts = new(StringComparer.Ordinal);
        private static readonly TimeSpan BroadcastCheck = TimeSpan.FromMinutes(30);
        // The Live folder shows soon that an announced stream has begun.
        private static readonly TimeSpan BroadcastStartCheck = TimeSpan.FromMinutes(5);
        // Rooms for a chat are announced years ahead.
        private static readonly TimeSpan MaxBroadcastWait = TimeSpan.FromDays(7);

        private static void NoteBroadcast(string videoId, JsonElement detail)
        {
            var now = DateTime.UtcNow;
            var wait = DateTime.TryParse(YouTubeApi.GetNestedString(detail, "liveStreamingDetails", "scheduledStartTime"),
                CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var start)
                && start > now ? start - now : TimeSpan.Zero;
            var next = now + (wait < MaxBroadcastWait ? wait : MaxBroadcastWait)
                + (wait > TimeSpan.Zero && ShowsLiveFolders ? BroadcastStartCheck : BroadcastCheck);
            Broadcasts.TryGetValue(videoId, out var before);
            Broadcasts[videoId] = new Broadcast(next,
                before?.Channel ?? (IsUpcoming(detail) ? YouTubeApi.GetNestedString(detail, "snippet", "channelId") : null),
                before?.Followed == true);
        }

        // Null when the video is no stream or its stream is over.
        internal static DateTime? NextBroadcastCheck(string videoId) =>
            Broadcasts.TryGetValue(videoId, out var broadcast) ? broadcast.NextLook : null;

        // Streams announced on a channel whose start has come, each once. A
        // stream that runs around the clock was never announced and costs nothing.
        internal static List<string> TakeStartedBroadcasts(string channelId)
        {
            var now = DateTime.UtcNow;
            var started = new List<string>();
            foreach (var (videoId, broadcast) in Broadcasts)
                if (!broadcast.Followed && broadcast.Channel == channelId && broadcast.NextLook <= now
                    && Broadcasts.TryUpdate(videoId, broadcast with { Followed = true }, broadcast))
                    started.Add(videoId);
            return started;
        }

        private static readonly ConcurrentDictionary<string, ShortsPageCacheEntry> LiveStreamsPageCache =
            new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> LiveStreamsPageLocks =
            new(StringComparer.Ordinal);
        private static readonly TimeSpan LiveStreamsPageCacheTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan LiveStreamsPageEmptyCacheTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan LiveStreamsPageStaleFallbackTtl = TimeSpan.FromMinutes(15);

        // Live state is volatile. Positive results are deliberately short-lived
        // so an ended stream cannot remain classified as live for hours.
        private static async Task<ChannelPageProbeResult> GetChannelLiveAndUpcomingIdsAsync(
            string channelId, CancellationToken cancellationToken)
        {
            if (!IsChannelId(channelId))
                return new ChannelPageProbeResult(new HashSet<string>(StringComparer.Ordinal), true);

            if (LiveStreamsPageCache.TryGetValue(channelId, out var cached)
                && (DateTime.UtcNow - cached.CachedAt)
                    < (cached.VideoIds.Count == 0 ? LiveStreamsPageEmptyCacheTtl : LiveStreamsPageCacheTtl))
                return new ChannelPageProbeResult(
                    new HashSet<string>(cached.VideoIds, StringComparer.Ordinal),
                    true);

            var probeLock = LiveStreamsPageLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
            await probeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (LiveStreamsPageCache.TryGetValue(channelId, out cached)
                    && (DateTime.UtcNow - cached.CachedAt)
                        < (cached.VideoIds.Count == 0 ? LiveStreamsPageEmptyCacheTtl : LiveStreamsPageCacheTtl))
                    return new ChannelPageProbeResult(
                        new HashSet<string>(cached.VideoIds, StringComparer.Ordinal),
                        true);

                try
                {
                    var url = $"https://www.youtube.com/channel/{channelId}/streams";
                    var html = await GetShortsPageHtmlAsync(url, cancellationToken).ConfigureAwait(false);
                    var ids = IsUsableStreamsPage(html) ? ReadLiveIds(html) : null;
                    if (ids == null)
                        throw new InvalidOperationException("YouTube returned a consent, block, or incomplete streams page.");

                    LiveStreamsPageCache[channelId] = new ShortsPageCacheEntry(ids, DateTime.UtcNow);
                    Log($"[YT] Live streams page probe for {channelId}: {ids.Count} live/upcoming ids");
                    return new ChannelPageProbeResult(ids, true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log($"[YT] Live streams page probe failed for {channelId} ({ex.GetType().Name}).");
                    if (LiveStreamsPageCache.TryGetValue(channelId, out var stale)
                        && (DateTime.UtcNow - stale.CachedAt) < LiveStreamsPageStaleFallbackTtl)
                    {
                        return new ChannelPageProbeResult(
                            new HashSet<string>(stale.VideoIds, StringComparer.Ordinal),
                            false);
                    }
                    return new ChannelPageProbeResult(new HashSet<string>(StringComparer.Ordinal), false);
                }
            }
            finally
            {
                probeLock.Release();
            }
        }

        private static bool IsUsableStreamsPage(string? html)
        {
            if (string.IsNullOrWhiteSpace(html) || html.Length < 512)
                return false;

            return html.IndexOf("ytInitialData", StringComparison.Ordinal) >= 0
                && (html.IndexOf("channelMetadataRenderer", StringComparison.Ordinal) >= 0
                    || html.IndexOf("tabRenderer", StringComparison.Ordinal) >= 0
                    || html.IndexOf("videoId", StringComparison.Ordinal) >= 0);
        }
    }
}
