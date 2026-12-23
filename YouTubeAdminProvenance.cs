using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Emby.YouTubePlugin;

// Which channel each @handle of the administrator's list belongs to, as
// YouTube answered. An answer counts as long as its handle is in the list,
// whatever else changes there. Public admin-channel identities only: never
// serialize configuration, keys, personal profiles or a union of unproven
// historical library rows.
internal static class YouTubeAdminProvenance
{
    internal const string FileName = "youtube-admin-channel-provenance-v1.json";
    private const int MaxMappings = 1024;
    private const int MaxBytes = 128 * 1024;
    private static readonly object Sync = new();
    // Never changed in place, so a reader needs no lock.
    private static Dictionary<string, string> _known = new(StringComparer.Ordinal);
    // What the answers mean for one saved list. The library guard asks for it
    // once per public channel and query.
    private sealed record View(Dictionary<string, string> Known, string Items, string Revision,
        Dictionary<string, string> Listed, HashSet<string> Channels);
    private static View? _view;
    private sealed class Entry
    {
        public string Handle { get; set; } = "";
        public string ChannelId { get; set; } = "";
    }
    private sealed class Document
    {
        public int Schema { get; set; }
        // The saved list the file was written for. Versions before 2.1.1.8
        // read the file only when it matches.
        public string Revision { get; set; } = "";
        public Entry[] Mappings { get; set; } = Array.Empty<Entry>();
    }
    internal static void Reset() => Volatile.Write(ref _known, new Dictionary<string, string>(StringComparer.Ordinal));
    private static string Normalize(string term) => term.StartsWith("@", StringComparison.Ordinal) ? term.ToLowerInvariant() : term;
    private static string? StoragePath => string.IsNullOrWhiteSpace(Plugin.DataPath) ? null : Path.Combine(Plugin.DataPath, FileName);

    private static View Of(PluginConfiguration config)
    {
        var items = config.SavedItems ?? "";
        var known = Volatile.Read(ref _known);
        if (Volatile.Read(ref _view) is { } view && ReferenceEquals(view.Known, known) && view.Items == items) return view;
        var terms = YouTubeChannel.ConfiguredTerms(items)
            .Where(term => YouTubeChannel.IsCanonicalHandle(term) || YouTubeChannel.IsCanonicalChannelId(term))
            .Select(Normalize).Distinct(StringComparer.Ordinal).OrderBy(term => term, StringComparer.Ordinal).ToArray();
        var listed = terms.Where(known.ContainsKey).ToDictionary(term => term, term => known[term], StringComparer.Ordinal);
        view = new View(known, items, Hash(Encoding.UTF8.GetBytes("admin-channel-identities-v1\n" + string.Join("\n", terms))),
            listed, listed.Values.ToHashSet(StringComparer.Ordinal));
        Volatile.Write(ref _view, view);
        return view;
    }

    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    internal static bool Allows(string legacyId, PluginConfiguration config) =>
        legacyId.StartsWith("channel_x_", StringComparison.Ordinal)
        && Of(config).Channels.Contains(legacyId.Substring("channel_x_".Length));

    internal static string? KnownChannel(PluginConfiguration config, string handle) =>
        Of(config).Listed.TryGetValue(Normalize(handle), out var id) ? id : null;

    internal static string IdentityRevision(PluginConfiguration config)
    {
        var view = Of(config);
        return view.Listed.Count == 0 ? view.Revision : Hash(JsonSerializer.SerializeToUtf8Bytes(
            view.Listed.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()));
    }

    internal static void Load()
    {
        lock (Sync)
        {
            try
            {
                var path = StoragePath;
                if (path == null || !File.Exists(path)) return;
                var info = new FileInfo(path);
                if (info.Length > MaxBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllBytes(path), new JsonSerializerOptions { MaxDepth = 8 });
                if (document?.Schema != 1 || document.Mappings == null || document.Mappings.Length > MaxMappings) return;
                var known = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in document.Mappings)
                    if (!IsMapping(entry?.Handle, entry?.ChannelId) || Normalize(entry!.Handle) != entry.Handle
                        || !known.TryAdd(entry.Handle, entry.ChannelId)) return;
                Volatile.Write(ref _known, known);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { YouTubeChannel.LogPublic("[YT] Admin channel identity load unavailable (" + error.GetType().Name + ")."); }
        }
    }

    private static bool IsMapping(string? handle, string? channelId) => handle is { Length: <= 512 }
        && YouTubeChannel.IsCanonicalHandle(handle) && channelId != null && YouTubeChannel.IsCanonicalChannelId(channelId);

    internal static void Record(PluginConfiguration config, string handle, string channelId)
    {
        if (YouTubePersonalRequestContext.Current != null || !IsMapping(handle, channelId)) return;
        var key = Normalize(handle);
        lock (Sync)
        {
            var view = Of(config);
            if (view.Listed.TryGetValue(key, out var known) && known == channelId) return;
            if (!YouTubeChannel.ConfiguredTerms(view.Items).Any(term => Normalize(term) == key)) return;
            // Handles that left the list are dropped here.
            var next = new Dictionary<string, string>(view.Listed, StringComparer.Ordinal) { [key] = channelId };
            if (next.Count > MaxMappings) return;
            Volatile.Write(ref _known, next);
            Persist(next, view.Revision);
        }
    }

    private static void Persist(Dictionary<string, string> known, string revision)
    {
        string? temporary = null;
        try
        {
            var path = StoragePath;
            if (path == null) return;
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document
            {
                Schema = 1,
                Revision = revision,
                Mappings = known.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new Entry { Handle = pair.Key, ChannelId = pair.Value }).ToArray()
            });
            if (bytes.Length > MaxBytes) return;
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { YouTubeChannel.LogPublic("[YT] Admin channel identities not persisted (" + error.GetType().Name + ")."); }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
        }
    }

    // Reads the recorded answers and asks YouTube for the handles without one.
    internal static async Task BootstrapAsync(CancellationToken cancellation = default)
    {
        if (Plugin.Instance?.Options is not { } config) return;
        Load();
        var snapshot = YouTubeChannelProvenance.Copy(config);
        var missing = string.IsNullOrWhiteSpace(snapshot.ApiKey) ? Array.Empty<string>()
            : YouTubeChannel.ConfiguredTerms(snapshot.SavedItems).Where(YouTubeChannel.IsCanonicalHandle)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(handle => KnownChannel(snapshot, handle) == null)
                .Take(128).ToArray();
        if (missing.Length > 0)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            async Task Resolve(string handle)
            {
                try
                {
                    var (id, _, _, _) = await YouTubeApi.GetChannelDetailsAsync(snapshot.ApiKey, handle, true, token).ConfigureAwait(false);
                    if (id != null) Record(snapshot, handle, id);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                { YouTubeChannel.LogPublic("[YT] Admin channel identity resolution unavailable (" + error.GetType().Name + ")."); }
            }
            try { await Task.WhenAll(missing.Select(Resolve)).WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        YouTubeChannel.LogPublic("[YT] Verified admin handle identities available: " + Of(snapshot).Listed.Count + "; unresolved configured handles stay hidden.");
    }
}
