using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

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
    //   -reinit_filter 0 on that input (frames of any size enter one graph).
    //   Where Emby scales down for the client, that is the size, and nothing
    //   better is loaded for it;
    // - no filter chain, software encoder: -s:v:0 (ffmpeg scales at the end);
    // - pictures that stay on the GPU after decoding: HardwareDecoded.
    // Any other shape keeps the ladder on its start variant.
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
                if (string.IsNullOrEmpty(__result)) return;
                var input0 = __instance.GetType().GetProperty("Input0")?.GetValue(__instance);
                var url = input0?.GetType().GetProperty("Url")?.GetValue(input0) as string;
                if (url == null || !YouTubeDirectPlayback.IsOwnedInput(url)) return;
                __result = InSync(__result);
                if (!Manifests.TryGetValue(url, out var registration)) return;
                var adjusted = Adjust(__result, url, registration.Width, registration.Height, out var mode, out var target);
                // Command first, then switching: never switch on an unadjusted command.
                if (adjusted != null) __result = adjusted;
                // The output comes last, and Emby names it after the play session.
                string viewer = __result.Substring(Math.Max(0, __result.LastIndexOf(" \"", StringComparison.Ordinal)));
                YouTubeDirectRangeProxy.ConfigureAdaptive(registration.Token, viewer, adjusted != null, target);
                if (Logged.TryAdd(registration.Token + mode + target.ToString(CultureInfo.InvariantCulture), true))
                    YouTubeChannel.LogPublic(adjusted != null
                        ? "[YT] Adaptive output fixed at " + target.ToString(CultureInfo.InvariantCulture) + "p (" + mode + ")."
                        : "[YT] Adaptive output not fixable (" + mode + "); staying at the start quality.");
            }
            catch (Exception)
            {
                // Never break a native transcode; the ladder stays on its start.
            }
        }

        // Reducing 60 to 30 fps, ffmpeg leaves a picture out only when it is more
        // than one output picture late, so the picture ran 67 ms behind the sound
        // (measured on 4.10.3.0, 4.11.0.20 and 4.11.0.27). With this threshold a
        // picture whose time is over is left out at once: below 1 ms, and nothing
        // changes at 30 fps. A global option, in front it holds for all outputs.
        private static string InSync(string command) =>
            command.Contains(" -r:v:0 ", StringComparison.Ordinal) && !command.Contains("-frame_drop_threshold ", StringComparison.Ordinal)
                ? "-frame_drop_threshold 0.1 " + command : command;

        // Software decoding above 1080p is not real time on ordinary servers:
        // 4K VP9 decode + x264 encode measured 0.65x, and live on 16.12. a
        // software-decoded VP9 source scaled up to 2160p for h264_vaapi ran at
        // 0.75x and stalled. So any software-decoded path keeps its ladder and
        // output at 1080p; only GPU decoding goes above that.
        internal const int SoftwareMaximumHeight = 1080;

        // Above 1080p only when Emby's video bitrate carries it; 2160p at the
        // 4 Mbit/s Emby chose for a remote client (16.12.) costs GPU time and
        // looks worse than 1080p at the same rate. Unknown bitrate: no limit.
        internal static int BitrateMaximumHeight(long bitrate) =>
            bitrate <= 0 ? int.MaxValue : bitrate >= 10_000_000 ? 2160 : bitrate >= 6_000_000 ? 1440 : SoftwareMaximumHeight;

        // Emby's own scaler in the first chain (scale@f1=width=1280:height=720).
        private static readonly Regex OwnScale = new("[\\],](?:scale(?:_vaapi|_qsv|_cuda)?|vpp_qsv)(?:@\\w+)?=(?:w|width)=([0-9]{2,5}):(?:h|height)=([0-9]{2,5})",
            RegexOptions.CultureInvariant);

        // target: the quality of the output, the ladder's upper end.
        internal static string? Adjust(string command, string path, int width, int height, out string mode, out int target)
        {
            target = YouTubeDirectQualityPolicy.Quality(width, height);
            string Size(string separator) => width.ToString(CultureInfo.InvariantCulture) + separator + height.ToString(CultureInfo.InvariantCulture);
            void Limit(int maximum)
            {
                int quality = YouTubeDirectQualityPolicy.Quality(width, height);
                if (quality <= maximum) return;
                double factor = (double)maximum / quality;
                width = Math.Max(2, (int)Math.Round(width * factor) & ~1);
                height = Math.Max(2, (int)Math.Round(height * factor) & ~1);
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
            long.TryParse(Argument(command, "-b:v:0 ", input), NumberStyles.None, CultureInfo.InvariantCulture, out var bitrate);
            Limit(BitrateMaximumHeight(bitrate));
            // "-hwaccel" without "-hwaccel_output_format": decoded on the GPU, but
            // the pictures come back to main memory, because the captions are drawn
            // there. From then on it is the software path. QSV is not in the list:
            // its decoders hand out GPU pictures without naming the format.
            string memory = !head.Contains("-hwaccel_output_format", StringComparison.Ordinal)
                && Argument(head, "-hwaccel:v:0 ", 0) is "vaapi" or "cuda" or "nvdec" ? ", decoded on the GPU" : "";
            if (memory.Length == 0 && head.Contains("-hwaccel", StringComparison.Ordinal))
                return HardwareDecoded(command, head, input, width, height, out mode, out target);
            Limit(SoftwareMaximumHeight);
            // Only Emby's software decoder for this input (tested); a hardware
            // decoder would hand GPU frames to the software scale.
            string decoder = Argument(command.Substring(0, input), "-c:v:0 ", Math.Max(0, previous));
            if (decoder is not ("" or "h264" or "hevc" or "vp9" or "av1")) { mode = "decoder " + decoder; return null; }
            string encoder = Argument(command, "-c:v:0 ", input);
            const string chain = "-filter_complex \"[0:0]";
            int filters = command.IndexOf("-filter_complex \"", StringComparison.Ordinal);
            if (filters >= 0)
            {
                // VAAPI tested on AMD; QSV and NVENC take the same software-scaled
                // frames before their upload, but are untested on real hardware.
                if (encoder is not ("libx264" or "libx265" or "h264_vaapi" or "hevc_vaapi"
                    or "h264_qsv" or "hevc_qsv" or "h264_nvenc" or "hevc_nvenc")) { mode = "encoder " + encoder; return null; }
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
                mode = encoder.EndsWith("_vaapi", StringComparison.Ordinal) ? "vaapi"
                    : encoder.EndsWith("_qsv", StringComparison.Ordinal) ? "qsv (untested)"
                    : encoder.EndsWith("_nvenc", StringComparison.Ordinal) ? "nvenc (untested)" : "software";
                mode += memory;
                int chainEnd = command.IndexOf('[', filters + chain.Length);
                if (OwnScale.Match(command, filters + chain.Length - 1, Math.Max(0, chainEnd - filters - chain.Length + 1)) is { Success: true } own)
                {
                    width = Math.Min(width, int.Parse(own.Groups[1].Value, CultureInfo.InvariantCulture));
                    height = Math.Min(height, int.Parse(own.Groups[2].Value, CultureInfo.InvariantCulture));
                }
                target = YouTubeDirectQualityPolicy.Quality(width, height);
                size = Size(":");
                if (command.Contains(chain + "scale=" + size + ",", StringComparison.Ordinal)) return command;
                var scaled = command.Insert(filters + chain.Length, "scale=" + size + ",");
                return scaled.Replace(quotedInput, "-reinit_filter 0 " + quotedInput, StringComparison.Ordinal);
            }
            if (encoder is not ("libx264" or "libx265")) { mode = "encoder " + encoder; return null; }
            mode = "software" + memory;
            target = YouTubeDirectQualityPolicy.Quality(width, height);
            string codec = "-c:v:0 " + encoder;
            int at = command.IndexOf(codec, input, StringComparison.Ordinal);
            if (at < 0) return null;
            string option = " -s:v:0 " + Size("x");
            if (command.Contains(option, StringComparison.Ordinal)) return command;
            return command.Insert(at + codec.Length, option);
        }

        private static string? HardwareDecoded(string command, string head, int input, int width, int height, out string mode, out int target)
        {
            target = YouTubeDirectQualityPolicy.Quality(width, height);
            // VAAPI tested on AMD (scale_vaapi). CUDA (scale_cuda) takes the same
            // w/h options in Emby's ffmpeg (checked with "ffmpeg -h filter=…"),
            // untested on real hardware. Not QSV: at a size change ffmpeg builds
            // the chain anew, and Intel's encoder refuses its pictures if the pool
            // it was opened with has a fixed size (ff_qsv_find_surface_idx): always
            // in Emby 4.10's ffmpeg, in 4.11's with an Intel runtime before 2.9 or
            // with captions. The first switch would end the transcode, and again
            // after every restart.
            string? api = null;
            foreach (var candidate in new[] { "vaapi", "cuda" })
                if ((head.Contains("-hwaccel:v:0 " + candidate, StringComparison.Ordinal) || head.Contains("-hwaccel " + candidate, StringComparison.Ordinal))
                    && (head.Contains("-hwaccel_output_format:v:0 " + candidate, StringComparison.Ordinal) || head.Contains("-hwaccel_output_format " + candidate, StringComparison.Ordinal)))
                    api = candidate;
            string encoder = Argument(command, "-c:v:0 ", input), decoder = Argument(head, "-c:v:0 ", 0);
            // NVIDIA's cuvid decoders (Emby takes vp9_cuvid for VP9) keep the pool
            // of the first size and give up at a bigger one ("AVHWFramesContext is
            // already initialized"). "h264 -hwaccel cuda" opens a new pool.
            if (decoder.EndsWith("_cuvid", StringComparison.Ordinal)) { mode = "decoder " + decoder; return null; }
            mode = (Argument(head, "-hwaccel:v:0 ", 0) is { Length: > 0 } accel ? accel : "hardware") + " decoding, " + encoder;
            bool encoderMatches = api switch
            {
                "vaapi" => encoder is "h264_vaapi" or "hevc_vaapi",
                "cuda" => encoder is "h264_nvenc" or "hevc_nvenc",
                _ => false
            };
            if (api == null || !encoderMatches) return null;
            string scaler = "scale_" + api;
            int filters = command.IndexOf("-filter_complex \"", StringComparison.Ordinal);
            if (filters < 0)
                return HardwareChain(command, api, scaler, encoder, input, width, height, out mode, out target);
            int name = filters + Prefix.Length + scaler.Length;
            if (string.CompareOrdinal(command, filters, Prefix + scaler, 0, Prefix.Length + scaler.Length) != 0
                || name >= command.Length || command[name] is not ('@' or '=' or ',' or '[' or '"'))
            { mode = api + " decoding, filter chain"; return null; }
            // Optional instance label (scale_vaapi@f3), then optional parameters.
            int at = name;
            if (at < command.Length && command[at] == '@') while (at < command.Length && (char.IsLetterOrDigit(command[at]) || command[at] == '@')) at++;
            int end = command.IndexOfAny(new[] { ',', '[', ';', '"' }, at);
            if (end < 0) { mode = api + " decoding, filter chain"; return null; }
            string parameters = at < end && command[at] == '=' ? command.Substring(at + 1, end - at - 1) : "";
            var items = parameters.Split(':', StringSplitOptions.RemoveEmptyEntries);
            mode = api == "vaapi" ? "vaapi decoding" : api + " decoding (untested)";
            string adjusted;
            string? Option(string name) => items.FirstOrDefault(p => p.StartsWith(name[..1] + "=", StringComparison.Ordinal)
                || p.StartsWith(name + "=", StringComparison.Ordinal))?.Split('=', 2)[1];
            if (Option("width") is { } ownWidth && Option("height") is { } ownHeight)
            {
                // Emby already scales to its own output size (client or bitrate
                // limit): keep it; the switch only needs -noautoscale then.
                adjusted = command;
                if (int.TryParse(ownWidth, NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                    && int.TryParse(ownHeight, NumberStyles.None, CultureInfo.InvariantCulture, out var h))
                    target = Math.Min(target, YouTubeDirectQualityPolicy.Quality(w, h));
            }
            else
            {
                string sized = "=w=" + width.ToString(CultureInfo.InvariantCulture) + ":h=" + height.ToString(CultureInfo.InvariantCulture)
                    + string.Concat(items.Select(p => ":" + p));
                adjusted = command.Substring(0, at) + sized + command.Substring(end);
            }
            string codec = "-c:v:0 " + encoder;
            int encoderAt = adjusted.IndexOf(codec, input, StringComparison.Ordinal);
            if (encoderAt < 0) return null;
            if (adjusted.LastIndexOf("-noautoscale", encoderAt, StringComparison.Ordinal) < input)
                adjusted = adjusted.Insert(encoderAt, "-noautoscale ");
            return adjusted;
        }

        // GPU decoding without any filter (live 16.12.: Emby 4.11.0.20 maps
        // 0:0 straight into h264_vaapi when nothing needs converting): add the
        // GPU scaler with the fixed size as a labelled chain, the same shape
        // Emby builds when it scales (tested through Elias' ladder wrapper:
        // VP9 1080p60 1.61x, AVC 2.19x).
        private static string? HardwareChain(string command, string api, string scaler, string encoder, int input,
            int width, int height, out string mode, out int target)
        {
            target = YouTubeDirectQualityPolicy.Quality(width, height);
            mode = api == "vaapi" ? "vaapi decoding, own chain" : api + " decoding, own chain (untested)";
            const string map = " -map 0:0 ";
            int at = command.IndexOf(map, input, StringComparison.Ordinal);
            string codec = "-c:v:0 " + encoder;
            if (at < 0 || command.IndexOf(map, at + 1, StringComparison.Ordinal) >= 0
                || command.IndexOf(codec, at, StringComparison.Ordinal) < 0
                || command.Contains("-vf ", StringComparison.Ordinal) || command.Contains("-filter:v", StringComparison.Ordinal))
            { mode = api + " decoding, no chain"; return null; }
            string size = "w=" + width.ToString(CultureInfo.InvariantCulture) + ":h=" + height.ToString(CultureInfo.InvariantCulture);
            string chain = scaler + "@yt=" + size + (api == "vaapi" ? ":format=nv12" : "");
            var adjusted = command.Substring(0, at) + " -filter_complex \"[0:0]" + chain + "[yt_out0]\" -map [yt_out0] "
                + command.Substring(at + map.Length);
            int encoderAt = adjusted.IndexOf(codec, input, StringComparison.Ordinal);
            return adjusted.Insert(encoderAt, "-noautoscale ");
        }

        private const string Prefix = "-filter_complex \"[0:0]";

        private static string Argument(string command, string name, int from)
        {
            int at = command.IndexOf(name, from, StringComparison.Ordinal);
            if (at < 0) return "";
            int start = at + name.Length, end = command.IndexOf(' ', start);
            return end < 0 ? command.Substring(start) : command.Substring(start, end - start);
        }
    }
}
