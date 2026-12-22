using System;

namespace Emby.YouTubePlugin
{
    // Shared by persisted settings and compatible source/output dimensions.
    // The hard upper bound also applies to legacy configurations above 1080p.
    internal static class YouTubeDirectQualityPolicy
    {
        internal const int MinimumHeight = 144;
        internal const int MaximumHeight = 2160;
        // Highest AVC rung YouTube serves; above it the ladder is VP9.
        internal const int MaximumAvcHeight = 1080;
        internal const int MaximumFrameRate = 30;
        // Default limit (Elias 16.12.): 2160p needs GPU decoding and a server
        // without extra encode load, so 4K is opt-in in the settings page.
        internal const int DefaultHeight = 1080;

        internal static int ClampHeight(int? height) =>
            Math.Clamp(height ?? DefaultHeight, MinimumHeight, MaximumHeight);
    }
}
