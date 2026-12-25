using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Emby.YouTubePlugin
{
    // Only the exact validated channel item is touched. Native intro/credit
    // markers and chapters edited outside this plugin are never replaced.
    internal static class YouTubeChapterSync
    {
        private static readonly SemaphoreSlim Writer = new(1, 1);
        private static readonly ConcurrentDictionary<(long Id, bool AfterPage), byte> Queued = new();
        private static readonly object StateGate = new();
        private const int MaximumQueued = 512;
        private const int MaximumItems = 4096;
        private const int MaximumStateBytes = 256 * 1024;

        // Item detail and NowPlaying responses. Everything here is local: no
        // resolver request while Emby's synchronous DTO service is executing.
        internal static void ApplyItemDto(BaseItem originalItem, BaseItemDto dto, bool withChapters)
        {
            if (!YouTubeDirectPlayback.Enabled || originalItem.InternalId <= 0
                || !TryReadId(dto.Id, out long id) || id != originalItem.InternalId) return;
            string? videoId = YouTubeImageProvider.TryGetVideoId(originalItem);
            if (string.IsNullOrEmpty(videoId) || !IsOwnedItem(originalItem, videoId)) return;
            Apply(dto, withChapters ? dto : null, id, videoId);
        }

        internal static async Task ApplyPlaybackInfoAsync(object response, string? itemId, string videoId)
        {
            if (!YouTubeDirectPlayback.Enabled || !TryReadId(itemId, out long id)) return;
            // Only a video without stored chapters needs its watch page and waits
            // a moment for one that is loading. A page that had none is loaded
            // again in the background: its chapters show at the next opening.
            if (!HasStoredChapters(id))
            {
                if (YouTubeWatchChapters.Pending(videoId) != null) await YouTubeWatchChapters.WaitAsync(videoId).ConfigureAwait(false);
                else if (YouTubeDirectMetadata.TryGet(videoId, out _)) YouTubeWatchChapters.Load(videoId);
            }
            Apply(response, null, id, videoId);
        }

        private static bool HasStoredChapters(long id)
        {
            try
            {
                return Plugin.ResolveService<ILibraryManager>()?.GetItemById(id) is { } item
                    && Plugin.ResolveService<IItemRepository>()?.GetChapters(item).Any(chapter => chapter.MarkerType == MarkerType.Chapter) == true;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return true; }
        }

        private static void Apply(object response, BaseItemDto? dto, long id, string videoId)
        {
            try
            {
                var item = Plugin.ResolveService<ILibraryManager>()?.GetItemById(id);
                var repository = Plugin.ResolveService<IItemRepository>();
                if (item == null || repository == null || !IsOwnedItem(item, videoId)) return;
                var existing = repository.GetChapters(item);
                if (existing.Count > 4096) return;
                var incoming = GetIncoming(item, videoId, out bool descriptionDerived);
                var merged = Merge(id, videoId, existing, incoming, descriptionDerived, out var state);
                if (merged != null || YouTubeWatchChapters.Pending(videoId) != null
                    || !descriptionDerived && state?.SourceKind == "description") SynchronizeSoon(id, videoId);
                if (incoming.Length == 0 && existing.Count == 0) return;
                // Emby copies an item's chapters from its media source, which
                // has none here, instead of reading the stored ones.
                if (dto != null) dto.Chapters = (merged ?? existing).Select(CloneChapter).ToList();
                if (response.GetType().GetProperty("MediaSources", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(response) is not IEnumerable sources) return;
                foreach (var source in sources.Cast<object>().OfType<MediaSourceInfo>()
                    .Where(source => string.Equals(source.Id, YouTubeDirectPlayback.SourceId(videoId), StringComparison.Ordinal)))
                    source.Chapters = (merged ?? existing).Select(CloneChapter).ToArray();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                YouTubeChannel.LogPublic("[YT] Native chapter selection unavailable (" + error.GetType().Name + ").");
            }
        }

        // Emby lets a writer in only after every running read has ended, so no
        // request writes itself. Chapters of a watch page that is still loading
        // are saved once it is there.
        private static void SynchronizeSoon(long id, string videoId)
        {
            var page = YouTubeWatchChapters.Pending(videoId);
            var key = (id, page != null);
            if (Queued.Count >= MaximumQueued || !Queued.TryAdd(key, 0)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (page != null) await page.ConfigureAwait(false);
                    await Writer.WaitAsync().ConfigureAwait(false);
                }
                finally { Queued.TryRemove(key, out _); } // Before reading, so that newer data queues again.
                try { Synchronize(id, videoId); }
                finally { Writer.Release(); }
            });
        }

        private static void Synchronize(long id, string videoId)
        {
            try
            {
                var repository = Plugin.ResolveService<IItemRepository>();
                var item = Plugin.ResolveService<ILibraryManager>()?.GetItemById(id);
                var directory = StateDirectory();
                if (item == null || repository == null || directory == null || !IsOwnedItem(item, videoId)) return;
                var existing = repository.GetChapters(item);
                if (existing.Count > 4096) return;
                var incoming = GetIncoming(item, videoId, out bool descriptionDerived);
                var merged = Merge(id, videoId, existing, incoming, descriptionDerived, out var state);
                if (merged == null)
                {
                    // Equivalent validated resolver data still upgrades the
                    // origin of our own description-derived chapter set.
                    // Never claim matching but externally owned chapters.
                    if (!descriptionDerived && state?.SourceKind == "description" && state.OwnedFingerprint == Fingerprint(incoming))
                    {
                        state.SourceKind = "resolver";
                        Store(id, state);
                    }
                    return;
                }
                Directory.CreateDirectory(directory);
                // Persist the initial per-item rollback before the first DB
                // write. No whole-library rewrite or metadata scan is used.
                if (state == null)
                {
                    state = new State { ItemId = id, VideoId = videoId, OriginalChapters = existing.ToArray() };
                    MakeRoom(directory);
                    Store(id, state);
                }
                // Local locks cannot serialize an external metadata editor.
                // Recheck after the rollback flush rather than knowingly
                // replacing chapters changed while the backup was written.
                if (Fingerprint(repository.GetChapters(item)) != Fingerprint(existing)) return;
                repository.SaveChapters(id, merged);
                state.OwnedFingerprint = Fingerprint(incoming);
                state.SourceKind = descriptionDerived ? "description" : "resolver";
                Store(id, state);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // SaveChapters can succeed before the ownership-state flush
                // fails, so do not claim the repository was left unchanged.
                YouTubeChannel.LogPublic("[YT] Native chapter synchronization incomplete ("
                    + error.GetType().Name + ").");
            }
        }

        // What the item gets, or null when the stored chapters stay: nothing
        // new, or a set that is not ours.
        private static List<ChapterInfo>? Merge(long id, string videoId, List<ChapterInfo> existing, ChapterInfo[] incoming,
            bool descriptionDerived, out State? state)
        {
            state = null;
            if (incoming.Length == 0) return null; // Absence is never a deletion request.
            var ordinary = existing.Where(c => c.MarkerType == MarkerType.Chapter).ToArray();
            var stored = Fingerprint(ordinary);
            state = ReadState(id, videoId);
            if (stored == Fingerprint(incoming)) return null;
            // A short-lived resolver cache expiring must not downgrade
            // previously persisted resolver chapters to a description.
            // Old ownership files have unknown origin, so preserve them.
            if (descriptionDerived && ordinary.Length > 0 && state?.SourceKind != "description") return null;
            // Without an ownership record, existing ordinary chapters
            // are user/provider data. A later edit, including deleting
            // every ordinary chapter, also wins. A rollback-only record
            // with no owned fingerprint has not yet claimed any chapters.
            if (state?.OwnedFingerprint is string owned ? owned != stored : ordinary.Length != 0) return null;
            return existing.Where(c => c.MarkerType != MarkerType.Chapter)
                .Concat(incoming).OrderBy(c => c.StartPositionTicks).ToList();
        }

        private static bool TryReadId(string? value, out long id) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

        private static ChapterInfo[] GetIncoming(BaseItem item, string videoId, out bool descriptionDerived)
        {
            var resolved = YouTubeDirectMetadata.GetChapters(videoId);
            descriptionDerived = resolved.Length == 0;
            if (resolved.Length > 0) return resolved;
            // A currently live item has no stable end boundary for a chapter
            // block; persisted plain descriptions otherwise need no new request.
            if (item.ExternalId?.StartsWith("LIVE_", StringComparison.Ordinal) == true) return Array.Empty<ChapterInfo>();
            return YouTubeDescriptionChapters.Read(item.Overview, item.RunTimeTicks);
        }

        private static bool IsOwnedItem(BaseItem item, string videoId)
        {
            if (videoId.Length != 11 || videoId.Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))
                || !string.Equals(YouTubeImageProvider.TryGetVideoId(item), videoId, StringComparison.Ordinal)
                || !Uri.TryCreate(item.Path, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port != 443
                || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || item.Path.Any(char.IsWhiteSpace) || item.Path.Contains('\\')) return false;
            // Mapping.GetYouTubeWatchUrl persists the two player flags even in
            // native mode. They are part of our own stable item identity.
            bool watchQuery = uri.Query == "?v=" + videoId
                || uri.Query == "?v=" + videoId + "&playsinline=1&enablejsapi=1";
            return (uri.Host is "www.youtube.com" or "youtube.com") && uri.AbsolutePath == "/watch" && watchQuery
                || (uri.Host == "youtu.be" && uri.AbsolutePath == "/" + videoId && uri.Query.Length == 0);
        }

        private static string? StateDirectory()
        {
            var root = Plugin.DataPath;
            if (string.IsNullOrWhiteSpace(root)) return null;
            var directory = Path.Combine(root, "youtube-chapter-state");
            if (Directory.Exists(directory) && new DirectoryInfo(directory).LinkTarget != null)
                throw new InvalidDataException("Unsafe chapter state directory.");
            return directory;
        }

        private static string StatePath(string directory, long id) =>
            Path.Combine(directory, id.ToString(CultureInfo.InvariantCulture) + ".json");

        private static State? ReadState(long id, string videoId)
        {
            if (StateDirectory() is not { } directory) return null;
            var path = StatePath(directory, id);
            byte[] bytes;
            lock (StateGate)
            {
                if (!File.Exists(path)) return null;
                var info = new FileInfo(path);
                if (info.LinkTarget != null || info.Length > MaximumStateBytes)
                    throw new InvalidDataException("Unsafe chapter state.");
                bytes = File.ReadAllBytes(path);
            }
            var state = JsonSerializer.Deserialize<State>(bytes);
            if (state?.ItemId != id || state.VideoId != videoId || state.OwnedFingerprint is string fingerprint
                && (fingerprint.Length != 64 || fingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))))
                throw new InvalidDataException("Invalid chapter ownership state.");
            return state;
        }

        // Records only grow, one per video that was opened. The oldest leave;
        // their chapters stay in the library and are no longer updated.
        private static void MakeRoom(string directory)
        {
            var records = new DirectoryInfo(directory).GetFiles("*.json");
            if (records.Length < MaximumItems) return;
            var old = records.OrderBy(file => file.LastWriteTimeUtc).Take(records.Length - MaximumItems + MaximumItems / 10).ToArray();
            lock (StateGate)
                foreach (var file in old) file.Delete();
            YouTubeChannel.LogPublic("[YT] Chapter store full: released the " + old.Length + " oldest records.");
        }

        private static ChapterInfo CloneChapter(ChapterInfo chapter) => new()
        {
            StartPositionTicks = chapter.StartPositionTicks,
            Name = chapter.Name,
            MarkerType = chapter.MarkerType,
            ChapterIndex = chapter.ChapterIndex,
            ImagePath = chapter.ImagePath,
            ImageTag = chapter.ImageTag,
            ImageDateModified = chapter.ImageDateModified
        };

        internal static string Fingerprint(IEnumerable<ChapterInfo> chapters)
        {
            // Include image/marker identity so an external edit cannot silently
            // become plugin-owned just because its title and position match.
            var value = chapters.Select(c => new
            {
                c.StartPositionTicks, c.Name, c.MarkerType, c.ChapterIndex,
                c.ImagePath, c.ImageTag, c.ImageDateModified
            }).ToArray();
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
        }

        private static void Store(long id, State state)
        {
            var path = StatePath(StateDirectory()!, id);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
            if (bytes.Length > MaximumStateBytes) throw new InvalidDataException("Chapter state exceeds limit.");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes);
                    file.Flush(true);
                }
                lock (StateGate)
                {
                    if (File.Exists(path) && new FileInfo(path).LinkTarget != null)
                        throw new InvalidDataException("Unsafe chapter state.");
                    File.Move(temporary, path, true);
                }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private sealed class State
        {
            public long ItemId { get; set; }
            public string VideoId { get; set; } = "";
            public string? OwnedFingerprint { get; set; }
            public string? SourceKind { get; set; }
            public ChapterInfo[] OriginalChapters { get; set; } = Array.Empty<ChapterInfo>();
        }
    }
}
