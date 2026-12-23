using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // Shows new uploads of followed channels within minutes instead of at the
    // next channel scan. Emby asks the plugin for a folder's videos only while
    // it scans the channel, so a new video used to wait for Emby's scheduled
    // "Refresh Internet Channels" task plus up to 55 minutes of uploads cache.
    //
    // Every minute this reads YouTube's public RSS feed of each channel and
    // public playlist that has a folder in the library: admin channels and
    // playlists, shared and own subscriptions, and the Subscriptions and
    // public playlists of a signed-in Google account (YouTube Music folders
    // are not watched). The feeds cost no API quota. A video id the feed did
    // not list before drops that list's cache and refills only its folders,
    // the same way Emby's scan fills each folder (about 1 to 2 quota units).
    // A playlist feed lists the first 15 entries in playlist order, so it
    // only notices additions at the top of the list.
    //
    // The feeds have failed intermittently since December 2025 (404/500 for
    // active channels). A failed feed changes nothing; the scheduled scan
    // still applies. Requests are spread over the round, at most one every two
    // seconds (the round grows beyond a minute above 30 feeds), and pause for
    // half an hour when YouTube answers 429.
    internal static class YouTubeUploadWatcher
    {
        private static readonly TimeSpan MinRound = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan FeedSpacing = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan NoFeedPause = TimeSpan.FromHours(24);
        private const int NoFeedFailures = 3;
        private static readonly TimeSpan ThrottlePause = TimeSpan.FromMinutes(30);
        // The feed server answers 503 in bursts for hours (on Elias' server
        // daily around 04-07 UTC). Three 5xx answers in a row end the round
        // and pause the watcher 5 minutes, doubling up to 30 while it lasts;
        // the first round that reads a feed again resets the pause.
        private const int UnavailableInARow = 3;
        private static readonly TimeSpan UnavailableFirstPause = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan UnavailableMaxPause = TimeSpan.FromMinutes(30);
        private static TimeSpan _unavailablePause = TimeSpan.Zero;
        private const int KnownLimit = 60;
        // A video the feed lists before the uploads playlist does is refilled
        // again after 2, 4, 8, 16 and 32 minutes, then given up (about an
        // hour, 6 fills). A Short never shows up when Shorts are switched off,
        // or after a fill when the channel has a Videos folder but no Shorts
        // folder, so there a pending id that YouTube's /shorts/<id> check
        // calls a Short is dropped instead of refilled.
        private const int MaxAttempts = 6;
        private static readonly TimeSpan ScanRetry = TimeSpan.FromMinutes(2);
        private const int MaxFillsPerRound = 30;
        private const string FeedUrl = "https://www.youtube.com/feeds/videos.xml?";

        private static readonly Regex FeedVideoId = new(@"<yt:videoId>([A-Za-z0-9_-]{11})</yt:videoId>", RegexOptions.Compiled);
        // Folder ids that belong to one channel, also when wrapped for shared
        // or personal folders (the wrapped id always ends with the inner id).
        private static readonly Regex ChannelFolder = new(@"(?:^|_)(channel|channelvideos|channelshorts|channellive)_x_(UC[A-Za-z0-9_-]{22})$", RegexOptions.Compiled);
        // YouTube Music playlists (ytmpl_x_) do not match and are not watched.
        private static readonly Regex PlaylistFolder = new(@"(?:^|_)playlist_x_([A-Za-z0-9_-]{10,})$", RegexOptions.Compiled);

        private static readonly HttpClient Http = CreateClient();
        private static readonly object StateLock = new();
        private static Dictionary<string, ChannelState> _state = new(StringComparer.Ordinal);
        private static bool _loaded, _dirty;
        private static CancellationTokenSource? _cts;
        private static Task? _loop;
        private static DateTime _pausedUntil = DateTime.MinValue;
        // Feed health of the last rounds, so a disturbance is logged when it
        // starts, changes and ends instead of every minute.
        private static int _lastHealth;
        private static DateTime _lastAllFailedLog = DateTime.MinValue;
        private static readonly TimeSpan AllFailedLogInterval = TimeSpan.FromMinutes(15);
        // Private playlists (own account lists) answer 404 every time.
        private static readonly Dictionary<string, (int Failures, DateTime SkipUntil)> NoFeed = new(StringComparer.Ordinal);

        private sealed class ChannelState
        {
            public List<string> Known { get; set; } = new();
            public Dictionary<string, PendingVideo> Pending { get; set; } = new(StringComparer.Ordinal);
        }

        private sealed class PendingVideo
        {
            public int Attempts { get; set; }
            public DateTime NextTry { get; set; }
        }

        private sealed record WatchedFolder(BaseItem Item, string Kind);

        private static string StatePath => Path.Combine(Plugin.DataPath ?? Path.GetTempPath(), "youtube-upload-watch.json");

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(YouTubeHttpClientFactory.CreateHandler(
                allowAutoRedirect: true,
                DecompressionMethods.GZip | DecompressionMethods.Deflate))
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; Emby-YouTube-Plugin)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/atom+xml,application/xml;q=0.9,*/*;q=0.5");
            return client;
        }

        internal static void Start()
        {
            Stop();
            var cts = new CancellationTokenSource();
            _cts = cts;
            _loop = Task.Run(() => RunAsync(cts.Token));
        }

        internal static void Stop()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts == null) return;
            cts.Cancel();
            try { _loop?.Wait(TimeSpan.FromSeconds(10)); }
            catch (Exception) { }
            Save();
            cts.Dispose();
        }

        private static async Task RunAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(FirstDelay, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    var started = DateTime.UtcNow;
                    var round = MinRound;
                    try { round = await RunRoundAsync(started, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        YouTubeChannel.LogPublic($"[YT] Upload watch round failed ({error.GetType().Name}: {error.Message}).");
                    }
                    Save();
                    var wait = started + round - DateTime.UtcNow;
                    if (wait < TimeSpan.FromSeconds(10)) wait = TimeSpan.FromSeconds(10);
                    await Task.Delay(wait, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        // Returns the length of this round: one minute, or two seconds per
        // feed when there are more than 30.
        private static async Task<TimeSpan> RunRoundAsync(DateTime started, CancellationToken token)
        {
            if (DateTime.UtcNow < _pausedUntil) return MinRound;
            if (string.IsNullOrWhiteSpace(Plugin.Instance?.Options.ApiKey)) return MinRound;
            var library = Plugin.ResolveService<ILibraryManager>();
            if (library == null) return MinRound;
            Load();

            var watched = FindChannelFolders(library, token);
            // An empty answer (no channel yet, a migration rebuilding the
            // roots) must not throw away every baseline.
            if (watched.Count == 0) return MinRound;
            lock (StateLock)
            {
                foreach (var gone in _state.Keys.Where(id => !watched.ContainsKey(id)).ToList())
                {
                    _state.Remove(gone);
                    _dirty = true;
                }
            }

            var round = TimeSpan.FromTicks(Math.Max(MinRound.Ticks, FeedSpacing.Ticks * watched.Count));
            // Spread over 90 % of the round so the next one starts on time.
            var spacing = TimeSpan.FromTicks(round.Ticks * 9 / 10 / watched.Count);

            int read = 0, failed = 0, baseline = 0, fills = 0;
            var refilled = false;
            var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
            var unavailableInARow = 0;
            var unavailable = false;
            foreach (var pair in watched.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (SkipFeed(pair.Key)) continue;
                var (ids, throttled, notFound, reason) = await ReadFeedAsync(pair.Key, token).ConfigureAwait(false);
                if (throttled)
                {
                    _pausedUntil = DateTime.UtcNow + ThrottlePause;
                    YouTubeChannel.LogPublic($"[YT] Upload watch: YouTube throttles the feeds (429), pausing {ThrottlePause.TotalMinutes:0} minutes.");
                    break;
                }
                NoteFeedResult(pair.Key, notFound);
                if (ids == null)
                {
                    failed++;
                    reasons[reason ?? "unknown"] = reasons.TryGetValue(reason ?? "unknown", out var count) ? count + 1 : 1;
                    unavailableInARow = reason != null && reason.StartsWith("HTTP 5", StringComparison.Ordinal) ? unavailableInARow + 1 : 0;
                    if (unavailableInARow >= UnavailableInARow)
                    {
                        unavailable = true;
                        break;
                    }
                }
                else
                {
                    unavailableInARow = 0;
                    read++;
                    if (Remember(pair.Key, ids)) baseline++;
                }

                var pending = PendingOf(pair.Key, dueOnly: false);
                if (pending.Count > 0)
                {
                    // Already there (a scan, an earlier fill): nothing to do.
                    Resolve(pair.Key, Visible(library, pair.Value, pending, token), null);
                    pending = PendingOf(pair.Key, dueOnly: true);
                }
                // With Shorts switched off a fill can never bring a Short:
                // skip it (and its quota) when the new ids are all Shorts.
                if (pending.Count > 0 && Plugin.Instance?.Options.ShortsEnabled == false)
                    pending = await DropShortsAsync(pair.Key, pending, "Shorts are switched off", token).ConfigureAwait(false);
                if (pending.Count > 0 && fills < MaxFillsPerRound)
                {
                    fills++;
                    var filled = await RefillAsync(pair.Key, pair.Value, library, token).ConfigureAwait(false);
                    refilled |= filled > 0;
                    var visible = Visible(library, pair.Value, pending, token);
                    if (filled >= 0 && visible.Count < pending.Count && LacksShortsFolder(pair.Value))
                    {
                        // The Videos folder drops Shorts and the channel has
                        // no Shorts folder (yet): refilling cannot bring them.
                        // Elsewhere a Short may only be late in the uploads
                        // list, like any video, and keeps its retries.
                        var kept = await DropShortsAsync(pair.Key, pending.Where(id => !visible.Contains(id)).ToList(),
                            "no folder shows it", token).ConfigureAwait(false);
                        pending = pending.Where(id => visible.Contains(id) || kept.Contains(id)).ToList();
                    }
                    Resolve(pair.Key, visible, filled >= 0 ? pending : null);
                    if (filled < 0) Postpone(pair.Key, pending.Where(id => !visible.Contains(id)).ToList());
                    YouTubeChannel.LogPublic(filled >= 0
                        ? $"[YT] Upload watch: {pending.Count} new video(s) on {pair.Key}, {filled} folder(s) refilled, {visible.Count} now in the library."
                        : $"[YT] Upload watch: {pending.Count} new video(s) on {pair.Key}, cache dropped; a channel scan is running.");
                }

                await Task.Delay(spacing, token).ConfigureAwait(false);
            }

            if (refilled) PluginEntryPoint.RequestHomeSectionSync("new uploads", TimeSpan.FromSeconds(5));
            if (unavailable)
            {
                _unavailablePause = _unavailablePause == TimeSpan.Zero ? UnavailableFirstPause
                    : TimeSpan.FromTicks(Math.Min(UnavailableMaxPause.Ticks, _unavailablePause.Ticks * 2));
                _pausedUntil = DateTime.UtcNow + _unavailablePause;
                var why = string.Join(", ", reasons.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Value}x {entry.Key}"));
                YouTubeChannel.LogPublic($"[YT] Upload watch: the feed server is unavailable ({read} read, {why}), pausing {_unavailablePause.TotalMinutes:0} minutes.");
                // The pause line replaces the round summary; the next
                // summary then reports the change back to normal.
                _lastHealth = 2;
                _lastAllFailedLog = DateTime.UtcNow;
                return round;
            }
            if (read > 0 && _unavailablePause != TimeSpan.Zero)
            {
                YouTubeChannel.LogPublic("[YT] Upload watch: the feed server answers again, polling every round.");
                _unavailablePause = TimeSpan.Zero;
            }
            LogRound(watched.Count, read, failed, baseline, reasons, round);
            return round;
        }

        // Health 0: all feeds read, 1: some failed, 2: all failed. Logged on
        // every change, while all fail at most every 15 minutes, and with the
        // reasons, so an outage shows whether YouTube or the network failed.
        private static void LogRound(int feeds, int read, int failed, int baseline,
            Dictionary<string, int> reasons, TimeSpan round)
        {
            if (read + failed == 0) return;
            var health = failed == 0 ? 0 : read == 0 ? 2 : 1;
            var now = DateTime.UtcNow;
            var changed = health != _lastHealth;
            var repeat = health == 2 && now - _lastAllFailedLog >= AllFailedLogInterval;
            _lastHealth = health;
            if (health == 2 && (changed || repeat)) _lastAllFailedLog = now;
            if (baseline == 0 && !changed && !repeat) return;
            var why = reasons.Count == 0 ? string.Empty
                : " (" + string.Join(", ", reasons.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Value}x {entry.Key}")) + ")";
            YouTubeChannel.LogPublic($"[YT] Upload watch: {feeds} feeds, {read} read, {failed} failed{why}, {baseline} new baselines, round {round.TotalSeconds:0} s.");
        }

        private static bool SkipFeed(string key)
        {
            lock (NoFeed)
                return NoFeed.TryGetValue(key, out var entry) && entry.SkipUntil > DateTime.UtcNow;
        }

        // Only playlists get skipped: a channel feed's 404 is the known
        // intermittent outage, a private playlist's 404 is permanent.
        private static void NoteFeedResult(string key, bool notFound)
        {
            if (IsChannelKey(key)) return;
            lock (NoFeed)
            {
                if (!notFound) { NoFeed.Remove(key); return; }
                NoFeed.TryGetValue(key, out var entry);
                var failures = entry.Failures + 1;
                NoFeed[key] = (failures, failures >= NoFeedFailures ? DateTime.UtcNow + NoFeedPause : DateTime.MinValue);
            }
        }

        private static bool IsChannelKey(string key) => key.Length == 24 && key.StartsWith("UC", StringComparison.Ordinal);

        // Feed key (channel id UC…, or a public playlist id) -> its folders in
        // the library, from the stored folder ids. A channel's uploads list
        // (UU…, used for account subscriptions) counts as the channel.
        private static Dictionary<string, List<WatchedFolder>> FindChannelFolders(ILibraryManager library, CancellationToken token)
        {
            var result = new Dictionary<string, List<WatchedFolder>>(StringComparer.Ordinal);
            foreach (var channel in YouTubeLazyImage.FindOwnChannels(library, token))
            {
                var folders = library.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { channel.InternalId },
                    IsFolder = true,
                    Recursive = true,
                    GroupByPresentationUniqueKey = false,
                    EnableTotalRecordCount = false,
                    ForceOriginalFolders = true
                }, token);
                foreach (var folder in folders)
                {
                    var externalId = folder.ExternalId;
                    if (string.IsNullOrEmpty(externalId)) continue;
                    string channelId, kind;
                    var match = ChannelFolder.Match(externalId);
                    if (match.Success)
                    {
                        kind = match.Groups[1].Value;
                        channelId = match.Groups[2].Value;
                    }
                    else if ((match = PlaylistFolder.Match(externalId)).Success
                        && YouTubeChannel.IsSupportedPublicPlaylistId(match.Groups[1].Value))
                    {
                        var playlistId = match.Groups[1].Value;
                        var uploads = playlistId.Length == 24 && playlistId.StartsWith("UU", StringComparison.Ordinal);
                        kind = uploads ? "uploads" : "playlist";
                        channelId = uploads ? "UC" + playlistId.Substring(2) : playlistId;
                    }
                    else continue;
                    if (!result.TryGetValue(channelId, out var list)) result[channelId] = list = new List<WatchedFolder>();
                    list.Add(new WatchedFolder(folder, kind));
                }
            }
            return result;
        }

        // Reason is set when Ids is null: "HTTP 404", "redirected to <host>"
        // (a consent page), "no feed" (other HTML), "empty feed" or the
        // exception type (timeout, DNS, connection reset).
        private static async Task<(List<string>? Ids, bool Throttled, bool NotFound, string? Reason)> ReadFeedAsync(string key, CancellationToken token)
        {
            try
            {
                var url = FeedUrl + (IsChannelKey(key) ? "channel_id=" : "playlist_id=") + Uri.EscapeDataString(key);
                using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
                if (response.StatusCode == (HttpStatusCode)429) return (null, true, false, "HTTP 429");
                if (!response.IsSuccessStatusCode)
                    return (null, false, response.StatusCode == HttpStatusCode.NotFound, $"HTTP {(int)response.StatusCode}");
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                var ids = FeedVideoId.Matches(body).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
                if (ids.Count > 0) return (ids, false, false, null);
                // A feed without a single entry is treated like a failed one:
                // the feeds have returned empty documents during outages.
                var host = response.RequestMessage?.RequestUri?.Host;
                if (host != null && !host.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase))
                    return (null, false, false, "redirected to " + host);
                return (null, false, false, body.Contains("<feed", StringComparison.Ordinal) ? "empty feed" : "no feed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                var cause = error.GetBaseException();
                var name = error is TaskCanceledException ? "timeout" : cause.GetType().Name;
                return (null, false, false, cause is System.Net.Sockets.SocketException socket ? $"{name} {socket.SocketErrorCode}" : name);
            }
        }

        // True on the first read of a channel (baseline, nothing triggered).
        private static bool Remember(string channelId, List<string> feedIds)
        {
            lock (StateLock)
            {
                if (!_state.TryGetValue(channelId, out var state))
                {
                    _state[channelId] = new ChannelState { Known = feedIds.Take(KnownLimit).ToList() };
                    _dirty = true;
                    return true;
                }
                var known = new HashSet<string>(state.Known, StringComparer.Ordinal);
                var fresh = feedIds.Where(id => !known.Contains(id)).ToList();
                if (fresh.Count == 0) return false;
                foreach (var id in fresh)
                    if (!state.Pending.ContainsKey(id)) state.Pending[id] = new PendingVideo();
                // Newest first; keeping more ids than the feed holds stops an
                // older video that slides back into the feed (after a deletion)
                // from counting as new.
                state.Known = fresh.Concat(state.Known).Take(KnownLimit).ToList();
                _dirty = true;
                return false;
            }
        }

        private static List<string> PendingOf(string channelId, bool dueOnly)
        {
            var now = DateTime.UtcNow;
            lock (StateLock)
                return _state.TryGetValue(channelId, out var state)
                    ? state.Pending.Where(entry => !dueOnly || entry.Value.NextTry <= now).Select(entry => entry.Key).ToList()
                    : new List<string>();
        }

        // Drops visible ids. With attempted set (a fill ran), the others of
        // those ids wait twice as long each time; when a running scan stopped
        // the fill (attempted null after a due check), they wait ScanRetry.
        private static void Resolve(string channelId, HashSet<string> visible, List<string>? attempted)
        {
            var now = DateTime.UtcNow;
            lock (StateLock)
            {
                if (!_state.TryGetValue(channelId, out var state)) return;
                foreach (var id in visible)
                    if (state.Pending.Remove(id)) _dirty = true;
                if (attempted == null) return;
                foreach (var id in attempted)
                {
                    if (!state.Pending.TryGetValue(id, out var entry)) continue;
                    entry.Attempts++;
                    if (entry.Attempts >= MaxAttempts) state.Pending.Remove(id);
                    else entry.NextTry = now + TimeSpan.FromMinutes(1 << entry.Attempts);
                    _dirty = true;
                }
            }
        }

        private static bool LacksShortsFolder(List<WatchedFolder> folders) =>
            folders.Any(folder => folder.Kind == "channelvideos")
            && !folders.Any(folder => folder.Kind == "channelshorts");

        // Removes the ids YouTube calls Shorts from the pending list and
        // returns the rest. The check costs no quota (one request to
        // youtube.com/shorts/<id>, cached for a day); an unclear answer keeps
        // the id pending, so a regular video is never dropped by mistake.
        private static async Task<List<string>> DropShortsAsync(string channelId, List<string> ids, string reason, CancellationToken token)
        {
            var shorts = new List<string>();
            var rest = new List<string>();
            foreach (var id in ids)
            {
                var kind = await YouTubeChannel.IsShortByUrlProbeAsync(id, token).ConfigureAwait(false);
                (kind == YouTubeChannel.ShortsClassification.Short ? shorts : rest).Add(id);
            }
            if (shorts.Count == 0) return rest;
            lock (StateLock)
            {
                if (_state.TryGetValue(channelId, out var state))
                    foreach (var id in shorts)
                        if (state.Pending.Remove(id)) _dirty = true;
            }
            YouTubeChannel.LogPublic($"[YT] Upload watch: {shorts.Count} new Short(s) on {channelId} not filled ({reason}).");
            return rest;
        }

        private static void Postpone(string channelId, List<string> ids)
        {
            var next = DateTime.UtcNow + ScanRetry;
            lock (StateLock)
            {
                if (!_state.TryGetValue(channelId, out var state)) return;
                foreach (var id in ids)
                    if (state.Pending.TryGetValue(id, out var entry)) entry.NextTry = next;
                _dirty = true;
            }
        }

        // Pending ids that already have a video item directly below one of
        // the channel's folders (video ids may carry a LIVE_/REEL_ prefix).
        private static HashSet<string> Visible(ILibraryManager library, List<WatchedFolder> folders, List<string> pending, CancellationToken token)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var items = library.GetItemList(new InternalItemsQuery
            {
                ParentIds = folders.Select(folder => folder.Item.InternalId).ToArray(),
                IsFolder = false,
                Recursive = false,
                GroupByPresentationUniqueKey = false,
                EnableTotalRecordCount = false
            }, token);
            foreach (var item in items)
            {
                var externalId = item.ExternalId;
                if (string.IsNullOrEmpty(externalId)) continue;
                foreach (var id in pending)
                    if (externalId.EndsWith(id, StringComparison.Ordinal)) found.Add(id);
            }
            return found;
        }

        // Number of folders filled, or -1 when a running scan stopped it.
        private static async Task<int> RefillAsync(string channelId, List<WatchedFolder> folders,
            ILibraryManager library, CancellationToken token)
        {
            YouTubeApi.InvalidateCacheContaining(IsChannelKey(channelId) ? "UU" + channelId.Substring(2) : channelId);
            // A running scan reads the channel anyway, now without the stale
            // cache. Filling at the same time could store videos twice; the
            // next round checks whether the scan brought them.
            if (ChannelRefreshInvoker.IsRefreshInProgress) return -1;

            var parents = new HashSet<long>(folders.Select(folder => folder.Item.ParentId));
            var targets = folders
                // A channel root with Videos/Shorts/Live subfolders holds no
                // videos itself; the subfolders are filled instead.
                .Where(folder => folder.Kind != "channel" || !parents.Contains(folder.Item.InternalId))
                .ToList();
            var filled = 0;
            foreach (var folder in targets)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await FillAsync(folder.Item, token).ConfigureAwait(false);
                    RemoveDuplicates(library, folder.Item);
                    filled++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    YouTubeChannel.LogPublic($"[YT] Upload watch: refilling a folder of {channelId} failed ({error.GetBaseException().GetType().Name}: {error.GetBaseException().Message}).");
                }
            }
            return filled;
        }

        // Own async method: the AsyncLocal flag reaches GetChannelItems inside
        // the fill and is gone again for the caller afterwards.
        private static async Task FillAsync(BaseItem folder, CancellationToken token)
        {
            ChannelRefreshInvoker.WatcherFill.Value = true;
            if (!await ChannelRefreshInvoker.FillFolderDirectAsync(folder, token).ConfigureAwait(false))
                await ChannelRefreshInvoker.RefreshFolderAsync(folder.ExternalId, 1).ConfigureAwait(false);
        }

        // A scan that started right after the IsRefreshInProgress check can
        // store a video a second time. Keep the oldest copy.
        private static void RemoveDuplicates(ILibraryManager library, BaseItem folder)
        {
            var extra = library.GetItemList(new InternalItemsQuery { ParentIds = new[] { folder.InternalId }, IsFolder = false })
                .Where(item => !string.IsNullOrEmpty(item.ExternalId))
                .GroupBy(item => item.ExternalId, StringComparer.Ordinal)
                .SelectMany(group => group.OrderBy(item => item.InternalId).Skip(1))
                .ToList();
            foreach (var item in extra)
                library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false }, folder, false);
            if (extra.Count > 0)
                YouTubeChannel.LogPublic($"[YT] Upload watch: removed {extra.Count} duplicate videos from {folder.ExternalId}.");
        }

        private static void Load()
        {
            lock (StateLock)
            {
                if (_loaded) return;
                _loaded = true;
                try
                {
                    if (!File.Exists(StatePath)) return;
                    var stored = JsonSerializer.Deserialize<Dictionary<string, ChannelState>>(File.ReadAllText(StatePath));
                    if (stored != null)
                        _state = new Dictionary<string, ChannelState>(stored, StringComparer.Ordinal);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    YouTubeChannel.LogPublic($"[YT] Upload watch state could not be read ({error.GetType().Name}); starting a new baseline.");
                }
            }
        }

        private static void Save()
        {
            lock (StateLock)
            {
                if (!_dirty) return;
                try
                {
                    var path = StatePath;
                    var temp = path + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(_state));
                    File.Move(temp, path, overwrite: true);
                    _dirty = false;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    YouTubeChannel.LogPublic($"[YT] Upload watch state could not be saved ({error.GetType().Name}).");
                }
            }
        }
    }
}
