using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // Sets on a stored video what Emby leaves out: a sort name with the newest
    // first, a lost thumbnail, and the studio when the video's channel has
    // changed. Emby takes the new channel name over, but it reads the stored
    // links while saving and so keeps the old studio, an entry every user finds
    // in the search.
    internal sealed class YouTubeSortNameRepairer : IDisposable
    {
        private static readonly TimeSpan UpdateSpacing = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan LockedDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan RefreshPollDelay = TimeSpan.FromMilliseconds(500);
        private const long SortDescendingFrom = 9_999_999_999L;
        private const int DayPrefixLength = 10;
        private const int TimePrefixLength = 12;

        // Emby reports a save here as an update of the item, on the same thread.
        // A repair that queued itself again could go on forever.
        [ThreadStatic] private static bool _saving;

        private readonly ConcurrentDictionary<long, byte> _pending = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private Task? _worker;

        public void Start(ILibraryManager library)
        {
            _worker ??= Task.Run(() => ProcessLoop(library));
        }

        public bool Enqueue(BaseItem? item)
        {
            if (item == null || _saving)
                return false;

            if (string.IsNullOrEmpty(YouTubeImageProvider.TryGetVideoId(item)))
                return false;

            _pending[item.InternalId] = 0;
            try { _signal.Release(); } catch { }
            return true;
        }

        public int Enqueue(IEnumerable<BaseItem> items)
        {
            var count = 0;
            foreach (var item in items)
            {
                if (Enqueue(item))
                    count++;
            }

            return count;
        }

        private async Task ProcessLoop(ILibraryManager library)
        {
            var ct = _cts.Token;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    int updated = 0, failed = 0;
                    string? failure = null;
                    var studios = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                    while (TryTakeNext(out var id))
                    {
                        try
                        {
                            if (!await WriteAsync(() => Repair(library, id, studios), ct).ConfigureAwait(false))
                                continue;
                            updated++;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            failed++;
                            failure ??= $"item {id}: {Reason(ex)}";
                        }
                        await Task.Delay(UpdateSpacing, ct).ConfigureAwait(false);
                    }

                    // One line for the whole batch: a new channel brings hundreds of items.
                    if (updated > 0)
                        YouTubeChannel.LogPublic($"[YT] SortName repair updated {updated} item(s).");
                    if (failed > 0)
                        YouTubeChannel.LogPublic($"[YT] SortName repair failed for {failed} item(s), first {failure}.");
                    if (studios.Count > 0)
                    {
                        var removed = await WriteAsync(() => YouTubePersonalVisibility.RemoveUnusedStudios(library, studios.Keys, ct), ct).ConfigureAwait(false);
                        YouTubeChannel.LogPublic($"[YT] Channel changed on {studios.Values.Sum()} stored video(s); {removed} unused studio entries deleted.");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    YouTubeChannel.LogPublic($"[YT] SortName repair loop failed: {Reason(ex)}");
                }
            }
        }

        // Never writes to library.db while Emby is persisting a channel refresh:
        // two concurrent writers make SQLite fail with "Busy: database is locked"
        // on macOS Emby. When something else holds the database, the step runs
        // again until it goes through.
        private static async Task<T> WriteAsync<T>(Func<T> step, CancellationToken ct)
        {
            for (var waiting = false; ; waiting = true)
            {
                ct.ThrowIfCancellationRequested();
                while (ChannelRefreshInvoker.IsRefreshInProgress)
                    await Task.Delay(RefreshPollDelay, ct).ConfigureAwait(false);
                try
                {
                    return step();
                }
                catch (Exception ex) when (Reason(ex).Contains("is locked", StringComparison.OrdinalIgnoreCase))
                {
                    if (!waiting)
                        YouTubeChannel.LogPublic($"[YT] SortName repair waits: {Reason(ex)}.");
                }
                await Task.Delay(LockedDelay, ct).ConfigureAwait(false);
            }
        }

        // Emby's SQLite exception names its reason only in ToString ("Busy:
        // database is locked"). Its Message is always the same.
        private static string Reason(Exception ex) => ex.GetBaseException().ToString().Split('\r', '\n')[0];

        private bool TryTakeNext(out long id)
        {
            foreach (var key in _pending.Keys)
            {
                id = key;
                if (_pending.TryRemove(key, out _))
                    return true;
            }

            id = 0;
            return false;
        }

        private static bool Repair(ILibraryManager library, long id, Dictionary<string, int> studios)
        {
            // Saving writes the whole row, and the queue can wait for minutes.
            // Reading the item now keeps what a scan or an edit changed since
            // and leaves a deleted video alone.
            var item = library.GetItemById(id);
            if (item == null)
                return false;

            var sorted = TryApplySortName(item);
            var image = YouTubeImageProvider.EnsurePrimaryImage(item, "item updated");
            var studio = TryApplyStudio(item);
            if (!sorted && !image && studio == null)
                return false;

            _saving = true;
            try { item.UpdateToRepository(ItemUpdateType.MetadataEdit); }
            finally { _saving = false; }
            if (studio != null)
                studios[studio] = studios.GetValueOrDefault(studio) + 1;
            return true;
        }

        // Returns the replaced studio. A video without one belongs to a private
        // folder, and one with several was edited. Emby finds a studio by its
        // name without regard to case and accents, so a new spelling of that
        // kind leads to the stored one again.
        private static string? TryApplyStudio(BaseItem item)
        {
            if (item is not Episode { SeriesName: { Length: > 0 } channel } || item.IsLocked
                || item.LockedFields?.Contains(MetadataFields.Studios) == true
                || item.Studios is not { Length: 1 } studios
                || CultureInfo.InvariantCulture.CompareInfo.Compare(studios[0], channel,
                    CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0)
                return null;
            item.Studios = new[] { channel };
            return studios[0];
        }

        private static bool TryApplySortName(BaseItem item)
        {
            var date = item.PremiereDate ?? item.DateCreated;
            if (date <= DateTimeOffset.MinValue)
                return false;

            var currentSortName = item.SortName ?? string.Empty;
            var baseSortName = StripDatePrefix(currentSortName);
            if (string.IsNullOrWhiteSpace(baseSortName))
                baseSortName = item.Name ?? string.Empty;

            baseSortName = baseSortName.Trim();
            if (baseSortName.Length == 0)
                return false;

            var utc = date.UtcDateTime;
            var dayNumber = utc.Ticks / TimeSpan.TicksPerDay;
            var dayPrefix = Math.Max(0, SortDescendingFrom - dayNumber)
                .ToString("D10", CultureInfo.InvariantCulture);
            var timePrefix = Math.Max(0, TimeSpan.TicksPerDay - 1 - utc.TimeOfDay.Ticks)
                .ToString("D12", CultureInfo.InvariantCulture);
            var desiredSortName = dayPrefix + " " + timePrefix + " " + baseSortName;

            if (string.Equals(currentSortName, desiredSortName, StringComparison.Ordinal))
                return false;

            item.SetSortNameDirect(desiredSortName);
            return true;
        }

        private static string StripDatePrefix(string sortName)
        {
            if (!HasNumericPrefix(sortName, DayPrefixLength) || sortName.Length <= DayPrefixLength || sortName[DayPrefixLength] != ' ')
                return sortName;

            var remainder = sortName.Substring(DayPrefixLength + 1);
            if (HasNumericPrefix(remainder, TimePrefixLength)
                && remainder.Length > TimePrefixLength
                && remainder[TimePrefixLength] == ' ')
            {
                return remainder.Substring(TimePrefixLength + 1);
            }

            return remainder;
        }

        private static bool HasNumericPrefix(string value, int length)
        {
            if (value.Length < length)
                return false;

            for (var i = 0; i < length; i++)
            {
                if (!char.IsDigit(value[i]))
                    return false;
            }

            return true;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _signal.Release(); } catch { }
            try { _worker?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _signal.Dispose();
            _cts.Dispose();
        }
    }
}
