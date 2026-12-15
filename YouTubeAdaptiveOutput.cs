using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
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
        private sealed record Registration(string Token, int Width, int Height, long Added);
        private static readonly ConcurrentDictionary<string, Registration> Manifests = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, bool> Logged = new(StringComparer.Ordinal);
        private const int MaximumManifests = 512;
        internal static volatile bool Available;

        internal static void Register(string manifestPath, string token, int width, int height)
        {
            if (string.IsNullOrEmpty(manifestPath) || string.IsNullOrEmpty(token)) return;
            // Evict the oldest registration only; a running group keeps its own.
            while (Manifests.Count >= MaximumManifests)
            {
                string? oldest = null; long at = long.MaxValue;
                foreach (var item in Manifests) if (item.Value.Added < at) { at = item.Value.Added; oldest = item.Key; }
                if (oldest == null || !Manifests.TryRemove(oldest, out _)) break;
            }
            if (Logged.Count > 4 * MaximumManifests) Logged.Clear();
            Manifests[manifestPath] = new Registration(token, Math.Max(2, width & ~1), Math.Max(2, height & ~1), Environment.TickCount64);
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
                var adjusted = Adjust(__result, url, registration.Width, registration.Height, out var mode, out var target);
                // Command first, then switching: never switch on an unadjusted command.
                if (adjusted != null) __result = adjusted;
                YouTubeDirectRangeProxy.ConfigureAdaptive(registration.Token, adjusted != null, target);
                if (Logged.TryAdd(registration.Token + mode, true))
                    YouTubeChannel.LogPublic(adjusted != null
                        ? "[YT] Adaptive output fixed at " + target.ToString(CultureInfo.InvariantCulture) + "p (" + mode + ")."
                        : "[YT] Adaptive output not fixable (" + mode + "); staying at the start quality.");
            }
            catch (Exception)
            {
                // Never break a native transcode; the ladder stays on its start.
            }
        }

        // Software encoding above 1080p is not real time on ordinary servers
        // (4K VP9 decode + x264 encode measured below 1x), so the software
        // path keeps its ladder and output at 1080p; hardware paths go to 2160p.
        internal const int SoftwareMaximumHeight = 1080;

        internal static string? Adjust(string command, string path, int width, int height, out string mode, out int target)
        {
            target = height;
            string Size(string separator) => width.ToString(CultureInfo.InvariantCulture) + separator + height.ToString(CultureInfo.InvariantCulture);
            void Software()
            {
                if (height <= SoftwareMaximumHeight) return;
                width = Math.Max(2, (int)Math.Round(width * (double)SoftwareMaximumHeight / height) & ~1);
                height = SoftwareMaximumHeight;
            }
            string size;
            string quotedInput = "-i \"" + path + "\"";
            int input = command.IndexOf(quotedInput, StringComparison.Ordinal);
            if (input < 0) { mode = "input"; return null; }
            // VAAPI decoding (tested on AMD, 4.10.3/4.11.0.24): frames stay on
            // the GPU, so the size goes into Emby's first scale_vaapi and
            // -noautoscale stops ffmpeg's software auto scaler at a size change.
            int previous = command.LastIndexOf(" -i ", Math.Max(0, input - 1), StringComparison.Ordinal);
            string head = command.Substring(Math.Max(0, previous), input - Math.Max(0, previous));
            if (head.Contains("-hwaccel", StringComparison.Ordinal))
                return HardwareDecoded(command, head, input, width, height, out mode, out target);
            // Only Emby's software decoder for this input (tested); a hardware
            // decoder would hand GPU frames to the software scale.
            string decoder = Argument(command.Substring(0, input), "-c:v:0 ", Math.Max(0, previous));
            if (decoder is not ("" or "h264" or "hevc" or "vp9" or "av1")) { mode = "decoder " + decoder; return null; }
            string encoder = Argument(command, "-c:v:0 ", input);
            const string chain = "-filter_complex \"[0:0]";
            int filters = command.IndexOf("-filter_complex \"", StringComparison.Ordinal);
            if (filters >= 0)
            {
                if (encoder is not ("libx264" or "libx265" or "h264_vaapi" or "hevc_vaapi")) { mode = "encoder " + encoder; return null; }
                if (string.CompareOrdinal(command, filters, chain, 0, chain.Length) != 0
                    || filters + chain.Length >= command.Length || !char.IsLetter(command[filters + chain.Length]))
                { mode = "filter chain"; return null; }
                // The first filter must take software frames (tested: format,
                // then hwupload for VAAPI); GPU filters before an upload fail.
                int end = command.IndexOfAny(new[] { ',', '[', ';', '"' }, filters + chain.Length);
                string first = end < 0 ? "" : command.Substring(filters + chain.Length, end - filters - chain.Length);
                if (first.StartsWith("hw", StringComparison.Ordinal) || first.Contains("_vaapi", StringComparison.Ordinal)
                    || first.Contains("_qsv", StringComparison.Ordinal) || first.Contains("_cuda", StringComparison.Ordinal)
                    || first.Contains("_opencl", StringComparison.Ordinal) || first.Contains("_vulkan", StringComparison.Ordinal))
                { mode = "filter " + first; return null; }
                mode = encoder.EndsWith("_vaapi", StringComparison.Ordinal) ? "vaapi" : "software";
                if (mode == "software") Software();
                target = height;
                size = Size(":");
                if (command.Contains(chain + "scale=" + size + ",", StringComparison.Ordinal)) return command;
                var scaled = command.Insert(filters + chain.Length, "scale=" + size + ",");
                return scaled.Replace(quotedInput, "-reinit_filter 0 " + quotedInput, StringComparison.Ordinal);
            }
            if (encoder is not ("libx264" or "libx265")) { mode = "encoder " + encoder; return null; }
            mode = "software";
            Software();
            target = height;
            string codec = "-c:v:0 " + encoder;
            int at = command.IndexOf(codec, input, StringComparison.Ordinal);
            if (at < 0) return null;
            string option = " -s:v:0 " + Size("x");
            if (command.Contains(option, StringComparison.Ordinal)) return command;
            return command.Insert(at + codec.Length, option);
        }

        private static string? HardwareDecoded(string command, string head, int input, int width, int height, out string mode, out int target)
        {
            target = height;
            mode = "hardware decoding";
            bool vaapi = (head.Contains("-hwaccel:v:0 vaapi", StringComparison.Ordinal) || head.Contains("-hwaccel vaapi", StringComparison.Ordinal))
                && (head.Contains("-hwaccel_output_format:v:0 vaapi", StringComparison.Ordinal) || head.Contains("-hwaccel_output_format vaapi", StringComparison.Ordinal));
            string encoder = Argument(command, "-c:v:0 ", input);
            if (!vaapi || encoder is not ("h264_vaapi" or "hevc_vaapi")) return null;
            const string chain = "-filter_complex \"[0:0]scale_vaapi";
            int filters = command.IndexOf("-filter_complex \"", StringComparison.Ordinal);
            if (filters < 0 || string.CompareOrdinal(command, filters, chain, 0, chain.Length) != 0) { mode = "vaapi decoding, filter chain"; return null; }
            int name = filters + chain.Length;
            // Optional instance label (scale_vaapi@f3), then optional parameters.
            int at = name;
            if (at < command.Length && command[at] == '@') while (at < command.Length && (char.IsLetterOrDigit(command[at]) || command[at] == '@')) at++;
            int end = command.IndexOfAny(new[] { ',', '[', ';', '"' }, at);
            if (end < 0) { mode = "vaapi decoding, filter chain"; return null; }
            string parameters = at < end && command[at] == '=' ? command.Substring(at + 1, end - at - 1) : "";
            var kept = parameters.Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith("w=", StringComparison.Ordinal) && !p.StartsWith("h=", StringComparison.Ordinal)
                    && !p.StartsWith("width=", StringComparison.Ordinal) && !p.StartsWith("height=", StringComparison.Ordinal));
            string sized = "=w=" + width.ToString(CultureInfo.InvariantCulture) + ":h=" + height.ToString(CultureInfo.InvariantCulture)
                + string.Concat(kept.Select(p => ":" + p));
            mode = "vaapi decoding";
            var adjusted = command.Substring(0, at) + sized + command.Substring(end);
            string codec = "-c:v:0 " + encoder;
            int encoderAt = adjusted.IndexOf(codec, input, StringComparison.Ordinal);
            if (encoderAt < 0) return null;
            if (adjusted.LastIndexOf("-noautoscale", encoderAt, StringComparison.Ordinal) < input)
                adjusted = adjusted.Insert(encoderAt, "-noautoscale ");
            return adjusted;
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
