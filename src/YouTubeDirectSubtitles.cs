using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Emby.YouTubePlugin
{
    // Captions are ordinary external Emby streams. No subtitle selection or user
    // preference is changed here, and no upstream URL is returned to the client.
    internal static class YouTubeDirectSubtitles
    {
        private const int FirstIndex = 2;
        private const int MaximumTracks = 32;
        private const int MaximumCaptionBytes = YouTubeCaptionNormalizer.MaximumPayloadBytes;
        private const int MaximumCacheFiles = 512;
        private const long MaximumCacheBytes = 128L * 1024 * 1024;
        private static readonly TimeSpan Retention = TimeSpan.FromHours(12);
        // A player that was opened moments ago is in no session yet.
        private static readonly TimeSpan RecentUse = TimeSpan.FromMinutes(10);
        // Counted from the resolved video. Files that are there by then are
        // checked before they are offered, the others follow in the background.
        private static readonly TimeSpan StartBudget = TimeSpan.FromSeconds(2.5);
        private static readonly TimeSpan SelectionBudget = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan TrackBudget = TimeSpan.FromSeconds(15);
        // Two of the four request slots stay free for masters and playlists.
        private static readonly SemaphoreSlim FetchGate = new(2, 2);
        private static readonly SemaphoreSlim CacheGate = new(1, 1);
        private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, CaptionLoad> Loads = new(StringComparer.Ordinal);
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        internal sealed record CaptionCandidate(
            string Key, string Language, string Title, bool Automatic,
            Uri? Url, string? Data, Dictionary<string, string> Headers);
        private sealed record CacheEntry(string Path, DateTime CachedUtc, DateTime LastUseUtc);

        // Starts loading the captions of a resolved video. The caller goes on
        // with the media source and adds the tracks to it at the end.
        internal static CaptionLoad Load(YouTubeResolvedVideo resolved)
        {
            var tracks = Array.Empty<CaptionTrack>();
            try
            {
                if (IsVideoId(resolved.VideoId) && !string.IsNullOrEmpty(Plugin.CachePath))
                {
                    var candidates = SelectCandidates(resolved.Metadata, out var translated, out var truncated);
                    if (translated > 0 || truncated > 0)
                        YouTubeChannel.LogPublic($"[YT] Direct subtitles: {translated} translated track(s) excluded; {truncated} original track(s) omitted by the {MaximumTracks}-track limit.");
                    // The index depends only on the stable track key, never its
                    // position in a changing language inventory. Conflicts are
                    // removed before fetch, not resolved by renumbering a track.
                    var indexed = AssignIndices(candidates, FirstIndex, out var collisions);
                    if (collisions > 0)
                        YouTubeChannel.LogPublic($"[YT] Direct subtitles: {collisions} track(s) omitted due to an index identity collision; no track was renumbered.");
                    tracks = indexed.Select(entry => new CaptionTrack(resolved.VideoId, entry.Candidate, entry.Index)).ToArray();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Exception messages from upstream/file APIs can contain private
                // signed URLs or filesystem paths. Report only a bounded category.
                YouTubeChannel.LogPublic($"[YT] Direct subtitles unavailable ({ex.GetType().Name}); video playback continues.");
            }
            var created = new CaptionLoad(resolved.VideoId, tracks);
            var load = tracks.Length == 0 ? created : Loads.GetOrAdd(resolved.VideoId, created);
            if (load == created)
                _ = load.RunAsync();
            return load;
        }

        // The encoder reads a caption file once, when it starts. A viewer who
        // picks a track that is still loading therefore waits for that track.
        internal static async Task WaitForSelectionAsync(string videoId, int? index)
        {
            if (index is not > 0 || !Loads.TryGetValue(videoId, out var load)
                || load.Tracks.FirstOrDefault(entry => entry.Index == index) is not CaptionTrack track)
                return;
            track.Start();
            await Task.WhenAny(track.File, Task.Delay(SelectionBudget)).ConfigureAwait(false);
        }

        internal sealed class CaptionTrack
        {
            private readonly string _videoId;
            private readonly CaptionCandidate _candidate;
            private readonly TaskCompletionSource<string?> _file = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _started;

            internal CaptionTrack(string videoId, CaptionCandidate candidate, int index)
            {
                _videoId = videoId;
                _candidate = candidate;
                Index = index;
            }

            internal int Index { get; }
            // Null when this track cannot be had.
            internal Task<string?> File => _file.Task;

            internal void Start()
            {
                if (Interlocked.Exchange(ref _started, 1) != 0) return;
                _ = Task.Run(async () =>
                {
                    string? path = null;
                    try { path = await LoadFileAsync(_videoId, _candidate).ConfigureAwait(false); }
                    finally { _file.TrySetResult(path); }
                });
            }

            internal MediaStream Stream(string path) => new()
            {
                Type = MediaStreamType.Subtitle,
                Index = Index,
                Codec = "vtt",
                Language = _candidate.Language,
                Title = _candidate.Title,
                DisplayTitle = _candidate.Title,
                IsExternal = true,
                IsDefault = false,
                IsForced = false,
                SupportsExternalStream = true,
                Protocol = MediaProtocol.File,
                Path = path
            };
        }

        internal sealed class CaptionLoad
        {
            private readonly string _videoId;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal CaptionLoad(string videoId, CaptionTrack[] tracks)
            {
                _videoId = videoId;
                Tracks = tracks;
            }

            internal CaptionTrack[] Tracks { get; }

            internal async Task RunAsync()
            {
                // Each video asks for its next file only when one is done, so
                // several viewers share the gate evenly.
                var next = -1;
                async Task WorkAsync()
                {
                    for (int index; (index = Interlocked.Increment(ref next)) < Tracks.Length;)
                    {
                        Tracks[index].Start();
                        await Tracks[index].File.ConfigureAwait(false);
                    }
                }
                await Task.WhenAll(WorkAsync(), WorkAsync()).ConfigureAwait(false);
                Loads.TryRemove(new KeyValuePair<string, CaptionLoad>(_videoId, this));
                _completion.TrySetResult();
                var verified = Tracks.Count(track => track.File.Result != null);
                if (verified < Tracks.Length)
                    YouTubeChannel.LogPublic($"[YT] Direct subtitles: {verified}/{Tracks.Length} original track(s) verified; unavailable tracks omitted without blocking video.");
            }

            internal async Task AddToAsync(MediaSourceInfo source, CancellationToken cancellationToken)
            {
                if (Tracks.Length == 0) return;
                var remaining = StartBudget - _clock.Elapsed;
                if (remaining > TimeSpan.Zero)
                    await Task.WhenAny(_completion.Task, Task.Delay(remaining, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                // An empty caption file stands in for each one that is still on
                // its way: Emby and ffmpeg need a file that exists.
                var loaded = Tracks.Select(track => track.File.IsCompleted).ToArray();
                var placeholder = loaded.All(done => done) ? null : await StorePlaceholderAsync(_videoId).ConfigureAwait(false);
                var occupied = source.MediaStreams.Select(stream => stream.Index).ToHashSet();
                var late = new List<(CaptionTrack Track, MediaStream Stream)>();
                for (var index = 0; index < Tracks.Length; index++)
                {
                    var path = loaded[index] ? Tracks[index].File.Result : placeholder;
                    if (path == null || !occupied.Add(Tracks[index].Index)) continue;
                    var stream = Tracks[index].Stream(path);
                    source.MediaStreams.Add(stream);
                    if (!loaded[index]) late.Add((Tracks[index], stream));
                }
                if (late.Count == 0) return;
                YouTubeChannel.LogPublic($"[YT] Direct subtitles: {late.Count}/{Tracks.Length} track(s) still loading at the start; they follow in the background.");
                foreach (var (track, stream) in late)
                    _ = SettleAsync(source, track, stream);
            }

            // Emby keeps this very source object for five minutes and in the
            // running play session: a later selection or jump sees the change.
            private async Task SettleAsync(MediaSourceInfo source, CaptionTrack track, MediaStream stream)
            {
                var path = await track.File.ConfigureAwait(false);
                if (path != null) stream.Path = path;
                else lock (_clock) source.MediaStreams = source.MediaStreams.Where(entry => entry != stream).ToList();
            }
        }

        internal static int TrackIndex(string key, int firstIndex)
        {
            if (firstIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(firstIndex));
            var minimum = Math.Max(firstIndex, 1); // Zero and Off(-1) are never subtitle identities.
            var digest = SHA256.HashData(StrictUtf8.GetBytes(key));
            var value = BinaryPrimitives.ReadUInt32BigEndian(digest.AsSpan(0, 4));
            var range = (ulong)int.MaxValue - (uint)minimum + 1;
            return (int)((ulong)minimum + value % range);
        }

        internal static List<(CaptionCandidate Candidate, int Index)> AssignIndices(
            IReadOnlyList<CaptionCandidate> candidates, int firstIndex, out int collisionCount)
        {
            var indexed = candidates.Select(candidate =>
                (Candidate: candidate, Index: TrackIndex(candidate.Key, firstIndex))).ToArray();
            var collisions = indexed.GroupBy(entry => entry.Index).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
            collisionCount = indexed.Count(entry => collisions.Contains(entry.Index));
            return indexed.Where(entry => !collisions.Contains(entry.Index)).ToList();
        }

        internal static List<CaptionCandidate> SelectCandidates(
            JsonElement metadata, out int translated, out int truncated)
        {
            translated = 0;
            truncated = 0;
            var selected = new Dictionary<string, CaptionCandidate>(StringComparer.Ordinal);
            if (metadata.ValueKind != JsonValueKind.Object)
                return new List<CaptionCandidate>();
            var commonHeaders = YouTubeDirectHttp.ReadHeaders(Property(metadata, "http_headers"));
            var german = GermanServer;
            foreach (var (property, automatic) in new[] { ("subtitles", false), ("automatic_captions", true) })
            {
                var dictionary = Property(metadata, property);
                if (dictionary.ValueKind != JsonValueKind.Object)
                    continue;
                // Extraction JSON is already byte-bounded by the resolver. Limit
                // work as well, without making dictionary insertion order a choice.
                var languages = dictionary.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Take(2048);
                foreach (var language in languages)
                {
                    if (language.Name.Length > 100 || language.Value.ValueKind != JsonValueKind.Array)
                        continue;
                    var isOriginalAlias = automatic && language.Name.EndsWith("-orig", StringComparison.Ordinal);
                    var keyLanguage = isOriginalAlias ? language.Name[..^5] : language.Name;
                    var key = (automatic ? "auto:" : "manual:") + keyLanguage;
                    CaptionCandidate? candidate = null;
                    var isTranslation = false;
                    foreach (var format in language.Value.EnumerateArray().Take(128))
                    {
                        if (!string.Equals(Text(format, "ext"), "vtt", StringComparison.OrdinalIgnoreCase))
                            continue;
                        try
                        {
                            Uri? uri = null;
                            var url = Text(format, "url");
                            var data = Text(format, "data");
                            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                uri = YouTubeDirectHttp.ValidateCaptionUri(url);
                                query = ReadQuery(uri);
                            }
                            else if (data == null || (automatic && !isOriginalAlias))
                                continue; // Inline automatic data needs explicit original provenance.
                            if (query.TryGetValue("tlang", out var target) && target.Length != 0)
                            {
                                isTranslation = true;
                                continue;
                            }
                            if (automatic && !isOriginalAlias && uri != null
                                && (!query.TryGetValue("kind", out var kind)
                                    || !string.Equals(kind, "asr", StringComparison.OrdinalIgnoreCase)))
                                continue; // Do not relabel an ambiguous translated/manual resource as ASR.
                            var sourceLanguage = query.TryGetValue("lang", out var lang) && lang.Length != 0
                                ? lang : keyLanguage;
                            var headers = new Dictionary<string, string>(commonHeaders, StringComparer.OrdinalIgnoreCase);
                            foreach (var header in YouTubeDirectHttp.ReadHeaders(Property(format, "http_headers")))
                                headers[header.Key] = header.Value;
                            var display = CleanTitle(Text(format, "name") ?? sourceLanguage);
                            // YouTube marks automatic tracks itself, in English.
                            const string mark = " (auto-generated)";
                            if (automatic && display.EndsWith(mark, StringComparison.OrdinalIgnoreCase))
                                display = display[..^mark.Length];
                            display += automatic ? german ? " (automatisch)" : mark : german ? " (manuell)" : " (manual)";
                            // yt-dlp's Original alias is preferred without changing
                            // its identity or merging manual and ASR of one language.
                            candidate = new CaptionCandidate(key, CanonicalLanguage(sourceLanguage), display, automatic, uri, data, headers);
                            break;
                        }
                        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException or InvalidOperationException)
                        {
                            // Invalid metadata cannot produce a selectable phantom.
                        }
                    }
                    if (candidate != null && (!selected.ContainsKey(key) || isOriginalAlias))
                        selected[key] = candidate;
                    else if (isTranslation)
                        translated++;
                }
            }
            // This order decides which tracks survive the limit, which are
            // fetched first and how they are listed.
            var preferred = PreferredLanguages(metadata);
            int Rank(CaptionCandidate candidate) =>
                preferred.IndexOf(candidate.Language) is >= 0 and var rank ? rank : preferred.Count;
            var ordered = selected.Values.OrderBy(Rank).ThenBy(c => c.Automatic)
                .ThenBy(c => c.Language, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal).ToArray();
            truncated = Math.Max(0, ordered.Length - MaximumTracks);
            return ordered.Take(MaximumTracks).ToList();
        }

        // Spoken language first, then the languages of the server, then English.
        private static List<string> PreferredLanguages(JsonElement metadata)
        {
            var languages = new List<string>();
            var formats = Property(metadata, "formats");
            if (formats.ValueKind == JsonValueKind.Array)
                foreach (var mark in new[] { "audio_is_original", "audio_is_default" })
                    languages.AddRange(formats.EnumerateArray().Where(format => Property(format, mark).ValueKind == JsonValueKind.True)
                        .Select(format => Text(format, "language") ?? string.Empty));
            // A video with a single audio track does not name its language,
            // but YouTube transcribes it in the language that is spoken.
            var automatic = Property(metadata, "automatic_captions");
            if (languages.Count == 0 && automatic.ValueKind == JsonValueKind.Object)
                languages.AddRange(automatic.EnumerateObject().Where(entry => entry.Name.EndsWith("-orig", StringComparison.Ordinal))
                    .Select(entry => entry.Name[..^5]).Take(1));
            var server = ServerLanguages();
            languages.Add(server.Interface);
            languages.Add(server.Metadata);
            languages.Add("en");
            return languages.Where(language => language.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(CanonicalLanguage).Distinct(StringComparer.Ordinal).ToList();
        }

        private static (string Interface, string Metadata) ServerLanguages()
        {
            try
            {
                var configuration = Plugin.ResolveService<IServerConfigurationManager>()?.Configuration;
                return (configuration?.UICulture ?? string.Empty, configuration?.PreferredMetadataLanguage ?? string.Empty);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return (string.Empty, string.Empty); }
        }

        // Names Emby's apps show: German on a server whose interface is German.
        internal static bool GermanServer =>
            ServerLanguages().Interface.Split('-', '_')[0].Equals("de", StringComparison.OrdinalIgnoreCase);

        private static async Task<string?> LoadFileAsync(string videoId, CaptionCandidate candidate)
        {
            try
            {
                // Format revisions invalidate payload cache entries, never the
                // stable manual/ASR key used for native subtitle track identity.
                var cacheKey = videoId + "|" + candidate.Key + "|" + YouTubeCaptionNormalizer.CacheRevision;
                if (await FindCachedAsync(cacheKey, CancellationToken.None).ConfigureAwait(false) is string cached)
                    return cached;
                await FetchGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    using var limit = new CancellationTokenSource(TrackBudget);
                    byte[] payload;
                    if (candidate.Data != null)
                        payload = Encoding.UTF8.GetBytes(candidate.Data);
                    else if (candidate.Url != null)
                        payload = await YouTubeDirectHttp.GetBytesAsync(candidate.Url, candidate.Headers,
                            YouTubeCaptionNormalizer.MaximumSourceBytes, limit.Token).ConfigureAwait(false);
                    else
                        return null;
                    return YouTubeCaptionNormalizer.TryNormalize(payload, out var normalized)
                        ? await StoreAsync(videoId, cacheKey, normalized, limit.Token).ConfigureAwait(false) : null;
                }
                finally
                {
                    FetchGate.Release();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null; // Includes the time limit of one track.
            }
        }

        private static async Task<string?> StorePlaceholderAsync(string videoId)
        {
            try
            {
                using var limit = new CancellationTokenSource(StartBudget);
                return await StoreAsync(videoId, videoId + "|placeholder", StrictUtf8.GetBytes("WEBVTT\n\n"), limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        private static async Task<string?> FindCachedAsync(string key, CancellationToken cancellationToken)
        {
            await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var now = DateTime.UtcNow;
                if (!Cache.TryGetValue(key, out var entry) || now - entry.CachedUtc >= Retention)
                    return null;
                var info = new FileInfo(entry.Path);
                if (!info.Exists || IsLink(info) || info.Length > MaximumCaptionBytes
                    || !entry.Path.EndsWith("-" + Hash(await File.ReadAllBytesAsync(entry.Path, cancellationToken).ConfigureAwait(false)) + ".vtt", StringComparison.Ordinal))
                {
                    Cache.Remove(key);
                    return null;
                }
                File.SetLastWriteTimeUtc(entry.Path, now);
                Cache[key] = entry with { LastUseUtc = now };
                return entry.Path;
            }
            finally
            {
                CacheGate.Release();
            }
        }

        private static async Task<string?> StoreAsync(
            string videoId, string key, byte[] payload, CancellationToken cancellationToken)
        {
            await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            string? temporaryPath = null;
            try
            {
                if (string.IsNullOrEmpty(Plugin.CachePath))
                    return null;
                var directory = Path.Combine(Path.GetFullPath(Plugin.CachePath), "direct-captions-v1");
                Directory.CreateDirectory(directory);
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    return null;
                var now = DateTime.UtcNow;
                var keyHash = Hash(StrictUtf8.GetBytes(key));
                var contentHash = Hash(payload);
                var path = Path.Combine(directory, $"ytcap-{videoId}-{keyHash}-{contentHash}.vtt");
                var existing = new FileInfo(path);
                if (existing.Exists && IsLink(existing))
                    return null;
                // A file of this name with other content was cut off by a crash.
                if (!existing.Exists || existing.Length != payload.Length
                    || Hash(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)) != contentHash)
                {
                    if (!MakeRoom(directory, payload.Length, now))
                    {
                        YouTubeChannel.LogPublic("[YT] Direct subtitle cache is full of files in use; a caption track was not stored.");
                        return null;
                    }
                    temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".part";
                    await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                    {
                        await output.WriteAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
                        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    File.Move(temporaryPath, path, overwrite: true);
                    temporaryPath = null;
                }
                File.SetLastWriteTimeUtc(path, now);
                if (Cache.Count >= MaximumCacheFiles && !Cache.ContainsKey(key))
                {
                    var oldest = Cache.OrderBy(pair => pair.Value.LastUseUtc).First().Key;
                    Cache.Remove(oldest); // Memory eviction does not delete a file.
                }
                Cache[key] = new CacheEntry(path, now, now);
                return path;
            }
            finally
            {
                if (temporaryPath != null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                CacheGate.Release();
            }
        }

        // Expired files go first, then the ones unused for the longest time. A
        // file is in use while its video is in a session or was just opened.
        private static bool MakeRoom(string directory, int incomingBytes, DateTime now)
        {
            var activeVideos = TryGetActiveVideos();
            var unused = now - (activeVideos == null ? Retention : RecentUse);
            // Exact dedicated directory, no recursion and no removal of unknown files.
            var files = new DirectoryInfo(directory).EnumerateFiles().Where(file => !IsLink(file))
                .OrderBy(file => file.LastWriteTimeUtc).ToArray();
            var count = files.Length;
            var bytes = files.Sum(file => file.Length) + incomingBytes;
            foreach (var file in files)
            {
                if (count < MaximumCacheFiles && bytes <= MaximumCacheBytes && now - file.LastWriteTimeUtc < Retention) break;
                var videoId = OwnedFileVideoId(file.Name);
                if (videoId == null || file.LastWriteTimeUtc > unused || activeVideos?.Contains(videoId) == true) continue;
                try
                {
                    var length = file.Length;
                    file.Delete();
                    count--;
                    bytes -= length;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return count < MaximumCacheFiles && bytes <= MaximumCacheBytes;
        }

        private static HashSet<string>? TryGetActiveVideos()
        {
            try
            {
                var manager = Plugin.ResolveService<ISessionManager>();
                if (manager == null)
                    return null; // Unknown: only expired files may go.
                var result = new HashSet<string>(StringComparer.Ordinal);
                foreach (var session in manager.Sessions)
                {
                    // Emby leaves this empty only for something outside the
                    // library, which is never one of these videos.
                    var item = session.FullNowPlayingItem;
                    if (item == null)
                        continue;
                    var id = YouTubeImageProvider.TryGetVideoId(item);
                    if (!string.IsNullOrEmpty(id))
                        result.Add(id);
                }
                return result;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        private static string CanonicalLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language) || language.Length > 100)
                return "und";
            // Named tracks can carry an id of their own: "en-nP7-2PuUl7o".
            var primary = language.Split('-', '_')[0];
            try
            {
                var localization = Plugin.ResolveService<ILocalizationManager>();
                var known = localization?.FindLanguageInfo(language) ?? localization?.FindLanguageInfo(primary);
                if (!string.IsNullOrEmpty(known?.ThreeLetterISOLanguageName))
                    return known.ThreeLetterISOLanguageName.ToLowerInvariant();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try
            {
                var culture = CultureInfo.GetCultureInfo(primary);
                var iso = culture.ThreeLetterISOLanguageName;
                return iso.Length == 3 && iso != "ivl" ? iso.ToLowerInvariant() : "und";
            }
            catch (CultureNotFoundException) { return "und"; }
        }

        private static Dictionary<string, string> ReadQuery(Uri uri)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in uri.Query.TrimStart('?').Split('&').Take(128))
            {
                var separator = part.IndexOf('=');
                if (separator <= 0) continue;
                result[Uri.UnescapeDataString(part[..separator])] = Uri.UnescapeDataString(part[(separator + 1)..]);
            }
            return result;
        }

        private static JsonElement Property(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
        private static string? Text(JsonElement value, string name) =>
            Property(value, name) is var property && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        private static string CleanTitle(string value) =>
            new(value.Where(character => !char.IsControl(character)).Take(120).ToArray());
        private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
        private static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0;
        private static bool IsVideoId(string value) => value.Length == 11
            && value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z'
                or >= '0' and <= '9' or '-' or '_');
        private static string? OwnedFileVideoId(string name)
        {
            const int expectedLength = 6 + 11 + 1 + 64 + 1 + 64 + 4;
            // Also the temporary file of a write that a crash interrupted.
            if (name.Length > expectedLength && name.EndsWith(".part", StringComparison.Ordinal))
                name = name[..expectedLength];
            if (name.Length != expectedLength || !name.StartsWith("ytcap-", StringComparison.Ordinal)
                || !name.EndsWith(".vtt", StringComparison.Ordinal) || name[17] != '-' || name[82] != '-')
                return null;
            var videoId = name.Substring(6, 11);
            return IsVideoId(videoId) && name.Substring(18, 64).All(IsHex) && name.Substring(83, 64).All(IsHex)
                ? videoId : null;
        }
        private static bool IsHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';
    }
}
