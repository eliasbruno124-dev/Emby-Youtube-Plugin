using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    internal sealed record YouTubeHlsMaster(string Text, Uri Uri, IReadOnlyDictionary<string, string> Headers);

    // YouTube's media addresses end about six hours after the start and are
    // bound to the server's public address. A playback that outlives them (a
    // ten-hour video, a pause overnight, a router with a new address) asks for
    // the video's master again and goes on with the same renditions. One object
    // per start, shared by its video and audio lists.
    internal sealed class YouTubeHlsRenewal
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);
        private readonly Func<CancellationToken, Task<YouTubeHlsMaster?>> _load;
        private DateTime _nextUtc;
        private YouTubeHlsMaster? _master;
        private bool _failed;

        internal YouTubeHlsRenewal(Func<CancellationToken, Task<YouTubeHlsMaster?>> load) => _load = load;

        internal SemaphoreSlim Gate { get; } = new(1, 1);

        // The caller holds Gate. Null: YouTube has no usable master any more.
        // Throws while YouTube cannot be asked. A refusal that has nothing to
        // do with old addresses must not cause a request per segment.
        internal async Task<YouTubeHlsMaster?> GetAsync(CancellationToken cancellationToken)
        {
            if (DateTime.UtcNow >= _nextUtc)
            {
                _failed = true;
                _nextUtc = DateTime.UtcNow + RetryInterval;
                _master = await _load(cancellationToken).ConfigureAwait(false);
                _failed = false;
                _nextUtc = DateTime.UtcNow + Interval;
            }
            return _failed ? throw new InvalidOperationException("YouTube could not be asked for new media addresses.") : _master;
        }
    }
}
