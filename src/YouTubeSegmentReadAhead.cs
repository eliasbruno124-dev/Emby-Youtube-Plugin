using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // Lets YouTube's transfer run at full speed while ffmpeg takes its time.
    // Emby pauses the encoder when it is far enough ahead, and ffmpeg opens the
    // next segment before it needs it. Transfers that waited with it were cut
    // off after ten seconds or closed by YouTube (live 08.-22.12.: 73 of 166
    // failed segments), held their slot, and made the measured rate useless.
    // Bytes written here wait in memory until ffmpeg reads them.
    internal sealed class YouTubeSegmentReadAhead : Stream
    {
        private const long MaximumBytes = 32 * 1024 * 1024;
        private const long MaximumTotalBytes = 256 * 1024 * 1024;
        // A segment always gets this much, also when the others use it all up.
        private const long GuaranteedBytes = 1024 * 1024;
        private static long _total;
        private readonly Channel<(byte[] Buffer, int Count)> _blocks = Channel.CreateUnbounded<(byte[], int)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly Stream _target;
        private readonly CancellationToken _cancellation;
        private readonly Task _pump;
        private long _queued;

        internal YouTubeSegmentReadAhead(Stream target, CancellationToken cancellation)
        {
            _target = target;
            _cancellation = cancellation;
            _pump = Task.Run(PumpAsync, CancellationToken.None);
            // ffmpeg may be gone before anyone waits for the pump again.
            _ = _pump.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            while (!_pump.IsCompleted)
            {
                long queued = Interlocked.Read(ref _queued);
                if (queued < GuaranteedBytes || queued < MaximumBytes && Interlocked.Read(ref _total) < MaximumTotalBytes) break;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            var buffer = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(buffer);
            Count(data.Length);
            if (_blocks.Writer.TryWrite((buffer, data.Length))) return;
            Release((buffer, data.Length));
            await _pump.ConfigureAwait(false);
            throw new IOException("The segment reader is closed.");
        }

        // Returns once ffmpeg has taken everything.
        internal async Task FinishAsync()
        {
            _blocks.Writer.TryComplete();
            await _pump.ConfigureAwait(false);
        }

        private async Task PumpAsync()
        {
            try
            {
                while (await _blocks.Reader.WaitToReadAsync(_cancellation).ConfigureAwait(false))
                    while (_blocks.Reader.TryRead(out var block))
                        try { await _target.WriteAsync(block.Buffer.AsMemory(0, block.Count), _cancellation).ConfigureAwait(false); }
                        finally { Release(block); }
            }
            finally
            {
                _blocks.Writer.TryComplete();
                while (_blocks.Reader.TryRead(out var block)) Release(block);
            }
        }

        private void Release((byte[] Buffer, int Count) block)
        {
            ArrayPool<byte>.Shared.Return(block.Buffer);
            Count(-block.Count);
        }

        private void Count(long bytes)
        {
            Interlocked.Add(ref _queued, bytes);
            Interlocked.Add(ref _total, bytes);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
