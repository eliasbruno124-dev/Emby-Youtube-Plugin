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

        // 48, 50 and 60 fps are halved: every second picture stays, evenly
        // spaced, and YouTube's own rungs up to 480p have that rate anyway.
        // 50 fps forced to 30 moved in uneven steps.
        internal static double OutputFrameRate(double rate) => rate <= MaximumFrameRate ? rate
            : rate is >= 47 and <= 60 ? rate / 2 : MaximumFrameRate;

        // Default limit (Elias 16.12.): 2160p needs GPU decoding and a server
        // without extra encode load, so 4K is opt-in in the settings page.
        internal const int DefaultHeight = 1080;

        internal static int ClampHeight(int? height) =>
            Math.Clamp(height ?? DefaultHeight, MinimumHeight, MaximumHeight);

        // YouTube's "1080p" means the height only at 16:9. 1080x1920 (a Short)
        // and 1920x804 (cinema format) are 1080p as well and cost the same;
        // by their height a Short ended at 480x854.
        internal static int Quality(int width, int height) =>
            Math.Max(Math.Min(width, height), (int)Math.Round(Math.Max(width, height) * 9 / 16.0));
    }
}
