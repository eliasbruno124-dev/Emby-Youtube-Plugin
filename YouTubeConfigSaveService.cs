using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // Emby Server 4.10.0.x (beta) regressed POST /Plugins/{guid}/Configuration:
    // its handler throws System.FormatException "Unrecognized Guid format" in
    // Emby.Api.PluginService.Post(UpdatePluginConfiguration) and returns HTTP 500
    // for EVERY plugin (confirmed against YouTube and TheIntroDB, both with valid
    // GUIDs). Reads still work; only saving is broken. This custom endpoint lets
    // the configuration page persist settings without touching Emby's broken
    // route, so settings remain saveable on the beta. The page auto-saves to it.
    [Route("/YouTubePlugin/SaveConfiguration", "POST", Summary = "Saves YouTube plugin configuration directly, bypassing Emby 4.10's broken PluginService endpoint.")]
    [Authenticated(Roles = "Admin")]
    public class SaveYouTubeConfiguration : IRequiresRequestStream, IReturn<SaveYouTubeConfigurationResult>
    {
        public Stream RequestStream { get; set; } = null!;
    }

    public class SaveYouTubeConfigurationResult
    {
        public bool Saved { get; set; }

        // The lists as stored now: another tab may have added entries.
        public string SavedItems { get; set; } = string.Empty;
        public string WatchLaterPlaylist { get; set; } = string.Empty;
    }

    [Route("/YouTubePlugin/Regions", "GET", Summary = "Returns content regions currently supported by YouTube.")]
    [Authenticated(Roles = "Admin")]
    public class GetYouTubeRegions : IReturn<GetYouTubeRegionsResult>
    {
    }

    public sealed class YouTubeRegionInfo
    {
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    public sealed class GetYouTubeRegionsResult
    {
        public bool LookupSucceeded { get; set; }
        public List<YouTubeRegionInfo> Regions { get; set; } = new();
    }

    public sealed class YouTubeConfigSaveService : IService, IRequiresRequest
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        // Auto-save can fire saves in quick succession (and from multiple
        // dashboard tabs). Serialize the mutate-then-persist so two requests
        // can't interleave field writes on the single live Configuration.
        private static readonly object SaveLock = new();

        public IRequest Request { get; set; } = null!;

        public async Task<object> Get(GetYouTubeRegions request)
        {
            var apiKey = (Plugin.Instance?.Options.ApiKey ?? string.Empty).Trim();
            if (apiKey.Length == 0)
                return new GetYouTubeRegionsResult();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            JsonDocument? doc;
            try
            {
                doc = await YouTubeApi.GetI18nRegionsAsync(apiKey, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return new GetYouTubeRegionsResult();
            }
            using (doc)
            {
                if (doc == null
                    || !doc.RootElement.TryGetProperty("items", out var items)
                    || items.ValueKind != JsonValueKind.Array)
                {
                    return new GetYouTubeRegionsResult();
                }

                var regions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in items.EnumerateArray())
                {
                    var code = YouTubeApi.GetString(item, "id")
                               ?? YouTubeApi.GetNestedString(item, "snippet", "gl");
                    var name = YouTubeApi.GetNestedString(item, "snippet", "name");
                    if (code is not { Length: 2 }
                        || !code.All(character =>
                            character is >= 'A' and <= 'Z'
                            || character is >= 'a' and <= 'z')
                        || string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    regions[code.ToUpperInvariant()] = name.Trim();
                }

                return new GetYouTubeRegionsResult
                {
                    LookupSucceeded = regions.Count > 0,
                    Regions = regions
                        .Select(pair => new YouTubeRegionInfo { Code = pair.Key, Name = pair.Value })
                        .OrderBy(region => region.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList()
                };
            }
        }

        public async Task<object> Post(SaveYouTubeConfiguration request)
        {
            var plugin = Plugin.Instance;
            if (plugin == null)
                throw new InvalidOperationException("YouTube plugin is not initialized.");

            // Read the body asynchronously: Emby 4.10's Kestrel host runs with
            // AllowSynchronousIO=false, so a synchronous stream read throws
            // "Synchronous operations are disallowed". The read is awaited
            // BEFORE the lock so no await sits inside the lock body.
            var dto = await ReadDtoAsync(request).ConfigureAwait(false);
            if (dto == null)
                throw new ArgumentException("Empty or invalid YouTube configuration payload.");

            // Every check comes before the first assignment: the live
            // configuration must never keep half of a rejected payload.
            if (dto.PersonalChannelVisibility != null
                && dto.PersonalChannelVisibility is not ("OwnUser" or "Shared"))
                throw new ArgumentException("Invalid personal channel visibility.");
            if (dto.ApiKey != null && !UsableApiKey(dto.ApiKey.Trim()))
                throw new ArgumentException("Invalid YouTube API key.");
            if (dto.GoogleOAuthClientId != null && !YouTubeGoogleAuth.ValidClientId(dto.GoogleOAuthClientId.Trim()))
                throw new ArgumentException("Invalid Google OAuth client ID.");
            if (dto.GoogleOAuthClientSecret != null && !YouTubeGoogleAuth.ValidClientSecret(dto.GoogleOAuthClientSecret.Trim()))
                throw new ArgumentException("Invalid Google OAuth client secret.");

            bool visibilityChanged;
            var result = new SaveYouTubeConfigurationResult { Saved = true };
            lock (SaveLock)
            lock (YouTubePersonalProfiles.SyncRoot)
            {
                var config = plugin.Options;
                visibilityChanged = dto.PersonalChannelVisibility != null
                    && dto.PersonalChannelVisibility != config.PersonalChannelVisibility;

                // Only overwrite fields the page actually sent. Strings/numbers/bools
                // are nullable on the DTO so a partial payload can't wipe other values.
                if (dto.ApiKey != null) config.ApiKey = dto.ApiKey;
                if (dto.EnablePersonalApiKeys.HasValue) config.EnablePersonalApiKeys = dto.EnablePersonalApiKeys.Value;
                if (dto.EnablePersonalSubscriptions.HasValue) config.EnablePersonalSubscriptions = dto.EnablePersonalSubscriptions.Value;
                if (dto.PersonalChannelVisibility != null) config.PersonalChannelVisibility = dto.PersonalChannelVisibility;
                if (dto.EnableGoogleSignIn.HasValue) config.EnableGoogleSignIn = dto.EnableGoogleSignIn.Value;
                if (dto.GoogleOAuthClientId != null) config.GoogleOAuthClientId = dto.GoogleOAuthClientId.Trim();
                if (dto.GoogleOAuthClientSecret != null) config.GoogleOAuthClientSecret = dto.GoogleOAuthClientSecret.Trim();
                if (dto.SavedItems != null)
                    config.SavedItems = MergeEntries(dto.SavedItemsBase, dto.SavedItems, config.SavedItems);
                if (dto.WatchLaterPlaylist != null)
                    config.WatchLaterPlaylist = MergeEntries(dto.WatchLaterPlaylistBase, dto.WatchLaterPlaylist, config.WatchLaterPlaylist);
                if (dto.ShowTrending.HasValue) config.ShowTrending = dto.ShowTrending.Value;
                if (dto.ShowCategories.HasValue) config.ShowCategories = dto.ShowCategories.Value;
                if (dto.ShowMusicGenres.HasValue) config.ShowMusicGenres = dto.ShowMusicGenres.Value;
                if (dto.ShowRootFoldersAtTopLevel.HasValue) config.ShowRootFoldersAtTopLevel = dto.ShowRootFoldersAtTopLevel.Value;
                if (dto.ShowRootFoldersAtTopLevel == false) YouTubeHomeSectionManager.ForgetPlacedRows();
                if (dto.ShowShorts.HasValue) config.ShowShorts = dto.ShowShorts.Value;
                if (dto.HideShorts.HasValue) config.HideShorts = dto.HideShorts.Value;
                if (dto.TrendingRegion != null) config.TrendingRegion = dto.TrendingRegion;
                if (dto.TrendingCategory != null) config.TrendingCategory = dto.TrendingCategory;
                if (dto.ShowLikeCount.HasValue) config.ShowLikeCount = dto.ShowLikeCount.Value;
                if (dto.ShowCommentCount.HasValue) config.ShowCommentCount = dto.ShowCommentCount.Value;
                if (dto.ChannelSortBy != null) config.ChannelSortBy = dto.ChannelSortBy;
                if (dto.MaxChannelVideos.HasValue) config.MaxChannelVideos = dto.MaxChannelVideos.Value;
                if (dto.MaxSearchVideos.HasValue) config.MaxSearchVideos = dto.MaxSearchVideos.Value;
                if (dto.WatchLaterPollMinutes.HasValue) config.WatchLaterPollMinutes = dto.WatchLaterPollMinutes.Value;
                if (dto.DirectPlaybackEnabled.HasValue) config.DirectPlaybackEnabled = dto.DirectPlaybackEnabled.Value;
                if (dto.NativeTrailersEnabled.HasValue) config.NativeTrailersEnabled = dto.NativeTrailersEnabled.Value;
                if (dto.PresentVideosAsVideos.HasValue) config.PresentVideosAsVideos = dto.PresentVideosAsVideos.Value;
                // Set the height marker first (it no longer changes values since 2.1.1.3).
                if (config.DirectPlaybackHeightPolicy < 2) _ = Plugin.Instance?.Options;
                if (dto.DirectPlaybackMaxHeight.HasValue) config.DirectPlaybackMaxHeight = dto.DirectPlaybackMaxHeight.Value;
                if (dto.DirectPlaybackH264MaxHeight.HasValue) config.DirectPlaybackH264MaxHeight = dto.DirectPlaybackH264MaxHeight.Value;
                if (dto.Donate != null) config.Donate = dto.Donate;

                // Reuse the plugin's own override: it normalizes/clamps the values,
                // persists to disk, and — only when a content field actually
                // changed — invalidates caches and kicks a channel refresh.
                plugin.SaveConfiguration();
                result.SavedItems = config.SavedItems;
                result.WatchLaterPlaylist = config.WatchLaterPlaylist;
            }

            // Do not acknowledge a mode switch while the next library request
            // would still read the old structure. Never await inside either lock.
            if (visibilityChanged && !await YouTubeRootMigration.WaitForCurrentAsync().ConfigureAwait(false))
                throw new InvalidOperationException("YouTube settings were saved, but the new channel layout could not be verified. Check the plugin log before reloading the channel.");

            YouTubeChannel.LogPublic("[YT] Configuration saved via plugin endpoint (Emby 4.10 PluginService 500 bypass).");
            return result;
        }

        // Google may change the format of its keys, so only text that cannot
        // be a key is refused: spaces, control characters, a link.
        private static bool UsableApiKey(string value) =>
            value.Length <= 256 && value.All(c => c > 32 && c < 127 && c is not ('/' or ':'));

        // The page also sends the list it started from. Only what was added or
        // removed there is applied, so an older tab cannot drop a channel (and
        // its watched marks) that was saved elsewhere in the meantime.
        private static string MergeEntries(string? start, string edited, string? stored)
        {
            if (start == null) return edited;
            var before = YouTubeChannel.ConfiguredTerms(start).ToHashSet(StringComparer.Ordinal);
            var after = YouTubeChannel.ConfiguredTerms(edited).ToList();
            var removed = before.Except(after, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            return string.Join(", ", YouTubeChannel.ConfiguredTerms(stored)
                .Where(term => !removed.Contains(term))
                .Concat(after.Where(term => !before.Contains(term)))
                .Distinct(StringComparer.Ordinal));
        }

        private static async Task<ConfigDto?> ReadDtoAsync(SaveYouTubeConfiguration request)
        {
            if (request.RequestStream == null)
                return null;

            // leaveOpen: the request body stream is owned by Emby's pipeline;
            // disposing it here could double-dispose on some server builds.
            using var reader = new StreamReader(
                request.RequestStream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 1024,
                leaveOpen: true);
            var json = await reader.ReadToEndAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return JsonSerializer.Deserialize<ConfigDto>(json, JsonOptions);
            }
            catch (JsonException)
            {
                throw new ArgumentException("Malformed YouTube configuration payload.");
            }
        }

        private sealed class ConfigDto
        {
            public string? ApiKey { get; set; }
            public bool? EnablePersonalApiKeys { get; set; }
            public bool? EnablePersonalSubscriptions { get; set; }
            public string? PersonalChannelVisibility { get; set; }
            public bool? EnableGoogleSignIn { get; set; }
            public string? GoogleOAuthClientId { get; set; }
            public string? GoogleOAuthClientSecret { get; set; }
            public string? SavedItems { get; set; }
            public string? SavedItemsBase { get; set; }
            public string? WatchLaterPlaylist { get; set; }
            public string? WatchLaterPlaylistBase { get; set; }
            public bool? ShowTrending { get; set; }
            public bool? ShowCategories { get; set; }
            public bool? ShowMusicGenres { get; set; }
            public bool? ShowRootFoldersAtTopLevel { get; set; }
            public bool? ShowShorts { get; set; }
            public bool? HideShorts { get; set; }
            public string? TrendingRegion { get; set; }
            public string? TrendingCategory { get; set; }
            public bool? ShowLikeCount { get; set; }
            public bool? ShowCommentCount { get; set; }
            public string? ChannelSortBy { get; set; }
            public int? MaxChannelVideos { get; set; }
            public int? MaxSearchVideos { get; set; }
            public int? WatchLaterPollMinutes { get; set; }
            public bool? DirectPlaybackEnabled { get; set; }
            public bool? NativeTrailersEnabled { get; set; }
            public bool? PresentVideosAsVideos { get; set; }
            public int? DirectPlaybackMaxHeight { get; set; }
            public int? DirectPlaybackH264MaxHeight { get; set; }
            public string? Donate { get; set; }
        }
    }
}
