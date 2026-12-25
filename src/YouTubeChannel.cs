using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    public partial class YouTubeChannel : IChannel, IHasChannelFeatures, IRequiresMediaInfoCallback
    {
        private static void Log(string msg)
        {
            // Shared catalog diagnostics may include channel names. A personal
            // refresh must not put its owner's subscriptions into shared logs.
            if (YouTubePersonalRequestContext.Current == null) LogPublic(msg);
        }
        public static void LogPublic(string msg)
        {
            // Emby's server log first, so one log file is enough for support.
            var server = Plugin.ServerLogger;
            var logger = Plugin.PluginLogger;
            if (server != null)
            {
                try { server.Info(msg); }
                catch (Exception) { /* logging must never break playback */ }
            }
            else if (logger != null)
                logger.Log(LogLevel.Information, 0, msg, null, (s, _) => s);
            else
                System.Diagnostics.Debug.WriteLine(msg);

            // Always tee to a plugin-owned file. Emby's ILoggerFactory does
            // not always surface plugin categories in embyserver.txt, and
            // without local logs we cannot diagnose client-specific issues
            // such as resume seeks misbehaving on the LG TV app.
            PluginFileLog.Write(msg);
        }

        public string Name => "YouTube";
        public string Description => "YouTube integration via official YouTube Data API v3.";
        public string Id => "youtube_channel_10";
        internal const string ChannelDataRevision = "20261104-private-flat-roots-v1";

        // Emby caches the channel's folders/items keyed by DataVersion and only
        // re-queries GetChannelItems when it changes. A constant version means a
        // saved setting (shorts/trending/categories/sort/saved-channels/API key…)
        // is not applied until the cache otherwise expires. Deriving the version
        // from the same content hash that gates the save-refresh makes any real
        // settings change invalidate the cache so it takes effect on next browse.
        public string DataVersion
        {
            get
            {
                try
                {
                    var config = Plugin.Instance?.Options;
                    return config == null
                        ? "1.0.0." + ChannelDataRevision
                        : "1.0.0." + ChannelDataRevision + "." + PluginEntryPoint.ComputeConfigHash(config)
                            + "." + Interlocked.Read(ref YouTubePersonalCatalog.Revision);
                }
                catch
                {
                    return "1.0.0";
                }
            }
        }
        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
        public bool IsEnabledByDefault => true;

        public ChannelFeatures Features => new ChannelFeatures
        {
            ShowRootFoldersAtTopLevel = Plugin.Instance?.Options.ShowRootFoldersAtTopLevel == true
        };

        public ChannelFeatures GetChannelFeatures() => Features;

        public async Task<ChannelItemResult> GetChannelItems(
            InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            ChannelRefreshInvoker.NoteChannelScanActivity();
            // An entry that only shows a message has nothing in it.
            if (YouTubeFolderRead.IsMessage(query.FolderId)) return ToResult(new List<ChannelItemInfo>());

            using var read = new YouTubeFolderRead(query.FolderId);
            var root = string.IsNullOrEmpty(query.FolderId);
            var rootAttempt = root ? YouTubeRootMigration.BeginRoot() : null;
            var result = read.Complete(await GetChannelItemsCore(query, cancellationToken).ConfigureAwait(false));
            // While the server stops, the guards of the personal folders are
            // already gone, and a list built without them misses these folders.
            if (YouTubePersonalCatalog.Stopped) throw new OperationCanceledException("The YouTube plugin is stopping.");
            if (root && !read.RootIncomplete) YouTubeRootMigration.ObserveRoot(rootAttempt, result);
            // Not for the about 6,000 YouTube Music folders without a video, whose
            // names never change.
            if (root || !YouTubeFolderRead.Plain(query.FolderId!).StartsWith("ytm", StringComparison.Ordinal)
                || result.Items?.Any(item => item.Type == ChannelItemType.Media) == true)
                read.MarkChanged(result);
            YouTubeLazyImage.LogHandover(query.FolderId, result);
            // Thumbnails are fetched by the plugin (IPv4-first), not by Emby.
            YouTubeLazyImage.Apply(result);
            return result;
        }

        private async Task<ChannelItemResult> GetChannelItemsCore(
            InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Options ?? throw new YouTubeUnavailableException("The plugin is not ready yet.");
            var apiKey = (config.ApiKey ?? "").Trim();

            if (query.FolderId?.StartsWith(YouTubePersonalCatalog.Prefix, StringComparison.Ordinal) == true)
                return await GetPersonalItemsAsync(query.FolderId, config, cancellationToken).ConfigureAwait(false);

            if (query.FolderId?.StartsWith(YouTubeChannelProvenance.Prefix, StringComparison.Ordinal) == true)
                return await GetSharedItemsAsync(query.FolderId, config, cancellationToken).ConfigureAwait(false);

            // YouTube Music sections and playlists add about 6,000 folders to
            // every channel scan; one line each would flood the log.
            if (query.FolderId?.StartsWith(YouTubeMusicGenres.SectionType + FolderSeparator, StringComparison.Ordinal) != true
                && query.FolderId?.StartsWith(YouTubeMusicGenres.PlaylistType + FolderSeparator, StringComparison.Ordinal) != true)
                Log($"[YT] GetChannelItems called. FolderId={query.FolderId ?? "(root)"}, ApiKey={!string.IsNullOrEmpty(apiKey)}, SavedItems={SplitConfiguredItems(config.SavedItems).Count()}");

            try
            {
                // Root: build the visible folders.
                if (string.IsNullOrEmpty(query.FolderId))
                    return await BuildRootItemsAsync(apiKey, config, cancellationToken).ConfigureAwait(false);

                return apiKey.Length == 0 ? Unavailable(NoApiKey)
                    : await GetStandardFolderAsync(query.FolderId, apiKey, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or YouTubeUnavailableException))
            {
                Log($"[YT] GetChannelItems error: {ex}");
                return Unavailable("This folder could not be loaded (" + ex.GetType().Name + ").");
            }
        }

        public IEnumerable<ImageType> GetSupportedChannelImages() =>
            new List<ImageType> { ImageType.Thumb, ImageType.Primary };

        public Task<DynamicImageResponse> GetChannelImage(
            ImageType type, CancellationToken cancellationToken)
        {
            var response = new DynamicImageResponse();
            var t = GetType();
            var stream = t.Assembly.GetManifestResourceStream(t.Namespace + ".thumb.png");
            if (stream != null)
            {
                response.Format = ImageFormat.Png;
                response.Stream = stream;
                return Task.FromResult(response);
            }
            var assemblyDir = Path.GetDirectoryName(t.Assembly.Location) ?? "";
            var filePath = Path.Combine(assemblyDir, "thumb.png");
            if (File.Exists(filePath))
            {
                response.Format = ImageFormat.Png;
                response.Path = filePath;
            }
            return Task.FromResult(response);
        }

        internal const string MessageId = "msg";
        private const string NoApiKey = "Please configure a YouTube API key in the plugin settings.";

        private static ChannelItemInfo Message(string text) => new()
        {
            Name = text,
            Id = MessageId,
            Type = ChannelItemType.Folder
        };

        // YouTube's answer is that there is nothing.
        internal static ChannelItemResult Msg(string text) => ToResult(new List<ChannelItemInfo> { Message(text) });

        // There is no answer: Emby keeps what the folder has, and only one
        // without content shows the message.
        private static ChannelItemResult Unavailable(string text)
        {
            YouTubeFolderRead.Fail(text);
            return Msg(text);
        }

        private static ChannelItemResult ToResult(List<ChannelItemInfo> items) =>
            new()
            {
                Items = items,
                TotalRecordCount = items.Count
            };

    }
}
