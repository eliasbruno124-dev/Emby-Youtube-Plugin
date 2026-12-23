using System.Text;

namespace Emby.YouTubePlugin
{
    // YouTube lists a video's chapters only on its watch page. The page loads
    // beside the player request and is optional: without it the video plays
    // without chapters, and a denial pauses nothing but further watch pages.
    internal static class YouTubeWatchChapters
    {
        private const int MaximumVideos = 256;
        private const long ReuseMilliseconds = 60 * 60 * 1000;
        // On 23.12. a video with chapters got none from its first page, for a
        // reason not found. A page that has none, or failed, is therefore asked
        // for again soon.
        private const long EmptyReuseMilliseconds = 60 * 1000;
        private const long FirstPauseMilliseconds = 5 * 60 * 1000;
        private const long LongestPauseMilliseconds = 60 * 60 * 1000;
        private const int StartBudgetMilliseconds = 500;
        private static readonly object Gate = new();
        private static readonly Dictionary<string, (long Started, Task<YouTubeDirectMetadata.Chapter[]> Chapters)> Pages = new(StringComparer.Ordinal);
        private static long _pausedUntil;
        private static long _pause;

        internal static void Load(string videoId)
        {
            lock (Gate)
            {
                var now = Environment.TickCount64;
                foreach (var old in Pages.Where(pair => now - pair.Value.Started >= (IsEmpty(pair.Value.Chapters) ? EmptyReuseMilliseconds : ReuseMilliseconds))
                    .Select(pair => pair.Key).ToArray())
                    Pages.Remove(old);
                if (now < _pausedUntil || Pages.ContainsKey(videoId)) return;
                if (Pages.Count >= MaximumVideos) Pages.Remove(Pages.MinBy(pair => pair.Value.Started).Key);
                Pages[videoId] = (now, Task.Run(() => LoadAsync(videoId)));
            }
        }

        private static bool IsEmpty(Task<YouTubeDirectMetadata.Chapter[]> page) =>
            page.IsCompleted && !(page.IsCompletedSuccessfully && page.Result.Length > 0);

        internal static YouTubeDirectMetadata.Chapter[] Get(string videoId)
        {
            lock (Gate)
                return Pages.TryGetValue(videoId, out var page) && page.Chapters.IsCompletedSuccessfully
                    ? page.Chapters.Result : Array.Empty<YouTubeDirectMetadata.Chapter>();
        }

        // The page while it is still loading, otherwise null.
        internal static Task? Pending(string videoId)
        {
            lock (Gate)
                return Pages.TryGetValue(videoId, out var page) && !page.Chapters.IsCompleted ? page.Chapters : null;
        }

        // A start waits only this long. Later chapters are saved for the next
        // opening (YouTubeChapterSync).
        internal static Task WaitAsync(string videoId) =>
            Pending(videoId) is { } page ? Task.WhenAny(page, Task.Delay(StartBudgetMilliseconds)) : Task.CompletedTask;

        private static async Task<YouTubeDirectMetadata.Chapter[]> LoadAsync(string videoId)
        {
            try
            {
                using var http = new HttpClient(new YouTubeManagedHttp(videoId, YouTubeDirectHttp.CreatePageClient()))
                { Timeout = Timeout.InfiniteTimeSpan };
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/watch?v=" + videoId);
                request.Headers.TryAddWithoutValidation("Accept", "text/html");
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                using var response = await http.SendAsync(request).ConfigureAwait(false);
                var html = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                var chapters = YouTubeManagedResolver.ReadWatchChapters(html);
                lock (Gate) _pause = 0;
                return chapters;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var failure = error as YouTubeManagedResolutionException;
                // An active server-wide pause refuses this page as well.
                bool denied = failure?.Kind == YouTubeManagedFailureKind.HTTP_DENIED && !YouTubeRequestBackoff.IsBlocked();
                long pause;
                lock (Gate)
                {
                    if (denied)
                    {
                        _pause = Math.Clamp(_pause * 2, FirstPauseMilliseconds, LongestPauseMilliseconds);
                        _pausedUntil = Environment.TickCount64 + _pause;
                    }
                    pause = _pause;
                }
                YouTubeChannel.LogPublic(denied
                    ? "[YT] YouTube denied the watch page. Playback continues; chapters from it pause for " + pause / 60000 + " minutes."
                    : "[YT] Watch page for chapters not loaded (" + (failure != null ? failure.Kind + "/" + failure.Stage : error.GetType().Name)
                        + "). Playback continues.");
                return Array.Empty<YouTubeDirectMetadata.Chapter>();
            }
        }
    }
}
