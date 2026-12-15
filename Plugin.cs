using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Emby.YouTubePlugin
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IHasThumbImage
    {
        private static readonly string PluginVersion =
            typeof(Plugin).Assembly.GetName().Version?.ToString(4) ?? "0.0.0.0";

        public override string Name => "YouTube";
        public override string Description => $"YouTube channel integration for Emby using the YouTube Data API v3. (v{PluginVersion})";
        public override Guid Id => Guid.Parse("B2C3D4E5-F6A7-4B5C-9D0E-1F2A3B4C5D6E");

        public static Plugin? Instance { get; private set; }
        public static string? LibraryDbPath { get; private set; }
        public static string? CachePath { get; private set; }
        public static string? DataPath { get; private set; }
        public static string? PluginsPath { get; private set; }
        public static string? SystemConfigurationFilePath { get; private set; }
        public static IApplicationHost? AppHost { get; private set; }
        internal static ILogger? PluginLogger { get; private set; }
        // Emby's own log (embyserver.txt). The Microsoft ILoggerFactory above
        // is not surfaced there on every server, so a user's server log did
        // not contain a single plugin line.
        internal static MediaBrowser.Model.Logging.ILogger? ServerLogger { get; private set; }

        public Plugin(
            IApplicationPaths applicationPaths,
            IXmlSerializer xmlSerializer) : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            // Before InitializePaths: the personal settings store calls libc.
            EmbeddedDependencyLoader.Register();
            InitializePaths(applicationPaths);
        }

        // Pulls a service out of Emby's IoC container via reflection. Emby
        // doesn't give us a typed Resolve<T> on IApplicationHost directly, so
        // we call it through the concrete type at runtime.
        internal static T? ResolveService<T>(IApplicationHost? host = null) where T : class
        {
            host ??= AppHost;
            if (host == null) return null;
            try
            {
                var resolve = host.GetType()
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "Resolve" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                return resolve?.MakeGenericMethod(typeof(T)).Invoke(host, null) as T;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[YT] ResolveService<{typeof(T).Name}> failed: {ex.Message}");
                return null;
            }
        }

        internal static void InitializeApplicationHost(IApplicationHost applicationHost)
        {
            AppHost = applicationHost;
            TryInitLogger(applicationHost);
        }

        private static void TryInitLogger(IApplicationHost applicationHost)
        {
            if (ServerLogger == null)
            {
                try { ServerLogger = ResolveService<MediaBrowser.Model.Logging.ILogManager>(applicationHost)?.GetLogger("YouTube"); }
                catch (Exception) { ServerLogger = null; }
            }
            if (PluginLogger != null)
                return;

            var factory = ResolveService<ILoggerFactory>(applicationHost);
            PluginLogger = factory?.CreateLogger("YouTubePlugin");
            if (PluginLogger == null)
                System.Diagnostics.Debug.WriteLine("[YT] ILoggerFactory not available; falling back to Debug.WriteLine");
        }

        public PluginConfiguration Options
        {
            get
            {
                var config = Configuration;
                // Loaded settings are migrated in memory too; saving persists it.
                if (config.DirectPlaybackHeightPolicy < 2) MigrateHeights(config);
                return config;
            }
        }

        private static void MigrateHeights(PluginConfiguration config)
        {
            // Until 2.1.1.0 1080 was the ceiling, so a stored 1080 meant
            // "highest available". Keep that meaning now that 2160p exists.
            if (config.DirectPlaybackMaxHeight == YouTubeDirectQualityPolicy.MaximumAvcHeight)
                config.DirectPlaybackMaxHeight = YouTubeDirectQualityPolicy.MaximumHeight;
            if (config.DirectPlaybackH264MaxHeight == YouTubeDirectQualityPolicy.MaximumAvcHeight)
                config.DirectPlaybackH264MaxHeight = YouTubeDirectQualityPolicy.MaximumHeight;
            config.DirectPlaybackHeightPolicy = 2;
        }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "YouTubeConfiguration",
                    DisplayName = "YouTube",
                    EmbeddedResourcePath = "Emby.YouTubePlugin.Configuration.YouTubeConfiguration.html",
                    EnableInMainMenu = true,
                    MenuIcon = "ondemand_video"
                },
                new PluginPageInfo
                {
                    Name = "YouTubeConfigurationjs",
                    EmbeddedResourcePath = "Emby.YouTubePlugin.Configuration.YouTubeConfiguration.js"
                },
                new PluginPageInfo
                {
                    Name = "YouTubePersonal",
                    DisplayName = "My YouTube",
                    EmbeddedResourcePath = "Emby.YouTubePlugin.Configuration.YouTubePersonal.html",
                    EnableInUserMenu = true,
                    // Emby lists only HTML marked as PluginConfiguration in user settings.
                    IsMainConfigPage = true,
                    MenuIcon = "subscriptions"
                },
                new PluginPageInfo
                {
                    Name = "YouTubePersonaljs",
                    EmbeddedResourcePath = "Emby.YouTubePlugin.Configuration.YouTubePersonal.js"
                }
            };
        }

        public override void SaveConfiguration()
        {
            NormalizeConfiguration(Configuration);

            // Only a change to a content-affecting field (the exact set
            // ComputeConfigHash covers) warrants cache invalidation and a
            // channel refresh. The configuration page auto-saves on every edit,
            // so a re-save with no content change — or a Donate/poll-interval
            // only change — must not invalidate caches and burn the tracked
            // YouTube API quota on a needless refresh. Same gate the poll loop's
            // RefreshOnConfigChange already uses.
            var contentChanged = !string.Equals(
                PluginEntryPoint.ComputeConfigHash(Configuration),
                PluginEntryPoint.LastConfigHash,
                StringComparison.Ordinal);

            base.SaveConfiguration();
            PluginEntryPoint.SuppressLegacyPlaybackForDirectMode();

            // Update the shared config hash so the polling loop doesn't
            // re-detect this same change and fire a duplicate refresh.
            try { PluginEntryPoint.MarkConfigSaved(Configuration); }
            catch (Exception ex) { YouTubeChannel.LogPublic($"[YT] MarkConfigSaved failed: {ex.Message}"); }

            // Not a content field: it must act even when nothing else changed.
            YouTubeTrailers.QueueCleanupIfDisabled("configuration save");

            if (!contentChanged)
                return;

            // Removing the option should remove only the plugin-owned rows
            // immediately. Enabling it is synchronized once now and once again
            // after the channel refresh has materialized all saved roots.
            PluginEntryPoint.RequestHomeSectionSync(
                "configuration save",
                TimeSpan.FromSeconds(1));

            try { YouTubeApi.InvalidateAllCache(); }
            catch (Exception ex) { YouTubeChannel.LogPublic($"[YT] Cache invalidation after settings save failed: {ex.Message}"); }

            try { YouTubeChannel.ResetCrossFolderSeen(); }
            catch (Exception ex) { YouTubeChannel.LogPublic($"[YT] Seen reset after settings save failed: {ex.Message}"); }

            // Kick off a channel refresh right away so users see their changes
            // immediately. Serialized via ChannelRefreshInvoker so a flurry of
            // saves doesn't fan out into parallel scans.
            if (YouTubeRootMigration.TryRequest("configuration save")) return;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try { await ChannelRefreshInvoker.TriggerRefreshAsync(ChannelRefreshInvoker.ContentRefreshDepth).ConfigureAwait(false); }
                catch (Exception ex) { YouTubeChannel.LogPublic($"[YT] Immediate refresh after save failed: {ex.Message}"); }
            });
        }

        public override PluginInfo GetPluginInfo()
        {
            var info = base.GetPluginInfo();
            var assemblyDir = Path.GetDirectoryName(AssemblyFilePath) ?? string.Empty;
            var thumbPath = Path.Combine(assemblyDir, "thumb.png");

            if (File.Exists(thumbPath))
            {
                var imageTag = File.GetLastWriteTimeUtc(thumbPath)
                    .Ticks
                    .ToString(CultureInfo.InvariantCulture);

                SetStringPropertyIfExists(info, "ImageTag", imageTag);

                var pngBytes = File.ReadAllBytes(thumbPath);
                var imageDataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes);
                SetStringPropertyIfExists(info, "ImageUrl", imageDataUrl);
            }

            return info;
        }

        public Stream GetThumbImage()
        {
            var type = GetType();
            var stream = type.Assembly.GetManifestResourceStream(type.Namespace + ".thumb.png");
            return stream ?? new MemoryStream();
        }

        private static void InitializePaths(IApplicationPaths applicationPaths)
        {
            try
            {
                DataPath = applicationPaths.DataPath;
                PluginsPath = applicationPaths.PluginsPath;
                SystemConfigurationFilePath = applicationPaths.SystemConfigurationFilePath;
                var candidate = Path.Combine(applicationPaths.DataPath, "library.db");
                if (File.Exists(candidate))
                    LibraryDbPath = candidate;

                var cacheDir = Path.Combine(applicationPaths.DataPath, "youtube-cache");
                Directory.CreateDirectory(cacheDir);
                CachePath = cacheDir;
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] Failed to initialize plugin paths: {ex.Message}");
            }
            // The server log is not wired up yet this early; YouTubePersonalStartup
            // retries and logs the reason once it is.
            YouTubePersonalProfiles.TryInitialize(applicationPaths.DataPath);
        }

        private static void NormalizeConfiguration(PluginConfiguration config)
        {
            config.ApiKey = (config.ApiKey ?? string.Empty).Trim();
            config.PersonalChannelVisibility = config.PersonalChannelVisibility == "Shared" ? "Shared" : "OwnUser";
            config.SavedItems = (config.SavedItems ?? string.Empty).Trim();
            config.WatchLaterPlaylist = (config.WatchLaterPlaylist ?? string.Empty).Trim();
            config.TrendingRegion = (config.TrendingRegion ?? string.Empty).Trim().ToUpperInvariant();
            if (config.TrendingRegion.Length > 0 && !IsRegionCodeShape(config.TrendingRegion))
                config.TrendingRegion = string.Empty;
            config.TrendingCategory = (config.TrendingCategory ?? string.Empty).Trim();
            if (config.TrendingCategory == "0")
                config.TrendingCategory = string.Empty;
            config.ChannelSortBy = NormalizeSort(config.ChannelSortBy);
            config.MaxChannelVideos = Math.Clamp(config.MaxChannelVideos, 1, 150);
            config.MaxSearchVideos = Math.Clamp(config.MaxSearchVideos, 1, 150);
            config.WatchLaterPollMinutes = Math.Clamp(config.WatchLaterPollMinutes, 1, 60);
            // Playback runs inside Emby. Keep obsolete tool paths inactive;
            // do not use them to change explicit playback preferences.
            config.YtDlpPath = string.Empty;
            config.YtDlpJsRuntimePath = string.Empty;
            config.YtDlpAutoUpdateEnabled = false;
            if (config.DirectPlaybackHeightPolicy < 2) MigrateHeights(config);
            config.DirectPlaybackMaxHeight = YouTubeDirectQualityPolicy.ClampHeight(config.DirectPlaybackMaxHeight);
            config.DirectPlaybackH264MaxHeight = YouTubeDirectQualityPolicy.ClampHeight(config.DirectPlaybackH264MaxHeight);
            if (config.HideShorts)
            {
                config.ShowShorts = false;
                config.HideShorts = false;
            }
            config.Donate = string.IsNullOrWhiteSpace(config.Donate)
                ? "https://paypal.me/eliasbruno123"
                : config.Donate.Trim();
        }

        private static string NormalizeSort(string? sortBy)
        {
            return (sortBy ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "date" => "date",
                "newest" => "date",
                "viewcount" => "viewCount",
                "popular" => "viewCount",
                "rating" => "rating",
                "relevance" => "relevance",
                _ => "date"
            };
        }

        private static bool IsRegionCodeShape(string value) =>
            value.Length == 2
            && value[0] is >= 'A' and <= 'Z'
            && value[1] is >= 'A' and <= 'Z';

        private static void SetStringPropertyIfExists(object target, string propertyName, string value)
        {
            var property = target.GetType().GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.Instance);

            if (property?.CanWrite == true && property.PropertyType == typeof(string))
            {
                property.SetValue(target, value);
            }
        }
    }
}
