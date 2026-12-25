using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // The HLS half of the loopback transport. ffmpeg reads each media playlist
    // and its segments from here: failed segments are repeated instead of
    // skipped, and the video comes from the quality the line carries.
    internal static partial class YouTubeDirectRangeProxy
    {
        private static readonly Regex MediaPlaylistPath = new("\\A/hlsm/([0-9a-f]{64})\\.m3u8\\z", RegexOptions.CultureInvariant);
        private static readonly Regex InitPath = new("\\A/hlsi/([0-9a-f]{64})\\.mp4\\z", RegexOptions.CultureInvariant);
        // /hlss/<playlist>/[<reader>-]<media sequence number>.<type>
        private static readonly Regex SegmentPath = new("\\A/hlss/([0-9a-f]{64})/(?:([0-9]{1,9})-)?([0-9]{1,12})\\.(?:ts|m4s|mp4|aac)\\z", RegexOptions.CultureInvariant);
        private static readonly Regex Expiry = new("[/?&]expire[/=]([0-9]{9,11})(?:[/&]|\\z)", RegexOptions.CultureInvariant);
        private const int MaximumMediaPlaylists = 512;
        private const int MaximumSegmentsPerPlaylist = 20000;
        private const int MaximumReaders = 32;
        // The init section takes part as a segment with this number.
        private const long InitNumber = -1;
        // Stand-ins in a stored playlist, replaced for the reader that asks.
        private const char SegmentMark = '\u0001';
        private const char InitMark = '\u0002';
        private static readonly TimeSpan IdlePlaylist = TimeSpan.FromMinutes(30);

        // ffmpeg skips a segment it cannot open: the picture jumps ahead, the
        // separate sound does not. Emby is usually one to two minutes ahead of
        // the viewer, so waiting for a line that comes back costs nothing.
        private static readonly TimeSpan[] SegmentRetryDelays =
            { TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5) };
        private static readonly TimeSpan AnsweredPatience = TimeSpan.FromSeconds(75);
        private static readonly TimeSpan SilentPatience = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan FirstByteLimit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan RetryFirstByteLimit = TimeSpan.FromSeconds(10);
        // How long a quality is left out after YouTube refused its segments.
        private static readonly TimeSpan FailedQuality = TimeSpan.FromMinutes(2);

        // From Emby's command to its ffmpeg's first request, also on a slow server.
        private static readonly TimeSpan SameMoment = TimeSpan.FromSeconds(3);

        // Seconds ffmpeg is ahead of the viewer. From SafeLead on one slow
        // segment cannot empty the player's buffer.
        private const double SafeLead = 20, PausedLead = 60, MaximumLead = 180;
        // Share of the measured rate a quality may use: to be picked, and to be
        // kept while the lead is safe.
        private const double PickShare = YouTubeSourceBudget.ThroughputHeadroom, KeepShare = 0.85;

        private static Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<byte[]>> _fetchMediaPlaylist =
            (uri, headers, cancellation) => YouTubeDirectHttp.GetMediaPlaylistBytesAsync(uri, headers,
                YouTubeDirectHttp.MaximumMediaPlaylistBytes, cancellation);

        // The private wrapper manifest points here instead of at YouTube's
        // media playlist. locate finds the same rendition in a newer master.
        // prefetch: ffmpeg asks for this list in a moment.
        internal static string RegisterMediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers,
            YouTubeHlsRenewal? renewal = null, Func<YouTubeHlsMaster, Uri?>? locate = null, bool prefetch = false)
        {
            var uri = YouTubeDirectHttp.ValidateMediaUri(upstream?.AbsoluteUri ?? "");
            var copy = YouTubeDirectHttp.CopyHeaders(headers ?? new Dictionary<string, string>());
            lock (Gate) return RunningServer().RegisterMediaPlaylist(uri, copy, renewal, locate, prefetch);
        }

        // Adaptive video: one capability for the whole ladder (cheapest
        // first). Returns the playlist URL Emby reads and the group token.
        internal static (string Url, string Token) RegisterAdaptiveGroup(IReadOnlyList<(Uri Uri, int Height, int Bandwidth)> ladder,
            int start, IReadOnlyDictionary<string, string> headers, YouTubeHlsRenewal? renewal = null,
            Func<YouTubeHlsMaster, int, Uri?>? locate = null)
        {
            if (ladder == null || ladder.Count < 2 || ladder.Count > 16 || start < 0 || start >= ladder.Count) throw Failure();
            var uris = ladder.Select(v => YouTubeDirectHttp.ValidateMediaUri(v.Uri?.AbsoluteUri ?? "")).ToArray();
            var copy = YouTubeDirectHttp.CopyHeaders(headers ?? new Dictionary<string, string>());
            lock (Gate)
                return RunningServer().RegisterAdaptiveGroup(uris, ladder.Select(v => v.Height).ToArray(),
                    ladder.Select(v => v.Bandwidth).ToArray(), start, copy, renewal, locate);
        }

        // Called from the encoder command hook: switching is allowed only
        // while that command forces one output size, up to the quality of it.
        // viewer: the same for all commands of one play session.
        internal static void ConfigureAdaptive(string token, string viewer, bool enabled, int output)
        {
            lock (Gate) _server?.ConfigureAdaptive(token, viewer, enabled, output);
        }

        // One segment of a list. YouTube's segment addresses repeat about a
        // thousand characters; kept as Uri objects, a ten-hour video took
        // 285 MB per start (measured 22.12.). Only the differing end is stored.
        private readonly record struct Segment(string Prefix, byte[] Rest, float Duration)
        {
            internal Uri Uri => new(Prefix + Encoding.Latin1.GetString(Rest));
        }

        // Where a segment comes from, with the list address it was found under.
        private sealed record Located(MediaPlaylist Playlist, Uri Uri, Uri List);

        private sealed class MediaPlaylist
        {
            internal MediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers, string token,
                YouTubeHlsRenewal? renewal, Func<YouTubeHlsMaster, Uri?>? locate)
            { Upstream = upstream; Headers = headers; Token = token; Renewal = renewal; Locate = locate; }

            // Empty for the ladder's other qualities: ffmpeg reads only the
            // list of the start quality.
            internal string Token { get; }
            internal YouTubeHlsRenewal? Renewal { get; }
            internal Func<YouTubeHlsMaster, Uri?>? Locate { get; }
            internal AdaptiveGroup? Group;
            // Playback keeps a capability alive; eviction and expiry follow use.
            internal DateTime LastAccessUtc = DateTime.UtcNow;

            internal object Sync { get; } = new();
            internal Uri Upstream;
            internal IReadOnlyDictionary<string, string> Headers;
            internal string? Text;
            internal bool Finished;
            internal bool HasInit => _init != null;
            internal DateTime ValidUntilUtc;
            internal Task<string>? Loading;
            private Uri? _init;
            private readonly Dictionary<long, Segment> _segments = new();

            internal Located? Find(long number)
            {
                lock (Sync)
                {
                    var uri = number == InitNumber ? _init : _segments.TryGetValue(number, out var segment) ? segment.Uri : null;
                    return uri == null ? null : new Located(this, uri, Upstream);
                }
            }

            internal double Duration(long number)
            { lock (Sync) return _segments.TryGetValue(number, out var segment) && segment.Duration > 0 ? segment.Duration : 5; }

            internal (long Number, float Duration)[] Timeline()
            { lock (Sync) return _segments.Select(item => (item.Key, item.Value.Duration)).OrderBy(item => item.Key).ToArray(); }

            // False: the list has new addresses meanwhile, this one is old.
            internal bool Store(Uri from, string text, bool finished, Uri? init, List<(long Number, Segment Segment)> segments, DateTime validUntil)
            {
                lock (Sync)
                {
                    if (!ReferenceEquals(Upstream, from)) return false;
                    // A finished list replaces the old one; a live list keeps
                    // the segments that just left its window.
                    if (finished) _segments.Clear();
                    foreach (var (number, segment) in segments) _segments[number] = segment;
                    if (_segments.Count > MaximumSegmentsPerPlaylist)
                        foreach (var old in _segments.Keys.OrderBy(k => k).Take(_segments.Count - MaximumSegmentsPerPlaylist).ToArray())
                            _segments.Remove(old);
                    Text = text; Finished = finished; ValidUntilUtc = validUntil; _init = init;
                    return true;
                }
            }

            internal void Renew(Uri upstream, IReadOnlyDictionary<string, string> headers)
            {
                lock (Sync)
                {
                    if (Upstream == upstream) return;
                    Upstream = upstream; Headers = headers;
                    Loading = null;
                    Clear();
                }
            }

            internal void Forget()
            { lock (Sync) if (Text != null && Loading is not { IsCompleted: false }) { Loading = null; Clear(); } }

            private void Clear()
            {
                Text = null; _init = null; ValidUntilUtc = default;
                _segments.Clear(); _segments.TrimExcess();
            }
        }

        // One video's ladder of compatible qualities (cheapest first). ffmpeg
        // reads the start quality's list; each segment comes from the quality
        // its reader is on. Until the encoder command is confirmed to hold a
        // fixed output size (Enabled), every segment is of the start quality.
        private sealed class AdaptiveGroup
        {
            internal AdaptiveGroup(MediaPlaylist[] variants, int[] heights, int[] bandwidths, int start)
            {
                Variants = variants; Heights = heights; Bandwidths = bandwidths; Start = start; Current = start; Ceiling = variants.Length - 1;
                FailedUntil = new DateTime[variants.Length];
                Aligned = new bool?[variants.Length];
                Aligned[start] = true;
            }
            internal MediaPlaylist[] Variants { get; }
            internal int[] Heights { get; }
            internal int[] Bandwidths { get; }
            internal int Start { get; }
            internal object Sync { get; } = new();
            // For the ffmpeg run that reads the list next, from the latest commands.
            internal int Ceiling;
            internal bool Enabled;
            internal List<(string Viewer, DateTime Utc, bool Enabled, int Ceiling)> Commands { get; } = new();
            // Same segments as the start quality; null until its list was compared.
            internal bool?[] Aligned { get; }
            internal Task? Comparing;
            // A quality whose segments YouTube refused is skipped for a while
            // (live 20.12.: 360p refused 52 segments in a row, no fallback).
            internal DateTime[] FailedUntil { get; }
            internal Dictionary<int, Reader> Readers { get; } = new();
            internal int LastReader;
            // What the last reader knew: a seek or restart continues with it.
            internal int Current;
            internal double? Estimate;

            internal string Name(int index) => Heights[index].ToString(CultureInfo.InvariantCulture) + "p";
        }

        // One run of ffmpeg. Emby hands the same media source to everyone who
        // starts the video within a few minutes; with one shared state a slow
        // viewer pulled the others down.
        private sealed class Reader
        {
            internal bool Adaptive;
            internal bool Fresh = true;
            internal int Current;
            internal int Ceiling;
            internal double? Estimate;
            internal int Samples;
            internal int Good;
            internal int HoldUp;
            internal bool LastSlow;
            internal bool LastLate;
            internal double Lead;
            internal long LastRequest;
            internal long LastTaken;
            internal double LastDuration;
            // Bytes of all its running transfers. ffmpeg loads two segments at
            // a time, so one transfer alone sees only a part of the line.
            internal long Received;
            internal DateTime LastAccessUtc = DateTime.UtcNow;
        }

        // YouTube answered and refused: the same address fails again.
        private static bool Definite(Exception error) =>
            error is YouTubeDirectHttp.SegmentRefusedException { Status: 403 or 404 or 410 };

        private static DateTime? ExpiresUtc(Uri address)
        {
            var match = Expiry.Match(address.AbsoluteUri);
            return match.Success ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).UtcDateTime : null;
        }

        private sealed partial class Server
        {
            private readonly Dictionary<string, MediaPlaylist> _mediaPlaylists = new(StringComparer.Ordinal);

            // Same upstream playlist, same capability: the wrapper manifest
            // (stored under its content hash) stays identical across starts.
            internal string RegisterMediaPlaylist(Uri upstream, IReadOnlyDictionary<string, string> headers,
                YouTubeHlsRenewal? renewal, Func<YouTubeHlsMaster, Uri?>? locate, bool prefetch)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    var media = _mediaPlaylists.Values.FirstOrDefault(m => m.Group == null && m.Upstream == upstream
                        && m.Headers.Count == headers.Count && m.Headers.All(h => headers.TryGetValue(h.Key, out var v) && v == h.Value));
                    if (media != null) media.LastAccessUtc = DateTime.UtcNow;
                    else
                    {
                        media = new MediaPlaylist(upstream, headers, NewPlaylistToken(), renewal, locate);
                        _mediaPlaylists.Add(media.Token, media);
                    }
                    if (prefetch) _ = LoadAsync(media);
                    return _origin + "/hlsm/" + media.Token + ".m3u8";
                }
            }

            internal (string Url, string Token) RegisterAdaptiveGroup(Uri[] uris, int[] heights, int[] bandwidths, int start,
                IReadOnlyDictionary<string, string> headers, YouTubeHlsRenewal? renewal, Func<YouTubeHlsMaster, int, Uri?>? locate)
            {
                lock (_gate)
                {
                    if (_stopped) throw Failure();
                    Prune();
                    string token = NewPlaylistToken();
                    var variants = uris.Select((uri, i) => new MediaPlaylist(uri, headers, i == start ? token : "", renewal,
                        locate == null ? null : master => locate(master, i))).ToArray();
                    var group = new AdaptiveGroup(variants, heights, bandwidths, start);
                    foreach (var variant in variants) variant.Group = group;
                    _mediaPlaylists.Add(token, variants[start]);
                    _ = LoadAsync(variants[start]);
                    return (_origin + "/hlsm/" + token + ".m3u8", token);
                }
            }

            // The caller holds _gate.
            private string NewPlaylistToken()
            {
                if (_mediaPlaylists.Count >= MaximumMediaPlaylists)
                    _mediaPlaylists.Remove(_mediaPlaylists.Values.OrderBy(m => m.LastAccessUtc).First().Token);
                return NewToken(_mediaPlaylists.ContainsKey);
            }

            // A paused ffmpeg may come back hours later: its capability stays,
            // only the loaded lists are dropped (read again on the next use).
            private void PruneMediaPlaylists(DateTime now)
            {
                foreach (var media in _mediaPlaylists.Values.Where(m => m.LastAccessUtc.Add(EntryLifetime) <= now).ToArray())
                    _mediaPlaylists.Remove(media.Token);
                foreach (var media in _mediaPlaylists.Values.Where(m => m.LastAccessUtc.Add(IdlePlaylist) <= now))
                    foreach (var list in media.Group?.Variants ?? new[] { media }) list.Forget();
            }

            internal void ConfigureAdaptive(string token, string viewer, bool enabled, int output)
            {
                AdaptiveGroup? group;
                lock (_gate) group = _mediaPlaylists.TryGetValue(token ?? "", out var media) ? media.Group : null;
                if (group == null) return;
                lock (group.Sync)
                {
                    // The cheapest quality that fills the output. Current stays:
                    // the ceiling is this viewer's (AddReader), and another one
                    // of the same video may show more.
                    int ceiling = Array.FindIndex(group.Heights, height => height >= output);
                    if (ceiling < 0) ceiling = group.Heights.Length - 1;
                    // Viewers can start a video in the same moment (Emby's
                    // parties), and whose ffmpeg reads the list first is open. So
                    // the settings must suit all of them: switching only if every
                    // command takes it, and the highest ceiling; where they differ,
                    // no more than a CPU decodes in time. A viewer's next command
                    // (a seek, Emby's second try without the GPU) replaces the last.
                    var now = DateTime.UtcNow;
                    group.Commands.RemoveAll(command => command.Viewer == viewer || now - command.Utc >= SameMoment);
                    group.Commands.Add((viewer, now, enabled, ceiling));
                    enabled = group.Commands.All(command => command.Enabled);
                    if (group.Commands.Any(command => command.Ceiling != ceiling))
                        ceiling = Math.Min(group.Commands.Max(command => command.Ceiling),
                            Math.Max(0, Array.FindLastIndex(group.Heights, height => height <= YouTubeAdaptiveOutput.SoftwareMaximumHeight)));
                    group.Ceiling = ceiling;
                    if (enabled && !group.Enabled)
                        YouTubeChannel.LogPublic("[YT] Adaptive: switching enabled from " + group.Name(Math.Min(group.Current, group.Ceiling))
                            + ", up to " + group.Name(group.Ceiling) + ".");
                    else if (!enabled && group.Enabled)
                        YouTubeChannel.LogPublic("[YT] Adaptive: switching disabled; staying at " + group.Name(group.Start) + ".");
                    group.Enabled = enabled;
                }
            }

            // Media playlists, their init section and segments. False: not an
            // HLS path of this proxy.
            private async Task<bool> HandleHlsAsync(HttpListenerContext context, string path, Action commit, CancellationToken cancellation)
            {
                Match list = MediaPlaylistPath.Match(path), init = InitPath.Match(path), segment = SegmentPath.Match(path);
                var match = list.Success ? list : init.Success ? init : segment;
                if (!match.Success) return false;
                MediaPlaylist? media;
                lock (_gate)
                {
                    Prune();
                    if (_stopped || !_mediaPlaylists.TryGetValue(match.Groups[1].Value, out media)) media = null;
                    else media.LastAccessUtc = DateTime.UtcNow;
                }
                if (media == null) { Reject(context, 404); return true; }
                try
                {
                    if (list.Success) await ServePlaylistAsync(context, media, commit, cancellation).ConfigureAwait(false);
                    else if (init.Success) await ServePlainAsync(context, media, InitNumber, commit, cancellation).ConfigureAwait(false);
                    else
                    {
                        long number = long.Parse(segment.Groups[3].Value, CultureInfo.InvariantCulture);
                        if (media.Group == null) await ServePlainAsync(context, media, number, commit, cancellation).ConfigureAwait(false);
                        else await ServeAdaptiveAsync(context, media, media.Group, segment.Groups[2].Success
                            ? int.Parse(segment.Groups[2].Value, CultureInfo.InvariantCulture) : 0, number, commit, cancellation).ConfigureAwait(false);
                    }
                }
                catch (KeyNotFoundException) { Reject(context, 404); }
                return true;
            }

            private async Task ServePlaylistAsync(HttpListenerContext context, MediaPlaylist media, Action commit, CancellationToken cancellation)
            {
                var text = await LoadAsync(media).WaitAsync(cancellation).ConfigureAwait(false);
                bool head = context.Request.HttpMethod == "HEAD";
                string reader = "";
                if (media.Group is { } group && !head)
                    lock (group.Sync)
                    {
                        // ffmpeg reads a finished list once, so each read is a
                        // new run (start, seek, Emby's restart). A live list is
                        // read again and again by the same one.
                        int id = media.Finished ? ++group.LastReader : 0;
                        if (!group.Readers.ContainsKey(id)) AddReader(group, id);
                        reader = id.ToString(CultureInfo.InvariantCulture) + "-";
                    }
                var payload = Encoding.UTF8.GetBytes(text
                    .Replace(SegmentMark.ToString(), _origin + "/hlss/" + media.Token + "/" + reader, StringComparison.Ordinal)
                    .Replace(InitMark.ToString(), _origin + "/hlsi/" + media.Token + ".mp4", StringComparison.Ordinal));
                var response = context.Response;
                response.StatusCode = 200;
                response.KeepAlive = false;
                response.ContentType = "application/vnd.apple.mpegurl";
                response.ContentLength64 = payload.Length;
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                commit();
                if (!head) await response.OutputStream.WriteAsync(payload.AsMemory(), cancellation).ConfigureAwait(false);
                response.Close();
            }

            // The caller holds group.Sync.
            private static Reader AddReader(AdaptiveGroup group, int id)
            {
                if (group.Readers.Count >= MaximumReaders)
                    group.Readers.Remove(group.Readers.OrderBy(item => item.Value.LastAccessUtc).First().Key);
                return group.Readers[id] = new Reader
                {
                    Adaptive = group.Enabled, Ceiling = group.Ceiling,
                    Current = Math.Min(group.Current, group.Ceiling), Estimate = group.Estimate
                };
            }

            private Task<string> LoadAsync(MediaPlaylist playlist)
            {
                lock (playlist.Sync)
                {
                    if (playlist.Text != null && playlist.ValidUntilUtc > DateTime.UtcNow) return Task.FromResult(playlist.Text);
                    if (playlist.Loading is { IsCompleted: false } running) return running;
                    playlist.Loading = Task.Run(() => FetchAsync(playlist));
                    _ = playlist.Loading.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return playlist.Loading;
                }
            }

            private async Task<string> FetchAsync(MediaPlaylist playlist)
            {
                for (int attempt = 0; ; attempt++)
                {
                    Uri upstream;
                    IReadOnlyDictionary<string, string> headers;
                    lock (playlist.Sync) { upstream = playlist.Upstream; headers = playlist.Headers; }
                    byte[] raw;
                    try { raw = await _fetchMediaPlaylist(upstream, headers, StopToken).ConfigureAwait(false); }
                    catch (Exception error) when (attempt < SegmentRetryDelays.Length && !StopToken.IsCancellationRequested)
                    {
                        if (!Definite(error)) await Task.Delay(SegmentRetryDelays[attempt], StopToken).ConfigureAwait(false);
                        else if (!await RenewAsync(playlist, upstream).ConfigureAwait(false)) throw;
                        continue;
                    }
                    if (Read(playlist, upstream, raw) is { } text) return text;
                }
            }

            // New addresses for this list and the other qualities of its video.
            // False: YouTube was asked and there are none. Throws while YouTube
            // cannot be reached.
            private async Task<bool> RenewAsync(MediaPlaylist playlist, Uri refused)
            {
                if (playlist.Renewal is not { } renewal) return false;
                await renewal.Gate.WaitAsync(StopToken).ConfigureAwait(false);
                try
                {
                    // Another segment was refused first and has done it already.
                    lock (playlist.Sync) if (playlist.Upstream != refused) return true;
                    var master = await renewal.GetAsync(StopToken).ConfigureAwait(false);
                    if (master == null) return false;
                    foreach (var list in playlist.Group?.Variants ?? new[] { playlist })
                        if (list.Locate?.Invoke(master) is { } next) list.Renew(next, master.Headers);
                    lock (playlist.Sync) if (playlist.Upstream == refused) return false;
                    if (playlist.Group is { } group) lock (group.Sync) Array.Clear(group.FailedUntil);
                    YouTubeChannel.LogPublic("[YT] HLS addresses renewed for a running playback.");
                    return true;
                }
                finally { renewal.Gate.Release(); }
            }

            // Rewrites one upstream list: segments and the init section get
            // loopback addresses, everything else stays. Null: the list has new
            // addresses meanwhile.
            private static string? Read(MediaPlaylist playlist, Uri upstream, byte[] raw)
            {
                // Line by line: a ten-hour video's list has seven megabytes.
                using var lines = new StreamReader(new MemoryStream(raw), Encoding.UTF8);
                if (lines.ReadLine()?.StartsWith("#EXTM3U", StringComparison.Ordinal) != true) throw Failure();
                var output = new StringBuilder("#EXTM3U\n");
                var addresses = new List<string>();
                var durations = new List<float>();
                Uri? init = null;
                long sequence = 0;
                bool finished = false;
                float duration = 0;
                while (lines.ReadLine()?.Trim() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#EXTINF:", StringComparison.Ordinal)
                        && !float.TryParse(line.Substring(8).Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out duration))
                        duration = 0;
                    if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                        || line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal)
                        || line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal))
                        throw Failure();
                    // Byte ranges are not mapped here: such a list is passed on
                    // unchanged (absolute URIs).
                    if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                        return Passthrough(upstream, raw);
                    if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                    {
                        var attributes = YouTubeDirectManifest.ParseAttributes(line.Substring(11));
                        if (attributes.ContainsKey("BYTERANGE") || init != null) return Passthrough(upstream, raw);
                        if (!attributes.TryGetValue("URI", out var mapUri)) throw Failure();
                        init = YouTubeDirectHttp.ValidateMediaUri(new Uri(upstream, mapUri).AbsoluteUri);
                        output.Append("#EXT-X-MAP:URI=\"").Append(InitMark).Append("\"\n");
                        continue;
                    }
                    if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)
                        && (!long.TryParse(line.Substring(22), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
                            || sequence > 999_999_999_000)) throw Failure();
                    if (line == "#EXT-X-ENDLIST") finished = true;
                    if (line.StartsWith('#')) { output.Append(line).Append('\n'); continue; }
                    if (addresses.Count >= MaximumSegmentsPerPlaylist) throw Failure();
                    var segment = YouTubeDirectHttp.ValidateMediaUri(new Uri(upstream, line).AbsoluteUri);
                    output.Append(SegmentMark).Append((sequence + addresses.Count).ToString(CultureInfo.InvariantCulture))
                        .Append('.').Append(Extension(segment)).Append('\n');
                    addresses.Add(segment.AbsoluteUri);
                    durations.Add(duration is > 0 and < 3600 ? duration : 0);
                }
                if (addresses.Count == 0) throw Failure();
                // One list may be spread over several hosts.
                static string Host(string address) => address.Substring(0, address.IndexOf('/', 8));
                var starts = addresses.GroupBy(Host).ToDictionary(same => same.Key, same => CommonStart(same.First(), same.Last()));
                var segments = new List<(long, Segment)>(addresses.Count);
                for (int i = 0; i < addresses.Count; i++)
                {
                    string shared = starts[Host(addresses[i])];
                    if (!addresses[i].StartsWith(shared, StringComparison.Ordinal)) shared = "";
                    segments.Add((sequence + i, new Segment(shared, Encoding.Latin1.GetBytes(addresses[i].Substring(shared.Length)), durations[i])));
                }
                // A finished list is reused as long as its addresses are valid;
                // a live list is read anew each time.
                var now = DateTime.UtcNow;
                var end = ExpiresUtc(new Uri(addresses[0]))?.AddMinutes(-5) ?? now.AddMinutes(10);
                var rewritten = output.ToString();
                return playlist.Store(upstream, rewritten, finished, init, segments,
                    !finished ? default : end < now.AddMinutes(1) ? now.AddMinutes(1) : end) ? rewritten : null;
            }

            private static string Extension(Uri segment)
            {
                foreach (var extension in new[] { "m4s", "mp4", "aac" })
                    if (segment.AbsolutePath.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase)) return extension;
                return "ts";
            }

            private static string CommonStart(string first, string second)
            {
                int length = 0;
                while (length < first.Length && length < second.Length && first[length] == second[length]) length++;
                return first.Substring(0, length);
            }

            private static string Passthrough(Uri upstream, byte[] raw)
            {
                var output = new StringBuilder();
                foreach (var rawLine in Encoding.UTF8.GetString(raw).Split('\n'))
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
                            line = "#EXT-X-MAP:URI=\"" + YouTubeDirectHttp.ValidateMediaUri(new Uri(upstream, mapUri).AbsoluteUri).AbsoluteUri + "\""
                                + (attributes.TryGetValue("BYTERANGE", out var range) && range.All(c => char.IsDigit(c) || c == '@') ? ",BYTERANGE=\"" + range + "\"" : "");
                        }
                        output.Append(line).Append('\n');
                        continue;
                    }
                    output.Append(YouTubeDirectHttp.ValidateMediaUri(new Uri(upstream, line).AbsoluteUri).AbsoluteUri).Append('\n');
                }
                return output.ToString();
            }

            private async Task<Located> FindAsync(MediaPlaylist playlist, long number, CancellationToken cancellation)
            {
                if (playlist.Find(number) is { } known) return known;
                await LoadAsync(playlist).WaitAsync(cancellation).ConfigureAwait(false);
                return playlist.Find(number) ?? throw new KeyNotFoundException();
            }

            // After a long pause the addresses are old, and YouTube may not
            // answer the first request for new ones. A segment that fails at
            // once is skipped, and ffmpeg would run through hundreds of them.
            private async Task<Located> FindPatientlyAsync(MediaPlaylist playlist, long number, CancellationToken cancellation)
            {
                var waiting = Stopwatch.StartNew();
                for (int attempt = 0; ; attempt++)
                {
                    try { return await FindAsync(playlist, number, cancellation).ConfigureAwait(false); }
                    catch (Exception error) when (error is not KeyNotFoundException && !Definite(error)
                        && waiting.Elapsed < AnsweredPatience && !cancellation.IsCancellationRequested) { }
                    await Task.Delay(SegmentRetryDelays[Math.Min(attempt, SegmentRetryDelays.Length - 1)], cancellation).ConfigureAwait(false);
                }
            }

            private async Task ServePlainAsync(HttpListenerContext context, MediaPlaylist media, long number, Action commit, CancellationToken cancellation) =>
                await StreamAsync(context, number, async error => error == null ? await FindPatientlyAsync(media, number, cancellation).ConfigureAwait(false) : null,
                    null, null, commit, cancellation).ConfigureAwait(false);

            private async Task ServeAdaptiveAsync(HttpListenerContext context, MediaPlaylist media, AdaptiveGroup group, int readerId, long number,
                Action commit, CancellationToken cancellation)
            {
                await FindPatientlyAsync(media, number, cancellation).ConfigureAwait(false);
                Reader reader;
                lock (group.Sync) reader = group.Readers.TryGetValue(readerId, out var known) ? known : AddReader(group, readerId);
                var (chosen, others) = Choose(group, reader, number);
                int index = chosen;
                var failed = new List<int>();
                // First the chosen quality; after a failure the nearest other
                // one, as long as ffmpeg has nothing of this segment.
                async Task<Located?> Source(Exception? error)
                {
                    if (error == null) { index = chosen; failed.Clear(); }
                    else
                    {
                        failed.Add(index);
                        if (Definite(error)) lock (group.Sync) group.FailedUntil[index] = DateTime.UtcNow + FailedQuality;
                        int next = -1;
                        if (others && failed.Count <= 2) lock (group.Sync) next = Nearest(group, reader, index, failed);
                        if (next < 0) return null;
                        YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Name(index) + " failed at segment "
                            + number.ToString(CultureInfo.InvariantCulture) + ", serving it from " + group.Name(next) + ".");
                        index = next;
                    }
                    try { return await FindAsync(group.Variants[index], number, cancellation).ConfigureAwait(false); }
                    catch (Exception) when (index != group.Start && !cancellation.IsCancellationRequested)
                    {
                        index = group.Start;
                        return await FindAsync(media, number, cancellation).ConfigureAwait(false);
                    }
                }
                await StreamAsync(context, number, Source, reader,
                    (bytes, all, transfer, total) => Observe(group, reader, index, number, bytes, all, transfer, total),
                    commit, cancellation).ConfigureAwait(false);
                lock (group.Sync)
                {
                    reader.LastTaken = Environment.TickCount64;
                    // The next quality delivered at once what this one could not
                    // three times. If that one failed as well, the line was down.
                    if (failed.Count == 1) group.FailedUntil[failed[0]] = DateTime.UtcNow + FailedQuality;
                }
            }

            // The quality for one segment request, and whether another one may
            // stand in for it.
            private (int Index, bool Others) Choose(AdaptiveGroup group, Reader reader, long number)
            {
                double duration = group.Variants[group.Start].Duration(number);
                lock (group.Sync)
                {
                    long now = Environment.TickCount64;
                    if (reader.LastRequest != 0)
                    {
                        reader.Lead = Math.Clamp(reader.Lead + reader.LastDuration - (now - reader.LastRequest) / 1000.0, 0, MaximumLead);
                        // The segments were there and ffmpeg took its time: Emby
                        // pauses it only when it is far ahead. By the clock
                        // alone a viewer's pause would use up the lead.
                        if (reader.LastTaken != 0 && (now - Math.Max(reader.LastTaken, reader.LastRequest)) / 1000.0 > Math.Max(10, 2 * reader.LastDuration))
                            reader.Lead = Math.Max(reader.Lead, PausedLead);
                    }
                    reader.LastRequest = now;
                    reader.LastDuration = duration;
                    reader.LastAccessUtc = DateTime.UtcNow;
                    if (!reader.Adaptive) return (group.Start, false);
                    if (group.Comparing is not { IsCompleted: false } && Enumerable.Range(0, group.Variants.Length).Any(i => Unknown(group, i)))
                        group.Comparing = Task.Run(() => CompareAsync(group));
                    // ffmpeg 5.1 (Emby 4.10) crashed when the first fMP4 fragment
                    // after opening the playlist came from another quality than
                    // its init section; later switches decode fine.
                    bool first = reader.Fresh;
                    reader.Fresh = false;
                    if (first && group.Variants[group.Start].HasInit) return (group.Start, false);
                    int index = reader.Current;
                    if (Usable(group, reader, index)) return (index, true);
                    int other = Nearest(group, reader, index, null);
                    // Every quality failed: the start quality.
                    if (other < 0) return (group.Start, true);
                    YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Name(index) + (group.Aligned[index] == true ? " is blocked, using " : " is not ready, using ")
                        + group.Name(other) + ".");
                    Move(group, reader, other);
                    return (other, true);
                }
            }

            // Qualities may be mixed only if they have the same segments. The
            // lists are compared beside the running playback; a quality that
            // does not match or cannot be read is left out, the others switch.
            private async Task CompareAsync(AdaptiveGroup group)
            {
                try
                {
                    await LoadAsync(group.Variants[group.Start]).ConfigureAwait(false);
                    var reference = group.Variants[group.Start].Timeline();
                    foreach (int i in Enumerable.Range(0, group.Variants.Length).OrderBy(i => Math.Abs(i - group.Start)).ToArray())
                    {
                        lock (group.Sync) if (!Unknown(group, i)) continue;
                        try { await LoadAsync(group.Variants[i]).ConfigureAwait(false); }
                        catch (Exception)
                        {
                            lock (group.Sync) group.FailedUntil[i] = DateTime.UtcNow + FailedQuality;
                            YouTubeChannel.LogPublic("[YT] Adaptive: the " + group.Name(i) + " list could not be read; next try in two minutes.");
                            continue;
                        }
                        bool aligned = SameSegments(reference, group.Variants[i].Timeline(), group.Variants[i].Finished);
                        lock (group.Sync) group.Aligned[i] = aligned;
                        if (!aligned) YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Name(i) + " has other segments than " + group.Name(group.Start) + "; left out.");
                    }
                }
                catch (Exception) { } // Asked again with a later segment.
            }

            // The windows of two live lists may differ by a segment or two.
            private static bool SameSegments((long Number, float Duration)[] first, (long Number, float Duration)[] second, bool finished)
            {
                if (finished && first.Length != second.Length) return false;
                var durations = second.ToDictionary(segment => segment.Number, segment => segment.Duration);
                double drift = 0;
                int common = 0;
                foreach (var (number, duration) in first)
                {
                    if (!durations.TryGetValue(number, out var other)) { if (finished) return false; else continue; }
                    common++;
                    drift += other - duration;
                    if (Math.Abs(drift) > 0.1) return false;
                }
                return common > 0;
            }

            // The callers of the next four hold group.Sync.
            private static bool Unknown(AdaptiveGroup group, int index) =>
                group.Aligned[index] == null && group.Readers.Values.Any(reader => index <= reader.Ceiling) && group.FailedUntil[index] <= DateTime.UtcNow;

            private static bool Usable(AdaptiveGroup group, Reader reader, int index) =>
                index >= 0 && index <= reader.Ceiling && group.Aligned[index] == true && group.FailedUntil[index] <= DateTime.UtcNow;

            // Nearest usable quality (lower first on a tie), or -1.
            private static int Nearest(AdaptiveGroup group, Reader reader, int from, List<int>? except)
            {
                for (int distance = 1; distance < group.Variants.Length; distance++)
                    foreach (int i in new[] { from - distance, from + distance })
                        if (Usable(group, reader, i) && except?.Contains(i) != true) return i;
                return -1;
            }

            private static void Move(AdaptiveGroup group, Reader reader, int index)
            {
                // No step back up for a while after a step down: each switch is
                // a new decoder setup in ffmpeg.
                if (index < reader.Current) reader.HoldUp = 4;
                reader.Current = group.Current = index;
                reader.Good = 0;
            }

            // After each segment. Rates count from the first received byte, so
            // request latency does not look like a slow transfer (as in the
            // start probe). bytes 0: it took several attempts, only the time
            // counts.
            private static void Observe(AdaptiveGroup group, Reader reader, int index, long number, long bytes, long all, TimeSpan transfer, TimeSpan total)
            {
                double duration = group.Variants[index].Duration(number);
                // Two transfers at a time each see only their part of the line.
                double share = bytes > 0 && all > bytes ? (double)bytes / all : 1;
                double rate = bytes / share * 8.0 / Math.Max(0.02, transfer.TotalSeconds);
                double realtime = total.TotalSeconds * share / Math.Max(0.5, duration);
                lock (group.Sync)
                {
                    if (!reader.Adaptive || index != reader.Current) return;
                    int old = reader.Current, next = old;
                    if (bytes > 0)
                    {
                        // Smoothed: one slow or fast segment (TCP start, a burst)
                        // must not flip the ladder.
                        reader.Estimate = group.Estimate = reader.Estimate is { } previous ? 0.6 * previous + 0.4 * rate : rate;
                        reader.Samples++;
                    }
                    double estimate = reader.Estimate ?? group.Bandwidths[old];
                    bool late = realtime > 1, slow = realtime > 0.8, known = reader.Samples >= 2;
                    // Far ahead of the viewer, also after this segment: only the
                    // rate counts, and all of it that is safe (live 16.-22.12.:
                    // 120 of 325 steps down came from single slow segments with
                    // two minutes in hand). Otherwise down at once when a segment
                    // took longer than its playback time, two in a row were slow,
                    // or the estimate no longer carries the quality.
                    bool ahead = reader.Lead - Math.Max(0, realtime - 1) * duration >= SafeLead;
                    bool down = ahead
                        ? late && (reader.LastLate || bytes > 0 && realtime > 2) || known && group.Bandwidths[old] > estimate * KeepShare
                        : late || slow && reader.LastSlow || (slow || known) && group.Bandwidths[old] > estimate * PickShare;
                    // Late twice is no accident: what the line carries now counts.
                    double budget = (late && reader.LastLate && bytes > 0 ? Math.Min(estimate, rate) : estimate) * PickShare;
                    reader.LastSlow = realtime > 0.6;
                    reader.LastLate = late;
                    if (reader.HoldUp > 0) reader.HoldUp--;
                    if (down)
                    {
                        // The highest one below that the budget carries, else
                        // the lowest usable.
                        for (int i = old - 1; i >= 0; i--)
                        {
                            if (!Usable(group, reader, i)) continue;
                            next = i;
                            if (group.Bandwidths[i] <= budget) break;
                        }
                        reader.Good = 0;
                    }
                    // Up one step after two segments with room for the next
                    // quality, not within four segments of a step down.
                    else if (reader.HoldUp == 0 && realtime < 0.5 && Usable(group, reader, old + 1) && group.Bandwidths[old + 1] <= budget)
                    {
                        if (++reader.Good >= 2) next = old + 1;
                    }
                    else reader.Good = 0;
                    if (next == old) return;
                    Move(group, reader, next);
                    YouTubeChannel.LogPublic("[YT] Adaptive: " + group.Name(old) + " -> " + group.Name(next)
                        + " at segment " + number.ToString(CultureInfo.InvariantCulture) + " (estimate " + YouTubeSourceBudget.Mbit(estimate)
                        + " Mbit/s, " + Math.Round(reader.Lead).ToString(CultureInfo.InvariantCulture) + " s ahead).");
                }
            }

            // Sends one upstream object to ffmpeg as it arrives. A transfer that
            // breaks continues where it stopped. source names the object, and
            // after a failure another quality of it or null.
            private async Task StreamAsync(HttpListenerContext context, long number, Func<Exception?, Task<Located?>> source,
                Reader? reader, Action<long, long, TimeSpan, TimeSpan>? measured, Action commit, CancellationToken cancellation)
            {
                var at = await source(null).ConfigureAwait(false) ?? throw new KeyNotFoundException();
                var response = context.Response;
                bool head = context.Request.HttpMethod == "HEAD";
                Stopwatch whole = Stopwatch.StartNew(), failing = new();
                YouTubeSegmentReadAhead? queue = null;
                bool begun = false, renewed = false;
                long sent = 0, receivedBefore = 0;
                long? length = null;
                int attempt = 0, tries = 0; // attempt: failures in a row without a new byte

                Stream Begin(long? remaining)
                {
                    if (reader != null) receivedBefore = Interlocked.Read(ref reader.Received);
                    if (begun)
                    {
                        if (length.HasValue && (!remaining.HasValue || sent + remaining.Value != length.Value)) throw Failure();
                        return queue ?? Stream.Null;
                    }
                    begun = true;
                    length = remaining;
                    response.StatusCode = 200;
                    response.KeepAlive = false;
                    response.ContentType = Extension(at.Uri) switch { "aac" => "audio/aac", "ts" => "video/mp2t", _ => "video/mp4" };
                    response.Headers["Cache-Control"] = "no-store";
                    response.Headers["X-Content-Type-Options"] = "nosniff";
                    if (remaining.HasValue) response.ContentLength64 = remaining.Value; else response.SendChunked = true;
                    commit();
                    if (!head) queue = new YouTubeSegmentReadAhead(response.OutputStream, cancellation);
                    return queue ?? Stream.Null;
                }
                void Written(int count)
                {
                    sent += count;
                    if (reader != null) Interlocked.Add(ref reader.Received, count);
                }
                // bytes leaves out the first block; so must the reader's total.
                void Network(long bytes, TimeSpan transfer, TimeSpan total) =>
                    measured!(bytes, Interlocked.Read(ref reader!.Received) - receivedBefore - (sent - bytes), transfer, total);

                while (true)
                {
                    long before = sent;
                    IReadOnlyDictionary<string, string> headers;
                    lock (at.Playlist.Sync) headers = at.Playlist.Headers;
                    Exception failure;
                    tries++;
                    try
                    {
                        await YouTubeDirectHttp.StreamSegmentAsync(at.Uri, headers, sent, attempt == 0 ? FirstByteLimit : RetryFirstByteLimit,
                            Begin, Written, cancellation, tries == 1 && !head && measured != null ? Network : null).ConfigureAwait(false);
                        break;
                    }
                    catch (YouTubeDirectHttp.SegmentClientException) { throw; }
                    catch (Exception error) when (!cancellation.IsCancellationRequested) { failure = error; }

                    if (sent > before) { attempt = 0; failing.Reset(); }
                    attempt++;
                    failing.Start();
                    bool definite = Definite(failure);
                    // An address past its end is not the quality's fault.
                    bool expired = definite && ExpiresUtc(at.Uri) <= DateTime.UtcNow.AddMinutes(1);
                    if (!begun && !expired && (definite || attempt >= 3) && await source(failure).ConfigureAwait(false) is { } other)
                    {
                        at = other;
                        attempt = 2; // One attempt each: ffmpeg is waiting.
                        continue;
                    }
                    if (definite && !renewed)
                        try
                        {
                            if (await RenewAsync(at.Playlist, at.List).WaitAsync(cancellation).ConfigureAwait(false))
                            {
                                at = begun ? await FindAsync(at.Playlist, number, cancellation).ConfigureAwait(false)
                                    : await source(null).ConfigureAwait(false) ?? at;
                                renewed = true;
                                attempt = 0;
                                continue;
                            }
                        }
                        catch (KeyNotFoundException) { }
                        // YouTube cannot be asked now: the same as no answer.
                        catch (Exception) when (!cancellation.IsCancellationRequested) { definite = false; }
                    // The new master has no such quality any more, but the others
                    // got their new addresses from it.
                    if (expired && definite && !begun && await source(failure).ConfigureAwait(false) is { } spare)
                    {
                        at = spare;
                        attempt = 2;
                        continue;
                    }
                    if (definite || failing.Elapsed > (failure is YouTubeDirectHttp.SegmentRefusedException { Status: not null } ? AnsweredPatience : SilentPatience))
                    {
                        YouTubeChannel.LogPublic("[YT] HLS segment failed after " + tries.ToString(CultureInfo.InvariantCulture)
                            + (tries == 1 ? " attempt (" : " attempts (") + failure.GetType().Name + ": " + failure.Message + ").");
                        // What arrived is still worth playing.
                        if (queue != null) await queue.FinishAsync().ConfigureAwait(false);
                        throw Failure();
                    }
                    await Task.Delay(SegmentRetryDelays[Math.Min(attempt, SegmentRetryDelays.Length) - 1], cancellation).ConfigureAwait(false);
                }
                if (tries > 1)
                {
                    YouTubeChannel.LogPublic("[YT] HLS segment loaded on attempt " + tries.ToString(CultureInfo.InvariantCulture) + ".");
                    if (!head) measured?.Invoke(0, 0, TimeSpan.Zero, whole.Elapsed);
                }
                if (queue != null) await queue.FinishAsync().ConfigureAwait(false);
                response.Close();
            }
        }
    }
}
