using MediaBrowser.Model.Plugins;
using System.Xml.Serialization;

namespace Emby.YouTubePlugin
{
    // Settings persisted by the custom configuration page.
    public class PluginConfiguration : BasePluginConfiguration
    {
        public string ApiKey { get; set; } = "";

        public bool EnablePersonalApiKeys { get; set; }

        public bool EnablePersonalSubscriptions { get; set; }

        public string PersonalChannelVisibility { get; set; } = "OwnUser";

        // Optional Google sign-in (OAuth device flow, youtube.readonly). Off by
        // default. The admin creates a "TV and Limited Input devices" OAuth
        // client in their own Google Cloud project; see docs/GOOGLE_SIGNIN.md.
        public bool EnableGoogleSignIn { get; set; }

        public string GoogleOAuthClientId { get; set; } = "";

        public string GoogleOAuthClientSecret { get; set; } = "";

        public string SavedItems { get; set; } = "";

        public string WatchLaterPlaylist { get; set; } = "";

        public bool ShowTrending { get; set; } = true;

        public bool ShowCategories { get; set; } = true;

        public bool ShowRootFoldersAtTopLevel { get; set; } = false;

        public bool ShowShorts { get; set; } = true;

        // Kept around so older saved configs migrate cleanly.
        public bool HideShorts { get; set; } = false;

        [XmlIgnore]
        public bool ShortsEnabled => ShowShorts && !HideShorts;

        public string TrendingRegion { get; set; } = "";

        public string TrendingCategory { get; set; } = "";

        public bool ShowLikeCount { get; set; } = true;

        public bool ShowCommentCount { get; set; } = false;

        public string ChannelSortBy { get; set; } = "date";

        public int MaxChannelVideos { get; set; } = 50;

        public int MaxSearchVideos { get; set; } = 50;

        public int WatchLaterPollMinutes { get; set; } = 3;

        public bool DirectPlaybackEnabled { get; set; } = true;

        // Plays movie/series trailers from metadata (YouTube watch URLs) as
        // native local trailers, independent of DirectPlaybackEnabled.
        public bool NativeTrailersEnabled { get; set; } = false;

        // Presents channel videos to the Emby apps as "Video" instead of
        // "Episode", so the apps' "hide episode spoilers" option does not
        // blank their thumbnails. Presentation only; stored items stay
        // episodes. Off restores the episode presentation (full date,
        // next-episode autoplay rules).
        public bool PresentVideosAsVideos { get; set; } = true;

        // YouTube Music's moods and genres (YouTubeMusicGenres) in the Music
        // category or as an own Music folder. Off by default: it adds a large
        // folder tree (41 categories, thousands of playlists) to the library.
        public bool ShowMusicGenres { get; set; } = false;

        // Legacy serialized paths are ignored by the in-process resolver and
        // cleared on save. Retain the properties only for old configuration files.
        public string YtDlpPath { get; set; } = "";

        // Legacy flag is ignored. Resolver updates ship with the plugin DLL.
        public bool YtDlpAutoUpdateEnabled { get; set; } = false;

        public string YtDlpJsRuntimePath { get; set; } = "";

        private int _directPlaybackMaxHeight = YouTubeDirectQualityPolicy.MaximumHeight;

        // Clamp on assignment as well as save: deserializing an old 2160p
        // setting must never expose it to playback before the next user save.
        public int DirectPlaybackMaxHeight
        {
            get => _directPlaybackMaxHeight;
            set => _directPlaybackMaxHeight = YouTubeDirectQualityPolicy.ClampHeight(value);
        }

        private int _directPlaybackH264MaxHeight = YouTubeDirectQualityPolicy.MaximumHeight;

        public int DirectPlaybackH264MaxHeight
        {
            get => _directPlaybackH264MaxHeight;
            set => _directPlaybackH264MaxHeight = YouTubeDirectQualityPolicy.ClampHeight(value);
        }

        // 0/1: limits stored while 1080p was the plugin's ceiling (that value
        // meant "highest"). 2: the ceiling is 2160p and the limits are literal.
        public int DirectPlaybackHeightPolicy { get; set; }

        public string Donate { get; set; } = "https://paypal.me/eliasbruno123";

        [XmlIgnore]
        public string QuotaStatus => QuotaTracker.FormatStatus();

        // Legacy structured fields retained for configuration compatibility. They
        // now represent only the common non-search bucket instead of mixing two
        // unrelated quota systems.
        [XmlIgnore]
        public long QuotaUsedToday => QuotaTracker.GetStats().OtherUnitsToday;

        [XmlIgnore]
        public long QuotaDailyLimit => QuotaTracker.GetStats().OtherUnitLimit;

        [XmlIgnore]
        public long QuotaResetSeconds
        {
            get
            {
                var sec = (long)QuotaTracker.GetStats().UntilReset.TotalSeconds;
                return sec < 0 ? 0 : sec;
            }
        }

        [XmlIgnore]
        public long QuotaLifetime => QuotaTracker.GetStats().TotalOtherUnits;

        [XmlIgnore]
        public long QuotaSearchCallsToday => QuotaTracker.GetStats().SearchCallsToday;

        [XmlIgnore]
        public long QuotaSearchDailyLimit => QuotaTracker.GetStats().SearchCallLimit;

        [XmlIgnore]
        public long QuotaOtherUnitsToday => QuotaTracker.GetStats().OtherUnitsToday;

        [XmlIgnore]
        public long QuotaOtherDailyLimit => QuotaTracker.GetStats().OtherUnitLimit;

        [XmlIgnore]
        public long QuotaTotalSearchCalls => QuotaTracker.GetStats().TotalSearchCalls;

        [XmlIgnore]
        public long QuotaTotalOtherUnits => QuotaTracker.GetStats().TotalOtherUnits;
    }
}
