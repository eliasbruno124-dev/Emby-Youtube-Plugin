using MediaBrowser.Controller.Channels;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    public partial class YouTubeChannel
    {
        internal enum ShortsClassification
        {
            Unknown = 0,
            Regular = 1,
            Short = 2
        }

        private static readonly HttpClient ShortsHttp = CreateShortsHttp();
        private const int ShortsProbeTimeoutSeconds = 10;
        private const string ShortsBrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

        // Pre-accepted YouTube consent cookie. Without it, EU/UK requests get
        // bounced to consent.youtube.com which makes the redirect probe
        // useless — we can't tell if YouTube would have served the Short or
        // sent us to /watch.
        private const string ShortsConsentCookie = "SOCS=CAESEwgDEgk2NzQwODc2NzAaAmRlIAEaBgiAtbGwBg";

        // /shorts/<channel> lists actual shorts inside JSON structures that
        // are unique to Shorts: "reelItemRenderer", "reelWatchEndpoint" and
        // "shortsLockupViewModel", plus the literal /shorts/<id> URL form.
        // We deliberately do NOT match bare "videoId":"..." — that would
        // also pull in header / related / recommendation entries (regular
        // long-form videos) and gave us false positives.
        private static readonly Regex ShortsVideoIdRegex = new(
            @"(?:reelItemRenderer|reelWatchEndpoint|shortsLockupViewModel)[^{}]{0,400}?\\?[""']videoId\\?[""']\s*:\s*\\?[""']([A-Za-z0-9_-]{11})\\?[""']" +
            @"|(?:/|\\/|%2F)shorts(?:/|\\/|%2F)([A-Za-z0-9_-]{11})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static HttpClient CreateShortsHttp()
        {
            var handler = YouTubeHttpClientFactory.CreateHandler(
                allowAutoRedirect: true,
                automaticDecompression: DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);

            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ShortsBrowserUserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,de;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Pragma", "no-cache");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", ShortsConsentCookie);
            return client;
        }

        // Separate client without auto-redirect so we can inspect the
        // 303/302 Location header directly. Going through auto-redirect
        // hides whether YouTube redirected /shorts/<id> to /watch (clearly
        // not a Short) or to a consent dialog (ambiguous).
        private static readonly HttpClient ShortsProbeHttp = CreateShortsProbeHttp();

        private static HttpClient CreateShortsProbeHttp()
        {
            var handler = YouTubeHttpClientFactory.CreateHandler(
                allowAutoRedirect: false,
                automaticDecompression: DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(ShortsProbeTimeoutSeconds) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ShortsBrowserUserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,de;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", ShortsConsentCookie);
            return client;
        }

        // Longer videos are never Shorts, whatever their text says.
        private const long MaxShortTicks = 240 * TimeSpan.TicksPerSecond;

        // YouTube's answer whether a video is a Short. A video does not change
        // its kind, so an answer that a second one confirmed is only asked for
        // again after three months.
        private sealed record ShortsAnswer(bool IsShort, DateTime AskedAt, bool Confirmed)
        {
            internal bool IsFresh => DateTime.UtcNow - AskedAt < (Confirmed ? TimeSpan.FromDays(90) : TimeSpan.FromDays(1));
        }

        private static readonly ConcurrentDictionary<string, ShortsAnswer> ShortsAnswers = new(StringComparer.Ordinal);
        private const int MaxShortsAnswers = 50_000;
        private const int ShortsProbeDocumentPrefixBytes = 80 * 1024;
        private static readonly byte[] ShortsWatchBootstrapMarker =
            Encoding.UTF8.GetBytes("\"WEB_PLAYER_CONTEXT_CONFIGS\"");
        private static readonly SemaphoreSlim ShortsUrlProbeConcurrency = new(8, 8);
        private static readonly object ShortsProbeCircuitLock = new();
        private static readonly TimeSpan ShortsProbeFailureWindow = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ShortsProbeCooldown = TimeSpan.FromMinutes(1);
        private const int ShortsProbeFailureThreshold = 8;
        private static DateTime _shortsProbeFailureWindowStartedUtc = DateTime.MinValue;
        private static DateTime _shortsProbeCooldownUntilUtc = DateTime.MinValue;
        private static int _shortsProbeAmbiguousCount;
        private static int _probeCacheLoaded;
        private static readonly TimeSpan ShortsAnswersSaveDelay = TimeSpan.FromSeconds(30);
        private static readonly Timer ShortsAnswersTimer = new(_ => SaveShortsAnswers());
        private static int _shortsAnswersDirty;

        private static string ShortsProbeCachePath =>
            System.IO.Path.Combine(
                Plugin.CachePath ?? System.IO.Path.GetTempPath(),
                "shorts-probe-cache-v3.json");

        // Loaded once per process. Persisting it across restarts means a user's
        // first refresh after an upgrade doesn't have to re-probe every Short.
        internal static void LoadShortsProbeCache()
        {
            if (Interlocked.CompareExchange(ref _probeCacheLoaded, 1, 0) != 0) return;
            try
            {
                var path = ShortsProbeCachePath;
                if (!System.IO.File.Exists(path)) return;
                var json = System.IO.File.ReadAllText(path);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    if (!prop.Value.TryGetProperty("isShort", out var isShortEl)) continue;
                    if (!prop.Value.TryGetProperty("cachedAt", out var cachedAtEl)) continue;
                    if (!cachedAtEl.TryGetInt64(out var ts)) continue;
                    var confirmed = prop.Value.TryGetProperty("confirmed", out var confirmedEl) && confirmedEl.GetBoolean();
                    ShortsAnswers[prop.Name] = new ShortsAnswer(isShortEl.GetBoolean(), new DateTime(ts, DateTimeKind.Utc), confirmed);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[YouTubeChannel] LoadShortsProbeCache failed: {ex.Message}");
            }
        }

        private static ShortsClassification RememberShortsAnswer(string videoId, bool isShort)
        {
            ShortsAnswers.AddOrUpdate(videoId, _ => new ShortsAnswer(isShort, DateTime.UtcNow, false),
                (_, last) => last.IsFresh && last.IsShort == isShort ? last
                    : new ShortsAnswer(isShort, DateTime.UtcNow, last.IsShort == isShort));
            if (ShortsAnswers.Count > MaxShortsAnswers)
                foreach (var old in ShortsAnswers.ToArray().OrderBy(pair => pair.Value.AskedAt).Take(MaxShortsAnswers / 10))
                    ShortsAnswers.TryRemove(old.Key, out _);
            // One write for the answers of the next half minute.
            if (Interlocked.Exchange(ref _shortsAnswersDirty, 1) == 0)
                ShortsAnswersTimer.Change(ShortsAnswersSaveDelay, Timeout.InfiniteTimeSpan);
            return isShort ? ShortsClassification.Short : ShortsClassification.Regular;
        }

        // Also called at shutdown.
        internal static void SaveShortsAnswers()
        {
            if (Interlocked.Exchange(ref _shortsAnswersDirty, 0) == 0) return;
            try
            {
                var path = ShortsProbeCachePath;
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    System.IO.Directory.CreateDirectory(dir);

                using (var file = System.IO.File.Create(path + ".tmp"))
                using (var writer = new System.Text.Json.Utf8JsonWriter(file))
                {
                    writer.WriteStartObject();
                    foreach (var kvp in ShortsAnswers)
                    {
                        writer.WriteStartObject(kvp.Key);
                        writer.WriteBoolean("isShort", kvp.Value.IsShort);
                        writer.WriteNumber("cachedAt", kvp.Value.AskedAt.Ticks);
                        if (kvp.Value.Confirmed) writer.WriteBoolean("confirmed", true);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }
                System.IO.File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[YouTubeChannel] SaveShortsAnswers failed: {ex.Message}");
            }
        }

        // YouTube gives no clear answer: the last one counts however old it is,
        // then what the video is in the folder that is being read. Another
        // guess would change its id, and Emby would replace it.
        private static ShortsClassification LastKnownKind(string videoId)
        {
            if (ShortsAnswers.TryGetValue(videoId, out var last))
                return last.IsShort ? ShortsClassification.Short : ShortsClassification.Regular;
            var read = YouTubeFolderRead.Current;
            return read?.Stored == null ? ShortsClassification.Unknown
                : read.Holds(ReelPrefix + videoId) ? ShortsClassification.Short
                : read.Holds(videoId) ? ShortsClassification.Regular
                : ShortsClassification.Unknown;
        }

        // Only the /shorts/<id> endpoint is authoritative. A successful response
        // is accepted only after its YouTube watch bootstrap confirms the exact
        // Shorts URL; an explicit redirect to /watch is a regular video. Consent,
        // block, rate-limit and network outcomes remain Unknown so the caller can
        // fail closed when the user disabled Shorts.
        internal static async Task<ShortsClassification> IsShortByUrlProbeAsync(
            string videoId,
            CancellationToken ct)
        {
            ShortsClassification? Fresh() => ShortsAnswers.TryGetValue(videoId, out var answer) && answer.IsFresh
                ? answer.IsShort ? ShortsClassification.Short : ShortsClassification.Regular
                : IsShortsProbeCircuitOpen() ? LastKnownKind(videoId) : null;
            if (Fresh() is { } known) return known;

            await ShortsUrlProbeConcurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // A concurrent request may have brought the answer while this
                // call waited for the global probe slot.
                if (Fresh() is { } meanwhile) return meanwhile;

                var url = $"https://www.youtube.com/shorts/{videoId}";
                var headProbe = await ProbeShortsRedirectAsync(url, HttpMethod.Head, ct)
                    .ConfigureAwait(false);
                var result = headProbe.Classification;

                if (result == ShortsClassification.Unknown && headProbe.ShouldRetryWithGet)
                {
                    // Some intermediaries handle HEAD differently. Retry the
                    // same authoritative URL with GET and inspect only a bounded
                    // document prefix for YouTube's watch bootstrap.
                    var getProbe = await ProbeShortsRedirectAsync(url, HttpMethod.Get, ct)
                        .ConfigureAwait(false);
                    result = getProbe.Classification;
                }

                if (result == ShortsClassification.Unknown)
                {
                    RegisterAmbiguousShortsProbe();
                    Log($"[YT] Shorts URL probe for {videoId}: ambiguous response, not cached");
                    return LastKnownKind(videoId);
                }

                Log($"[YT] Shorts URL probe for {videoId}: classification={result}");
                return RememberShortsAnswer(videoId, result == ShortsClassification.Short);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RegisterAmbiguousShortsProbe();
                Log($"[YT] Shorts URL probe failed for {videoId}: {ex.Message}");
                return LastKnownKind(videoId);
            }
            finally
            {
                ShortsUrlProbeConcurrency.Release();
            }
        }

        internal static bool IsShortsProbeCircuitOpen()
        {
            lock (ShortsProbeCircuitLock)
            {
                var now = DateTime.UtcNow;
                if (_shortsProbeCooldownUntilUtc > now)
                    return true;

                if (_shortsProbeCooldownUntilUtc != DateTime.MinValue)
                {
                    _shortsProbeCooldownUntilUtc = DateTime.MinValue;
                    _shortsProbeFailureWindowStartedUtc = DateTime.MinValue;
                    _shortsProbeAmbiguousCount = 0;
                }

                return false;
            }
        }

        private static void RegisterAmbiguousShortsProbe()
        {
            var opened = false;
            lock (ShortsProbeCircuitLock)
            {
                var now = DateTime.UtcNow;
                if (_shortsProbeFailureWindowStartedUtc == DateTime.MinValue
                    || now - _shortsProbeFailureWindowStartedUtc > ShortsProbeFailureWindow)
                {
                    _shortsProbeFailureWindowStartedUtc = now;
                    _shortsProbeAmbiguousCount = 0;
                }

                _shortsProbeAmbiguousCount++;
                if (_shortsProbeAmbiguousCount >= ShortsProbeFailureThreshold
                    && _shortsProbeCooldownUntilUtc <= now)
                {
                    _shortsProbeCooldownUntilUtc = now + ShortsProbeCooldown;
                    opened = true;
                }
            }

            if (opened)
                Log("[YT] Shorts URL probes temporarily paused for 1 minute after repeated ambiguous responses.");
        }

        internal static ShortsClassification ClassifyShortsProbeResponse(
            int status,
            Uri requestUri,
            Uri? location)
        {
            if (status >= 300 && status < 400 && location != null)
            {
                var resolved = location.IsAbsoluteUri
                    ? location
                    : new Uri(requestUri, location);
                var path = resolved.AbsolutePath;
                if (string.Equals(path, "/watch", StringComparison.OrdinalIgnoreCase))
                    return ShortsClassification.Regular;
                if (path.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
                    return ShortsClassification.Short;
            }

            return ShortsClassification.Unknown;
        }

        private static async Task<(ShortsClassification Classification, bool ShouldRetryWithGet)> ProbeShortsRedirectAsync(
            string url,
            HttpMethod method,
            CancellationToken ct)
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(TimeSpan.FromSeconds(ShortsProbeTimeoutSeconds));
            var requestToken = requestCts.Token;

            using var req = new HttpRequestMessage(method, url);
            req.Headers.Referrer = new Uri("https://www.youtube.com/");

            using var resp = await ShortsProbeHttp.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, requestToken)
                .ConfigureAwait(false);

            var result = ClassifyShortsProbeResponse(
                (int)resp.StatusCode,
                req.RequestUri!,
                resp.Headers.Location);

            if (result != ShortsClassification.Unknown
                || resp.StatusCode != HttpStatusCode.OK
                || method == HttpMethod.Head)
            {
                var shouldRetryWithGet = method == HttpMethod.Head
                    && (resp.StatusCode == HttpStatusCode.OK
                        || resp.StatusCode == HttpStatusCode.MethodNotAllowed
                        || resp.StatusCode == HttpStatusCode.NotImplemented);
                return (result, shouldRetryWithGet);
            }

            var documentResult = await ClassifyShortsDocumentAsync(
                    resp, req.RequestUri!, requestToken)
                .ConfigureAwait(false);
            return (documentResult, false);
        }

        private static async Task<ShortsClassification> ClassifyShortsDocumentAsync(
            HttpResponseMessage response,
            Uri requestUri,
            CancellationToken ct)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                return ShortsClassification.Unknown;

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[ShortsProbeDocumentPrefixBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(
                        buffer.AsMemory(total, buffer.Length - total), ct)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
            }

            if (total == 0)
                return ShortsClassification.Unknown;

            var expectedUrl = requestUri.GetLeftPart(UriPartial.Path);
            var expectedUrlMarker = Encoding.UTF8.GetBytes(
                $"\"originalUrl\":\"{expectedUrl}\"");
            var hasExpectedUrl = ContainsBytes(buffer, total, expectedUrlMarker);
            var hasWatchBootstrap = ContainsBytes(
                buffer, total, ShortsWatchBootstrapMarker);

            return hasExpectedUrl && hasWatchBootstrap
                ? ShortsClassification.Short
                : ShortsClassification.Unknown;
        }

        private static bool ContainsBytes(byte[] buffer, int count, byte[] marker) =>
            buffer.AsSpan(0, count).IndexOf(marker) >= 0;

        private static async Task<ChannelPageProbeResult> GetChannelShortVideoIdsAsync(
            string channelId,
            CancellationToken cancellationToken)
        {
            if (!IsChannelId(channelId))
                return new ChannelPageProbeResult(new HashSet<string>(StringComparer.Ordinal), true);

            if (ShortsPageCache.TryGetValue(channelId, out var cached)
                && (DateTime.UtcNow - cached.CachedAt) < (cached.VideoIds.Count == 0 ? ShortsPageEmptyCacheTtl : ShortsPageCacheTtl))
            {
                return new ChannelPageProbeResult(
                    new HashSet<string>(cached.VideoIds, StringComparer.Ordinal),
                    true);
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                var url = $"https://www.youtube.com/channel/{channelId}/shorts";
                var html = await GetShortsPageHtmlAsync(url, cancellationToken).ConfigureAwait(false);

                if (!IsUsableShortsPage(html))
                    throw new InvalidOperationException("YouTube returned a consent, block, or incomplete Shorts page.");

                foreach (Match match in ShortsVideoIdRegex.Matches(html))
                {
                    for (var groupIndex = 1; groupIndex < match.Groups.Count; groupIndex++)
                    {
                        var value = match.Groups[groupIndex].Value;
                        if (!string.IsNullOrEmpty(value))
                            ids.Add(value);
                    }
                }

                ShortsPageCache[channelId] = new ShortsPageCacheEntry(ids, DateTime.UtcNow);
                if (ids.Count == 0)
                {
                    var hasVideoIdMarker = html.IndexOf("\"videoId\":\"", StringComparison.Ordinal) >= 0
                                        || html.IndexOf("\\\"videoId\\\":\\\"", StringComparison.Ordinal) >= 0;
                    var hasShortsPathMarker = html.IndexOf("/shorts/", StringComparison.Ordinal) >= 0
                                           || html.IndexOf("\\/shorts\\/", StringComparison.Ordinal) >= 0;
                    Log($"[YT] Shorts page probe for {channelId}: 0 ids (html={html.Length}, videoIdMarker={hasVideoIdMarker}, shortsPathMarker={hasShortsPathMarker})");
                }
                else
                {
                    Log($"[YT] Shorts page probe for {channelId}: {ids.Count} ids");
                }

                return new ChannelPageProbeResult(ids, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"[YT] Shorts page probe failed for {channelId} ({ex.GetType().Name}).");
                if (ShortsPageCache.TryGetValue(channelId, out var stale))
                {
                    return new ChannelPageProbeResult(
                        new HashSet<string>(stale.VideoIds, StringComparer.Ordinal),
                        false);
                }
                return new ChannelPageProbeResult(ids, false);
            }
        }

        // The channel has something new: the next look at its Shorts and live
        // page is a fresh one. The last answer stays as the fallback.
        internal static void ExpireChannelPages(string channelId)
        {
            if (ShortsPageCache.TryGetValue(channelId, out var shorts))
                ShortsPageCache[channelId] = shorts with { CachedAt = DateTime.UtcNow - ShortsPageCacheTtl };
            if (LiveStreamsPageCache.TryGetValue(channelId, out var live) && DateTime.UtcNow - live.CachedAt < LiveStreamsPageCacheTtl)
                LiveStreamsPageCache[channelId] = live with { CachedAt = DateTime.UtcNow - LiveStreamsPageCacheTtl };
        }

        private static bool IsUsableShortsPage(string? html)
        {
            if (string.IsNullOrWhiteSpace(html) || html.Length < 512)
                return false;

            return html.IndexOf("ytInitialData", StringComparison.Ordinal) >= 0
                && (html.IndexOf("channelMetadataRenderer", StringComparison.Ordinal) >= 0
                    || html.IndexOf("tabRenderer", StringComparison.Ordinal) >= 0
                    || html.IndexOf("reelItemRenderer", StringComparison.Ordinal) >= 0
                    || html.IndexOf("shortsLockupViewModel", StringComparison.Ordinal) >= 0);
        }

        private static async Task<string> GetShortsPageHtmlAsync(string url, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = new Uri("https://www.youtube.com/");

            using var response = await ShortsHttp.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            const int maximumBytes = 4 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > maximumBytes)
                throw new InvalidOperationException("YouTube channel page exceeds the size limit.");
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var body = new System.IO.MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0,
                    Math.Min(buffer.Length, maximumBytes + 1 - (int)body.Length)), deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                body.Write(buffer, 0, read);
                if (body.Length > maximumBytes)
                    throw new InvalidOperationException("YouTube channel page exceeds the size limit.");
            }
            return Encoding.UTF8.GetString(body.ToArray());
        }

        private static void ApplyShortsPageMatches(List<ChannelItemInfo> batch, HashSet<string> shortsVideoIds)
        {
            if (shortsVideoIds.Count == 0)
                return;

            foreach (var item in batch)
            {
                if (item.Id.StartsWith(ReelPrefix, StringComparison.Ordinal)
                    || item.Id.StartsWith(LivePrefix, StringComparison.Ordinal))
                    continue;

                var rawId = StripPrefix(item.Id);
                if (!shortsVideoIds.Contains(rawId) || item.RunTimeTicks > MaxShortTicks)
                    continue;

                item.Id = ReelPrefix + rawId;
                if (!item.Name.StartsWith("Short:", StringComparison.Ordinal)
                    && !item.Name.StartsWith("▶ Short:", StringComparison.Ordinal))
                    item.Name = $"▶ Short: {item.Name}";
            }
        }
    }
}
