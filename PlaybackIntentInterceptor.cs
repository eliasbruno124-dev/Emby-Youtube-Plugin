using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Services;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    // What the client asked Emby to do immediately before playback starts.
    // StartTimeTicks == 0 means "play from beginning"; a larger value means resume.
    internal sealed record PlaybackIntent(
        string ItemId,
        string UserId,
        string DeviceId,
        long StartTimeTicks,
        DateTime CapturedUtc);

    internal sealed record PlaybackInfoPatchContext(
        string ItemId,
        string Client,
        string DeviceName,
        string UserAgent,
        string IpAddress,
        string MaxStreamingBitrate,
        long StartTimeTicks,
        bool HasStartTimeTicks,
        bool IsPlayback,
        bool IsLikelyIos,
        bool IsLikelyNativeAndroid,
        bool IsLikelyNativeTheater);

    internal sealed record PlaybackInfoNormalizationResult(
        int Changed,
        int NativeDirectPlayDisabled);

    // Captures PlaybackInfo requests server-side. Every normal Emby client goes
    // through this endpoint before playback, so this avoids client JS and log parsing.
    internal static class PlaybackIntentInterceptor
    {
        private const string HarmonyId = "emby.youtubeplugin.playback-intent";
        private static readonly TimeSpan IntentTtl = TimeSpan.FromSeconds(30);
        private static readonly Regex YouTubeVideoIdRegex = new(
            @"(?:youtube\.com/watch\?v=|youtu\.be/|/vi/|[?&]v=)([A-Za-z0-9_-]{6,})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly ConcurrentDictionary<string, PlaybackIntent> Intents = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();
        private static object? _harmony;
        private static Type? _harmonyType;
        private static DateTime _lastCleanupUtc = DateTime.MinValue;
        private static int _playbackInfoLogsRemaining = 24;
        private static int _mediaSourceNormalizeLogsRemaining = 24;
        private static int _startStampSuppressLogsRemaining = 12;
        private static int _legacyTabletSourceLogsRemaining = 12;
        private static int _requestSubtitleSuppressLogsRemaining = 16;
        private static int _nativeSourceBindingLogsRemaining = 16;
        private static int _initialSubtitleWarningsRemaining = 8;

        internal static void DiscardCapturedIntents()
        {
            lock (Sync) Intents.Clear();
        }

        internal static void Install()
        {
            lock (Sync)
            {
                if (_harmony != null)
                    return;

                try
                {
                    // MediaInfoService is internal to Emby. Looking it up at
                    // runtime lets unsupported Emby versions fall back cleanly.
                    var mediaInfoServiceType = FindLoadedType("Emby.Server.MediaEncoding.Api.MediaInfoService");

                    // Harmony is embedded and loaded by reflection so the plugin
                    // still ships as a single DLL and Emby's type scan stays safe.
                    var harmonyAssembly = EmbeddedDependencyLoader.LoadHarmonyAssembly();
                    var harmonyType = harmonyAssembly?.GetType("HarmonyLib.Harmony", throwOnError: false);
                    var harmonyMethodType = harmonyAssembly?.GetType("HarmonyLib.HarmonyMethod", throwOnError: false);
                    if (harmonyType == null || harmonyMethodType == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Playback intent interceptor disabled; Harmony types not available.");
                        return;
                    }

                    var postfixMethod = typeof(PlaybackIntentInterceptor)
                        .GetMethod(nameof(CapturePlaybackInfoPostfix), BindingFlags.NonPublic | BindingFlags.Static);
                    var prefixMethod = typeof(PlaybackIntentInterceptor)
                        .GetMethod(nameof(SanitizePlaybackInfoPrefix), BindingFlags.NonPublic | BindingFlags.Static);
                    if (postfixMethod == null || prefixMethod == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Playback intent interceptor disabled; patch method missing.");
                        return;
                    }

                    var prefix = Activator.CreateInstance(harmonyMethodType, prefixMethod);
                    var postfix = Activator.CreateInstance(harmonyMethodType, postfixMethod);
                    var harmony = Activator.CreateInstance(harmonyType, HarmonyId);
                    if (harmony == null || prefix == null || postfix == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Playback intent interceptor disabled; Harmony instance could not be created.");
                        return;
                    }

                    // Remember the instance before the first patch: a protected
                    // second target must not leave an orphaned first patch.
                    _harmony = harmony;
                    _harmonyType = harmonyType;
                    var patched = 0;

                    // Independent of PlaybackInfo: without this hook YouTube
                    // Music playlists would never get their videos.
                    if (YouTubeMusicBrowse.Install(harmony, harmonyMethodType) > 0)
                        YouTubeChannel.LogPublic("[YT] YouTube Music playlists load when opened.");

                    // Clients may use GET or POST PlaybackInfo depending on app
                    // and Emby version. Patch both shapes when they exist.
                    // Emby 4.11.0.20 renamed the request DTOs: GET takes
                    // GetPlaybackInfoLegacy, POST takes GetPlaybackInfo.
                    // One that cannot be patched must not take chapters,
                    // trailers and captions below with it.
                    void PatchPlaybackInfo(string method, params string[] requests)
                    {
                        try
                        {
                            if (mediaInfoServiceType != null && PatchPublicMethod(harmony, prefix, postfix, mediaInfoServiceType, method,
                                    requests.Select(request => "Emby.Server.MediaEncoding.Api." + request).ToArray())) patched++;
                        }
                        catch (Exception ex) { YouTubeChannel.LogPublic("[YT] Playback intent patch failed for " + method + ": " + NativeLibC.Describe(ex)); }
                    }
                    PatchPlaybackInfo("Get", "GetPlaybackInfo", "GetPlaybackInfoLegacy");
                    PatchPlaybackInfo("Post", "GetPostedPlaybackInfo", "GetPlaybackInfo");

                    YouTubeChapterDtoInterceptor.Install(harmony, harmonyMethodType);
                    YouTubeTrailers.Install(harmony, harmonyMethodType);
                    var subtitlePatches = YouTubeSubtitleDelivery.Install(harmony, harmonyMethodType);
                    var diagnosticPatches = YouTubeImageDiagnostics.Install(harmony, harmonyMethodType);
                    var presentationPatches = YouTubeVideoPresentation.Install(harmony, harmonyMethodType);
                    YouTubeChannel.LogPublic("[YT] Video presentation installed (" + presentationPatches + " patches).");
                    YouTubeChannel.LogPublic("[YTIMG] Image diagnostics installed (" + diagnosticPatches + " patches).");
                    YouTubeChannel.LogPublic(subtitlePatches > 0
                        ? "[YT] Native subtitle rendering installed (" + subtitlePatches + " patches)."
                        : "[YT] Native subtitle rendering unavailable; external subtitle delivery retained.");
                    YouTubeChannel.LogPublic(patched > 0
                        ? $"[YT] Playback intent interceptor installed ({patched} patches)."
                        : "[YT] Playback intent interceptor disabled; no PlaybackInfo methods matched.");
                }
                catch (Exception ex)
                {
                    YouTubeChannel.LogPublic($"[YT] Playback intent interceptor install failed: {NativeLibC.Describe(ex)}");
                }
            }
        }

        internal static void Uninstall()
        {
            lock (Sync)
            {
                try
                {
                    // Remove only our patch id; other Harmony users in the
                    // process must be left alone.
                    var unpatchAll = _harmonyType?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "UnpatchAll"
                                             && m.GetParameters().Length == 1
                                             && m.GetParameters()[0].ParameterType == typeof(string));
                    unpatchAll?.Invoke(_harmony, new object?[] { HarmonyId });
                    _harmony = null;
                    _harmonyType = null;
                    Intents.Clear();
                }
                catch (Exception ex)
                {
                    YouTubeChannel.LogPublic($"[YT] Playback intent interceptor uninstall failed: {ex.Message}");
                }
            }
        }

        internal static bool TryConsume(string? userId, long itemId, string? deviceId, out PlaybackIntent intent)
        {
            lock (Sync)
                return TryConsumeCore(userId, itemId, deviceId, out intent, out _);
        }

        internal static bool TryConsumeForResume(
            string? userId,
            long itemId,
            string? deviceId,
            out PlaybackIntent intent,
            out bool ambiguous)
        {
            lock (Sync)
                return TryConsumeCore(userId, itemId, deviceId, out intent, out ambiguous);
        }

        private static bool TryConsumeCore(
            string? userId,
            long itemId,
            string? deviceId,
            out PlaybackIntent intent,
            out bool ambiguous)
        {
            // PlaybackStart consumes the intent once. If nothing was captured,
            // the caller should avoid guessing and simply leave playback alone.
            ambiguous = false;
            CleanupExpired();

            var normalizedUserId = Normalize(userId);
            var normalizedItemId = itemId.ToString(CultureInfo.InvariantCulture);
            var normalizedDeviceId = Normalize(deviceId);

            // Without a device identifier, two simultaneous requests for the
            // same item are ambiguous. Do not borrow another player's start.
            if (string.IsNullOrEmpty(normalizedDeviceId)
                && Intents.Values.Where(candidate =>
                        string.Equals(candidate.UserId, normalizedUserId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(candidate.ItemId, normalizedItemId, StringComparison.OrdinalIgnoreCase)
                        && DateTime.UtcNow - candidate.CapturedUtc <= IntentTtl)
                    .Distinct().Take(2).Count() > 1)
            {
                ambiguous = true;
                intent = default!;
                return false;
            }

            if (TryConsumeKey(MakeKey(normalizedUserId, normalizedItemId, normalizedDeviceId), out intent))
                return true;

            if (TryConsumeCompatibleKey(
                    MakeKey(normalizedUserId, normalizedItemId, string.Empty),
                    normalizedDeviceId,
                    out intent))
                return true;

            // Some clients omit or rename device ids between PlaybackInfo and
            // PlaybackStart. A fresh same-user/same-item intent is still safe.
            foreach (var kvp in Intents.ToArray())
            {
                var candidate = kvp.Value;
                if (!string.Equals(candidate.UserId, normalizedUserId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(candidate.ItemId, normalizedItemId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(normalizedDeviceId)
                    && !string.IsNullOrEmpty(candidate.DeviceId)
                    && !string.Equals(candidate.DeviceId, normalizedDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryConsumeKey(kvp.Key, out intent))
                    return true;
            }

            intent = default!;
            return false;
        }

        private static bool TryConsumeKey(string key, out PlaybackIntent intent)
        {
            if (Intents.TryRemove(key, out intent!)
                && DateTime.UtcNow - intent.CapturedUtc <= IntentTtl)
            {
                RemoveIntentAliases(intent);
                return true;
            }

            intent = default!;
            return false;
        }

        private static void RemoveIntentAliases(PlaybackIntent consumed)
        {
            foreach (var pair in Intents)
            {
                if (ReferenceEquals(pair.Value, consumed))
                    Intents.TryRemove(pair);
            }
        }

        private static bool PatchPublicMethod(
            object harmony,
            object prefix,
            object postfix,
            Type serviceType,
            string methodName,
            params string[] requestTypeNames)
        {
            foreach (var requestTypeName in requestTypeNames)
            {
                var requestType = serviceType.Assembly.GetType(requestTypeName, throwOnError: false);
                var method = requestType == null ? null : serviceType.GetMethod(
                    methodName,
                    BindingFlags.Public | BindingFlags.Instance,
                    binder: null,
                    types: new[] { requestType },
                    modifiers: null);
                if (method == null)
                    continue;

                InvokeHarmonyPatch(harmony, method, prefix, postfix);
                return true;
            }

            // Only now: a name that one Emby version lacks is normal while another one matches.
            YouTubeChannel.LogPublic($"[YT] Playback intent patch missing: no known request type for {serviceType.FullName}.{methodName}.");
            return false;
        }

        private static void InvokeHarmonyPatch(object harmony, MethodInfo original, object prefix, object postfix)
        {
            EmbyPatchSafety.RequirePatchable(new[] { original });
            var patchMethod = harmony.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "Patch")
                        return false;

                    var parameters = m.GetParameters();
                    return parameters.Length >= 3
                           && typeof(MethodBase).IsAssignableFrom(parameters[0].ParameterType)
                           && parameters.Any(p => string.Equals(p.Name, "prefix", StringComparison.OrdinalIgnoreCase))
                           && parameters.Any(p => string.Equals(p.Name, "postfix", StringComparison.OrdinalIgnoreCase));
                });

            if (patchMethod == null)
                throw new MissingMethodException(harmony.GetType().FullName, "Patch");

            var patchParameters = patchMethod.GetParameters();
            var args = new object?[patchParameters.Length];
            args[0] = original;
            for (var i = 1; i < patchParameters.Length; i++)
            {
                if (string.Equals(patchParameters[i].Name, "prefix", StringComparison.OrdinalIgnoreCase))
                    args[i] = prefix;
                else if (string.Equals(patchParameters[i].Name, "postfix", StringComparison.OrdinalIgnoreCase))
                    args[i] = postfix;
                else
                    args[i] = null;
            }

            patchMethod.Invoke(harmony, args);
        }

        private static Type? FindLoadedType(string fullName)
        {
            // MediaInfoService lives in Emby's assemblies, not in this plugin.
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? type = null;
                try
                {
                    type = assembly.GetType(fullName, throwOnError: false);
                }
                catch
                {
                    // Ignore assemblies that cannot be inspected.
                }

                if (type != null)
                    return type;
            }

            return Type.GetType(fullName, throwOnError: false);
        }

        private static void SanitizePlaybackInfoPrefix(object __instance, object __0)
        {
            try
            {
                SanitizeYouTubePlaybackInfoRequest(__instance, __0);
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] PlaybackInfo request sanitize failed: {ex.Message}");
            }
        }

        private static void PreferNativeYouTubeAudio(object requestDto)
        {
            var property = requestDto.GetType().GetProperty("DeviceProfile", BindingFlags.Public | BindingFlags.Instance);
            if (property?.CanWrite != true || property.GetValue(requestDto) is not DeviceProfile profile
                || profile.TranscodingProfiles == null) return;
            TranscodingProfile[]? changed = null;
            var clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
            for (var i = 0; i < profile.TranscodingProfiles.Length; i++)
            {
                var candidate = profile.TranscodingProfiles[i];
                if (candidate == null || candidate.Type != DlnaProfileType.Video
                    || !string.Equals(candidate.Context.ToString(), "Streaming", StringComparison.Ordinal)
                    || !string.Equals(candidate.Protocol, "hls", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(candidate.AudioCodec)) continue;
                var codecs = candidate.AudioCodec.Split(',').Select(c => c.Trim()).ToArray();
                if (codecs.Any(c => c.Length == 0)) continue;
                var index = Array.FindIndex(codecs, c => string.Equals(c, "aac", StringComparison.OrdinalIgnoreCase));
                if (index < 1) continue;
                changed ??= (TranscodingProfile[])profile.TranscodingProfiles.Clone();
                var copy = (TranscodingProfile)clone.Invoke(candidate, null)!;
                copy.AudioCodec = string.Join(",", new[] { codecs[index] }.Concat(codecs.Take(index)).Concat(codecs.Skip(index + 1)));
                changed[i] = copy;
            }
            if (changed == null) return;
            // Emby can choose audio before assigning the encoding state's source,
            // when our source-guarded codec hook cannot apply. Clone each changed
            // layer; other codec conditions, limits and fields remain unchanged.
            var local = (DeviceProfile)clone.Invoke(profile, null)!;
            local.TranscodingProfiles = changed;
            property.SetValue(requestDto, local);
        }

        private static void SanitizeYouTubePlaybackInfoRequest(object service, object requestDto)
        {
            if (YouTubeDirectPlayback.Enabled)
            {
                // Keep every direct source on Emby's server-owned timeline.
                // The original.hls path otherwise exposes an upstream master
                // without the requested start offset or native subtitle map.
                // Start/audio/subtitle selection and output bitrate stay native.
                // The client and main Emby settings own the output budget.
                var directItemId = Normalize(GetStringProperty(requestDto, "Id"));
                var directVideoId = TryResolveYouTubeVideoId(directItemId);
                if (!string.IsNullOrEmpty(directVideoId))
                {
                    SetBoolProperty(requestDto, "AllowVideoStreamCopy", false);
                    SetBoolProperty(requestDto, "EnableDirectPlay", false);
                    SetBoolProperty(requestDto, "EnableDirectStream", false);
                    var directQuery = GetServiceRequest(service)?.QueryString;
                    // Emby applies requested track indices only to the matching
                    // source. Starts and track changes can omit MediaSourceId; without it
                    // even explicit Off falls back to the account's language
                    // preference. Bind that missing identity before negotiation,
                    // not by changing the displayed default after URL creation.
                    var sourceId = YouTubeDirectPlayback.SourceId(directVideoId);
                    var requestedSourceId = GetStringProperty(requestDto, "MediaSourceId");
                    var querySourceId = directQuery?["MediaSourceId"];
                    if (string.IsNullOrWhiteSpace(requestedSourceId)
                        && (string.IsNullOrWhiteSpace(querySourceId)
                            || string.Equals(querySourceId, sourceId, StringComparison.OrdinalIgnoreCase)))
                    {
                        SetStringProperty(requestDto, "MediaSourceId", sourceId);
                        TrySetRequestCollectionValue(directQuery, "MediaSourceId", sourceId);
                        if (string.Equals(GetStringProperty(requestDto, "MediaSourceId"), sourceId, StringComparison.Ordinal)
                            && System.Threading.Interlocked.Decrement(ref _nativeSourceBindingLogsRemaining) >= 0)
                            YouTubeChannel.LogPublic("[YT] Native source identity bound before track negotiation ("
                                + (IsNewNativePlayback(requestDto, GetServiceRequest(service)) ? "new playback" : "continuation") + ").");
                    }
                    TrySetRequestCollectionValue(directQuery, "AllowVideoStreamCopy", "false");
                    TrySetRequestCollectionValue(directQuery, "EnableDirectPlay", "false");
                    TrySetRequestCollectionValue(directQuery, "EnableDirectStream", "false");
                    // Null means Emby's automatic language selection, not Off.
                    // Clients also send positive indices for automatic or
                    // remembered choices. Start every new playback Off, even
                    // when the client supplied one. Once playback is running,
                    // CurrentPlaySessionId distinguishes a manual track switch
                    // or seek/quality change; leave that selection untouched.
                    if (IsNewNativePlayback(requestDto, GetServiceRequest(service)))
                    {
                        SetNullableIntProperty(requestDto, "SubtitleStreamIndex", -1);
                        TrySetRequestCollectionValue(directQuery, "SubtitleStreamIndex", "-1");
                    }
                    PreferNativeYouTubeAudio(requestDto);
                    YouTubeSubtitleDelivery.PreferNativeRendering(requestDto);
                }
                return;
            }
            var serviceRequest = GetServiceRequest(service);
            var itemId = Normalize(GetStringProperty(requestDto, "Id"));
            if (string.IsNullOrEmpty(itemId))
                return;

            var videoId = TryResolveYouTubeVideoId(itemId);
            if (string.IsNullOrEmpty(videoId))
                return;

            // Emby may carry an old resume position on a persisted live item.
            // Clear the request value before its normal playback pipeline sees
            // it; the postfix already avoids adding our own URL start stamp.
            if (IsYouTubeLiveItem(itemId))
            {
                SetNullableLongProperty(requestDto, "StartTimeTicks", 0);
                TrySetRequestCollectionValue(serviceRequest?.QueryString, "StartTimeTicks", "0");
            }

            // A YouTube watch URL exposes neither Emby-managed audio tracks nor
            // subtitle tracks. Remove a client-supplied audio index before Emby
            // builds its response so stale native state cannot select a fake or
            // previously remembered track. Subtitle off remains explicit -1;
            // null is interpreted as automatic selection by some clients.
            var previousAudioDtoValue = TryReadIntProperty(requestDto, "AudioStreamIndex");
            var previousAudioQueryValue = serviceRequest?.QueryString["AudioStreamIndex"];
            var audioDtoChanged = SetNullableIntProperty(requestDto, "AudioStreamIndex", null);
            var audioQueryChanged = TryRemoveRequestCollectionValue(
                serviceRequest?.QueryString,
                "AudioStreamIndex");

            var currentDtoValue = TryReadIntProperty(requestDto, "SubtitleStreamIndex");
            var currentQueryValue = serviceRequest?.QueryString["SubtitleStreamIndex"];
            var dtoChanged = SetNullableIntProperty(requestDto, "SubtitleStreamIndex", -1);
            var queryChanged = TrySetRequestCollectionValue(serviceRequest?.QueryString, "SubtitleStreamIndex", "-1");

            var isNativeAndroidTablet = IsLikelyNativeAndroidTabletRequest(serviceRequest);

            if (audioDtoChanged
                || audioQueryChanged
                || previousAudioDtoValue.HasValue
                || !string.IsNullOrEmpty(previousAudioQueryValue)
                || dtoChanged
                || queryChanged
                || currentDtoValue != -1
                || !string.Equals(currentQueryValue, "-1", StringComparison.Ordinal))
            {
                LogPlaybackInfoSubtitleSuppressed(
                    serviceRequest,
                    itemId,
                    videoId,
                    currentDtoValue,
                    currentQueryValue,
                    dtoChanged,
                    queryChanged,
                    previousAudioDtoValue,
                    previousAudioQueryValue,
                    audioDtoChanged,
                    audioQueryChanged,
                    isNativeAndroidTablet);
            }
        }

        private static bool IsNewNativePlayback(object requestDto, IRequest? request)
        {
            var currentSession = GetStringProperty(requestDto, "CurrentPlaySessionId");
            if (string.IsNullOrWhiteSpace(currentSession))
                currentSession = request?.QueryString["CurrentPlaySessionId"];
            return string.IsNullOrWhiteSpace(currentSession);
        }

        private static void LogPlaybackInfoSubtitleSuppressed(
            IRequest? request,
            string itemId,
            string videoId,
            int? previousDtoValue,
            string? previousQueryValue,
            bool dtoChanged,
            bool queryChanged,
            int? previousAudioDtoValue,
            string? previousAudioQueryValue,
            bool audioDtoChanged,
            bool audioQueryChanged,
            bool isNativeAndroidTablet)
        {
            if (_requestSubtitleSuppressLogsRemaining <= 0)
                return;

            _requestSubtitleSuppressLogsRemaining--;
            var client = GetRequestValue(request, "X-Emby-Client") ?? "unknown";
            var deviceName = GetRequestValue(request, "X-Emby-Device-Name") ?? "unknown";
            var userAgent = request?.UserAgent ?? request?.Headers["User-Agent"] ?? "unknown";
            var previousDtoText = previousDtoValue.HasValue
                ? previousDtoValue.Value.ToString(CultureInfo.InvariantCulture)
                : "null";
            var previousAudioDtoText = previousAudioDtoValue.HasValue
                ? previousAudioDtoValue.Value.ToString(CultureInfo.InvariantCulture)
                : "null";
            var clientKind = isNativeAndroidTablet ? "native Android tablet" : "YouTube client";
            YouTubeChannel.LogPublic(
                $"[YT] PlaybackInfo sanitized stream selection for {clientKind}. Video={videoId}, Item={itemId}, PreviousAudioDto={previousAudioDtoText}, PreviousAudioQuery={previousAudioQueryValue ?? "null"}, AudioDtoChanged={audioDtoChanged}, AudioQueryChanged={audioQueryChanged}, PreviousSubtitleDto={previousDtoText}, PreviousSubtitleQuery={previousQueryValue ?? "null"}, SubtitleDtoChanged={dtoChanged}, SubtitleQueryChanged={queryChanged}, Client={client}, Device={deviceName}, UA={Shorten(userAgent, 160)}.");
        }

        private static string ResolveRequestUserId(IRequest? request, object requestDto)
        {
            var userId = Normalize(GetStringProperty(requestDto, "UserId"));
            if (string.IsNullOrEmpty(userId))
                userId = Normalize(GetRequestValue(request, "UserId"));
            if (string.IsNullOrEmpty(userId))
                userId = Normalize(GetRequestValue(request, "X-Emby-User-Id"));
            if (string.IsNullOrEmpty(userId))
                userId = Normalize(GetRequestValue(request, "X-MediaBrowser-UserId"));
            if (!string.IsNullOrEmpty(userId))
                return userId;

            // Some native clients authenticate PlaybackInfo but omit UserId
            // from both the DTO and query. Their already registered Emby
            // session still carries the user. Only accept an unambiguous user
            // across that device's sessions, so paired web/native sessions work
            // without attaching a shared/reused device to the wrong user.
            var deviceId = Normalize(GetDeviceId(request));
            if (string.IsNullOrEmpty(deviceId))
                return string.Empty;

            var sessionManager = Plugin.ResolveService<ISessionManager>();
            return ResolveUniqueDeviceUserId(sessionManager?.Sessions, deviceId);
        }

        private static string ResolveUniqueDeviceUserId(IEnumerable<SessionInfo>? sessions, string deviceId)
        {
            if (sessions == null || string.IsNullOrEmpty(deviceId))
                return string.Empty;

            string? userId = null;
            long userInternalId = 0;
            foreach (var session in sessions)
            {
                if (!string.Equals(Normalize(session.DeviceId), deviceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Android's web playback and native socket can be separate
                // sessions for one user. Count identities, not sessions; an
                // incomplete or conflicting identity is still fail-closed.
                var candidateUserId = Normalize(session.UserId);
                if (session.UserInternalId <= 0 || string.IsNullOrEmpty(candidateUserId)
                    || userId != null
                       && (!string.Equals(userId, candidateUserId, StringComparison.OrdinalIgnoreCase)
                           || userInternalId != session.UserInternalId))
                {
                    return string.Empty;
                }

                userId = candidateUserId;
                userInternalId = session.UserInternalId;
            }

            return userId ?? string.Empty;
        }

        private static void CapturePlaybackInfoPostfix(object __instance, object __0, ref Task<object> __result)
        {
            try
            {
                if (YouTubeDirectPlayback.Enabled)
                {
                    var itemId = Normalize(GetStringProperty(__0, "Id"));
                    var videoId = TryResolveYouTubeVideoId(itemId);
                    if (!string.IsNullOrEmpty(videoId) && __result != null)
                        __result = RequireDirectPlaybackInfoAsync(__result, videoId, itemId,
                            IsNewNativePlayback(__0, GetServiceRequest(__instance)),
                            TryReadIntProperty(__0, "SubtitleStreamIndex")
                                ?? TryReadInt(GetServiceRequest(__instance)?.QueryString["SubtitleStreamIndex"]),
                            MayEncodeVideo(ResolveRequestUserId(GetServiceRequest(__instance), __0)));
                    return;
                }
                var context = CapturePlaybackInfo(__instance, __0);
                if (context != null && __result != null)
                    __result = PatchYouTubePlaybackInfoAsync(__result, context);
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] Playback intent capture failed: {ex.Message}");
            }
        }

        private static bool MayEncodeVideo(string userId) => userId.Length == 0
            || Plugin.ResolveService<IUserManager>()?.GetUserById(userId)?.Policy.EnableVideoPlaybackTranscoding != false;

        private static async Task<object> RequireDirectPlaybackInfoAsync(Task<object> responseTask, string videoId, string? itemId, bool defaultSubtitlesOff,
            int? subtitleIndex, bool mayEncode)
        {
            var response = await responseTask.ConfigureAwait(false);
            await YouTubeDirectSubtitles.WaitForSelectionAsync(videoId, subtitleIndex).ConfigureAwait(false);
            var verified = YouTubeDirectPlayback.RequireDirectPlaybackInfo(response, videoId);
            // Picture and sound are separate inputs, so the video is always
            // encoded. Emby offers the address also to a user who may not
            // convert video, and answered the first segment with HTTP 500.
            if (!mayEncode && verified is PlaybackInfoResponse { MediaSources: { Length: > 0 } sources } denied
                && sources.All(source => source.MediaStreams.Any(stream => stream.Type == MediaStreamType.Audio && stream.IsExternal)))
            {
                YouTubeChannel.LogPublic("[YT] Playback of " + videoId + " refused: this user may not convert video (Emby user settings).");
                denied.MediaSources = Array.Empty<MediaSourceInfo>();
                denied.ErrorCode = PlaybackErrorCode.NotAllowed;
                return denied;
            }
            if (defaultSubtitlesOff)
                DefaultInitialNativeSubtitlesOff(verified);
            await YouTubeChapterSync.ApplyPlaybackInfoAsync(verified, itemId, videoId).ConfigureAwait(false);
            return verified;
        }

        private static void DefaultInitialNativeSubtitlesOff(object response)
        {
            // Metadata-only GETs do not negotiate a device profile. Keep that
            // initial offer Off, but never disguise an already negotiated URL's
            // real selection: prepared playback is entirely Emby's decision.
            // Clone sources so cached metadata cannot affect another player.
            var property = response.GetType().GetProperty("MediaSources", BindingFlags.Public | BindingFlags.Instance);
            if (property?.GetValue(response) is not IEnumerable original)
                return;
            var clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var sources = original.Cast<object>().OfType<MediaSourceInfo>().Select(source =>
            {
                if (!string.IsNullOrWhiteSpace(source.TranscodingUrl))
                {
                    if (source.DefaultSubtitleStreamIndex is >= 0
                        && System.Threading.Interlocked.Decrement(ref _initialSubtitleWarningsRemaining) >= 0)
                        YouTubeChannel.LogPublic("[YT] Initial native playback unexpectedly selected captions; native result retained for diagnosis.");
                    return source;
                }
                var local = (MediaSourceInfo)clone.Invoke(source, null)!;
                local.DefaultSubtitleStreamIndex = -1;
                return local;
            }).ToArray();
            if (property.CanWrite && property.PropertyType.IsAssignableFrom(typeof(MediaSourceInfo[])))
                property.SetValue(response, sources);
            else if (property.CanWrite && property.PropertyType.IsAssignableFrom(typeof(List<MediaSourceInfo>)))
                property.SetValue(response, sources.ToList());
            else throw new InvalidOperationException("Native subtitle default projection is unavailable.");
        }

        private static PlaybackInfoPatchContext? CapturePlaybackInfo(object service, object requestDto)
        {
            if (YouTubeDirectPlayback.Enabled)
                return null;
            // In Emby 4.9 GET keeps StartTimeTicks in the query string, while
            // POST can carry it directly on the request DTO. Read both.
            var serviceRequest = GetServiceRequest(service);
            var itemId = Normalize(GetStringProperty(requestDto, "Id"));
            var userId = ResolveRequestUserId(serviceRequest, requestDto);
            if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(userId))
                return null;

            var isPlayback = TryReadBoolProperty(requestDto, "IsPlayback")
                ?? TryReadBool(serviceRequest?.QueryString["IsPlayback"])
                ?? true;

            var startTimeTicks = TryReadLongProperty(requestDto, "StartTimeTicks")
                ?? TryReadLong(serviceRequest?.QueryString["StartTimeTicks"]);
            var hasStartTimeTicks = startTimeTicks.HasValue;
            var effectiveStartTimeTicks = startTimeTicks ?? 0;

            if (isPlayback && hasStartTimeTicks)
            {
                LogPlaybackInfoCapture(serviceRequest, itemId, effectiveStartTimeTicks);
                CleanupExpired();

                var deviceId = Normalize(GetDeviceId(serviceRequest));
                var intent = new PlaybackIntent(itemId, userId, deviceId, effectiveStartTimeTicks, DateTime.UtcNow);

                // Store an exact key plus a same-user/item fallback. The short TTL
                // prevents an abandoned click from influencing later playback.
                lock (Sync)
                {
                    Intents[MakeKey(userId, itemId, deviceId)] = intent;

                    if (!string.IsNullOrEmpty(deviceId))
                        Intents[MakeKey(userId, itemId, string.Empty)] = intent;
                }
            }

            var client = GetRequestValue(serviceRequest, "X-Emby-Client") ?? "unknown";
            var deviceName = GetRequestValue(serviceRequest, "X-Emby-Device-Name") ?? "unknown";
            var userAgent = serviceRequest?.UserAgent ?? serviceRequest?.Headers["User-Agent"] ?? "unknown";
            var ipAddress = serviceRequest?.XRealIp
                            ?? serviceRequest?.XForwardedFor
                            ?? serviceRequest?.RemoteIp?.ToString()
                            ?? "unknown";
            var maxBitrate = GetRequestValue(serviceRequest, "MaxStreamingBitrate") ?? "unknown";
            return new PlaybackInfoPatchContext(
                itemId,
                client,
                deviceName,
                userAgent,
                ipAddress,
                maxBitrate,
                effectiveStartTimeTicks,
                hasStartTimeTicks,
                isPlayback,
                IsLikelyIosClient(serviceRequest),
                IsLikelyNativeAndroidClient(serviceRequest),
                IsLikelyNativeTheaterClient(serviceRequest));
        }

        private static void LogPlaybackInfoCapture(IRequest? request, string itemId, long startTimeTicks)
        {
            if (_playbackInfoLogsRemaining <= 0)
                return;

            var isLikelyIos = IsLikelyIosClient(request);
            var isLikelyNativeAndroid = IsLikelyNativeAndroidClient(request);
            var isLikelyNativeTheater = IsLikelyNativeTheaterClient(request);
            if (!isLikelyIos && !isLikelyNativeAndroid && !isLikelyNativeTheater)
                return;

            _playbackInfoLogsRemaining--;
            var client = GetRequestValue(request, "X-Emby-Client");
            var deviceName = GetRequestValue(request, "X-Emby-Device-Name");
            var maxBitrate = GetRequestValue(request, "MaxStreamingBitrate") ?? "unknown";
            var clientKind = isLikelyNativeTheater
                ? "native Theater/Xbox client"
                : isLikelyNativeAndroid
                    ? "native Android client"
                    : "iOS-like client";
            YouTubeChannel.LogPublic(
                $"[YT] PlaybackInfo captured for {clientKind}. Item={itemId}, StartTimeTicks={startTimeTicks}, MaxStreamingBitrate={maxBitrate}, Client={client ?? "unknown"}, Device={deviceName ?? "unknown"}.");
        }

        private static async Task<object> PatchYouTubePlaybackInfoAsync(Task<object> responseTask, PlaybackInfoPatchContext context)
        {
            var response = await responseTask.ConfigureAwait(false);
            if (YouTubeDirectPlayback.Enabled)
            {
                var videoId = TryResolveYouTubeVideoId(context.ItemId);
                return string.IsNullOrEmpty(videoId) ? response : YouTubeDirectPlayback.RequireDirectPlaybackInfo(response, videoId);
            }
            try
            {
                // Resolve the YouTube video id from the library item itself. This
                // is authoritative even when Emby rewrote the media source path
                // for a transcode decision, and it lets us normalize the existing
                // library items whose stored media source isn't a clean watch URL.
                var youTubeVideoId = TryResolveYouTubeVideoId(context.ItemId);
                var normalized = NormalizeYouTubeMediaSources(response, youTubeVideoId, context);
                if (normalized.Changed > 0)
                    LogPlaybackInfoNormalization(context, normalized);

                if (!IsYouTubeLiveItem(context.ItemId)
                    && context.HasStartTimeTicks
                    && context.StartTimeTicks >= TimeSpan.TicksPerSecond * 5)
                {
                    if (ShouldSuppressYouTubeStartStamp(context))
                        LogYouTubeStartStampSuppressed(context);
                    else
                        StampYouTubeStartTime(
                            response,
                            context.StartTimeTicks,
                            includePlayerHints: true);
                }
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] PlaybackInfo YouTube patch failed: {ex.Message}");
            }

            return response;
        }

        private static void LogPlaybackInfoNormalization(PlaybackInfoPatchContext context, PlaybackInfoNormalizationResult result)
        {
            if (_mediaSourceNormalizeLogsRemaining <= 0)
                return;

            _mediaSourceNormalizeLogsRemaining--;
            var clientKind = context.IsLikelyNativeTheater
                ? "native Theater/Xbox client"
                : context.IsLikelyNativeAndroid
                    ? "native Android client"
                : context.IsLikelyIos
                    ? "iOS-like client"
                    : "client";
            var nativePart = result.NativeDirectPlayDisabled > 0
                ? $", NativeDirectPlayDisabled={result.NativeDirectPlayDisabled}"
                : string.Empty;
            YouTubeChannel.LogPublic(
                $"[YT] PlaybackInfo normalized {result.Changed} YouTube media source(s) for {clientKind}{nativePart}. Item={context.ItemId}, IsPlayback={context.IsPlayback}, StartTimeTicks={context.StartTimeTicks}, MaxStreamingBitrate={context.MaxStreamingBitrate}, Client={context.Client}, Device={context.DeviceName}, Ip={context.IpAddress}, UA={Shorten(context.UserAgent, 160)}.");
        }

        private static void StampYouTubeStartTime(
            object? response,
            long startTimeTicks,
            bool includePlayerHints = true)
        {
            var mediaSources = response?.GetType()
                .GetProperty("MediaSources", BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(response) as IEnumerable;
            if (mediaSources == null)
                return;

            var changed = 0;
            var seconds = Math.Max(0, startTimeTicks / TimeSpan.TicksPerSecond);
            foreach (var mediaSource in mediaSources)
            {
                if (mediaSource == null)
                    continue;

                var pathProp = mediaSource.GetType()
                    .GetProperty("Path", BindingFlags.Instance | BindingFlags.Public);
                if (pathProp?.CanWrite != true)
                    continue;

                var path = pathProp.GetValue(mediaSource) as string;
                var stampedPath = PatchYouTubeUrl(
                    path,
                    seconds,
                    includePlayerHints);
                if (string.IsNullOrEmpty(stampedPath)
                    || string.Equals(path, stampedPath, StringComparison.Ordinal))
                {
                    continue;
                }

                pathProp.SetValue(mediaSource, stampedPath);
                SetNullableLongProperty(mediaSource, "ContainerStartTimeTicks", startTimeTicks);
                changed++;
            }

            if (changed > 0)
                YouTubeChannel.LogPublic($"[YT] PlaybackInfo media source stamped with YouTube start={seconds}s.");
        }

        private static bool ShouldSuppressYouTubeStartStamp(PlaybackInfoPatchContext context)
            => false;

        private static bool IsLikelyNativeAndroidTablet(PlaybackInfoPatchContext context)
        {
            if (!context.IsLikelyNativeAndroid
                || IsLikelyFireTvOrAndroidTv(
                    context.Client,
                    context.DeviceName,
                    context.UserAgent))
                return false;

            if (ContainsIgnoreCase(context.DeviceName, "Tab")
                || ContainsIgnoreCase(context.DeviceName, "Tablet")
                || ContainsIgnoreCase(context.UserAgent, "SM-X"))
            {
                return true;
            }

            return ContainsIgnoreCase(context.UserAgent, "Android")
                   && ContainsIgnoreCase(context.UserAgent, "Safari/")
                   && !ContainsIgnoreCase(context.UserAgent, "Mobile")
                   && !ContainsIgnoreCase(context.UserAgent, "TV")
                   && !ContainsIgnoreCase(context.DeviceName, "TV");
        }

        private static bool IsLikelyNativeAndroidTabletRequest(IRequest? request)
        {
            if (!IsLikelyNativeAndroidClient(request))
                return false;

            var client = GetRequestValue(request, "X-Emby-Client");
            var deviceName = GetRequestValue(request, "X-Emby-Device-Name");
            var userAgent = request?.UserAgent ?? request?.Headers["User-Agent"];
            if (IsLikelyFireTvOrAndroidTv(client, deviceName, userAgent))
                return false;

            if (ContainsIgnoreCase(deviceName, "Tab")
                || ContainsIgnoreCase(deviceName, "Tablet")
                || ContainsIgnoreCase(userAgent, "SM-X"))
            {
                return true;
            }

            return ContainsIgnoreCase(userAgent, "Android")
                   && ContainsIgnoreCase(userAgent, "Safari/")
                   && !ContainsIgnoreCase(userAgent, "Mobile")
                   && !ContainsIgnoreCase(userAgent, "TV")
                   && !ContainsIgnoreCase(deviceName, "TV");
        }

        private static bool IsLikelyFireTvOrAndroidTv(
            string? client,
            string? deviceName,
            string? userAgent)
        {
            return ContainsIgnoreCase(deviceName, "Fire TV")
                   || ContainsIgnoreCase(deviceName, "FireTV")
                   || ContainsIgnoreCase(deviceName, "AFT")
                   || ContainsIgnoreCase(userAgent, "Fire TV")
                   || ContainsIgnoreCase(userAgent, "AFT")
                   || ContainsIgnoreCase(userAgent, "Android TV")
                   || ContainsIgnoreCase(deviceName, "Android TV")
                   || ContainsIgnoreCase(client, "AndroidTv")
                   || ContainsIgnoreCase(client, "Android TV")
                   || ContainsIgnoreCase(client, "Emby for Android TV");
        }

        private static string GetContextualYouTubeWatchUrl(string videoId, PlaybackInfoPatchContext context)
        {
            if (IsLikelyNativeAndroidTablet(context))
                return $"https://www.youtube.com/watch?v={videoId}&playsinline=1&enablejsapi=1";

            return YouTubeChannel.GetYouTubeWatchUrl(videoId);
        }

        private static void LogNativeAndroidTabletLegacySource(PlaybackInfoPatchContext context, string videoId)
        {
            if (_legacyTabletSourceLogsRemaining <= 0)
                return;

            _legacyTabletSourceLogsRemaining--;
            YouTubeChannel.LogPublic(
                $"[YT] PlaybackInfo using official YouTube watch source for native Android tablet. Video={videoId}, Item={context.ItemId}, Client={context.Client}, Device={context.DeviceName}, UA={Shorten(context.UserAgent, 160)}.");
        }

        private static void LogYouTubeStartStampSuppressed(PlaybackInfoPatchContext context)
        {
            if (_startStampSuppressLogsRemaining <= 0)
                return;

            _startStampSuppressLogsRemaining--;
            var seconds = Math.Max(0, context.StartTimeTicks / TimeSpan.TicksPerSecond);
            YouTubeChannel.LogPublic(
                $"[YT] PlaybackInfo YouTube start={seconds}s suppressed for native Android tablet. Item={context.ItemId}, Client={context.Client}, Device={context.DeviceName}, UA={Shorten(context.UserAgent, 160)}.");
        }

        private static PlaybackInfoNormalizationResult NormalizeYouTubeMediaSources(
            object? response,
            string? youTubeVideoId,
            PlaybackInfoPatchContext context)
        {
            if (YouTubeDirectPlayback.Enabled)
                return new PlaybackInfoNormalizationResult(0, 0);
            var mediaSources = response?.GetType()
                .GetProperty("MediaSources", BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(response) as IEnumerable;
            if (mediaSources == null)
                return new PlaybackInfoNormalizationResult(0, 0);

            var changed = 0;
            var nativeDirectPlayDisabled = 0;
            foreach (var mediaSource in mediaSources)
            {
                if (mediaSource == null)
                    continue;

                var pathProp = mediaSource.GetType()
                    .GetProperty("Path", BindingFlags.Instance | BindingFlags.Public);
                var path = pathProp?.GetValue(mediaSource) as string;

                // The library item is the authoritative source of the video id.
                // Only when that lookup is unavailable do we fall back to a
                // YouTube URL still present on the media source. We never key off
                // a bare id so a non-YouTube item can't be misidentified.
                var videoId = youTubeVideoId;
                if (string.IsNullOrEmpty(videoId))
                {
                    videoId = ExtractYouTubeVideoId(path)
                              ?? ExtractYouTubeVideoId(GetStringProperty(mediaSource, "OriginalPath"))
                              ?? ExtractYouTubeVideoId(GetStringProperty(mediaSource, "DirectStreamUrl"));
                }

                if (string.IsNullOrEmpty(videoId))
                    continue;

                var mediaSourceChanged = false;

                // Rewrite the path to a clean watch URL so the web client's
                // YouTube player canPlayItem() matches and the embed gets the id.
                if (pathProp?.CanWrite == true)
                {
                    var normalizedPath = GetContextualYouTubeWatchUrl(videoId, context);
                    if (!string.IsNullOrEmpty(normalizedPath)
                        && !string.Equals(path, normalizedPath, StringComparison.Ordinal))
                    {
                        pathProp.SetValue(mediaSource, normalizedPath);
                        if (IsLikelyNativeAndroidTablet(context))
                            LogNativeAndroidTabletLegacySource(context, videoId);
                        mediaSourceChanged = true;
                    }
                }

                // Existing library items can carry a stored ~40 Mbps bitrate that
                // trips a client's bitrate cap (e.g. iPad web at 4 Mbps) into a
                // transcode it cannot perform for a YouTube watch page.
                if (IsLikelyNativeAndroidTablet(context))
                {
                    mediaSourceChanged |= SetBoolProperty(mediaSource, "IsRemote", false);
                    mediaSourceChanged |= SetPropertyToNull(mediaSource, "Bitrate");
                    mediaSourceChanged |= SetPropertyToNull(mediaSource, "ContainerStartTimeTicks");
                }
                else
                {
                    mediaSourceChanged |= SetBoolProperty(mediaSource, "IsRemote", true);
                    mediaSourceChanged |= SetNumberProperty(mediaSource, "Bitrate", 1_000_000);
                }
                mediaSourceChanged |= SetBoolProperty(mediaSource, "SupportsProbing", false);
                mediaSourceChanged |= SetStringPropertyToNull(mediaSource, "ProbePath");
                mediaSourceChanged |= SetPropertyToNull(mediaSource, "ProbeProtocol");

                if (context.IsLikelyNativeTheater)
                {
                    // Native Theater clients without a browser engine treat Path
                    // as raw video. A YouTube watch URL is HTML, so advertising
                    // direct play here causes MPV/native playback to spin or fail.
                    mediaSourceChanged |= SetBoolProperty(mediaSource, "SupportsDirectPlay", false);
                    mediaSourceChanged |= SetStringPropertyToNull(mediaSource, "DirectStreamUrl");
                    nativeDirectPlayDisabled++;
                }
                else
                {
                    // Browser/webview clients need the source to remain selectable
                    // so their YouTube player can claim the item and embed it.
                    mediaSourceChanged |= SetBoolProperty(mediaSource, "SupportsDirectPlay", true);
                }

                mediaSourceChanged |= SetBoolProperty(mediaSource, "SupportsDirectStream", false);
                mediaSourceChanged |= SetBoolProperty(mediaSource, "SupportsTranscoding", false);
                mediaSourceChanged |= SetBoolProperty(mediaSource, "RequiresOpening", false);
                mediaSourceChanged |= SetBoolProperty(mediaSource, "RequiresClosing", false);
                mediaSourceChanged |= SetBoolProperty(mediaSource, "RequiresLooping", false);

                // YouTube captions are controlled by the official player. Do not
                // expose synthetic streams to Emby: stale virtual selections can
                // otherwise make the iframe turn captions back on.
                mediaSourceChanged |= ClearListProperty(mediaSource, "MediaStreams");
                mediaSourceChanged |= SetPropertyToNull(mediaSource, "DefaultAudioStream");
                mediaSourceChanged |= SetPropertyToNull(mediaSource, "DefaultAudioStreamIndex");
                mediaSourceChanged |= SetNumberProperty(
                    mediaSource,
                    "DefaultSubtitleStreamIndex",
                    -1);
                mediaSourceChanged |= SetPropertyToNull(mediaSource, "VideoStream");

                // Drop any transcode plan Emby attached before we forced direct play.
                mediaSourceChanged |= SetStringPropertyToNull(mediaSource, "TranscodingUrl");
                mediaSourceChanged |= SetStringPropertyToNull(mediaSource, "TranscodingSubProtocol");
                mediaSourceChanged |= SetStringPropertyToNull(mediaSource, "TranscodingContainer");

                if (mediaSourceChanged)
                    changed++;
            }

            return new PlaybackInfoNormalizationResult(changed, nativeDirectPlayDisabled);
        }

        // Resolves the canonical YouTube video id for a library item id using the
        // same strict check (watch path + matching provider id + plugin external
        // id) the rest of the plugin uses, so normal library items are untouched.
        private static string? TryResolveYouTubeVideoId(string? itemId)
        {
            if (string.IsNullOrEmpty(itemId))
                return null;

            try
            {
                var library = Plugin.ResolveService<ILibraryManager>();
                if (library == null)
                    return null;

                var item = ResolveBaseItem(library, itemId);
                return item == null ? null : YouTubeImageProvider.TryGetVideoId(item);
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] PlaybackInfo YouTube item lookup failed: {ex.Message}");
                return null;
            }
        }

        private static BaseItem? ResolveBaseItem(ILibraryManager library, string itemId)
        {
            // GetItemById overloads vary across Emby builds (long/Guid/string), so
            // pick whichever exists at runtime instead of binding to one shape.
            var methods = library.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "GetItemById" && m.GetParameters().Length == 1)
                .ToArray();

            if (long.TryParse(itemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
            {
                var longMethod = methods.FirstOrDefault(m => m.GetParameters()[0].ParameterType == typeof(long));
                if (longMethod != null)
                    return longMethod.Invoke(library, new object[] { numericId }) as BaseItem;
            }

            if (Guid.TryParse(itemId, out var guidId))
            {
                var guidMethod = methods.FirstOrDefault(m => m.GetParameters()[0].ParameterType == typeof(Guid));
                if (guidMethod != null)
                    return guidMethod.Invoke(library, new object[] { guidId }) as BaseItem;
            }

            var stringMethod = methods.FirstOrDefault(m => m.GetParameters()[0].ParameterType == typeof(string));
            if (stringMethod != null)
                return stringMethod.Invoke(library, new object[] { itemId }) as BaseItem;

            return null;
        }

        private static string? ExtractYouTubeVideoId(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            var match = YouTubeVideoIdRegex.Match(value);
            return match.Success ? match.Groups[1].Value : null;
        }

        private static string? PatchYouTubeUrl(
            string? path,
            long? startSeconds,
            bool includePlayerHints = true)
        {
            if (string.IsNullOrWhiteSpace(path)
                || !Uri.TryCreate(path, UriKind.Absolute, out var uri)
                || !IsYouTubeHost(uri.Host))
            {
                return null;
            }

            var queryParts = uri.Query.TrimStart('?')
                .Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(p =>
                {
                    var keyEnd = p.IndexOf('=');
                    var key = keyEnd >= 0 ? p.Substring(0, keyEnd) : p;
                    if (startSeconds.HasValue
                        && (string.Equals(key, "t", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(key, "start", StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }

                    if (string.Equals(key, "playsinline", StringComparison.OrdinalIgnoreCase))
                        return false;

                    if (string.Equals(key, "enablejsapi", StringComparison.OrdinalIgnoreCase))
                        return false;

                    return true;
                })
                .ToList();

            if (includePlayerHints)
            {
                queryParts.Add("playsinline=1");
                queryParts.Add("enablejsapi=1");
            }
            if (startSeconds.HasValue)
            {
                var secondsText = startSeconds.Value.ToString(CultureInfo.InvariantCulture);
                queryParts.Add($"t={secondsText}s");
                queryParts.Add($"start={secondsText}");
            }

            var builder = new UriBuilder(uri)
            {
                Query = string.Join("&", queryParts),
                Fragment = string.Empty
            };
            return builder.Uri.ToString();
        }

        private static void SetStringProperty(object source, string name, string value)
        {
            var property = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (property?.CanWrite == true && property.PropertyType == typeof(string))
                property.SetValue(source, value);
        }

        private static bool SetStringPropertyToNull(object source, string name)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite != true || prop.PropertyType != typeof(string))
                return false;

            if (prop.GetValue(source) is null)
                return false;

            prop.SetValue(source, null);
            return true;
        }

        private static bool IsYouTubeLiveItem(string? itemId)
        {
            if (string.IsNullOrEmpty(itemId))
                return false;

            try
            {
                var library = Plugin.ResolveService<ILibraryManager>();
                var item = library == null ? null : ResolveBaseItem(library, itemId);
                return item != null
                       && YouTubeImageProvider.TryGetVideoId(item) != null
                       && !string.IsNullOrEmpty(item.ExternalId)
                       && item.ExternalId.StartsWith("LIVE_", StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] PlaybackInfo live-item lookup failed: {ex.Message}");
                return false;
            }
        }

        private static bool SetPropertyToNull(object source, string name)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite != true)
                return false;

            if (prop.PropertyType.IsValueType
                && Nullable.GetUnderlyingType(prop.PropertyType) == null)
            {
                return false;
            }

            if (prop.GetValue(source) is null)
                return false;

            prop.SetValue(source, null);
            return true;
        }

        private static bool ClearListProperty(object source, string name)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.GetValue(source) is not IList list || list.Count == 0)
                return false;

            try
            {
                list.Clear();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsYouTubeHost(string host) =>
            host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase);

        private static void SetNullableLongProperty(object source, string name, long value)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite == true
                && (prop.PropertyType == typeof(long) || prop.PropertyType == typeof(long?)))
            {
                prop.SetValue(source, value);
            }
        }

        private static bool SetNullableIntProperty(object source, string name, int? value)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite != true
                || (prop.PropertyType != typeof(int) && prop.PropertyType != typeof(int?)))
            {
                return false;
            }

            if (!value.HasValue && prop.PropertyType == typeof(int))
                return false;

            var current = prop.GetValue(source);
            if (current is int currentInt && value.HasValue && currentInt == value.Value)
                return false;

            if (current == null && !value.HasValue)
                return false;

            prop.SetValue(source, value.HasValue ? value.Value : null);
            return true;
        }

        private static bool SetBoolProperty(object source, string name, bool value)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite != true
                || (prop.PropertyType != typeof(bool) && prop.PropertyType != typeof(bool?)))
            {
                return false;
            }

            var current = prop.GetValue(source);
            if (current is bool currentBool && currentBool == value)
                return false;

            prop.SetValue(source, value);
            return true;
        }

        private static bool SetNumberProperty(object source, string name, int value)
        {
            var prop = source.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop?.CanWrite != true)
                return false;

            var current = prop.GetValue(source);
            if (prop.PropertyType == typeof(int) || prop.PropertyType == typeof(int?))
            {
                if (current is int currentInt && currentInt == value)
                    return false;

                prop.SetValue(source, value);
                return true;
            }

            if (prop.PropertyType == typeof(long) || prop.PropertyType == typeof(long?))
            {
                if (current is long currentLong && currentLong == value)
                    return false;

                prop.SetValue(source, (long)value);
                return true;
            }

            return false;
        }

        private static IRequest? GetServiceRequest(object service)
        {
            return service.GetType()
                .GetProperty("Request", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(service) as IRequest;
        }

        private static string? GetDeviceId(IRequest? request)
        {
            if (request == null)
                return null;

            // Header/query names vary between Emby clients and older
            // MediaBrowser-compatible callers.
            return request.QueryString["X-Emby-Device-Id"]
                   ?? request.Headers["X-Emby-Device-Id"]
                   ?? request.QueryString["X-MediaBrowser-DeviceId"]
                   ?? request.Headers["X-MediaBrowser-DeviceId"]
                   ?? request.QueryString["DeviceId"]
                   ?? request.Headers["DeviceId"];
        }

        private static string? GetRequestValue(IRequest? request, string name)
        {
            if (request == null)
                return null;

            return request.QueryString[name] ?? request.Headers[name];
        }

        private static bool TrySetRequestCollectionValue(object? collection, string name, string value)
        {
            if (collection == null)
                return false;

            try
            {
                var collectionType = collection.GetType();
                var indexer = collectionType
                    .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(p =>
                    {
                        var indexParameters = p.GetIndexParameters();
                        return indexParameters.Length == 1
                               && indexParameters[0].ParameterType == typeof(string);
                    });

                if (indexer?.CanRead == true)
                {
                    var current = indexer.GetValue(collection, new object[] { name }) as string;
                    if (string.Equals(current, value, StringComparison.Ordinal))
                        return false;
                }

                if (indexer?.CanWrite == true)
                {
                    indexer.SetValue(collection, value, new object[] { name });
                    return true;
                }

                var setMethod = collectionType
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(m =>
                    {
                        if (m.Name != "Set")
                            return false;

                        var parameters = m.GetParameters();
                        return parameters.Length == 2
                               && parameters[0].ParameterType == typeof(string)
                               && parameters[1].ParameterType == typeof(string);
                    });
                if (setMethod != null)
                {
                    setMethod.Invoke(collection, new object[] { name, value });
                    return true;
                }
            }
            catch
            {
                // Query collection mutation is best-effort; the request DTO is
                // the primary path and unsupported collection shapes are fine.
            }

            return false;
        }

        private static bool TryConsumeCompatibleKey(
            string key,
            string deviceId,
            out PlaybackIntent intent)
        {
            while (Intents.TryGetValue(key, out var candidate))
            {
                // The shared no-device fallback may have been overwritten by a
                // concurrent request from another device. Never consume that
                // request when both sides identify different devices.
                if (!string.IsNullOrEmpty(deviceId)
                    && !string.IsNullOrEmpty(candidate.DeviceId)
                    && !string.Equals(candidate.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (!Intents.TryRemove(new KeyValuePair<string, PlaybackIntent>(key, candidate)))
                    continue;

                if (DateTime.UtcNow - candidate.CapturedUtc <= IntentTtl)
                {
                    RemoveIntentAliases(candidate);
                    intent = candidate;
                    return true;
                }

                break;
            }

            intent = default!;
            return false;
        }

        private static bool TryRemoveRequestCollectionValue(object? collection, string name)
        {
            if (collection == null)
                return false;

            try
            {
                if (collection is IDictionary dictionary)
                {
                    if (!dictionary.Contains(name))
                        return false;

                    dictionary.Remove(name);
                    return true;
                }

                var collectionType = collection.GetType();
                var indexer = collectionType
                    .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(p =>
                    {
                        var indexParameters = p.GetIndexParameters();
                        return p.CanRead
                               && indexParameters.Length == 1
                               && indexParameters[0].ParameterType == typeof(string);
                    });
                var current = indexer?.GetValue(collection, new object[] { name });
                if (current == null)
                    return false;

                var removeMethod = collectionType
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(m =>
                    {
                        if (m.Name != "Remove")
                            return false;

                        var parameters = m.GetParameters();
                        return parameters.Length == 1
                               && parameters[0].ParameterType == typeof(string);
                    });
                if (removeMethod == null)
                    return false;

                removeMethod.Invoke(collection, new object[] { name });
                return true;
            }
            catch
            {
                // Request collection shapes differ between Emby releases. The
                // request DTO and response normalization remain the fallback.
                return false;
            }
        }

        private static bool IsLikelyIosClient(IRequest? request)
        {
            var deviceName = GetRequestValue(request, "X-Emby-Device-Name");
            var userAgent = request?.UserAgent ?? request?.Headers["User-Agent"];
            return ContainsIgnoreCase(deviceName, "iOS")
                   || ContainsIgnoreCase(deviceName, "iPad")
                   || ContainsIgnoreCase(userAgent, "iPad")
                   || ContainsIgnoreCase(userAgent, "iPhone")
                   || ContainsIgnoreCase(userAgent, "Mobile/")
                   || ContainsIgnoreCase(userAgent, "VivaiOS");
        }

        private static bool IsLikelyNativeAndroidClient(IRequest? request)
        {
            var client = GetRequestValue(request, "X-Emby-Client");
            return ContainsIgnoreCase(client, "Emby for Android");
        }

        private static bool IsLikelyNativeTheaterClient(IRequest? request)
        {
            var client = GetRequestValue(request, "X-Emby-Client");
            var deviceName = GetRequestValue(request, "X-Emby-Device-Name");
            var userAgent = request?.UserAgent ?? request?.Headers["User-Agent"];

            if (ContainsIgnoreCase(client, "Emby Web")
                || IsLikelyBrowserEngineClient(userAgent))
            {
                return false;
            }

            return ContainsIgnoreCase(client, "Emby Xbox")
                   || ContainsIgnoreCase(client, "Emby Theater")
                   || ContainsIgnoreCase(client, "Emby Theatre")
                   || ContainsIgnoreCase(client, "Emby Windows")
                   || ContainsIgnoreCase(deviceName, "XBOX")
                   || ContainsIgnoreCase(deviceName, "Xbox")
                   || ContainsIgnoreCase(userAgent, "Xbox");
        }

        private static bool IsLikelyBrowserEngineClient(string? userAgent) =>
            ContainsIgnoreCase(userAgent, "Chrome/")
            || ContainsIgnoreCase(userAgent, "Chromium/")
            || ContainsIgnoreCase(userAgent, "Edg/")
            || ContainsIgnoreCase(userAgent, "AppleWebKit/")
            || ContainsIgnoreCase(userAgent, "Safari/")
            || ContainsIgnoreCase(userAgent, "Firefox/")
            || ContainsIgnoreCase(userAgent, "CriOS/")
            || ContainsIgnoreCase(userAgent, "FxiOS/");

        private static bool ContainsIgnoreCase(string? value, string needle) =>
            !string.IsNullOrEmpty(value)
            && value.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        private static string Shorten(string value, int maxLength)
        {
            if (value.Length <= maxLength)
                return value;

            return value.Substring(0, maxLength) + "...";
        }

        private static string? GetStringProperty(object source, string name)
        {
            return source.GetType()
                .GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(source) as string;
        }

        private static long? TryReadLongProperty(object source, string name)
        {
            var value = source.GetType()
                .GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(source);
            return TryReadLong(value);
        }

        private static int? TryReadIntProperty(object source, string name)
        {
            var value = source.GetType()
                .GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(source);
            return TryReadInt(value);
        }

        private static int? TryReadInt(object? value)
        {
            return value switch
            {
                int intValue => intValue,
                long longValue when longValue >= int.MinValue && longValue <= int.MaxValue => (int)longValue,
                string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };
        }

        private static long? TryReadLong(object? value)
        {
            return value switch
            {
                long longValue => longValue,
                int intValue => intValue,
                string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };
        }

        private static bool? TryReadBoolProperty(object source, string name)
        {
            var value = source.GetType()
                .GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(source);
            return TryReadBool(value);
        }

        private static bool? TryReadBool(object? value)
        {
            return value switch
            {
                bool boolValue => boolValue,
                string text when bool.TryParse(text, out var parsed) => parsed,
                _ => null
            };
        }

        private static void CleanupExpired()
        {
            // Keep the dictionary small and make sure stale intents cannot be
            // reused after a cancelled playback attempt.
            var now = DateTime.UtcNow;
            if (now - _lastCleanupUtc < IntentTtl)
                return;

            _lastCleanupUtc = now;
            foreach (var kvp in Intents)
            {
                if (now - kvp.Value.CapturedUtc > IntentTtl)
                    Intents.TryRemove(kvp);
            }
        }

        private static string MakeKey(string userId, string itemId, string deviceId)
        {
            return $"{Normalize(userId)}|{Normalize(itemId)}|{Normalize(deviceId)}";
        }

        private static string Normalize(string? value)
        {
            return (value ?? string.Empty).Trim();
        }
    }
}
