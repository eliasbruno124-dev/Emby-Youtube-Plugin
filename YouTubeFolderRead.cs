using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using System.Collections.Concurrent;

namespace Emby.YouTubePlugin;

// Ends a reading whose result Emby must not take for the complete list.
internal sealed class YouTubeUnavailableException : Exception
{
    internal YouTubeUnavailableException(string message) : base(message) { }
}

// One reading of a channel folder for Emby.
//
// Emby takes every list a channel returns as complete: a stored item that is
// missing in it is deleted with its watched state, and a video that comes back
// later is a new item. Only an exception makes Emby keep what it has. So every
// lookup that got no answer from YouTube reports that here (Fail), from
// whatever depth, and Complete turns the reading into an exception as soon as
// there is stored content to lose.
internal sealed class YouTubeFolderRead : IDisposable
{
    private static readonly AsyncLocal<YouTubeFolderRead?> Slot = new();
    private static readonly Dictionary<string, DateTime> Logged = new(StringComparer.Ordinal);
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, long> Doubts = new(StringComparer.Ordinal);
    private const long DoubtMs = 12 * 60 * 60 * 1000;

    private readonly YouTubeFolderRead? _previous;
    private readonly string? _folderId;
    private readonly Lazy<BaseItem[]?> _stored;
    private readonly Lazy<HashSet<string>> _storedIds;
    private readonly HashSet<ChannelItemInfo> _unnamed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _doubts = new(StringComparer.Ordinal);
    private string? _failure;

    internal YouTubeFolderRead(string? folderId) : this(folderId, false) { }

    private YouTubeFolderRead(string? folderId, bool optional)
    {
        _folderId = string.IsNullOrEmpty(folderId) ? null : folderId;
        _stored = new Lazy<BaseItem[]?>(optional ? Array.Empty<BaseItem>: ReadStored);
        // Emby compares external ids without case.
        _storedIds = new Lazy<HashSet<string>>(() => Require().Select(IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase));
        _previous = Slot.Value;
        Slot.Value = this;
    }

    // For lookups that only add detail, such as a picture: they report to a
    // reading of their own, which nobody asks.
    internal static YouTubeFolderRead Optional() => new(null, true);

    // Null outside of a reading (playback, the upload watcher's own checks).
    internal static YouTubeFolderRead? Current => Slot.Value;
    internal static bool Failed => Current is { } read && Volatile.Read(ref read._failure) != null;

    // A configured channel is missing in this root because YouTube did not
    // answer, so the root is no proof of a finished refresh.
    internal bool RootIncomplete { get; set; }

    // The reason is shown to users and logged: a readable sentence without
    // names or ids. The first one counts.
    internal static void Fail(string reason)
    {
        if (Current is { } read) Interlocked.CompareExchange(ref read._failure, reason, null);
    }

    // YouTube's answer contradicts what Emby shows, for instance an unknown
    // list that still has videos here. A folder without content believes it.
    internal static void FailIfStored(string reason)
    {
        if (Current is { Stored: not { Length: 0 } }) Fail(reason);
    }

    // An odd answer that nothing else can confirm or refute. A glitch passes,
    // so what every reading says for twelve hours is believed. Failing for good
    // would freeze the folder. A restart begins the wait again.
    internal static void Doubt(string reason)
    {
        if (Failed || Current is not { Stored: not { Length: 0 } } read) return;
        var key = read._folderId + "|" + reason;
        var now = Environment.TickCount64;
        lock (read._doubts) read._doubts.Add(key);
        if (now - Doubts.GetOrAdd(key, now) < DoubtMs) Fail(reason);
    }

    private void SettleDoubts()
    {
        foreach (var key in Doubts.Keys)
            if (key.StartsWith(_folderId + "|", StringComparison.Ordinal) && !_doubts.Contains(key)) Doubts.TryRemove(key, out _);
    }

    public void Dispose() => Slot.Value = _previous;

    // What Emby has in this folder, without its message entries. Null when the
    // library cannot tell.
    internal BaseItem[]? Stored => _stored.Value;
    internal BaseItem[] Require() => Stored ?? throw new YouTubeUnavailableException("Emby's library cannot be read right now.");

    // The id the folder builders use: below a shared or personal folder they
    // leave out the wrapper, which is added to the finished list.
    internal string IdOf(BaseItem item) => _folderId == null ? item.ExternalId : Plain(item.ExternalId);
    internal bool Holds(string id) => _storedIds.Value.Contains(id);

    // Whether a stored subfolder has more than a message in it.
    internal static bool HasContent(BaseItem folder) => Children(new[] { folder.InternalId }).Length > 0;

    // YouTube gave no name for this folder: a stored one is better than the
    // substitute in the item.
    internal static void Unnamed(ChannelItemInfo folder)
    {
        if (Current is { } read) lock (read._unnamed) read._unnamed.Add(folder);
    }

    private BaseItem[]? ReadStored()
    {
        try
        {
            var library = Plugin.ResolveService<ILibraryManager>();
            if (library == null) return null;
            long[] parents;
            if (_folderId == null)
            {
                if (EmbyChannelBinding.ProviderMethod(Plugin.ResolveService<IChannelManager>()) == null) return null;
                parents = YouTubeLazyImage.FindOwnChannels(library, CancellationToken.None)
                    .Select(channel => channel.InternalId).ToArray();
            }
            else
            {
                var folders = Query();
                folders.ExternalId = _folderId;
                folders.IncludeItemTypes = new[] { "Folder" };
                folders.Recursive = true;
                parents = library.GetItemList(folders).Select(folder => folder.InternalId).ToArray();
            }
            return parents.Length == 0 ? Array.Empty<BaseItem>() : Children(parents);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            YouTubeChannel.LogPublic("[YT] Stored folder content could not be read (" + error.GetType().Name + ").");
            return null;
        }
    }

    private static BaseItem[] Children(long[] parents)
    {
        var query = Query();
        query.ParentIds = parents;
        return Plugin.ResolveService<ILibraryManager>()!.GetItemList(query)
            .Where(item => !string.IsNullOrEmpty(item.ExternalId) && !IsMessage(item.ExternalId)).ToArray();
    }

    private static InternalItemsQuery Query() => new()
    {
        GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false, ForceOriginalFolders = true,
        // Everything read from a stored item has to be named here: a column that
        // was not loaded looks like an empty one.
        DtoOptions = new DtoOptions(new[]
        {
            ItemFields.Id, ItemFields.ExternalId, ItemFields.Name, ItemFields.SeriesName, ItemFields.RunTimeTicks,
            ItemFields.Settings, ItemFields.Tags, ItemFields.OfficialRating
        })
        { EnableImages = false, EnableUserData = false, AutoExcludeExternalId = false }
    };

    internal ChannelItemResult Complete(ChannelItemResult result)
    {
        var failure = Volatile.Read(ref _failure);
        if (failure == null)
        {
            SettleDoubts();
            return result;
        }
        var real = result.Items?.Where(item => !IsMessage(item.Id)).ToList() ?? new List<ChannelItemInfo>();
        // The root names stored folders again where a lookup failed, so what
        // it lists is complete.
        if (_folderId == null && real.Count > 0)
        {
            LogFailure(failure);
            return result;
        }
        if (Stored is not { Length: 0 })
        {
            LogFailure(failure);
            throw new YouTubeUnavailableException(failure + " The stored content stays.");
        }
        LogFailure(failure);
        // Nothing to lose: show what there is, the next scan adds the rest.
        return real.Count > 0 ? result : YouTubeChannel.Msg(failure);
    }

    private static void LogFailure(string failure)
    {
        var now = DateTime.UtcNow;
        lock (Logged)
        {
            if (Logged.TryGetValue(failure, out var last) && now - last < LogInterval) return;
            if (Logged.Count > 100) Logged.Clear();
            Logged[failure] = now;
        }
        YouTubeChannel.LogPublic("[YT] A channel folder could not be read: " + failure + " Stored content stays.");
    }

    // Emby updates a stored item only when the item in the list asks for it.
    // DateModified changes the runtime, a video's channel and a folder's name
    // and leaves the rest alone. A video's title needs ForceUpdate, which also
    // resets everything an administrator edited, so it is limited to items
    // without such a trace. Emby's editor locks each field that is edited there.
    internal void MarkChanged(ChannelItemResult result)
    {
        if (result.Items == null || Stored is not { Length: > 0 } stored) return;
        // A folder can be stored more than once (a music playlist in two
        // sections), and nothing says which copy Emby reads now.
        var known = stored.ToLookup(item => item.ExternalId, StringComparer.OrdinalIgnoreCase);
        foreach (var item in result.Items)
        {
            var copies = known[item.Id ?? string.Empty].ToArray();
            if (copies.Length == 0) continue;
            if (_unnamed.Contains(item))
            {
                // Without its details an item has no runtime either, and an
                // update would clear the stored one.
                item.Name = copies[0].Name;
                continue;
            }
            if (copies.Any(old => old.IsLocked)) continue;
            var renamed = !string.IsNullOrEmpty(item.Name)
                && copies.Any(old => item.Name != old.Name && old.LockedFields?.Contains(MetadataFields.Name) != true);
            if (item.Type == ChannelItemType.Folder)
            {
                if (renamed) item.DateModified = DateTimeOffset.UtcNow;
            }
            else if (renamed && !copies.Any(old => old.LockedFields?.Length > 0 || old.Tags?.Length > 0
                || !string.IsNullOrEmpty(old.OfficialRating)))
                item.ForceUpdate = true;
            else if (item.RunTimeTicks > 0 && copies.Any(old => !(old.RunTimeTicks > 0))
                || !string.IsNullOrEmpty(item.SeriesName) && copies.OfType<Episode>().Any(old => item.SeriesName != old.SeriesName))
                item.DateModified = DateTimeOffset.UtcNow;
        }
    }

    // The id inside the wrappers of shared and personal folders.
    internal static string Plain(string id)
    {
        if (YouTubeChannelProvenance.TryParse(id, out _, out var inner)) return inner;
        if (!YouTubePersonalCatalog.TryParse(id, out _, out inner)) return id;
        if (YouTubePersonalCatalog.TryParseOwn(inner, out _, out var own)) return own;
        return inner.StartsWith(YouTubeChannel.AccountMarker, StringComparison.Ordinal)
            ? inner.Substring(YouTubeChannel.AccountMarker.Length) : inner;
    }

    internal static bool IsMessage(string? id) => id != null && Plain(id) == YouTubeChannel.MessageId;
}
