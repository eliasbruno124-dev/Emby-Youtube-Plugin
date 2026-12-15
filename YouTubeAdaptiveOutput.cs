using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace Emby.YouTubePlugin
{
    // Fixes the encoder output size for an adaptive YouTube source, the
    // condition for switching variants during playback (tested on 4.10.3.0
    // and 4.11.0.24, software and VAAPI). ffmpeg rebuilds its filters when the
    // input size changes; without a fixed size it keeps the first segment's
    // size, and with VAAPI the rebuilt graph fails ("Impossible to convert ...
    // auto_scale"). Emby's option model has neither -reinit_filter nor
    // -noautoscale, so the finished command line is adjusted for owned
    // manifests only:
    // - filter chain on [0:0]: software scale to the fixed size first, and
    //   -reinit_filter 0 on that input (frames of any size enter one graph);
    // - no filter chain, software encoder: -s:v:0 (ffmpeg scales at the end).
    // Any other shape (hardware decoding, other encoders) keeps the ladder on
    // its start variant.
    internal static class YouTubeAdaptiveOutput
    {
        private sealed record Registration(string Token, int Width, int Height);
        private static readonly ConcurrentDictionary<string, Registration> Manifests = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, bool> Logged = new(StringComparer.Ordinal);
        private const int MaximumManifests = 512;
        internal static volatile bool Available;

        internal static void Register(string manifestPath, string token, int width, int height)
        {
            if (string.IsNullOrEmpty(manifestPath) || string.IsNullOrEmpty(token)) return;
            if (Manifests.Count >= MaximumManifests) Manifests.Clear();
            Manifests[manifestPath] = new Registration(token, Math.Max(2, width & ~1), Math.Max(2, height & ~1));
        }

        private static void CommandLinePostfix(object __instance, ref string __result)
        {
            try
            {
                if (Manifests.IsEmpty || string.IsNullOrEmpty(__result)) return;
                var input0 = __instance.GetType().GetProperty("Input0")?.GetValue(__instance);
                var url = input0?.GetType().GetProperty("Url")?.GetValue(input0) as string;
                if (url == null || !Manifests.TryGetValue(url, out var registration)) return;
                YouTubeDirectPlayback.RequireOwnedManifestPath(url);
                var adjusted = Adjust(__result, url, registration.Width, registration.Height, out var mode);
                YouTubeDirectRangeProxy.ConfigureAdaptive(registration.Token, adjusted != null, registration.Height);
                if (Logged.TryAdd(registration.Token + mode, true))
                    YouTubeChannel.LogPublic(adjusted != null
                        ? "[YT] Adaptive output fixed at " + registration.Width.ToString(CultureInfo.InvariantCulture) + "x"
                            + registration.Height.ToString(CultureInfo.InvariantCulture) + " (" + mode + ")."
                        : "[YT] Adaptive output not fixable (" + mode + "); staying at the start quality.");
                if (adjusted != null) __result = adjusted;
            }
            catch (Exception)
            {
                // Never break a native transcode; the ladder stays on its start.
            }
        }

        internal static string? Adjust(string command, string path, int width, int height, out string mode)
        {
            string size = width.ToString(CultureInfo.InvariantCulture) + ":" + height.ToString(CultureInfo.InvariantCulture);
            string quotedInput = "-i \"" + path + "\"";
            int input = command.IndexOf(quotedInput, StringComparison.Ordinal);
            if (input < 0) { mode = "input"; return null; }
            if (command.LastIndexOf("-hwaccel", input, StringComparison.Ordinal) >= 0) { mode = "hardware decoding"; return null; }
            string encoder = Argument(command, "-c:v:0 ", input);
            const string chain = "-filter_complex \"[0:0]";
            int filters = command.IndexOf("-filter_complex \"", StringComparison.Ordinal);
            if (filters >= 0)
            {
                if (encoder is not ("libx264" or "libx265" or "h264_vaapi" or "hevc_vaapi")) { mode = "encoder " + encoder; return null; }
                if (string.CompareOrdinal(command, filters, chain, 0, chain.Length) != 0
                    || filters + chain.Length >= command.Length || !char.IsLetter(command[filters + chain.Length]))
                { mode = "filter chain"; return null; }
                mode = encoder.EndsWith("_vaapi", StringComparison.Ordinal) ? "vaapi" : "software";
                if (command.Contains(chain + "scale=" + size + ",", StringComparison.Ordinal)) return command;
                var scaled = command.Insert(filters + chain.Length, "scale=" + size + ",");
                return scaled.Replace(quotedInput, "-reinit_filter 0 " + quotedInput, StringComparison.Ordinal);
            }
            if (encoder is not ("libx264" or "libx265")) { mode = "encoder " + encoder; return null; }
            mode = "software";
            string codec = "-c:v:0 " + encoder;
            int at = command.IndexOf(codec, input, StringComparison.Ordinal);
            if (at < 0) return null;
            string option = " -s:v:0 " + width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
            if (command.Contains(option, StringComparison.Ordinal)) return command;
            return command.Insert(at + codec.Length, option);
        }

        private static string Argument(string command, string name, int from)
        {
            int at = command.IndexOf(name, from, StringComparison.Ordinal);
            if (at < 0) return "";
            int start = at + name.Length, end = command.IndexOf(' ', start);
            return end < 0 ? command.Substring(start) : command.Substring(start, end - start);
        }
    }
}
