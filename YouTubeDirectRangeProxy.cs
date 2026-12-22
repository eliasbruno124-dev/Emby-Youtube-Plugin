using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // A server-private transport capability, not an Emby API or a general URL
    // proxy. FFmpeg sees a seekable object; only bounded byte slices are fetched.
    internal static class YouTubeDirectRangeProxy
    {
        private const int ChunkBytes = 4 * 1024 * 1024;
        // Each selectable audio language owns a capability, but only the
        // selected one performs IO. Bound metadata separately from the
        // unchanged request slots and chunk buffers.
        private const int MaximumEntries = 1024;
        private const long MaximumFileBytes = 1L << 40;
        private static readonly object Gate = new();
        private static readonly SemaphoreSlim RequestSlots = new(16, 16);
        private static readonly Regex VideoId = new("\\A[A-Za-z0-9_-]{11}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex FormatId = new("\\A[A-Za-z0-9_.-]{1,80}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex CapabilityPath = new("\\A/media/[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex PlaylistPath = new("\\A/hls/[0-9a-f]{64}\\.m3u8\\z", RegexOptions.CultureInvariant);
        private static readonly Regex MediaPlaylistPath = new("\\A/hlsm/[0-9a-f]{64}\\.m3u8\\z", RegexOptions.CultureInvariant);
        private static readonly Regex SegmentPath = new("\\A/hlss/([0-9a-f]{64})/([0-9]{1,12})\\.(ts|m4s|mp4|aac)\\z", RegexOptions.CultureInvariant);
        private const int MaximumMediaPlaylists = 512;
        private const int MaximumSegmentsPerPlaylist = 20000;
        // A failed segment would otherwise be skipped by ffmpeg's HLS reader:
        // the video input jumps ahead while the separate audio input does not.
        private static readonly TimeSpan[] SegmentRetryDelays = { TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1.5) };
        private const int MaximumPlaylists = 512;
        private const int MaximumPlaylistBytes = 256 * 1024;
        private static Server? _server;
        private static bool _shutdown;

        // Private seams permit linked-source tests to replace only upstream IO;
        // they are not configurable or reachable through any HTTP request.
        private static Func<Uri, IReadOnlyDictionary<string, string>, long, int, long, CancellationToken, Task<byte[]>> _fetchRange =
            YouTubeDirectHttp.GetRangeBytesAsync;
        private static Func<string, CancellationToken, Task<YouTubeResolvedVideo>> _resolve = YouTubeStreamResolver.ResolveAsync;
        private static Action<string> _invalidate = YouTubeStreamResolver.Invalidate;
        private static Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<byte[]>> _fetchMediaPlaylist =
            (uri, headers, cancellation) => YouTubeDirectHttp.GetMediaPlaylistBytesAsync(uri, headers,
                YouTubeDirectHttp.MaximumMediaPlaylistBytes, cancellation);

        internal static Task<string> RegisterAsync(YouTubeResolvedVideo video, JsonElement format,
            IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = ValidateSelection(video, format, headers);
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_shutdown) throw Failure();
                _server ??= Server.Start();
                return Task.FromResult(_server.Register(snapshot));
            }
        }

        // Hook-free HLS (Emby builds whose transcoder cannot be patched, e.g.
        // 4.11.0.18): serve the already validated combined master over the
        // same loopback-only listener, so native ffmpeg reads it as ordinary
        // HTTP HLS input without a protocol whitelist hook.
        internal static string RegisterPlaylist(string content)
        {
            if (string.IsNullOrEmpty(content) || Encoding.UTF8.GetByteCount(content) > MaximumPlaylistBytes
                || !content.StartsWith("#EXTM3U\n", StringComparison.Ordinal)) throw Failure();
            lock (Gate)
            {
                if (_shutdown) throw Failure();
                _server ??= Server.Start();
                return _server.RegisterPlaylist(Encoding.UTF8.GetBytes(content));
            }
        }

        // Hooked HLS: the private wrapper manifest points here instead of at
        // YouTube's media playlist. The loopback copy names each segment by
        // its media sequence number and fetches it with bounded retries.
        internal static string RegisterMediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers)
        {
            var uri = YouTubeDirectHttp.ValidateMediaUri(upstream?.AbsoluteUri ?? "");
            var copy = YouTubeDirectHttp.CopyHeaders(headers ?? new Dictionary<string, string>());
            lock (Gate)
            {
                if (_shutdown) throw Failure();
                _server ??= Server.Start();
                return _server.RegisterMediaPlaylist(uri, copy);
            }
        }

        // Adaptive video: one capability for the whole ladder (cheapest
        // first). Returns the playlist URL Emby reads and the group token.
        internal static (string Url, string Token) RegisterAdaptiveGroup(IReadOnlyList<(Uri Uri, int Height, int Bandwidth)> ladder,
            int start, IReadOnlyDictionary<string, string> headers)
        {
            if (ladder == null || ladder.Count < 2 || ladder.Count > 16 || start < 0 || start >= ladder.Count) throw Failure();
            var uris = ladder.Select(v => YouTubeDirectHttp.ValidateMediaUri(v.Uri?.AbsoluteUri ?? "")).ToArray();
            var copy = YouTubeDirectHttp.CopyHeaders(headers ?? new Dictionary<string, string>());
            lock (Gate)
            {
                if (_shutdown) throw Failure();
                _server ??= Server.Start();
                return _server.RegisterAdaptiveGroup(uris, ladder.Select(v => v.Height).ToArray(),
                    ladder.Select(v => v.Bandwidth).ToArray(), start, copy);
            }
        }

        // Called from the encoder command hook: switching is allowed only
        // while that command forces one output size (and up to its height).
        internal static void ConfigureAdaptive(string token, bool enabled, int maximumHeight)
        {
            lock (Gate) _server?.ConfigureAdaptive(token, enabled, maximumHeight);
        }

        internal static bool IsOwnedUri(string value)
        {
            lock (Gate) return _server?.Owns(value) == true;
        }

        internal static void Shutdown()
        {
            Server? previous;
            lock (Gate) { _shutdown = true; previous = _server; _server = null; }
            previous?.Stop();
        }

        private static Snapshot ValidateSelection(YouTubeResolvedVideo video, JsonElement format,
            IReadOnlyDictionary<string, string> headers)
        {
            if (video == null || !VideoId.IsMatch(video.VideoId ?? "")
                || Text(video.Metadata, "id") != video.VideoId || Text(format, "protocol") != "https")
                throw Failure();
            string id = Text(format, "format_id");
            if (!FormatId.IsMatch(id) || !format.TryGetProperty("filesize", out var size)
                || !size.TryGetInt64(out long length) || length <= 0 || length > MaximumFileBytes)
                throw Failure();
            var uri = YouTubeDirectHttp.ValidateMediaUri(Text(format, "url"));
            long? declaredLength = null;
            long? expiry = null;
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pieces = pair.Split('=', 2);
                string name = Uri.UnescapeDataString(pieces[0]);
                if (name == "clen")
                {
                    if (pieces[0] != "clen" || declaredLength.HasValue || pieces.Length != 2
                        || !Decimal(pieces[1], out long value) || pieces[1][0] == '0') throw Failure();
                    declaredLength = value;
                }
                else if (name == "expire")
                {
                    if (pieces[0] != "expire" || expiry.HasValue || pieces.Length != 2 || !Decimal(pieces[1], out long value)) throw Failure();
                    expiry = value;
                }
            }
            if (declaredLength != length) throw Failure();
            if (!video.Metadata.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array
                || formats.GetArrayLength() > 1000) throw Failure();
            var matches = formats.EnumerateArray().Where(f => Text(f, "format_id") == id).ToArray();
            if (matches.Length != 1 || matches[0].GetRawText() != format.GetRawText()) throw Failure();
            var identity = new Identity(video.VideoId, id, length, Text(format, "vcodec"), Text(format, "acodec"),
                Text(format, "ext"), Text(format, "language"), Integer(format, "width"), Integer(format, "height"),
                Integer(format, "audio_channels"), Integer(format, "asr"));
            if (identity.VideoCodec.Length > 128 || identity.AudioCodec.Length > 128 || identity.Language.Length > 80
                || identity.Extension is not ("mp4" or "m4a" or "webm")
                || (identity.VideoCodec is "" or "none") && (identity.AudioCodec is "" or "none")) throw Failure();
            DateTime expires;
            try { expires = expiry.HasValue ? DateTimeOffset.FromUnixTimeSeconds(expiry.Value).UtcDateTime.AddSeconds(-120) : video.ExpiresUtc; }
            catch (ArgumentOutOfRangeException) { throw Failure(); }
            return new Snapshot(identity, uri, new ReadOnlyDictionary<string, string>(YouTubeDirectHttp.CopyHeaders(headers)), expires);
        }

        private static string Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "";

        private static int? Integer(JsonElement value, string name)
        {
            // yt-dlp explicitly emits null for dimensions on audio-only formats
            // and audio properties on video-only formats. These are unknown,
            // not malformed integers; TryGetInt32 itself throws on JSON null.
            if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return null;
            if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out int number)) throw Failure();
            return number;
        }

        private static bool Decimal(string value, out long number)
        {
            number = 0;
            return value.Length is > 0 and <= 19 && value.All(c => c is >= '0' and <= '9')
                && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        private static bool ParseRange(string? value, long length, out long start, out long end)
        {
            start = 0; end = length - 1;
            if (value == null) return true;
            if (value.Length > 128 || !value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || value.Contains(',')) return false;
            var pieces = value.Substring(6).Split('-');
            if (pieces.Length != 2) return false;
            if (pieces[0].Length == 0)
            {
                if (!Decimal(pieces[1], out long suffix) || suffix == 0) return false;
                start = suffix >= length ? 0 : length - suffix;
                return true;
            }
            if (!Decimal(pieces[0], out start) || start >= length) return false;
            if (pieces[1].Length == 0) return true;
            if (!Decimal(pieces[1], out long requestedEnd) || requestedEnd < start) return false;
            end = Math.Min(requestedEnd, length - 1);
            return true;
        }

        private static async Task<byte[]> ReadChunkAsync(Server server, Entry entry, RequestState request,
            long offset, int count, CancellationToken cancellationToken)
        {
            Snapshot snapshot;
            lock (entry.Sync) snapshot = entry.Current;
            if (snapshot.ExpiresUtc <= DateTime.UtcNow)
            {
                if (request.Renewed) throw Failure();
                request.Renewed = true;
                snapshot = await RenewAsync(server, entry, snapshot, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                return await _fetchRange(snapshot.Uri, snapshot.Headers, offset, count, snapshot.Identity.Length,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (YouTubeDirectHttp.RangeForbiddenException error) when (!request.Renewed && !error.RateLimited)
            {
                request.Renewed = true;
                snapshot = await RenewAsync(server, entry, snapshot, cancellationToken).ConfigureAwait(false);
                return await _fetchRange(snapshot.Uri, snapshot.Headers, offset, count, snapshot.Identity.Length,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<Snapshot> RenewAsync(Server server, Entry entry, Snapshot stale, CancellationToken cancellationToken)
        {
            Task<Snapshot> renewal;
            lock (entry.Sync)
            {
                if (!ReferenceEquals(stale, entry.Current) && entry.Current.ExpiresUtc > DateTime.UtcNow) return entry.Current;
                if (entry.Renewal == null || entry.Renewal.IsCompleted && entry.RenewalRetryAfterUtc <= DateTime.UtcNow)
                {
                    entry.RenewalRetryAfterUtc = DateTime.UtcNow.AddSeconds(15);
                    entry.Renewal = Task.Run(() => RefreshAsync(server, entry, stale));
                    _ = entry.Renewal.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                renewal = entry.Renewal;
            }
            return await renewal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<Snapshot> RefreshAsync(Server server, Entry entry, Snapshot stale)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(server.StopToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(95));
            _invalidate(entry.Identity.VideoId);
            var resolved = await _resolve(entry.Identity.VideoId, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!resolved.Metadata.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array) throw Failure();
            var selected = formats.EnumerateArray().Where(f => Text(f, "format_id") == entry.Identity.FormatId).ToArray();
            if (selected.Length != 1) throw Failure();
            var headers = YouTubeDirectHttp.ReadHeaders(resolved.Metadata.TryGetProperty("http_headers", out var global) ? global : default);
            foreach (var header in YouTubeDirectHttp.ReadHeaders(selected[0].TryGetProperty("http_headers", out var local) ? local : default))
                headers[header.Key] = header.Value;
            var refreshed = ValidateSelection(resolved, selected[0], headers);
            if (refreshed.Identity != entry.Identity || refreshed.ExpiresUtc <= DateTime.UtcNow) throw Failure();
            deadline.Token.ThrowIfCancellationRequested();
            lock (entry.Sync)
            {
                if (!ReferenceEquals(entry.Current, stale) && entry.Current.ExpiresUtc >= refreshed.ExpiresUtc
                    && entry.Current.ExpiresUtc > DateTime.UtcNow)
                    return entry.Current;
                entry.Current = refreshed;
                return refreshed;
            }
        }

        private static InvalidOperationException Failure() => new("YouTube local media transport is unavailable.");

        private sealed class MediaPlaylist
        {
            internal MediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers, string token)
            { Upstream = upstream; Headers = headers; Token = token; }
            internal Uri Upstream { get; }
            internal IReadOnlyDictionary<string, string> Headers { get; }
            internal string Token { get; }
            internal object Sync { get; } = new();
            // Playback keeps a capability alive; eviction and expiry follow use.
            internal DateTime LastAccessUtc = DateTime.UtcNow;
            internal byte[]? Body;
            internal DateTime FetchedUtc;
            internal readonly Dictionary<long, Uri> Segments = new();
            internal readonly Dictionary<long, double> Durations = new();
            // Set only on the start variant that Emby reads; the other
            // variants of the ladder are reached through the group.
            internal AdaptiveGroup? Group;
        }

        // One video's ladder of compatible variants (cheapest first). Emby
        // reads the start variant's playlist; each segment request is served
        // from the variant the measured throughput currently carries. Until
        // the encoder command is confirmed to hold a fixed output size
        // (Enabled), every segment comes from the start variant.
        private sealed class AdaptiveGroup
        {
            internal AdaptiveGroup(MediaPlaylist[] variants, int[] heights, int[] bandwidths, int start)
            {
                Variants = variants; Heights = heights; Bandwidths = bandwidths; Start = start; Current = start; Ceiling = variants.Length - 1;
                FailedUntil = new DateTime[variants.Length];
            }
            internal MediaPlaylist[] Variants { get; }
            internal int[] Heights { get; }
            internal int[] Bandwidths { get; }
            internal int Start { get; }
            internal object Sync { get; } = new();
            internal int Current;
            internal int Ceiling;
            internal bool Enabled;
            internal bool Pinned;
            internal bool Validated;
            internal bool FreshReader;
            internal double? Estimate;
            internal int Samples;
            internal int Good;
            internal bool LastSlow;
            internal int HoldUp;
            // A variant whose segments YouTube refused is skipped for a while
            // (live 20.12.: 360p refused 52 segments in a row, no fallback).
            internal readonly DateTime[] FailedUntil;
        }

        private sealed record Identity(string VideoId, string FormatId, long Length, string VideoCodec,
            string AudioCodec, string Extension, string Language, int? Width, int? Height, int? Channels, int? SampleRate);
        private sealed record Snapshot(Identity Identity, Uri Uri, IReadOnlyDictionary<string, string> Headers, DateTime ExpiresUtc);
        private sealed class RequestState { internal bool Renewed; }
        private sealed class Entry
        {
            internal Entry(Snapshot snapshot, string token)
            { Current = snapshot; Identity = snapshot.Identity; Token = token; }
            internal object Sync { get; } = new();
            internal Snapshot Current;
            internal Identity Identity { get; }
            internal string Token { get; }
            internal DateTime CreatedUtc { get; } = DateTime.UtcNow;
            internal DateTime LastAccessUtc = DateTime.UtcNow;
            internal int ActiveRequests;
            internal Task<Snapshot>? Renewal;
            internal DateTime RenewalRetryAfterUtc;
        }

        private sealed class Server
        {
            private readonly object _gate = new();
            private readonly HttpListener _listener;
            private readonly CancellationTokenSource _stop = new();
            private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
            private readonly Dictionary<string, (byte[] Body, DateTime CreatedUtc)> _playlists = new(StringComparer.Ordinal);
            private readonly Dictionary<string, MediaPlaylist> _mediaPlaylists = new(StringComparer.Ordinal);
            private readonly HashSet<HttpListenerContext> _contexts = new();
            private readonly string _origin;
            private bool _stopped;
            private Server(HttpListener listener, int port)
            { _listener = listener; _origin = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture); StopToken = _stop.Token; }
            internal CancellationToken StopToken { get; }

            internal static Server Start()
            {
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    var reservation = new TcpListener(IPAddress.Loopback, 0);
                    int port;
                    try { reservation.Start(1); port = ((IPEndPoint)reservation.LocalEndpoint).Port; }
                    finally { reservation.Stop(); }
                    var listener = new HttpListener { IgnoreWriteExceptions = false };
                    listener.Prefixes.Add("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/");
                    try
                    {
                        listener.Start();
                        var server = new Server(listener, port);
                        _ = server.AcceptAsync();
                        return server;
                    }
                    catch (HttpListenerException) { listener.Close(); }
                    catch (Exception) { listener.Close(); throw Failure(); }
                }
                throw Failure();
            }

            internal string Register(Snapshot snapshot)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    var existing = _entries.Values.FirstOrDefault(e => e.Identity == snapshot.Identity);
                    if (existing != null)
                    {
                        lock (existing.Sync)
                            if (snapshot.ExpiresUtc > existing.Current.ExpiresUtc) existing.Current = snapshot;
                        existing.LastAccessUtc = DateTime.UtcNow;
                        return _origin + "/media/" + existing.Token;
                    }
                    if (_entries.Count >= MaximumEntries)
                        throw Failure(); // A paused player can still own an idle capability.
                    string token;
                    do { token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); }
                    while (_entries.ContainsKey(token));
                    _entries.Add(token, new Entry(snapshot, token));
                    return _origin + "/media/" + token;
                }
            }

            internal string RegisterPlaylist(byte[] body)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    foreach (var known in _playlists)
                        if (known.Value.Body.AsSpan().SequenceEqual(body))
                        {
                            _playlists[known.Key] = (known.Value.Body, DateTime.UtcNow);
                            return _origin + "/hls/" + known.Key + ".m3u8";
                        }
                    if (_playlists.Count >= MaximumPlaylists)
                        _playlists.Remove(_playlists.OrderBy(p => p.Value.CreatedUtc).First().Key);
                    string token;
                    do { token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); }
                    while (_playlists.ContainsKey(token));
                    _playlists.Add(token, (body, DateTime.UtcNow));
                    return _origin + "/hls/" + token + ".m3u8";
                }
            }

            // Same upstream playlist, same capability: the wrapper manifest
            // (stored under its content hash) stays identical across starts.
            internal string RegisterMediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    var known = _mediaPlaylists.Values.FirstOrDefault(m => m.Upstream.AbsoluteUri == upstream.AbsoluteUri
                        && m.Headers.Count == headers.Count && m.Headers.All(h => headers.TryGetValue(h.Key, out var v) && v == h.Value));
                    if (known != null) { known.LastAccessUtc = DateTime.UtcNow; return _origin + "/hlsm/" + known.Token + ".m3u8"; }
                    if (_mediaPlaylists.Count >= MaximumMediaPlaylists)
                        _mediaPlaylists.Remove(_mediaPlaylists.Values.OrderBy(m => m.LastAccessUtc).First().Token);
                    string token;
                    do { token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); }
                    while (_mediaPlaylists.ContainsKey(token));
                    _mediaPlaylists.Add(token, new MediaPlaylist(upstream, headers, token));
                    return _origin + "/hlsm/" + token + ".m3u8";
                }
            }

            internal (string Url, string Token) RegisterAdaptiveGroup(Uri[] uris, int[] heights, int[] bandwidths, int start,
                IReadOnlyDictionary<string, string> headers)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    if (_mediaPlaylists.Count >= MaximumMediaPlaylists)
                        _mediaPlaylists.Remove(_mediaPlaylists.Values.OrderBy(m => m.LastAccessUtc).First().Token);
                    string token;
                    do { token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); }
                    while (_mediaPlaylists.ContainsKey(token));
                    var variants = uris.Select((uri, i) => i == start ? new MediaPlaylist(uri, headers, token) : new MediaPlaylist(uri, headers, "")).ToArray();
                    var group = new AdaptiveGroup(variants, heights, bandwidths, start);
                    variants[start].Group = group;
                    _mediaPlaylists.Add(token, variants[start]);
                    return (_origin + "/hlsm/" + token + ".m3u8", token);
                }
            }

            internal void ConfigureAdaptive(string token, bool enabled, int maximumHeight)
            {
                AdaptiveGroup? group;
                lock (_gate) group = _mediaPlaylists.TryGetValue(token ?? "", out var media) ? media.Group : null;
                if (group == null) return;
                lock (group.Sync)
                {
                    int ceiling = 0;
                    for (int i = 0; i < group.Heights.Length; i++) if (group.Heights[i] <= maximumHeight) ceiling = i;
                    group.Ceiling = Math.Max(ceiling, 0);
                    if (enabled && !group.Enabled)
                        YouTubeChannel.LogPublic("[YT] Adaptive: switching enabled from " + group.Heights[group.Current].ToString(CultureInfo.InvariantCulture)
                            + "p, up to " + group.Heights[group.Ceiling].ToString(CultureInfo.InvariantCulture) + "p.");
                    else if (!enabled && group.Enabled)
                        YouTubeChannel.LogPublic("[YT] Adaptive: switching disabled; staying at " + group.Heights[group.Current].ToString(CultureInfo.InvariantCulture) + "p.");
                    group.Enabled = enabled;
                    if (group.Current > group.Ceiling) group.Current = group.Ceiling;
                }
            }

            // The variant for one segment request. All variants must expose the
            // same media sequence numbers with matching durations; otherwise the
            // group stays on its start variant for good. Switch is false where
            // the segment must come from the start variant (no fallback either).
            private async Task<(MediaPlaylist Target, int Index, bool Switch)> PickAsync(MediaPlaylist primary, long number, CancellationToken cancellation)
            {
                var group = primary.Group!;
                bool validate;
                lock (group.Sync)
                {
                    if (!group.Enabled || group.Pinned) return (group.Variants[group.Start], group.Start, false);
                    // Emby 4.10's ffmpeg 5.1 crashed (exit 139) when the first
                    // fMP4 fragment after opening the playlist came from another
                    // variant than its EXT-X-MAP; later switches decode fine.
                    if (group.FreshReader)
                    {
                        group.FreshReader = false;
                        return (group.Variants[group.Start], group.Start, false);
                    }
                    validate = !group.Validated;
                }
                if (validate)
                {
                    bool same = true;
                    try
                    {
                        await Task.WhenAll(group.Variants.Select(variant => MediaPlaylistBodyAsync(variant, cancellation))).ConfigureAwait(false);
                        var reference = group.Variants[group.Start];
                        long[] keys;
                        Dictionary<long, double> referenceDurations;
                        lock (reference.Sync) { keys = reference.Segments.Keys.OrderBy(k => k).ToArray(); referenceDurations = new(reference.Durations); }
                        foreach (var variant in group.Variants)
                        {
                            lock (variant.Sync)
                            {
                                if (variant.Segments.Count != keys.Length || keys.Any(k => !variant.Segments.ContainsKey(k))) { same = false; break; }
                                double drift = 0;
                                foreach (var k in keys)
                                {
                                    drift += (variant.Durations.TryGetValue(k, out var a) ? a : 0) - (referenceDurations.TryGetValue(k, out var b) ? b : 0);
                                    if (Math.Abs(drift) > 0.1) { same = false; break; }
                                }
                            }
                            if (!same) break;
                        }
                    }
                    // A cancelled or failed check is no verdict: serve the start
                    // variant now and check again with the next segment.
                    catch (Exception) { return (group.Variants[group.Start], group.Start, false); }
                    lock (group.Sync)
                    {
                        if (!group.Validated && !same)
                        {
                            group.Pinned = true;
                            group.Current = group.Start;
                            YouTubeChannel.LogPublic("[YT] Adaptive: variants are not segment-aligned; staying at "
                                + group.Heights[group.Start].ToString(CultureInfo.InvariantCulture) + "p.");
                        }
                        group.Validated = true;
                        if (group.Pinned) return (group.Variants[group.Start], group.Start, false);
                    }
                }
                int index;
                lock (group.Sync)
                {
                    index = Math.Min(group.Current, group.Ceiling);
                    if (group.FailedUntil[index] > DateTime.UtcNow)
                    {
                        // Every variant failed (a network outage): the start
                        // variant until the first block expires.
                        int usable = Usable(group, index, DateTime.UtcNow);
                        if (usable < 0) return (group.Variants[group.Start], group.Start, true);
                        YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Heights[index].ToString(CultureInfo.InvariantCulture)
                            + "p is blocked, using " + group.Heights[usable].ToString(CultureInfo.InvariantCulture) + "p.");
                        index = group.Current = usable;
                        group.Good = 0;
                        group.HoldUp = 4;
                    }
                }
                var target = group.Variants[index];
                bool known;
                lock (target.Sync) known = target.Segments.ContainsKey(number);
                if (!known && index != group.Start)
                {
                    try { await MediaPlaylistBodyAsync(target, cancellation).ConfigureAwait(false); }
                    catch (Exception) when (!cancellation.IsCancellationRequested) { return (group.Variants[group.Start], group.Start, true); }
                    lock (target.Sync) known = target.Segments.ContainsKey(number);
                    if (!known) return (group.Variants[group.Start], group.Start, true);
                }
                return (target, index, true);
            }

            // Nearest variant not refused recently (lower first on a tie); -1 if
            // every variant failed. Caller holds group.Sync.
            private static int Usable(AdaptiveGroup group, int failed, DateTime now)
            {
                for (int distance = 1; distance < group.Variants.Length; distance++)
                    foreach (int i in new[] { failed - distance, failed + distance })
                        if (i >= 0 && i <= group.Ceiling && group.FailedUntil[i] <= now) return i;
                return -1;
            }

            // A segment YouTube refused on one variant is served from the
            // nearest other variant (all are segment-aligned), so ffmpeg gets
            // no gap. Returns -1 when no other variant can serve it.
            private async Task<int> FallbackAsync(MediaPlaylist primary, int failed, bool block, long number, CancellationToken cancellation)
            {
                var group = primary.Group!;
                int next;
                lock (group.Sync)
                {
                    if (!group.Enabled || group.Pinned) return -1;
                    var now = DateTime.UtcNow;
                    // Only a variant that failed all its attempts, or that YouTube
                    // clearly refused, is blocked; a single failed fallback
                    // attempt (reset, full slots) is not enough.
                    if (block) group.FailedUntil[failed] = now.AddMinutes(2);
                    next = Usable(group, failed, now);
                    if (next < 0) return -1;
                }
                var target = group.Variants[next];
                bool known;
                lock (target.Sync) known = target.Segments.ContainsKey(number);
                if (!known)
                {
                    try { await MediaPlaylistBodyAsync(target, cancellation).ConfigureAwait(false); }
                    catch (Exception) when (!cancellation.IsCancellationRequested) { return -1; }
                    lock (target.Sync) known = target.Segments.ContainsKey(number);
                    if (!known) return -1;
                }
                lock (group.Sync)
                {
                    if (group.Current == failed)
                    {
                        group.Current = next;
                        group.Good = 0;
                        group.HoldUp = 4;
                    }
                    YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Heights[failed].ToString(CultureInfo.InvariantCulture)
                        + "p failed at segment " + number.ToString(CultureInfo.InvariantCulture) + ", serving it from "
                        + group.Heights[next].ToString(CultureInfo.InvariantCulture) + "p.");
                }
                return next;
            }

            // Only an upstream failure marks a variant as refused: an unknown
            // segment number (404) or ffmpeg going away says nothing about it.
            private static bool Refused(Exception error) =>
                error is not (KeyNotFoundException or YouTubeDirectHttp.SegmentClientException or OperationCanceledException);

            // YouTube answered and refused (403/404/410): the same URL fails again.
            private static bool Definite(Exception error) =>
                error is YouTubeDirectHttp.SegmentRefusedException { Status: 403 or 404 or 410 };

            // Throughput is measured from the first received byte, so request
            // latency does not count as slow transfer (as in the start probe).
            // Down at once when a segment took longer than its playback time,
            // two in a row took more than 60/80 %, or the 60 % budget of the
            // smoothed estimate no longer carries the variant; up one step
            // after two segments with room for the next variant, not within
            // four segments of a step down.
            private static void Observe(MediaPlaylist primary, int index, long number, long bytes, TimeSpan transfer, TimeSpan total)
            {
                var group = primary.Group;
                if (group == null || index < 0 || bytes <= 0) return;
                double duration;
                lock (group.Variants[index].Sync)
                    duration = group.Variants[index].Durations.TryGetValue(number, out var d) ? d : 5;
                double rate = bytes * 8.0 / Math.Max(0.02, transfer.TotalSeconds);
                lock (group.Sync)
                {
                    if (!group.Enabled || group.Pinned || index != group.Current) return;
                    // Smoothed: one slow or fast segment (TCP start, a burst)
                    // must not flip the ladder; a segment that could not be
                    // fetched in time (realtime) still drops at once.
                    group.Estimate = group.Estimate is { } previous ? 0.6 * previous + 0.4 * rate : rate;
                    group.Samples++;
                    double budget = group.Estimate.Value * YouTubeSourceBudget.ThroughputHeadroom;
                    double realtime = total.TotalSeconds / Math.Max(0.5, duration);
                    int old = group.Current, next = old;
                    // One slow segment alone (a CDN hiccup, often in the first
                    // byte) dropped a step although the estimate carried the
                    // variant several times over (live 16.12.: 1080p -> 720p at
                    // 30 Mbit/s, back up 5 segments later). Down at once only
                    // when it was slower than realtime, two in a row were slow,
                    // or the estimate no longer carries the variant.
                    bool slow = realtime > 0.8;
                    bool down = realtime > 1.0 || slow && group.LastSlow
                        || (slow || group.Samples >= 2) && group.Bandwidths[old] > budget;
                    group.LastSlow = realtime > 0.6;
                    if (group.HoldUp > 0) group.HoldUp--;
                    var now = DateTime.UtcNow;
                    if (down && old > 0)
                    {
                        // The highest variant below that the budget carries and
                        // YouTube did not refuse recently; else the lowest usable.
                        next = old;
                        for (int i = old - 1; i >= 0; i--)
                        {
                            if (group.FailedUntil[i] > now) continue;
                            next = i;
                            if (group.Bandwidths[i] <= budget) break;
                        }
                        group.Good = 0;
                        // No step back up for a while after a step down: each
                        // switch is a new decoder setup in ffmpeg.
                        group.HoldUp = 4;
                    }
                    else if (old < group.Ceiling && group.HoldUp == 0 && group.Bandwidths[old + 1] <= budget && realtime < 0.5
                        && group.FailedUntil[old + 1] <= now)
                    {
                        if (++group.Good >= 2) { next = old + 1; group.Good = 0; }
                    }
                    else group.Good = 0;
                    if (next == old) return;
                    group.Current = next;
                    YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Heights[old].ToString(CultureInfo.InvariantCulture) + "p -> "
                        + group.Heights[next].ToString(CultureInfo.InvariantCulture) + "p at segment " + number.ToString(CultureInfo.InvariantCulture)
                        + " (estimate " + YouTubeSourceBudget.Mbit(group.Estimate.Value) + " Mbit/s).");
                }
            }

            private async Task<byte[]> MediaPlaylistBodyAsync(MediaPlaylist playlist, CancellationToken cancellation)
            {
                lock (playlist.Sync)
                    if (playlist.Body != null && playlist.FetchedUtc.AddMinutes(10) > DateTime.UtcNow) return playlist.Body;
                byte[]? raw = null;
                for (int attempt = 0; raw == null; attempt++)
                {
                    try { raw = await _fetchMediaPlaylist(playlist.Upstream, playlist.Headers, cancellation).ConfigureAwait(false); }
                    catch (Exception) when (attempt < SegmentRetryDelays.Length && !cancellation.IsCancellationRequested)
                    { await Task.Delay(SegmentRetryDelays[attempt], cancellation).ConfigureAwait(false); }
                }
                var text = Encoding.UTF8.GetString(raw).Replace("\r", "", StringComparison.Ordinal);
                var output = new StringBuilder();
                var segments = new Dictionary<long, Uri>();
                long sequence = 0;
                bool ended = false;
                double duration = 0;
                var durations = new Dictionary<long, double>();
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#EXTINF:", StringComparison.Ordinal)
                        && !double.TryParse(line.Substring(8).Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out duration))
                        duration = 0;
                    if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                        || line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal)
                        || line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal))
                        throw Failure();
                    // Byte ranges are not mapped here: such a list is passed on
                    // unchanged (absolute URIs), as before. A whole-file init
                    // section (VP9 rungs, fMP4) stays an absolute upstream URI;
                    // its segments are mapped like TS segments.
                    if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                        return Passthrough(playlist, text);
                    if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                    {
                        var attributes = YouTubeDirectManifest.ParseAttributes(line.Substring(11));
                        if (attributes.ContainsKey("BYTERANGE")) return Passthrough(playlist, text);
                        if (!attributes.TryGetValue("URI", out var mapUri)) throw Failure();
                        output.Append("#EXT-X-MAP:URI=\"")
                            .Append(YouTubeDirectHttp.ValidateMediaUri(new Uri(playlist.Upstream, mapUri).AbsoluteUri).AbsoluteUri).Append("\"\n");
                        continue;
                    }
                    if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)
                        && (!long.TryParse(line.Substring(22), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
                            || sequence > 999_999_999_000)) throw Failure();
                    if (line == "#EXT-X-ENDLIST") ended = true;
                    if (line.StartsWith('#')) { output.Append(line).Append('\n'); continue; }
                    if (segments.Count >= MaximumSegmentsPerPlaylist) throw Failure();
                    var segment = YouTubeDirectHttp.ValidateMediaUri(new Uri(playlist.Upstream, line).AbsoluteUri);
                    var name = segment.AbsolutePath.ToLowerInvariant();
                    string extension = name.EndsWith(".m4s", StringComparison.Ordinal) ? "m4s"
                        : name.EndsWith(".mp4", StringComparison.Ordinal) ? "mp4"
                        : name.EndsWith(".aac", StringComparison.Ordinal) ? "aac" : "ts";
                    long number = sequence + segments.Count;
                    segments[number] = segment;
                    if (duration is > 0 and < 3600) durations[number] = duration;
                    output.Append(_origin).Append("/hlss/").Append(playlist.Token).Append('/')
                        .Append(number.ToString(CultureInfo.InvariantCulture)).Append('.').Append(extension).Append('\n');
                }
                if (segments.Count == 0 || !text.StartsWith("#EXTM3U", StringComparison.Ordinal)) throw Failure();
                var body = Encoding.UTF8.GetBytes(output.ToString());
                lock (playlist.Sync)
                {
                    foreach (var segment in segments) playlist.Segments[segment.Key] = segment.Value;
                    foreach (var item in durations) playlist.Durations[item.Key] = item.Value;
                    // Live playlists keep only their recent window.
                    if (playlist.Segments.Count > MaximumSegmentsPerPlaylist)
                        foreach (var old in playlist.Segments.Keys.OrderBy(k => k).Take(playlist.Segments.Count - MaximumSegmentsPerPlaylist).ToArray())
                        { playlist.Segments.Remove(old); playlist.Durations.Remove(old); }
                    // Only a finished (VOD) list is reused; a live list is read anew.
                    playlist.Body = ended ? body : null;
                    playlist.FetchedUtc = DateTime.UtcNow;
                }
                return body;
            }

            private static byte[] Passthrough(MediaPlaylist playlist, string text)
            {
                var output = new StringBuilder();
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith('#'))
                    {
                        if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                            || line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal)
                            || line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal)
                            || line.Contains("URI=", StringComparison.Ordinal) && !line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                            throw Failure();
                        if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                        {
                            var attributes = YouTubeDirectManifest.ParseAttributes(line.Substring(11));
                            if (!attributes.TryGetValue("URI", out var mapUri)) throw Failure();
                            line = "#EXT-X-MAP:URI=\"" + YouTubeDirectHttp.ValidateMediaUri(new Uri(playlist.Upstream, mapUri).AbsoluteUri).AbsoluteUri + "\""
                                + (attributes.TryGetValue("BYTERANGE", out var range) && range.All(c => char.IsDigit(c) || c == '@') ? ",BYTERANGE=\"" + range + "\"" : "");
                        }
                        output.Append(line).Append('\n');
                        continue;
                    }
                    output.Append(YouTubeDirectHttp.ValidateMediaUri(new Uri(playlist.Upstream, line).AbsoluteUri).AbsoluteUri).Append('\n');
                }
                lock (playlist.Sync) { playlist.Body = null; playlist.FetchedUtc = DateTime.UtcNow; }
                return Encoding.UTF8.GetBytes(output.ToString());
            }

            // Streams the segment to ffmpeg as it arrives (no added start-up
            // delay). A transfer that breaks continues from the received byte
            // by range request; a failure before the first byte starts over.
            private static async Task StreamSegmentAsync(MediaPlaylist playlist, long number, HttpListenerContext context,
                bool head, Action commit, CancellationToken cancellation, Action<long, TimeSpan, TimeSpan>? measured = null, bool retry = true, bool fallback = false)
            {

                Uri? upstream;
                lock (playlist.Sync) playlist.Segments.TryGetValue(number, out upstream);
                if (upstream == null) throw new KeyNotFoundException();
                var response = context.Response;
                Stream? output = null;
                long sent = 0;
                long? total = null;
                Stream Begin(long? remaining)
                {
                    if (output != null)
                    {
                        if (total.HasValue && (!remaining.HasValue || sent + remaining.Value != total.Value)) throw Failure();
                        return output;
                    }
                    response.StatusCode = 200;
                    response.KeepAlive = false;
                    response.ContentType = upstream.AbsolutePath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase) ? "audio/aac"
                        : upstream.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase)
                          || upstream.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" : "video/mp2t";
                    response.Headers["Cache-Control"] = "no-store";
                    response.Headers["X-Content-Type-Options"] = "nosniff";
                    total = remaining;
                    if (remaining.HasValue) response.ContentLength64 = remaining.Value; else response.SendChunked = true;
                    commit();
                    output = head ? Stream.Null : response.OutputStream;
                    return output;
                }
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        await YouTubeDirectHttp.StreamSegmentAsync(upstream, playlist.Headers, sent, Begin,
                            count => sent += count, cancellation,
                            head || attempt > 0 ? null : measured).ConfigureAwait(false);
                        if (attempt > 0) YouTubeChannel.LogPublic("[YT] HLS segment loaded on attempt " + (attempt + 1).ToString(CultureInfo.InvariantCulture) + ".");
                        response.Close();
                        return;
                    }
                    catch (YouTubeDirectHttp.SegmentClientException) { throw; }
                    // A definite refusal (403/404/410) fails the same way again;
                    // the adaptive fallback serves the segment sooner.
                    catch (Exception error) when (retry && attempt < SegmentRetryDelays.Length && !cancellation.IsCancellationRequested
                        && !(fallback && Definite(error)))
                    { await Task.Delay(SegmentRetryDelays[attempt], cancellation).ConfigureAwait(false); }
                    catch (Exception error) when (!cancellation.IsCancellationRequested)
                    {
                        YouTubeChannel.LogPublic("[YT] HLS segment failed after " + (attempt + 1).ToString(CultureInfo.InvariantCulture)
                            + (attempt == 0 ? " attempt (" : " attempts (") + error.GetType().Name + ": " + error.Message + ").");
                        throw;
                    }
                }
            }

            internal bool Owns(string value)
            {
                lock (_gate)
                {
                    if (!_stopped && value != null && value.StartsWith(_origin + "/hls/", StringComparison.Ordinal)
                        && PlaylistPath.IsMatch(value.Substring(_origin.Length)))
                        return _playlists.TryGetValue(value.Substring(_origin.Length + 5, 64), out var known)
                            && known.CreatedUtc.AddHours(12) > DateTime.UtcNow;
                    if (_stopped || value == null || !value.StartsWith(_origin + "/media/", StringComparison.Ordinal)) return false;
                    string path = value.Substring(_origin.Length);
                    if (!CapabilityPath.IsMatch(path) || !_entries.TryGetValue(path.Substring(7), out var entry)) return false;
                    if (entry.ActiveRequests == 0 && entry.CreatedUtc.AddHours(12) <= DateTime.UtcNow)
                    { _entries.Remove(entry.Token); return false; }
                    return true;
                }
            }

            private void Prune()
            {
                foreach (var key in _playlists.Where(p => p.Value.CreatedUtc.AddHours(12) <= DateTime.UtcNow).Select(p => p.Key).ToArray())
                    _playlists.Remove(key);
                foreach (var key in _mediaPlaylists.Values.Where(m => m.LastAccessUtc.AddHours(12) <= DateTime.UtcNow).Select(m => m.Token).ToArray())
                    _mediaPlaylists.Remove(key);
                foreach (var entry in _entries.Values.Where(e => e.ActiveRequests == 0
                    && e.Renewal?.IsCompleted != false && e.CreatedUtc.AddHours(12) <= DateTime.UtcNow).ToArray())
                    _entries.Remove(entry.Token);
            }

            private async Task AcceptAsync()
            {
                try
                {
                    while (!StopToken.IsCancellationRequested)
                    {
                        var context = await _listener.GetContextAsync().ConfigureAwait(false);
                        if (!RequestSlots.Wait(0)) { Reject(context, 429); continue; }
                        lock (_gate)
                        {
                            if (_stopped) { RequestSlots.Release(); Reject(context, 503); continue; }
                            _contexts.Add(context);
                        }
                        // HandleAsync owns its context and catches every failure;
                        // there is no unbounded queue of tasks or buffered bodies.
                        _ = HandleAsync(context);
                    }
                }
                catch (Exception) { Stop(); }
            }

            private async Task HandleAsync(HttpListenerContext context)
            {
                Entry? entry = null;
                bool committed = false;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(StopToken);
                deadline.CancelAfter(TimeSpan.FromHours(6));
                try
                {
                    var request = context.Request;
                    if (request.RemoteEndPoint == null || !IPAddress.IsLoopback(request.RemoteEndPoint.Address)
                        || request.Headers["Host"] != _origin.Substring(7) || request.Url?.Host != "127.0.0.1"
                        || request.HasEntityBody || request.Headers["Origin"] != null)
                    { Reject(context, 400); return; }
                    if (request.HttpMethod is not ("GET" or "HEAD")) { Reject(context, 405); return; }
                    string path = request.RawUrl ?? "";
                    var segmentMatch = SegmentPath.Match(path);
                    if (MediaPlaylistPath.IsMatch(path) || segmentMatch.Success)
                    {
                        MediaPlaylist? media;
                        lock (_gate)
                        {
                            Prune();
                            _mediaPlaylists.TryGetValue(segmentMatch.Success ? segmentMatch.Groups[1].Value : path.Substring(6, 64), out media);
                            if (_stopped) media = null;
                            if (media != null) media.LastAccessUtc = DateTime.UtcNow;
                        }
                        if (media == null) { Reject(context, 404); return; }
                        if (segmentMatch.Success)
                        {
                            try
                            {
                                long number = long.Parse(segmentMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                                var target = media;
                                int index = -1;
                                bool canSwitch = false;
                                if (media.Group != null) (target, index, canSwitch) = await PickAsync(media, number, deadline.Token).ConfigureAwait(false);
                                var primary = media;
                                bool headOnly = request.HttpMethod == "HEAD";
                                try
                                {
                                    await StreamSegmentAsync(target, number, context, headOnly, () => committed = true, deadline.Token,
                                        index < 0 ? null : (bytes, transfer, total) => Observe(primary, index, number, bytes, transfer, total),
                                        fallback: canSwitch).ConfigureAwait(false);
                                }
                                catch (Exception error) when (canSwitch && !committed && Refused(error) && !deadline.IsCancellationRequested)
                                {
                                    // Up to two other variants, one attempt each (bounded
                                    // delay for ffmpeg); nothing was sent yet, so the
                                    // response can still come from another one.
                                    int failed = index;
                                    bool block = true;
                                    for (int round = 0; ; round++)
                                    {
                                        int other = await FallbackAsync(primary, failed, block, number, deadline.Token).ConfigureAwait(false);
                                        if (other < 0) throw;
                                        bool again = false;
                                        try
                                        {
                                            await StreamSegmentAsync(primary.Group!.Variants[other], number, context, headOnly, () => committed = true,
                                                deadline.Token, retry: false).ConfigureAwait(false);
                                            break;
                                        }
                                        catch (Exception next) when (!committed && !deadline.IsCancellationRequested
                                            && next is not YouTubeDirectHttp.SegmentClientException)
                                        { again = round == 0 && Refused(next); block = Definite(next); }
                                        // Otherwise ffmpeg gets the primary variant's failure
                                        // (502), not a 404 from a refreshed fallback list.
                                        if (!again) throw;
                                        failed = other;
                                    }
                                }
                            }
                            catch (KeyNotFoundException) { Reject(context, 404); }
                            return;
                        }
                        var payload = await MediaPlaylistBodyAsync(media, deadline.Token).ConfigureAwait(false);
                        // A new reader (start, seek, Emby's restart) gets its first
                        // segment from the start variant, which matches the init
                        // section in this playlist (see PickAsync).
                        if (media.Group != null) lock (media.Group.Sync) media.Group.FreshReader = true;
                        var mediaResponse = context.Response;
                        mediaResponse.StatusCode = 200;
                        mediaResponse.KeepAlive = false;
                        mediaResponse.ContentType = "application/vnd.apple.mpegurl";
                        mediaResponse.ContentLength64 = payload.Length;
                        mediaResponse.Headers["Cache-Control"] = "no-store";
                        mediaResponse.Headers["X-Content-Type-Options"] = "nosniff";
                        committed = true;
                        if (request.HttpMethod == "GET")
                            await mediaResponse.OutputStream.WriteAsync(payload.AsMemory(), deadline.Token).ConfigureAwait(false);
                        mediaResponse.Close();
                        return;
                    }
                    if (PlaylistPath.IsMatch(path))
                    {
                        byte[]? body = null;
                        lock (_gate)
                        {
                            Prune();
                            if (!_stopped && _playlists.TryGetValue(path.Substring(5, 64), out var playlist)) body = playlist.Body;
                        }
                        if (body == null) { Reject(context, 404); return; }
                        var playlistResponse = context.Response;
                        playlistResponse.StatusCode = 200;
                        playlistResponse.KeepAlive = false;
                        playlistResponse.ContentType = "application/vnd.apple.mpegurl";
                        playlistResponse.ContentLength64 = body.Length;
                        playlistResponse.Headers["Cache-Control"] = "no-store";
                        playlistResponse.Headers["X-Content-Type-Options"] = "nosniff";
                        if (request.HttpMethod == "GET")
                            await playlistResponse.OutputStream.WriteAsync(body.AsMemory(), deadline.Token).ConfigureAwait(false);
                        committed = true;
                        playlistResponse.Close();
                        return;
                    }
                    lock (_gate)
                    {
                        Prune();
                        if (!_stopped && CapabilityPath.IsMatch(path) && _entries.TryGetValue(path.Substring(7), out entry))
                        { entry.ActiveRequests++; entry.LastAccessUtc = DateTime.UtcNow; }
                        else entry = null;
                    }
                    if (entry == null) { Reject(context, 404); return; }
                    bool head = request.HttpMethod == "HEAD";
                    string? range = head || request.Headers["If-Range"] != null ? null : request.Headers["Range"];
                    if (!ParseRange(range, entry.Identity.Length, out long offset, out long end))
                    {
                        context.Response.Headers["Content-Range"] = "bytes */" + entry.Identity.Length.ToString(CultureInfo.InvariantCulture);
                        Reject(context, 416); return;
                    }
                    long remaining = end - offset + 1;
                    var state = new RequestState();
                    byte[]? first = head ? null : await ReadChunkAsync(this, entry, state, offset,
                        (int)Math.Min(ChunkBytes, remaining), deadline.Token).ConfigureAwait(false);
                    if (first != null && first.Length != Math.Min(ChunkBytes, remaining)) throw Failure();
                    var response = context.Response;
                    response.StatusCode = range == null ? 200 : 206;
                    response.KeepAlive = false;
                    response.SendChunked = false;
                    response.ContentLength64 = remaining;
                    response.ContentType = (entry.Identity.VideoCodec is "" or "none" ? "audio/" : "video/")
                        + (entry.Identity.Extension == "webm" ? "webm" : "mp4");
                    response.Headers["Accept-Ranges"] = "bytes";
                    response.Headers["Cache-Control"] = "no-store";
                    response.Headers["X-Content-Type-Options"] = "nosniff";
                    if (range != null) response.Headers["Content-Range"] = "bytes " + offset.ToString(CultureInfo.InvariantCulture)
                        + "-" + end.ToString(CultureInfo.InvariantCulture) + "/" + entry.Identity.Length.ToString(CultureInfo.InvariantCulture);
                    if (!head)
                    {
                        while (remaining > 0)
                        {
                            int count = (int)Math.Min(ChunkBytes, remaining);
                            var bytes = first ?? await ReadChunkAsync(this, entry, state, offset, count, deadline.Token).ConfigureAwait(false);
                            first = null;
                            if (bytes.Length != count) throw Failure();
                            committed = true;
                            // Native encoding can deliberately stop reading while
                            // paused or throttled. Retain only this bounded slice;
                            // shutdown and the six-hour request deadline still abort.
                            await response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token).AsTask()
                                .WaitAsync(deadline.Token).ConfigureAwait(false);
                            bytes = Array.Empty<byte>();
                            offset += count; remaining -= count;
                        }
                    }
                    response.Close();
                }
                catch (YouTubeDirectHttp.RangeBusyException) { if (!committed) Reject(context, 503); else Abort(context); }
                catch (Exception) { if (!committed && !StopToken.IsCancellationRequested) Reject(context, 502); else Abort(context); }
                finally
                {
                    lock (_gate)
                    {
                        if (entry != null) { entry.ActiveRequests--; entry.LastAccessUtc = DateTime.UtcNow; }
                        _contexts.Remove(context);
                    }
                    RequestSlots.Release();
                }
            }

            private static void Reject(HttpListenerContext context, int status)
            {
                try
                {
                    context.Response.StatusCode = status;
                    context.Response.KeepAlive = false;
                    context.Response.ContentLength64 = 0;
                    context.Response.Headers["Cache-Control"] = "no-store";
                    context.Response.Close();
                }
                catch (Exception) { Abort(context); }
            }

            private static void Abort(HttpListenerContext context)
            { try { context.Response.Abort(); } catch (Exception) { } }

            internal void Stop()
            {
                HttpListenerContext[] contexts;
                lock (_gate)
                {
                    if (_stopped) return;
                    _stopped = true;
                    contexts = _contexts.ToArray();
                    _entries.Clear();
                    _mediaPlaylists.Clear();
                }
                try { _stop.Cancel(); } catch (Exception) { }
                try { _listener.Abort(); _listener.Close(); } catch (Exception) { }
                foreach (var context in contexts) Abort(context);
            }
        }
    }
}
