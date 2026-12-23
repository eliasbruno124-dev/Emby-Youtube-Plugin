using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using System.Collections;
using System.Reflection;

namespace Emby.YouTubePlugin
{
    internal static class YouTubeSubtitleDelivery
    {
        private const string SourcePrefix = "youtube-direct-";
        private static readonly MethodInfo Clone = typeof(object).GetMethod(
            "MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static volatile bool _installed;
        private static InputBinding? _input;
        private static RenderBinding? _render;
        private static PatternBinding? _pattern;
        private sealed record InputBinding(PropertyInfo Inputs, PropertyInfo Input0, PropertyInfo Url,
            PropertyInfo Subtitles0, PropertyInfo IsExternal, PropertyInfo SubtitlePath);
        private sealed record RenderBinding(MethodInfo EnsureSoftware, MethodInfo Legacy,
            PropertyInfo Steps, PropertyInfo Demand, PropertyInfo InHardware,
            PropertyInfo? ForceStyle, PropertyInfo? FontFolder);
        private sealed record PatternBinding(MethodInfo Setup, FieldInfo Item, PropertyInfo Config, PropertyInfo Pattern,
            object Software, Type Demand);

        // The caller must already have established an owned direct YouTube
        // request. This changes delivery, never the user's selected index/Off.
        // Native rendering is a compatibility workaround for clients that fetch
        // external VTT successfully but do not display it, not a renderer diagnosis.
        internal static void PreferNativeRendering(object requestDto)
        {
            if (!_installed || requestDto == null) return;
            var property = requestDto.GetType().GetProperty("DeviceProfile", BindingFlags.Public | BindingFlags.Instance);
            if (property?.CanRead != true || !property.CanWrite || property.GetIndexParameters().Length != 0
                || property.GetValue(requestDto) is not DeviceProfile profile)
                return;

            // Copy the profile rather than modifying shared client capabilities.
            // Remove alternate External/Hls conversion routes as well: merely
            // changing a vtt entry leaves e.g. External/ass eligible for conversion.
            // Direct YouTube caption inventory contains only verified text VTT.
            var local = (DeviceProfile)Clone.Invoke(profile, null)!;
            local.SubtitleProfiles = NativeProfiles();
            property.SetValue(requestDto, local);
        }

        // GET/null-profile requests resolve their device profile inside Emby.
        // Guard the exact native negotiation boundary as well, without changing
        // the shared profile or any caller's array in place.
        internal static int Install(object harmony, Type harmonyMethodType)
        {
            try
            {
                _installed = false;
                // Bound by shape, not by version: Emby 4.11.0.18+ moved the
                // demand/codec types into Emby.MediaEncoding.Model and
                // obfuscates private method names and some builder types.
                // Every binding must be unique, otherwise native rendering
                // stays off and external subtitle delivery remains.
                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var target = typeof(StreamBuilder).GetMethod("GetSubtitleStreams", BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(MediaSourceInfo), typeof(List<MediaStream>), typeof(int?), typeof(SubtitleProfile[]),
                        typeof(PlayMethod), typeof(EncodingContext), typeof(string), typeof(string), typeof(string), typeof(int) }, null);
                if (target?.ReturnType != typeof(RequestedStreamInfo[])) return 0;
                var patch = harmony.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .SingleOrDefault(method => method.Name == "Patch" && method.GetParameters() is var parameters
                        && parameters.Length >= 3 && parameters[0].ParameterType == typeof(MethodBase)
                        && parameters.Any(parameter => parameter.Name == "prefix"));
                if (patch == null) return 0;
                var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(assembly => assembly.GetName().Name is string name && (name.StartsWith("Emby.", StringComparison.Ordinal)
                        || name.StartsWith("MediaBrowser.", StringComparison.Ordinal))).ToArray();
                Type[] Exported(Assembly assembly)
                {
                    try { return assembly.GetExportedTypes(); }
                    catch (Exception error) when (error is not OutOfMemoryException) { return Array.Empty<Type>(); }
                }
                // Full name first; otherwise the single public type of that
                // simple name (the namespace moved in 4.11.0.18).
                Type Find(string name)
                {
                    var exact = assemblies.Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);
                    if (exact != null) return exact;
                    var simple = name.Substring(name.LastIndexOf('.') + 1);
                    var matches = assemblies.SelectMany(Exported).Where(type => type.Name == simple).Distinct().ToArray();
                    return matches.Length == 1 ? matches[0] : throw new InvalidOperationException();
                }
                MethodInfo Single(IEnumerable<MethodInfo> candidates, string preferred)
                {
                    var list = candidates.ToArray();
                    var named = list.Where(method => method.Name == preferred).ToArray();
                    if (named.Length == 1) return named[0];
                    return list.Length == 1 ? list[0] : throw new InvalidOperationException();
                }
                bool Shape(MethodInfo method, params Type[] types)
                    => method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(types);
                var pipeline = Find("Emby.Server.MediaEncoding.Encoder.Pipelines.Video.PipelineBuilderBase");
                var tracking = Find("Emby.Server.MediaEncoding.Encoder.Pipelines.FilterBuilder.StateTrackingFilterBuilder");
                var command = Find("Emby.Ffmpeg.Model.FfmpegCommand");
                var demand = Find("Emby.Server.MediaEncoding.Encoder.Demands.VideoProcessing.SubtitleBurnInDemand");
                var demands = Find("Emby.Server.MediaEncoding.Encoder.Demands.DemandsList");
                var source = Find("Emby.Ffmpeg.Model.Interfaces.ISubtitleStreamSource");
                var declared = pipeline.GetMethods(all | BindingFlags.DeclaredOnly);
                var nativeSource = Single(declared.Where(method => method.ReturnType == source
                    && Shape(method, tracking, command, demand, demands)), "CreateTextSubtitleStreamSource");
                PropertyInfo Property(Type type, string name, Type? expected = null)
                {
                    var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    if (property?.CanRead != true || expected != null && property.PropertyType != expected) throw new InvalidOperationException();
                    return property;
                }
                var first = Property(command, "Input0");
                var inputs = Property(command, "Inputs");
                var subtitles = Property(first.PropertyType, "Subtitles0");
                if (!typeof(IEnumerable).IsAssignableFrom(inputs.PropertyType)
                    || !nativeSource.ReturnType.IsAssignableFrom(subtitles.PropertyType)) throw new InvalidOperationException();
                _input = new InputBinding(inputs, first, Property(first.PropertyType, "Url", typeof(string)), subtitles,
                    Property(demand, "IsExternal", typeof(bool)), Property(demand, "SubtitlePath", typeof(string)));
                MethodInfo Method(Type type, string name, params Type[] types)
                {
                    var method = type.GetMethod(name, all, null, types, null);
                    if (method?.ReturnType != typeof(void)) throw new InvalidOperationException();
                    return method;
                }
                var software = Method(pipeline, "AddSoftwareSubtitleBurnInFilter", command, tracking, demand, demands);
                var legacy = Single(declared.Where(method => method.ReturnType == typeof(void) && !method.IsVirtual
                    && Shape(method, tracking, demand)), "AddLegacySoftwareSubtitleBurnInFilter");
                var plan = Find("Emby.Server.MediaEncoding.Encoder.Pipelines.ProcessingSteps.ProcessingPlan");
                var step = Find("Emby.Server.MediaEncoding.Encoder.Pipelines.ProcessingSteps.ProcessingStep");
                var hardware = Property(step, "WillDoInHardware", typeof(bool));
                var steps = Property(plan, "ProcessingSteps");
                if (!hardware.CanWrite || !typeof(IEnumerable).IsAssignableFrom(steps.PropertyType)) throw new InvalidOperationException();
                PropertyInfo? Optional(string name)
                {
                    var property = demand.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    return property?.PropertyType == typeof(string) && property.CanRead ? property : null;
                }
                var forceStyle = Optional("ForceStyle");
                _render = new RenderBinding(Method(pipeline, "EnsureSoftwareContext", tracking), legacy,
                    steps, Property(step, "Demand"), hardware,
                    forceStyle?.CanWrite == true ? forceStyle : null, Optional("DefaultFontFolder"));
                var pipelineArguments = new[] { plan, demands, command,
                    Find("Emby.Server.MediaEncoding.Codecs.Common.Types.ConfiguredVideoDecoder"),
                    Find("Emby.Server.MediaEncoding.Codecs.Common.Types.ConfiguredVideoEncoder"), tracking };
                // Every concrete video pipeline (Software, VAAPI, NVIDIA,
                // QuickSync, MediaCodec, ...). From 4.11.0.18 on only the
                // software one is found, the others override the method under
                // an obfuscated name; there the GPU setting decides (Pattern).
                Type[] builderTypes;
                try { builderTypes = pipeline.Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException error) { builderTypes = error.Types.Where(type => type != null).ToArray()!; }
                var pipelines = builderTypes.Where(type => type.IsClass && !type.IsAbstract && pipeline.IsAssignableFrom(type))
                    .Select(type => type.GetMethod("SetupVideoProcessing", all | BindingFlags.DeclaredOnly, null, pipelineArguments, null))
                    .Where(method => method != null && method.ReturnType == typeof(void)).Select(method => method!).ToArray();
                if (pipelines.Length == 0 || pipelines.Any(method => method.IsAbstract)
                    || !pipelines.Any(method => method.DeclaringType!.Name == "PipelineBuilderSoftware")) throw new InvalidOperationException();
                _pattern = Pattern(assemblies, pipeline, demands, command, demand);
                EmbyPatchSafety.RequirePatchable(new MethodBase[] { nativeSource, software, target }.Concat(pipelines)
                    .Concat(_pattern == null ? Array.Empty<MethodBase>() : new MethodBase[] { _pattern.Setup }));
                void Add(MethodInfo original, string? prefix, string? postfix)
                {
                    var parameters = patch.GetParameters();
                    var arguments = new object?[parameters.Length];
                    arguments[0] = original;
                    for (var i = 1; i < arguments.Length; i++)
                    {
                        var callbackName = parameters[i].Name == "prefix" ? prefix : parameters[i].Name == "postfix" ? postfix : null;
                        if (callbackName != null) arguments[i] = Activator.CreateInstance(harmonyMethodType,
                            typeof(YouTubeSubtitleDelivery).GetMethod(callbackName, BindingFlags.NonPublic | BindingFlags.Static)!);
                    }
                    patch.Invoke(harmony, arguments);
                }
                Add(nativeSource, nameof(NativeSourcePrefix), nameof(NativeSourcePostfix));
                Add(software, nameof(NativeRenderPrefix), null);
                foreach (var method in pipelines) Add(method, nameof(NativePlanPrefix), null);
                if (_pattern != null) Add(_pattern.Setup, nameof(NativePatternPrefix), null);
                Add(target, nameof(NativeSubtitlePrefix), null);
                _installed = true;
                return 3 + pipelines.Length + (_pattern == null ? 0 : 1);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                YouTubeChannel.LogPublic("[YT] Native subtitle delivery interceptor unavailable (" + error.GetType().Name + ").");
                return 0;
            }
        }

        // Emby 4.11: the hardware pipelines burn captions in the way the GPU's
        // settings say (TextSubtitlePattern) and do not ask the plan. Null on
        // 4.10, where the plan decides.
        private static PatternBinding? Pattern(Assembly[] assemblies, Type pipeline, Type demands, Type command, Type demand)
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var item = assemblies.Select(assembly => assembly.GetType("Emby.MediaEncoding.Hwa.Eval.HwaConfigResultItem", false))
                .FirstOrDefault(type => type != null);
            var setup = pipeline.GetMethod("SetupVideoPipeline", all, null, new[] { demands, command }, null);
            var fields = pipeline.GetFields(all | BindingFlags.DeclaredOnly).Where(field => field.FieldType == item).ToArray();
            var config = item?.GetProperty("GpuConfig", BindingFlags.Public | BindingFlags.Instance);
            var pattern = config?.PropertyType.GetProperty("TextSubtitlePattern", BindingFlags.Public | BindingFlags.Instance);
            if (setup?.ReturnType != typeof(void) || fields.Length != 1 || config?.CanRead != true || !config.CanWrite
                || pattern?.CanWrite != true || !pattern.PropertyType.IsEnum || !typeof(IDictionary).IsAssignableFrom(demands)
                || !Enum.TryParse(pattern.PropertyType, "SoftwareClassic", out var software)) return null;
            return new PatternBinding(setup, fields[0], config, pattern, software!, demand);
        }

        private static void NativeSubtitlePrefix(MediaSourceInfo __0, ref SubtitleProfile[] __3, PlayMethod __4, EncodingContext __5)
        {
            if (!_installed || __4 != PlayMethod.Transcode || __5 != EncodingContext.Streaming
                || __0?.Id == null || !__0.Id.StartsWith(SourcePrefix, StringComparison.Ordinal)
                || __0.Id.Length != SourcePrefix.Length + 11
                || !__0.Id.Substring(SourcePrefix.Length).All(YouTubeDirectPlayback.IsVideoIdCharacter)) return;
            try
            {
                if (__0.Protocol == MediaProtocol.Http)
                    YouTubeDirectPlayback.RequireOwnedMediaUri(__0.Path);
                else if (__0.Protocol == MediaProtocol.File && string.Equals(__0.Container, "hls", StringComparison.OrdinalIgnoreCase))
                    YouTubeDirectPlayback.RequireOwnedManifestPath(__0.Path);
                else return;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return; }
            __3 = NativeProfiles();
        }

        private static void NativeSourcePrefix(object __1, object __2, out int __state)
        {
            __state = -1;
            var binding = _input;
            if (!_installed || binding == null) return;
            try
            {
                if (!IsOwnedCaptionCommand(__1, __2)) return;
                __state = ((IEnumerable)binding.Inputs.GetValue(__1)!).Cast<object>().Count();
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }

        private static void NativeSourcePostfix(object __1, object __2, int __state, ref object? __result)
        {
            var binding = _input;
            if (__state < 0 || binding == null) return;
            // Emby 4.10.2 adds the correct external subtitle input, then returns
            // Inputs[1].Subtitles0. A separate audio input already occupies that
            // slot. Select only this call's newly added matching caption input;
            // never assume the last input or alter any audio/input options.
            var path = binding.SubtitlePath.GetValue(__2) as string;
            var matches = ((IEnumerable)binding.Inputs.GetValue(__1)!).Cast<object>().Skip(__state)
                .Where(input => string.Equals(binding.Url.GetValue(input) as string, path, StringComparison.Ordinal))
                .Select(input => binding.Subtitles0.GetValue(input)).Where(stream => stream != null).Take(2).ToArray();
            if (matches.Length == 1) __result = matches[0];
        }

        private static void NativePlanPrefix(object __0, object __2)
        {
            var binding = _render;
            if (!_installed || binding == null) return;
            foreach (var step in (IEnumerable)binding.Steps.GetValue(__0)!)
            {
                var demand = binding.Demand.GetValue(step);
                if (demand != null && IsOwnedCaptionCommand(__2, demand))
                    binding.InHardware.SetValue(step, false);
            }
        }

        // The pipeline belongs to this one command, its configuration to all of
        // them, so it gets a copy that burns captions in on the CPU. On the GPU
        // they come in as a stream of their own: after a seek the first 9 to 18
        // captions are missing, and with Emby's default for AMD the video also
        // ends early (shortest=1). The driver of a Radeon 680M cannot overlay at
        // all, there ffmpeg stops at once.
        private static void NativePatternPrefix(object __instance, object __0, object __1)
        {
            var binding = _pattern;
            if (!_installed || binding == null) return;
            try
            {
                if (((IDictionary)__0)[binding.Demand] is not object demand || !IsOwnedCaptionCommand(__1, demand)
                    || binding.Item.GetValue(__instance) is not object item || binding.Config.GetValue(item) is not object config) return;
                config = Clone.Invoke(config, null)!;
                binding.Pattern.SetValue(config, binding.Software);
                item = Clone.Invoke(item, null)!;
                binding.Config.SetValue(item, config);
                binding.Item.SetValue(__instance, item);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }

        private static bool NativeRenderPrefix(object __instance, object __0, object __1, object __2)
        {
            var binding = _render;
            if (!_installed || binding == null || !IsOwnedCaptionCommand(__0, __2)) return true;
            // Keep native hardware download/state tracking and native timestamp
            // handling. Only the text renderer changes to Emby's libass path;
            // the native pipeline still uploads again for hardware encoding.
            binding.EnsureSoftware.Invoke(__instance, new[] { __1 });
            ApplyFont(binding, __2);
            binding.Legacy.Invoke(__instance, new[] { __1, __2 });
            return false;
        }

        // The Emby image has no system fonts, only Emby's font folder
        // (GoNotoKurrent.ttf). libass looks for the default style's Arial,
        // finds no fallback without fontconfig and draws nothing: the filter
        // runs, the picture shows no text. Name the folder's own font in the
        // style unless one is already set.
        private static void ApplyFont(RenderBinding binding, object demand)
        {
            try
            {
                if (binding.ForceStyle == null || binding.FontFolder == null) return;
                var family = FontFamily(binding.FontFolder.GetValue(demand) as string);
                if (family == null) return;
                var style = binding.ForceStyle.GetValue(demand) as string;
                if (style?.IndexOf("FontName=", StringComparison.OrdinalIgnoreCase) >= 0) return;
                binding.ForceStyle.SetValue(demand, string.IsNullOrEmpty(style) ? "FontName=" + family : style + ",FontName=" + family);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Families = new(StringComparer.Ordinal);

        private static string? FontFamily(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            return Families.GetOrAdd(folder, path =>
            {
                try
                {
                    if (!Directory.Exists(path)) return null;
                    foreach (var file in Directory.EnumerateFiles(path).OrderBy(name => name, StringComparer.Ordinal))
                    {
                        var extension = Path.GetExtension(file);
                        if (!extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                            && !extension.Equals(".otf", StringComparison.OrdinalIgnoreCase)) continue;
                        var name = ReadFamily(file);
                        if (!string.IsNullOrWhiteSpace(name) && name.All(c => !char.IsControl(c) && c is not (',' or '\'' or ':' or '\\' or '=')))
                            return name;
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException) { }
                return null;
            });
        }

        // Family name (name ID 1) from an OpenType/TrueType 'name' table.
        private static string? ReadFamily(string file)
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length < 12 || info.Length > 64 * 1024 * 1024) return null;
            var data = File.ReadAllBytes(file);
            int U16(int at) => at + 2 <= data.Length ? data[at] << 8 | data[at + 1] : throw new InvalidDataException();
            long U32(int at) => (long)U16(at) << 16 | (uint)U16(at + 2);
            int tables = U16(4);
            for (int i = 0; i < tables; i++)
            {
                int record = 12 + 16 * i;
                if (data[record] != 'n' || data[record + 1] != 'a' || data[record + 2] != 'm' || data[record + 3] != 'e') continue;
                int table = checked((int)U32(record + 8));
                int count = U16(table + 2), strings = table + U16(table + 4);
                string? mac = null;
                for (int j = 0; j < count; j++)
                {
                    int entry = table + 6 + 12 * j;
                    int platform = U16(entry), id = U16(entry + 6), length = U16(entry + 8), offset = strings + U16(entry + 10);
                    if (id != 1 || offset + length > data.Length) continue;
                    if (platform == 3 || platform == 0) return System.Text.Encoding.BigEndianUnicode.GetString(data, offset, length);
                    if (platform == 1) mac ??= System.Text.Encoding.Latin1.GetString(data, offset, length);
                }
                return mac;
            }
            return null;
        }

        private static bool IsOwnedCaptionCommand(object command, object demand)
        {
            var binding = _input;
            if (binding == null || !binding.IsExternal.DeclaringType!.IsInstanceOfType(demand)) return false;
            try
            {
                if (binding.IsExternal.GetValue(demand) is not true
                    || binding.Input0.GetValue(command) is not object first
                    || binding.Url.GetValue(first) is not string primary
                    || binding.SubtitlePath.GetValue(demand) is not string caption
                    || !IsOwnedCaptionPath(caption)) return false;
                if (Uri.TryCreate(primary, UriKind.Absolute, out var uri) && uri.Scheme == "http")
                    YouTubeDirectPlayback.RequireOwnedMediaUri(primary);
                else YouTubeDirectPlayback.RequireOwnedManifestPath(primary);
                return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        }

        private static bool IsOwnedCaptionPath(string path)
        {
            if (string.IsNullOrWhiteSpace(Plugin.CachePath) || !Path.IsPathRooted(path)) return false;
            var root = Path.GetFullPath(Path.Combine(Plugin.CachePath, "direct-captions-v1"));
            var full = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetDirectoryName(full), root, comparison)) return false;
            var name = Path.GetFileName(full);
            if (name.Length != 151 || !name.StartsWith("ytcap-", StringComparison.Ordinal)
                || !name.EndsWith(".vtt", StringComparison.Ordinal) || name[17] != '-' || name[82] != '-'
                || !name.Substring(6, 11).All(YouTubeDirectPlayback.IsVideoIdCharacter)
                || !name.Substring(18, 64).All(IsHex) || !name.Substring(83, 64).All(IsHex)) return false;
            var directory = new DirectoryInfo(root);
            var file = new FileInfo(full);
            return directory.Exists && directory.LinkTarget == null && file.Exists && file.LinkTarget == null
                && file.Length is > 0 and <= 2 * 1024 * 1024;
        }

        private static bool IsHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

        private static SubtitleProfile[] NativeProfiles() => new[]
        {
            new SubtitleProfile { Format = "vtt", Method = SubtitleDeliveryMethod.Encode },
            new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.Encode }
        };
    }
}
