using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    internal static class DashboardYouTubePlayerInterceptor
    {
        private const string HarmonyId = "emby.youtubeplugin.dashboard-youtube-player";
        private const string PatchMarker = "ytPluginPatch20260606";
        private const string AppJsPatchMarker = "ytPluginAppJs20260608";
        private const string VideoOsdPatchMarker = "ytPluginOsdBackStop20260908";
        private const string PlaybackManagerPatchMarker = "ytPluginCaptionCommand20260919";
        private static readonly object Sync = new();
        private static object? _harmony;
        private static Type? _harmonyType;
        private static int _patchedResponseLogsRemaining = 24;
        private static int _optionalPatchLogsRemaining = 12;
        private static readonly ConcurrentDictionary<string, byte> MissingPatterns = new();

        internal static void Install()
        {
            lock (Sync)
            {
                if (_harmony != null)
                    return;

                try
                {
                    var webAppServiceType = FindLoadedType("Emby.Web.Api.WebAppService");
                    var dashboardResourceType = FindLoadedType("Emby.Web.Api.GetDashboardResource");
                    if (webAppServiceType == null || dashboardResourceType == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor disabled; WebAppService target not found.");
                        return;
                    }

                    var harmonyAssembly = EmbeddedDependencyLoader.LoadHarmonyAssembly();
                    var harmonyType = harmonyAssembly?.GetType("HarmonyLib.Harmony", throwOnError: false);
                    var harmonyMethodType = harmonyAssembly?.GetType("HarmonyLib.HarmonyMethod", throwOnError: false);
                    if (harmonyType == null || harmonyMethodType == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor disabled; Harmony types not available.");
                        return;
                    }

                    var prefixMethod = typeof(DashboardYouTubePlayerInterceptor)
                        .GetMethod(nameof(GetDashboardResourcePrefix), BindingFlags.NonPublic | BindingFlags.Static);
                    if (prefixMethod == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor disabled; prefix method missing.");
                        return;
                    }

                    var method = webAppServiceType.GetMethod(
                        "Get",
                        BindingFlags.Public | BindingFlags.Instance,
                        binder: null,
                        types: new[] { dashboardResourceType },
                        modifiers: null);
                    if (method == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor disabled; GetDashboardResource method missing.");
                        return;
                    }

                    var prefix = Activator.CreateInstance(harmonyMethodType, prefixMethod);
                    var harmony = Activator.CreateInstance(harmonyType, HarmonyId);
                    if (harmony == null || prefix == null)
                    {
                        YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor disabled; Harmony instance could not be created.");
                        return;
                    }

                    InvokeHarmonyPatch(harmony, method, prefix);
                    _harmony = harmony;
                    _harmonyType = harmonyType;
                    YouTubeChannel.LogPublic("[YT] Dashboard YouTube player interceptor installed.");
                }
                catch (Exception ex)
                {
                    YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player interceptor install failed: {NativeLibC.Describe(ex)}");
                }
            }
        }

        internal static void Uninstall()
        {
            lock (Sync)
            {
                try
                {
                    var unpatchAll = _harmonyType?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "UnpatchAll"
                                             && m.GetParameters().Length == 1
                                             && m.GetParameters()[0].ParameterType == typeof(string));
                    unpatchAll?.Invoke(_harmony, new object?[] { HarmonyId });
                    _harmony = null;
                    _harmonyType = null;
                }
                catch (Exception ex)
                {
                    YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player interceptor uninstall failed: {ex.Message}");
                }
            }
        }

        private static bool GetDashboardResourcePrefix(object __instance, object __0, ref Task<object> __result)
        {
            if (YouTubeDirectPlayback.Enabled)
                return true;
            try
            {
                var resourceName = GetStringProperty(__0, "ResourceName");

                // Client-side telemetry channel: the patched player JS pings
                // modules/youtubeplayer/ytdiag.js?m=<event> so we can see the real
                // in-webview playback flow (ready/state/error) in the plugin log.
                if (IsDiagResource(resourceName))
                {
                    var diagRequest = GetProperty(__instance, "Request") as IRequest;
                    var diagResultFactory = GetProperty(__instance, "ResultFactory") as IHttpResultFactory
                                            ?? GetField(__instance, "_resultFactory") as IHttpResultFactory;
                    LogDiagIfMatch(__instance, resourceName);

                    if (diagRequest == null || diagResultFactory == null)
                        return true;

                    __result = Task.FromResult(diagResultFactory.GetResult(
                        diagRequest,
                        ReadOnlyMemory<byte>.Empty,
                        "application/x-javascript",
                        NoCacheHeaders()));
                    return false;
                }

                if (!IsTargetResource(resourceName))
                    return true;

                byte[] patchedBytes;
                if (IsEmbedResource(resourceName))
                {
                    if (!TryReadEmbeddedPlayer(out patchedBytes))
                        return true;
                }
                else if (!TryReadAndPatchResource(__instance, resourceName!, out patchedBytes))
                {
                    return true;
                }

                var request = GetProperty(__instance, "Request") as IRequest;
                var resultFactory = GetProperty(__instance, "ResultFactory") as IHttpResultFactory
                                    ?? GetField(__instance, "_resultFactory") as IHttpResultFactory;
                if (request == null || resultFactory == null)
                    return true;

                var result = resultFactory.GetResult(
                    request,
                    new ReadOnlyMemory<byte>(patchedBytes),
                    GetContentType(resourceName),
                    NoCacheHeaders());

                __result = Task.FromResult(result);

                if (_patchedResponseLogsRemaining > 0)
                {
                    _patchedResponseLogsRemaining--;
                    YouTubeChannel.LogPublic(
                        $"[YT] Dashboard YouTube player response patched for {LogText(NormalizeResourceName(resourceName), 120)} ({DescribeRequest(request)}).");
                }

                return false;
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player response patch failed: {ex.Message}");
                return true;
            }
        }

        private static int _diagLogsRemaining = 400;

        private static bool IsDiagResource(string? resourceName)
        {
            var normalized = NormalizeResourceName(resourceName);
            return normalized.EndsWith("modules/youtubeplayer/ytdiag.js", StringComparison.OrdinalIgnoreCase);
        }

        private static void LogDiagIfMatch(object service, string? resourceName)
        {
            if (!IsDiagResource(resourceName))
                return;

            try
            {
                // Without the sign-in check anyone who reaches the server could fill the log.
                var request = GetProperty(service, "Request") as IRequest;
                if (_diagLogsRemaining <= 0
                    || request == null
                    || Plugin.ResolveService<IAuthorizationContext>()?.GetAuthorizationInfo(request)?.User == null)
                {
                    return;
                }

                _diagLogsRemaining--;
                YouTubeChannel.LogPublic($"[YT][DIAG] {LogText(request.QueryString["m"], 64)} ({DescribeRequest(request)})");
            }
            catch
            {
                // Telemetry must never break resource serving.
            }
        }

        private static Dictionary<string, string> NoCacheHeaders() =>
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = "no-cache, no-store, must-revalidate",
                ["Pragma"] = "no-cache",
                ["Expires"] = "0"
            };

        private static string DescribeRequest(IRequest? request)
        {
            if (request == null)
                return "client=?, device=?, ip=?, ua=?";

            var client = LogText(RequestValue(request, "X-Emby-Client"), 60);
            var device = LogText(RequestValue(request, "X-Emby-Device-Name"), 60);
            var ip = LogText(request.XRealIp
                             ?? request.XForwardedFor
                             ?? request.RemoteIp?.ToString(), 60);
            var userAgent = LogText(request.UserAgent ?? request.Headers["User-Agent"], 140);
            return $"client={client}, device={device}, ip={ip}, ua={userAgent}";
        }

        private static string? RequestValue(IRequest request, string name)
        {
            return request.QueryString[name] ?? request.Headers[name];
        }

        // Request values are the caller's text. A line break in one of them would
        // start a forged log line, so every control or format character is blanked.
        private static string LogText(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "?";

            var text = value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
            return string.Concat(text.Select(c => char.GetUnicodeCategory(c) is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator ? ' ' : c));
        }

        private static bool TryReadAndPatchResource(object service, string resourceName, out byte[] patchedBytes)
        {
            patchedBytes = Array.Empty<byte>();

            var dashboardPath = GetDashboardPath(service);
            if (string.IsNullOrWhiteSpace(dashboardPath))
                return false;

            var normalizedResourceName = NormalizeResourceName(resourceName);
            var dashboardFullPath = Path.GetFullPath(dashboardPath);
            var resourceFullPath = Path.GetFullPath(Path.Combine(
                dashboardFullPath,
                normalizedResourceName.Replace('/', Path.DirectorySeparatorChar)));

            if (!resourceFullPath.StartsWith(dashboardFullPath, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(resourceFullPath))
            {
                return false;
            }

            var original = File.ReadAllText(resourceFullPath, Encoding.UTF8);
            var patched = PatchResource(normalizedResourceName, original);

            if (string.IsNullOrEmpty(patched)
                || string.Equals(original, patched, StringComparison.Ordinal))
            {
                return false;
            }

            patchedBytes = Encoding.UTF8.GetBytes(patched);
            return true;
        }

        private static bool TryReadEmbeddedPlayer(out byte[] content)
        {
            content = Array.Empty<byte>();
            try
            {
                var assembly = typeof(DashboardYouTubePlayerInterceptor).Assembly;
                var resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name.EndsWith(".YouTubeEmbed.html", StringComparison.Ordinal));
                if (resourceName == null)
                    return false;

                using var stream = assembly.GetManifestResourceStream(resourceName);
                if (stream == null)
                    return false;

                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                content = buffer.ToArray();
                return content.Length > 0;
            }
            catch (Exception ex)
            {
                YouTubeChannel.LogPublic($"[YT] Embedded YouTube player read failed: {ex.Message}");
                return false;
            }
        }

        private static string PatchResource(string normalizedResourceName, string source)
        {
            if (YouTubeDirectPlayback.Enabled)
                return source;
            // Keep the shell patch narrow: app.js is only adjusted at the
            // YouTube-player registration site so browser-engine Theater/Xbox
            // clients load Emby's normal YouTube player instead of falling
            // through to a native/raw playback path.
            if (IsAppResource(normalizedResourceName))
                return PatchAppJs(source);

            if (IsVideoOsdResource(normalizedResourceName))
                return PatchVideoOsd(source);

            if (IsPlaybackManagerResource(normalizedResourceName))
                return PatchPlaybackManager(source);

            if (normalizedResourceName.EndsWith("plugin_webview.js", StringComparison.OrdinalIgnoreCase))
                return PatchWebViewPlayer(source);

            return PatchIframePlayer(source);
        }

        private static string PatchVideoOsd(string source)
        {
            if (source.Contains(VideoOsdPatchMarker, StringComparison.Ordinal))
                return source;

            // Treat only a navigation away from the OSD as an exit; dialogs and OSD-to-OSD transitions stay untouched.
            // Only the function head: Emby moved the base call behind it into an if.
            const string pauseStartBefore =
                "VideoOsd.prototype.onPause=function(options){";
            const string pauseStartAfter =
                "VideoOsd.prototype.onPause=function(options){var ytPluginCapturedPlayer=this.currentPlayer,ytPluginIsYoutube=null!=ytPluginCapturedPlayer&&\"youtubeplayer\"===ytPluginCapturedPlayer.id,ytPluginGeneration=null==ytPluginCapturedPlayer?void 0:ytPluginCapturedPlayer.ytGeneration20260908,ytPluginNext=null==options?null:options.newViewInfo,ytPluginPath=(null==ytPluginNext?\"\":ytPluginNext.path||ytPluginNext.contextPath||\"\").split(\"?\")[0].toLowerCase().replace(/^\\/+|\\/+$/g,\"\"),ytPluginGenuineExit=!!ytPluginPath&&!(null!=ytPluginNext.params&&\"true\"===ytPluginNext.params.asDialog)&&\"videoosd/videoosd.html\"!==ytPluginPath;";
            const string exitGateBefore =
                "this.enableBackOnStop=!1,this.enableStopOnBack&&\"true\"!==(null==options||null==(statsOverlay=options.newViewInfo)||null==(statsOverlay=statsOverlay.params)?void 0:statsOverlay.asDialog)?";
            const string exitGateAfter =
                "this.enableBackOnStop=!1,(ytPluginIsYoutube?ytPluginGenuineExit&&_playbackmanager.default.getCurrentPlayer()===ytPluginCapturedPlayer&&ytPluginCapturedPlayer.ytGeneration20260908===ytPluginGeneration:this.enableStopOnBack)&&\"true\"!==(null==options||null==(statsOverlay=options.newViewInfo)||null==(statsOverlay=statsOverlay.params)?void 0:statsOverlay.asDialog)?";
            const string stopBefore =
                "statsOverlay=this.currentPlayer,this.releaseCurrentPlayer(),null!=statsOverlay&&statsOverlay.isLocalPlayer&&_appsettings.default.enableVideoUnderUI()?_approuter.default.setTransparency(\"backdrop\"):statsOverlay&&_playbackmanager.default.stop(statsOverlay)";
            const string stopAfter =
                "statsOverlay=this.currentPlayer,this.releaseCurrentPlayer(),ytPluginIsYoutube?statsOverlay===ytPluginCapturedPlayer&&_playbackmanager.default.getCurrentPlayer()===ytPluginCapturedPlayer&&ytPluginCapturedPlayer.ytGeneration20260908===ytPluginGeneration?/*ytPluginOsdBackStop20260908*/_playbackmanager.default.stop(ytPluginCapturedPlayer):void 0:null!=statsOverlay&&statsOverlay.isLocalPlayer&&_appsettings.default.enableVideoUnderUI()?_approuter.default.setTransparency(\"backdrop\"):statsOverlay&&_playbackmanager.default.stop(statsOverlay)";

            var patched = source;
            return ReplaceRequired(ref patched, pauseStartBefore, pauseStartAfter, "videoosd YouTube Back exit state")
                   && ReplaceRequired(ref patched, exitGateBefore, exitGateAfter, "videoosd YouTube Back exit gate")
                   && ReplaceRequired(ref patched, stopBefore, stopAfter, "videoosd YouTube Back stop")
                ? patched
                : source;
        }

        private static string PatchAppJs(string source)
        {
            var patched = source;

            if (!patched.Contains(AppJsPatchMarker, StringComparison.Ordinal))
            {
                const string registrationPrefix =
                    "appHost.supports(\"youtube\"))switch(appMode){case\"android\":case\"tizen\":case\"webos\":";
                const string registrationPrefixWithIos =
                    registrationPrefix + "case\"ios\":";
                var replacement =
                    "(globalThis." + AppJsPatchMarker + "=1,true))switch(appMode){case\"android\":case\"tizen\":case\"webos\":case\"vegaos\":case\"xbox\":case\"uwp\":case\"ios\":";

                // Emby 4.10 builds exist both with and without an existing iOS
                // case directly after webOS. Consume it when present so the
                // transformed switch contains every platform exactly once.
                var registrationAnchor = patched.Contains(registrationPrefixWithIos, StringComparison.Ordinal)
                    ? registrationPrefixWithIos
                    : registrationPrefix;
                if (!ReplaceRequired(
                        ref patched,
                        registrationAnchor,
                        replacement,
                        "app.js YouTube player registration"))
                {
                    return source;
                }
            }

            // The cache token must keep the plugin path ending in ".js": app.js routes
            // "./..." plugin paths through getDynamicImport (which unwraps the module's
            // ES default export into the player constructor) only when
            // url.startsWith("./") && url.endsWith(".js"). Any other shape falls into
            // pluginmanager.loadPluginFromUrl, which calls `new pluginFactory` on the raw
            // AMD exports object ({__esModule, default}) and kills Emby Web at boot with
            // "pluginFactory is not a constructor". If Emby ever changes that branch,
            // skip the token entirely rather than risk the blank-web failure again.
            if (!patched.Contains("url.startsWith(\"./\")&&url.endsWith(\".js\")", StringComparison.Ordinal))
            {
                YouTubeChannel.LogPublic("[YT] Dashboard app.js cache token skipped; plugin-path .js branch not found.");
                return patched;
            }

            var token = $"?{PluginCacheQueryPart}&ext=.js";

            // The OSD controller is loaded through Emby.importModule, which accepts a normal module URL with a query string.
            if (!patched.Contains($"videoosd/videoosd.js{token}", StringComparison.Ordinal))
            {
                patched = patched.Replace(
                    "controller:\"videoosd/videoosd.js\",controllerType:\"module\"",
                    $"controller:\"videoosd/videoosd.js{token}\",controllerType:\"module\"",
                    StringComparison.Ordinal);
            }

            if (!patched.Contains($"plugin_webview.js{token}", StringComparison.Ordinal))
            {
                patched = patched.Replace(
                    "\"./modules/youtubeplayer/plugin_webview.js\"",
                    $"\"./modules/youtubeplayer/plugin_webview.js{token}\"",
                    StringComparison.Ordinal);
            }

            if (!patched.Contains($"plugin.js{token}", StringComparison.Ordinal))
            {
                patched = patched.Replace(
                    "\"./modules/youtubeplayer/plugin.js\"",
                    $"\"./modules/youtubeplayer/plugin.js{token}\"",
                    StringComparison.Ordinal);
            }

            // playbackmanager.js must keep its plain URL. The loader keys modules by
            // URL, so a token here started a second PlaybackManager on the same players:
            // it answered "stopped" in place of the real one, and closing the tab
            // reported no position at all.
            return patched;
        }

        private static string PatchPlaybackManager(string source)
        {
            if (source.Contains(PlaybackManagerPatchMarker, StringComparison.Ordinal))
                return source;

            // 4.10.2 uses an options object and getSubtitleChangeInfo instead of
            // the legacy early remote-player branch. With no Emby subtitle
            // streams that helper returns "none", so the owned YouTube player
            // never receives an off command. Keep the complete known prefix
            // exact; unfamiliar resource shapes must remain untouched.
            const string currentBefore =
                "self.setSubtitleStreamIndex=function(index,player,options){var subtitleChangeInfo=getSubtitleChangeInfo(this,getSubtitleStream(this,player=player||self._currentPlayer,index),player,null==options?void 0:options.RefreshMediaSource),currentIndex=this.getSubtitleStreamIndex(player);switch(subtitleChangeInfo.method){";
            const string currentAfter =
                "self.setSubtitleStreamIndex=function(index,player,options){if((player=player||self._currentPlayer)&&\"youtubeplayer\"===player.id&&-1===index&&\"function\"==typeof player.setSubtitleStreamIndex)return/*ytPluginCaptionCommand20260919*/player.setSubtitleStreamIndex(-1,options||{});var subtitleChangeInfo=getSubtitleChangeInfo(this,getSubtitleStream(this,player=player||self._currentPlayer,index),player,null==options?void 0:options.RefreshMediaSource),currentIndex=this.getSubtitleStreamIndex(player);switch(subtitleChangeInfo.method){";

            if (source.Contains(currentBefore, StringComparison.Ordinal))
                return source.Replace(currentBefore, currentAfter, StringComparison.Ordinal);

            const string before =
                "self.setSubtitleStreamIndex=function(index,player,refreshMediaSource){if((player=player||self._currentPlayer)&&!player.isLocalPlayer)return player.setSubtitleStreamIndex(index,refreshMediaSource);";
            const string after =
                "self.setSubtitleStreamIndex=function(index,player,refreshMediaSource){if((player=player||self._currentPlayer)&&\"youtubeplayer\"===player.id&&-1===index&&\"function\"==typeof player.setSubtitleStreamIndex)return/*ytPluginCaptionCommand20260919*/player.setSubtitleStreamIndex(-1,!1);if(player&&!player.isLocalPlayer)return player.setSubtitleStreamIndex(index,refreshMediaSource);";

            var patched = source;
            return ReplaceRequired(
                    ref patched,
                    before,
                    after,
                    "playback-manager YouTube caption command")
                ? patched
                : source;
        }

        private static string PatchIframePlayer(string source)
        {
            if (source.Contains(PatchMarker, StringComparison.Ordinal))
                return source;

            var patched = source;
            if (!InjectPlayerPatchHelpers(ref patched, "iframe"))
            {
                return source;
            }

            const string currentStart = "var tag,firstScriptTag,params=new URLSearchParams(options.url.split(\"?\")[1]);";
            if (patched.Contains(currentStart, StringComparison.Ordinal))
            {
                if (!ReplaceRequired(ref patched,
                        currentStart,
                        "var tag,firstScriptTag,params=new URLSearchParams(options.url.split(\"?\")[1]),startSeconds=ytPluginStartSeconds20260606(params);",
                        "iframe 4.10 parse start"))
                {
                    return source;
                }
            }
            else
            {
                if (!ReplaceRequired(ref patched,
                        "var params,tag,firstScriptTag;",
                        "var params,startSeconds,tag,firstScriptTag;",
                        "iframe legacy start var"))
                {
                    return source;
                }

                if (!ReplaceRequired(ref patched,
                        "params=new URLSearchParams(options.url.split(\"?\")[1]),window.onYouTubeIframeAPIReady=function(){",
                        "params=new URLSearchParams(options.url.split(\"?\")[1]),startSeconds=ytPluginStartSeconds20260606(params),window.onYouTubeIframeAPIReady=function(){",
                        "iframe legacy parse start"))
                {
                    return source;
                }
            }

            const string currentReady = "}else event.target.playVideo()},onStateChange:function(event){";
            if (patched.Contains(currentReady, StringComparison.Ordinal))
            {
                if (!ReplaceRequired(ref patched,
                        currentReady,
                        "}else{ytPluginDiag20260606(\"if-ready\");ytPluginStartCaptionGuard20260822(instance,event.target);event.target.playVideo()}},onStateChange:function(event){",
                        "iframe 4.10 play on ready"))
                {
                    return source;
                }
            }
            else if (!ReplaceRequired(ref patched,
                         "):event.target.playVideo()},onStateChange:function(event){",
                         "):(ytPluginDiag20260606(\"if-ready\"),ytPluginStartCaptionGuard20260822(instance,event.target),event.target.playVideo())},onStateChange:function(event){",
                         "iframe legacy play on ready"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "},onStateChange:function(event){",
                    "},onApiChange:function(event){ytPluginForceCaptionsOff20260822(event.target)},onStateChange:function(event){ytPluginForceCaptionsOff20260822(event.target);",
                    "iframe permanent caption-off events"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "playerVars:Object.assign({},playerVars)}",
                    "playerVars:ytPluginPlayerVars20260822(playerVars,startSeconds)}",
                    "iframe playerVars start/inline/jsapi/controls"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "YoutubePlayer.prototype.setSubtitleStreamIndex=function(index){},",
                    "YoutubePlayer.prototype.setSubtitleStreamIndex=function(index){ytPluginStartCaptionGuard20260822(this,this.currentYoutubePlayer);return Promise.resolve()},",
                    "iframe permanent caption-off selection"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "function onEndedInternal(instance,triggerStopped){",
                    "function onEndedInternal(instance,triggerStopped){ytPluginStopCaptionGuard20260822(instance);",
                    "iframe caption guard cleanup on end"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "function stopInternal(instance,destroyPlayer,triggerStopped){",
                    "function stopInternal(instance,destroyPlayer,triggerStopped){ytPluginStopCaptionGuard20260822(instance);",
                    "iframe caption guard cleanup on stop"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "YoutubePlayer.prototype.destroy=function(){var dlg=this.videoDialog;",
                    "YoutubePlayer.prototype.destroy=function(){ytPluginStopCaptionGuard20260822(this);var dlg=this.videoDialog;",
                    "iframe caption guard cleanup on destroy"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "onError:function(event){console.log(\"youtubeplayer, received error code during playback : \"+event.data);",
                    "onError:function(event){ytPluginStopCaptionGuard20260822(instance);console.log(\"youtubeplayer, received error code during playback : \"+event.data);",
                    "iframe caption guard cleanup on error"))
            {
                return source;
            }

            // Wrap the YT.Player options with host overrides (youtube-nocookie
            // on Android/Samsung). The opening Object.assign and its closing
            // paren must both land or neither, or the parentheses unbalance — so
            // this is applied as an atomic pair, and as OPTIONAL: a missed anchor
            // (e.g. a future Emby minifier change to this niche tablet feature)
            // keeps the rest of the iframe patch (seek/diag/canPlayItem) instead
            // of discarding the whole thing via `return source`.
            ApplyIframeHostOptionsWrap(ref patched);

            if (!ReplaceRequired(ref patched,
                "[\"VolumeUp\",\"VolumeDown\",\"Mute\",\"Unmute\",\"ToggleMute\",\"SetVolume\"]",
                "[\"VolumeUp\",\"VolumeDown\",\"Mute\",\"Unmute\",\"ToggleMute\",\"SetVolume\",\"Seek\",\"SeekRelative\"]",
                "iframe seek support"))
            {
                return source;
            }

            ReplaceOptional(ref patched,
                "if(event.data===YT.PlayerState.PLAYING){var rejectFn=reject;",
                "if(event.data===YT.PlayerState.PLAYING){ytPluginDiag20260606(\"if-playing\");var rejectFn=reject;");

            // Diagnostic beacons at the iframe player's own console.log points.
            ReplaceOptional(ref patched,
                "console.log(\"youtube playing: \"+options.url)",
                "(ytPluginDiag20260606(\"if-play\"),console.log(\"youtube playing: \"+options.url))");
            ReplaceOptional(ref patched,
                "console.log(\"youtubeplayer, received error code during playback : \"+event.data)",
                "(ytPluginDiag20260606(\"if-err-\"+event.data),console.log(\"youtubeplayer, received error code during playback : \"+event.data))");

            PatchLocalPlayerFlag(ref patched, "iframe");
            if (!PatchCanPlayItem(ref patched, "iframe"))
                return source;

            return PatchIframeTeardown(patched);
        }

        private static string PatchIframeTeardown(string source)
        {
            // Apply as a unit. An unfamiliar client resource keeps its existing
            // compatibility patches rather than receiving half a lifecycle fix.
            // The abort handler only cancels a pending start (resolve is still set):
            // Emby aborts the signal before every stop as well, and tearing down there
            // without "stopped" left Emby counting the position of a closed video.
            var patched = source;
            var replacements = new (string Before, string After)[]
            {
                ("function onEndedInternal(instance,triggerStopped){ytPluginStopCaptionGuard20260822(instance);!function(instance){instance.timeUpdateInterval&&instance.timeUpdateInterval.destroy(),instance.timeUpdateInterval=null}(instance);var resizeListener=instance.resizeListener;resizeListener&&(window.removeEventListener(\"resize\",resizeListener),window.removeEventListener(\"orientationChange\",resizeListener),instance.resizeListener=null),triggerStopped&&_events.default.trigger(instance,\"stopped\",[{}]),instance.currentYoutubePlayer&&instance.currentYoutubePlayer.destroy(),instance.currentYoutubePlayer=null}",
                 "function onEndedInternal(instance,triggerStopped){ytPluginDisposePlayback20260908(instance,triggerStopped)}"),
                ("function stopInternal(instance,destroyPlayer,triggerStopped){ytPluginStopCaptionGuard20260822(instance);var currentYoutubePlayer=instance.currentYoutubePlayer;currentYoutubePlayer&&(currentYoutubePlayer.stopVideo&&currentYoutubePlayer.stopVideo(),onEndedInternal(instance,triggerStopped)),destroyPlayer&&instance.destroy()}",
                 "function stopInternal(instance,destroyPlayer,triggerStopped){ytPluginDisposePlayback20260908(instance,triggerStopped)}"),
                ("YoutubePlayer.prototype.destroy=function(){ytPluginStopCaptionGuard20260822(this);var dlg=this.videoDialog;dlg&&(this.videoDialog=null,dlg.parentNode.removeChild(dlg))}",
                 "YoutubePlayer.prototype.destroy=function(){ytPluginDisposePlayback20260908(this,!1)}"),
                ("function setCurrentSrc(instance,elem,options,signal){return",
                 "function setCurrentSrc(instance,elem,options,signal){var ytGeneration=(instance.ytGeneration20260908||0)+1;instance.ytGeneration20260908=ytGeneration;instance.ytApiCreated20260908=0;instance.ytReadyHandled20260908=0;instance.ytFinalTime20261223=null;instance.ytStartSeconds20261223=ytPluginStartSeconds20260606(new URLSearchParams(options.url.split(\"?\")[1]));return"),
                ("new Promise(function(resolve,reject){try{null!=signal&&signal.throwIfAborted()}",
                 "new Promise(function(resolve,reject){instance.ytStartReject20260908=function(){if(reject){var fn=reject;reject=null;resolve=null;var err=new Error(\"YouTube playback stopped\");err.name=\"AbortError\";fn(err)}};instance.ytAbortSignal20260908=signal;instance.ytAbortHandler20260908=function(){resolve&&instance.ytGeneration20260908===ytGeneration&&ytPluginDisposePlayback20260908(instance,!1)};signal&&signal.addEventListener&&signal.addEventListener(\"abort\",instance.ytAbortHandler20260908,{once:!0});try{null!=signal&&signal.throwIfAborted()}"),
                ("window.onYouTubeIframeAPIReady=function(){try{",
                 "window.onYouTubeIframeAPIReady=function(){if(instance.ytGeneration20260908!==ytGeneration||!instance.videoDialog||instance.ytApiCreated20260908===ytGeneration)return;instance.ytApiCreated20260908=ytGeneration;try{"),
                ("onReady:function(event){if(signal.aborted)",
                 "onReady:function(event){if(instance.ytGeneration20260908!==ytGeneration||!instance.videoDialog||instance.ytReadyHandled20260908===ytGeneration)return;instance.ytReadyHandled20260908=ytGeneration;if(signal.aborted)"),
                ("onStateChange:function(event){ytPluginForceCaptionsOff20260822(event.target);",
                 "onStateChange:function(event){if(instance.ytGeneration20260908!==ytGeneration)return;ytPluginForceCaptionsOff20260822(event.target);"),
                ("onApiChange:function(event){ytPluginForceCaptionsOff20260822(event.target)}",
                 "onApiChange:function(event){instance.ytGeneration20260908===ytGeneration&&ytPluginForceCaptionsOff20260822(event.target)}"),
                ("onError:function(event){ytPluginStopCaptionGuard20260822(instance);",
                 "onError:function(event){if(instance.ytGeneration20260908!==ytGeneration)return;ytPluginStopCaptionGuard20260822(instance);"),
                ("YoutubePlayer.prototype.currentTime=function(val){var currentYoutubePlayer=this.currentYoutubePlayer;if(",
                 "YoutubePlayer.prototype.currentTime=function(val){var currentYoutubePlayer=this.currentYoutubePlayer;if(null==val&&!currentYoutubePlayer)return this.ytFinalTime20261223;if(")
            };
            foreach (var replacement in replacements)
            {
                if (!ReplaceRequired(ref patched, replacement.Before, replacement.After, "iframe playback teardown"))
                    return source;
            }
            return patched.Replace("function ytPluginPatch20260606(){return 1}",
                "function ytPluginPatch20260606(){return 1}" + IframeTeardownHelper, StringComparison.Ordinal);
        }

        private const string IframeTeardownHelper = @"
function ytPluginDisposePlayback20260908(instance,triggerStopped){
    var player=instance.currentYoutubePlayer,dlg=instance.videoDialog,
        timer=instance.timeUpdateInterval,resize=instance.resizeListener,
        signal=instance.ytAbortSignal20260908,abort=instance.ytAbortHandler20260908,
        reject=instance.ytStartReject20260908,active=!!(player||dlg||reject),time=0;
    try{time=player&&player.getCurrentTime&&player.getCurrentTime()}catch(e){}
    // Emby asks for the position after this teardown. While YouTube loads or shows an
    // advertisement it reports 0, which would erase the resume point: keep the start then.
    if(active)instance.ytFinalTime20261223=1e3*(time||instance.ytStartSeconds20261223||0);
    instance.ytGeneration20260908=(instance.ytGeneration20260908||0)+1;
    instance.currentYoutubePlayer=null;instance.videoDialog=null;
    instance.timeUpdateInterval=null;instance.resizeListener=null;
    instance.ytAbortSignal20260908=null;instance.ytAbortHandler20260908=null;
    instance.ytStartReject20260908=null;
    ytPluginStopCaptionGuard20260822(instance);
    try{signal&&abort&&signal.removeEventListener('abort',abort)}catch(e){}
    try{timer&&timer.destroy()}catch(e){}
    try{resize&&(window.removeEventListener('resize',resize),window.removeEventListener('orientationChange',resize))}catch(e){}
    try{player&&player.stopVideo&&player.stopVideo()}catch(e){}
    try{player&&player.destroy&&player.destroy()}catch(e){}
    // Detach even when YouTube rejects stop/destroy during an advertisement.
    if(dlg){try{var frames=dlg.querySelectorAll('iframe');for(var i=0;i<frames.length;i++)frames[i].src='about:blank'}catch(e){}
        try{dlg.parentNode&&dlg.parentNode.removeChild(dlg)}catch(e){}}
    try{reject&&reject()}catch(e){}
    // Notify only after teardown: a handler may immediately start another item.
    active&&triggerStopped&&_events.default.trigger(instance,'stopped',[{}]);
}
";

        private static string PatchWebViewPlayer(string source)
        {
            if (source.Contains(PatchMarker, StringComparison.Ordinal))
                return source;

            var patched = source;
            if (!InjectPlayerPatchHelpers(ref patched, "webview"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "iframeBaseUrl=\"https://mediabrowser.github.io\",iframeUrl=iframeBaseUrl+\"/youtube-embed\"",
                    "iframeBaseUrl=window.location.origin,iframeUrl=\"modules/youtubeplayer/youtube-embed.html\"",
                    "webview local player"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "if(event.origin===iframeBaseUrl){var data=event.data,",
                    "if(event.origin===iframeBaseUrl&&this.videoDialog&&this.videoDialog.querySelector(\"iframe\")&&event.source===this.videoDialog.querySelector(\"iframe\").contentWindow){var data=event.data,",
                    "webview message source validation"))
            {
                return source;
            }

            ReplaceOptional(ref patched,
                "switch(event){case\"youtubePlayerReady\":",
                "switch(event){case\"youtubeAutoplayBlocked\":ytPluginDiag20260606(\"wv-autoplay-blocked\");break;"
                    + "case\"youtubeAutoplayRetryMuted\":ytPluginDiag20260606(\"wv-autoplay-retry-muted\");break;"
                    + "case\"youtubeAutoplayRetryFailed\":ytPluginDiag20260606(\"wv-autoplay-retry-failed\");break;"
                    + "case\"youtubeAutoplayRecoveredMuted\":ytPluginDiag20260606(\"wv-autoplay-recovered-muted\");break;"
                    + "case\"youtubePlayerReady\":");

            if (!ReplaceRequired(ref patched,
                    "instance.playerData=null,triggerStopped&&_events.default.trigger(instance,\"stopped\",[{}])}",
                    // Emby reads the position for its stop report inside "stopped". Before
                    // the first status message that is the requested start, never 0.
                    "instance.ytFinalTime20261223=1e3*(instance.playerData&&instance.playerData.currentTime||instance.ytStartSeconds20261223||0),instance.playerData=null,instance.destroy(),triggerStopped&&_events.default.trigger(instance,\"stopped\",[{}])}",
                    "webview deterministic teardown on end"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "function stopInternal(instance,destroyPlayer,triggerStopped){var _instance$videoDialog3=null==(_instance$videoDialog3=instance.videoDialog)?void 0:_instance$videoDialog3.querySelector(\"iframe\");_instance$videoDialog3&&(sendMessage(_instance$videoDialog3,\"stopVideo\"),onEndedInternal(instance,triggerStopped)),destroyPlayer&&instance.destroy()}",
                    "function stopInternal(instance,destroyPlayer,triggerStopped){var wasActive=!!(instance.videoDialog||instance.playerData),_instance$videoDialog3=null==(_instance$videoDialog3=instance.videoDialog)?void 0:_instance$videoDialog3.querySelector(\"iframe\");if(!wasActive)return;try{_instance$videoDialog3&&sendMessage(_instance$videoDialog3,\"stopVideo\")}catch(e){}onEndedInternal(instance,triggerStopped)}",
                    "webview deterministic teardown on stop"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "[\"VolumeUp\",\"VolumeDown\",\"Mute\",\"Unmute\",\"ToggleMute\",\"SetVolume\"]",
                    "[\"VolumeUp\",\"VolumeDown\",\"Mute\",\"Unmute\",\"ToggleMute\",\"SetVolume\",\"Seek\",\"SeekRelative\"]",
                    "webview seek support"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "YoutubePlayer.prototype.setSubtitleStreamIndex=function(index){},",
                    "YoutubePlayer.prototype.setSubtitleStreamIndex=function(index){var iframe=this.videoDialog&&this.videoDialog.querySelector(\"iframe\");iframe&&sendMessage(iframe,\"forceCaptionsOff\",[]);return Promise.resolve()},",
                    "webview permanent caption-off selection"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "var _instance$videoDialog=null==(_instance$videoDialog=this.videoDialog)?void 0:_instance$videoDialog.querySelector(\"iframe\");_instance$videoDialog&&sendMessage(_instance$videoDialog,\"playVideo\");break;",
                    "var startSeconds=null==lastPlayerData?void 0:lastPlayerData.startTime,_instance$videoDialog=null==(_instance$videoDialog=this.videoDialog)?void 0:_instance$videoDialog.querySelector(\"iframe\");ytPluginDiag20260606(\"wv-ready\"),_instance$videoDialog&&!lastPlayerData.ytReadyHandled20260908&&(lastPlayerData.ytReadyHandled20260908=!0,lastPlayerData.startTime=0,startSeconds>0&&sendMessage(_instance$videoDialog,\"seekTo\",[startSeconds,!0]),sendMessage(_instance$videoDialog,\"playVideo\"));break;",
                    "webview seek on ready"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    "case\"youtubeStatus\":lastPlayerData.currentTime=data.currentTime,lastPlayerData.volume=data.volume,lastPlayerData.isMuted=data.isMuted,lastPlayerData.duration=data.duration,_events.default.trigger(this,\"timeupdate\");break;",
                    "case\"youtubeStatus\":lastPlayerData.currentTime=data.currentTime,lastPlayerData.startTime>0&&data.currentTime>=lastPlayerData.startTime&&(lastPlayerData.startTime=0),lastPlayerData.volume=data.volume,lastPlayerData.isMuted=data.isMuted,lastPlayerData.duration=data.duration,_events.default.trigger(this,\"timeupdate\");break;",
                    "webview consume start on confirmed progress"))
            {
                return source;
            }

            if (!ReplaceRequired(ref patched,
                    // Without the tail: builds differ in what follows the seekTo message.
                    "YoutubePlayer.prototype.currentTime=function(val){var playerData;if(null==val)return null!=(null==(playerData=this.playerData)?void 0:playerData.currentTime)?1e3*playerData.currentTime:null;",
                    "YoutubePlayer.prototype.currentTime=function(val){var playerData;if(null==val)return null!=(null==(playerData=this.playerData)?void 0:playerData.currentTime)?1e3*playerData.currentTime:this.playerData?null:this.ytFinalTime20261223;this.playerData&&(this.playerData.startTime=0);",
                    "webview cancel start on explicit seek"))
            {
                return source;
            }

            const string currentPlay = "var instance=this;return new Promise";
            if (patched.Contains(currentPlay, StringComparison.Ordinal))
            {
                if (!ReplaceRequired(ref patched,
                        currentPlay,
                        "var instance=this,params;return new Promise",
                        "webview 4.10 params var"))
                {
                    return source;
                }

                if (!ReplaceRequired(ref patched,
                        "else instance.playerData={resolve:resolve,reject:reject,signal:signal},function(instance,options){",
                        "else params=new URLSearchParams(options.url.split(\"?\")[1]),instance.playerData={resolve:resolve,reject:reject,signal:signal,startTime:instance.ytStartSeconds20261223=ytPluginStartSeconds20260606(params)},function(instance,options,params){",
                        "webview 4.10 parse start"))
                {
                    return source;
                }

                if (!ReplaceRequired(ref patched,
                        "new URLSearchParams(options.url.split(\"?\")[1]).get(\"v\")",
                        "params.get(\"v\")",
                        "webview 4.10 video id"))
                {
                    return source;
                }
            }
            else
            {
                if (!ReplaceRequired(ref patched,
                        "YoutubePlayer.prototype.play=function(options,signal){var instance;return",
                        "YoutubePlayer.prototype.play=function(options,signal){var instance,params;return",
                        "webview legacy params var"))
                {
                    return source;
                }

                if (!ReplaceRequired(ref patched,
                        "signal.aborted?reject(getSignalRejectReason(signal)):(instance.playerData={resolve:resolve,reject:reject,signal:signal},function(instance,options){var dlg=document.querySelector(\".youtubePlayerContainer\"),instance=(dlg||((dlg=document.createElement(\"div\")).classList.add(\"youtubePlayerContainer\"),document.body.insertBefore(dlg,document.body.firstChild),instance.videoDialog=dlg),window.removeEventListener(\"message\",instance.boundOnWindowMessage),window.addEventListener(\"message\",instance.boundOnWindowMessage),new URLSearchParams(options.url.split(\"?\")[1]).get(\"v\"));",
                        "signal.aborted?reject(getSignalRejectReason(signal)):(params=new URLSearchParams(options.url.split(\"?\")[1]),instance.playerData={resolve:resolve,reject:reject,signal:signal,startTime:instance.ytStartSeconds20261223=ytPluginStartSeconds20260606(params)},function(instance,options,params){var dlg=document.querySelector(\".youtubePlayerContainer\"),instance=(dlg||((dlg=document.createElement(\"div\")).classList.add(\"youtubePlayerContainer\"),document.body.insertBefore(dlg,document.body.firstChild),instance.videoDialog=dlg),window.removeEventListener(\"message\",instance.boundOnWindowMessage),window.addEventListener(\"message\",instance.boundOnWindowMessage),params.get(\"v\"));",
                        "webview legacy parse start"))
                {
                    return source;
                }
            }

            if (!ReplaceRequired(ref patched,
                    "}(instance,options),options.fullscreen&&",
                    "}(instance,options,params),options.fullscreen&&",
                    "webview pass params"))
            {
                return source;
            }

            ReplaceOptional(ref patched,
                "src=\"'+(iframeUrl+\"?videoId=\"+instance)+'\"",
                "src=\"'+(iframeUrl+\"?videoId=\"+instance+\"&playsinline=1&enablejsapi=1\")+'\"");

            // Diagnostic beacons at the webview player's own console.log points.
            ReplaceOptional(ref patched,
                "console.log(\"youtube playing: \"+options.url)",
                "(ytPluginDiag20260606(\"wv-play\"),console.log(\"youtube playing: \"+options.url))");
            ReplaceOptional(ref patched,
                "console.log(\"youtubeData: \"+youtubeData)",
                "(ytPluginDiag20260606(\"wv-state-\"+youtubeData),console.log(\"youtubeData: \"+youtubeData))");
            ReplaceOptional(ref patched,
                "console.log(\"youtubeplayer, received error code during playback : \"+youtubeData)",
                "(ytPluginDiag20260606(\"wv-err-\"+youtubeData),console.log(\"youtubeplayer, received error code during playback : \"+youtubeData))");

            PatchLocalPlayerFlag(ref patched, "webview");
            if (!PatchCanPlayItem(ref patched, "webview"))
                return source;

            return patched;
        }

        private static bool InjectPlayerPatchHelpers(ref string source, string moduleName)
        {
            if (source.Contains(PatchMarker, StringComparison.Ordinal))
                return true;

            const string cssLoader = "require([\"css!modules/youtubeplayer/style.css\"]);";
            if (source.Contains(cssLoader, StringComparison.Ordinal))
            {
                source = source.Replace(
                    cssLoader,
                    cssLoader + PlayerPatchHelpers,
                    StringComparison.Ordinal);
                return true;
            }

            const string legacyAbortHelper =
                "function getSignalRejectReason(signal){signal=signal.reason;return signal||((signal=new Error(\"Aborted\")).name=\"AbortError\"),signal}";
            if (source.Contains(legacyAbortHelper, StringComparison.Ordinal))
            {
                source = source.Replace(
                    legacyAbortHelper,
                    legacyAbortHelper + PlayerPatchHelpers,
                    StringComparison.Ordinal);
                return true;
            }

            YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player patch pattern missing: {moduleName} helper injection.");
            return false;
        }

        private static void PatchLocalPlayerFlag(ref string source, string moduleName)
        {
            if (source.Contains("this.isLocalPlayer", StringComparison.Ordinal))
                return;

            var patched = false;
            patched |= ReplaceOptional(ref source,
                "this.name=\"Youtube Player\",this.type=\"mediaplayer\",this.id=\"youtubeplayer\",this.priority=1",
                "this.name=\"Youtube Player\",this.type=\"mediaplayer\",this.id=\"youtubeplayer\",this.isLocalPlayer=!0,this.priority=1");
            patched |= ReplaceOptional(ref source,
                "this.name=\"YouTube Player\",this.type=\"mediaplayer\",this.id=\"youtubeplayer\",this.priority=1",
                "this.name=\"YouTube Player\",this.type=\"mediaplayer\",this.id=\"youtubeplayer\",this.isLocalPlayer=!0,this.priority=1");
            patched |= ReplaceOptional(ref source,
                "this.name=\"Youtube Player\";this.type=\"mediaplayer\";this.id=\"youtubeplayer\";this.priority=1",
                "this.name=\"Youtube Player\";this.type=\"mediaplayer\";this.id=\"youtubeplayer\";this.isLocalPlayer=!0;this.priority=1");
            patched |= ReplaceOptional(ref source,
                "this.name=\"YouTube Player\";this.type=\"mediaplayer\";this.id=\"youtubeplayer\";this.priority=1",
                "this.name=\"YouTube Player\";this.type=\"mediaplayer\";this.id=\"youtubeplayer\";this.isLocalPlayer=!0;this.priority=1");

            if (!patched && _optionalPatchLogsRemaining > 0)
            {
                _optionalPatchLogsRemaining--;
                YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player optional isLocalPlayer patch not applied for {moduleName}; pattern not found.");
            }
        }

        private static bool PatchCanPlayItem(ref string source, string moduleName)
        {
            if (source.Contains("return ytPluginCanPlayItem20260606(item)", StringComparison.Ordinal))
                return true;

            var patched = false;
            patched |= ReplaceOptional(ref source,
                "canPlayItem:function(item){return!1}",
                "canPlayItem:function(item){return ytPluginCanPlayItem20260606(item)}");
            patched |= ReplaceOptional(ref source,
                "canPlayItem:function(){return!1}",
                "canPlayItem:function(item){return ytPluginCanPlayItem20260606(item)}");
            patched |= ReplaceOptional(ref source,
                "canPlayItem(item){return!1}",
                "canPlayItem(item){return ytPluginCanPlayItem20260606(item)}");
            patched |= ReplaceOptional(ref source,
                "canPlayItem(){return!1}",
                "canPlayItem(item){return ytPluginCanPlayItem20260606(item)}");
            patched |= ReplaceOptional(ref source,
                "YoutubePlayer.prototype.canPlayItem=function(item){return!1}",
                "YoutubePlayer.prototype.canPlayItem=function(item){return ytPluginCanPlayItem20260606(item)}");
            patched |= ReplaceOptional(ref source,
                "YoutubePlayer.prototype.canPlayItem=function(){return!1}",
                "YoutubePlayer.prototype.canPlayItem=function(item){return ytPluginCanPlayItem20260606(item)}");

            if (!patched && _optionalPatchLogsRemaining > 0)
            {
                _optionalPatchLogsRemaining--;
                YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player optional canPlayItem patch not applied for {moduleName}; pattern not found.");
            }

            return patched;
        }

        private static void ApplyIframeHostOptionsWrap(ref string source)
        {
            const string startOld = "new YT.Player(\"player\",{height:";
            const string startNew = "new YT.Player(\"player\",Object.assign({},ytPluginHostOptions20260617(),{height:";
            const string legacyEndOld = "},playerVars:ytPluginPlayerVars20260822(playerVars,startSeconds)}),(resizeListener=";
            const string legacyEndNew = "},playerVars:ytPluginPlayerVars20260822(playerVars,startSeconds)})),(resizeListener=";
            const string currentEndOld = "},playerVars:ytPluginPlayerVars20260822(playerVars,startSeconds)}),instance.resizeListener);";
            const string currentEndNew = "},playerVars:ytPluginPlayerVars20260822(playerVars,startSeconds)})),instance.resizeListener);";

            // Both edits balance each other (opening wrap + its closing paren),
            // so commit only when BOTH anchors are present. A partial apply can
            // never unbalance the parentheses, and a full miss leaves the prior
            // iframe patches untouched.
            if (!source.Contains(startOld, StringComparison.Ordinal))
            {
                if (_optionalPatchLogsRemaining > 0)
                {
                    _optionalPatchLogsRemaining--;
                    YouTubeChannel.LogPublic("[YT] Dashboard iframe host-options wrap skipped; anchors not found (rest of iframe patch kept).");
                }
                return;
            }

            var endOld = source.Contains(currentEndOld, StringComparison.Ordinal)
                ? currentEndOld
                : source.Contains(legacyEndOld, StringComparison.Ordinal)
                    ? legacyEndOld
                    : null;
            var endNew = string.Equals(endOld, currentEndOld, StringComparison.Ordinal)
                ? currentEndNew
                : legacyEndNew;
            if (endOld == null)
            {
                if (_optionalPatchLogsRemaining > 0)
                {
                    _optionalPatchLogsRemaining--;
                    YouTubeChannel.LogPublic("[YT] Dashboard iframe host-options wrap skipped; closing anchor not found (rest of iframe patch kept).");
                }
                return;
            }

            source = source
                .Replace(startOld, startNew, StringComparison.Ordinal)
                .Replace(endOld, endNew, StringComparison.Ordinal);
        }

        private static bool ReplaceOptional(ref string source, string oldValue, string newValue)
        {
            if (!source.Contains(oldValue, StringComparison.Ordinal))
                return false;

            source = source.Replace(oldValue, newValue, StringComparison.Ordinal);
            return true;
        }

        private static bool ReplaceRequired(ref string source, string oldValue, string newValue, string label)
        {
            if (!source.Contains(oldValue, StringComparison.Ordinal))
            {
                // Once per pattern: every page load of every client requests these files again.
                if (MissingPatterns.TryAdd(label, 0))
                    YouTubeChannel.LogPublic($"[YT] Dashboard YouTube player patch pattern missing: {label}.");
                return false;
            }

            source = source.Replace(oldValue, newValue, StringComparison.Ordinal);
            return true;
        }

        private static bool IsTargetResource(string? resourceName)
        {
            // Intercept only the YouTube player modules plus app.js' small
            // player-registration block. index.html and apploader.js stay under
            // Emby's original generation path.
            var normalized = NormalizeResourceName(resourceName);
            return IsAppResource(normalized)
                   || normalized.EndsWith("modules/youtubeplayer/plugin.js", StringComparison.OrdinalIgnoreCase)
                   || normalized.EndsWith("modules/youtubeplayer/plugin_webview.js", StringComparison.OrdinalIgnoreCase)
                   || IsPlaybackManagerResource(normalized)
                   || IsVideoOsdResource(normalized)
                   || IsEmbedResource(normalized);
        }

        // Whole file name: serviceworker-app.js ends with "app.js" too and registers no player.
        private static bool IsAppResource(string? resourceName) =>
            ("/" + NormalizeResourceName(resourceName))
                .EndsWith("/app.js", StringComparison.OrdinalIgnoreCase);

        private static bool IsVideoOsdResource(string? resourceName) =>
            NormalizeResourceName(resourceName)
                .EndsWith("videoosd/videoosd.js", StringComparison.OrdinalIgnoreCase);

        private static bool IsPlaybackManagerResource(string? resourceName) =>
            NormalizeResourceName(resourceName)
                .EndsWith("modules/common/playback/playbackmanager.js", StringComparison.OrdinalIgnoreCase);

        private static bool IsEmbedResource(string? resourceName)
        {
            var normalized = NormalizeResourceName(resourceName);
            return normalized.EndsWith("modules/youtubeplayer/youtube-embed.html", StringComparison.OrdinalIgnoreCase)
                   // Older WebView bundles requested the embedded page by its
                   // original resource filename. On Linux, letting that legacy
                   // alias reach Emby's static-file handler produces a 404 and
                   // FileNotFoundException because it is not a dashboard file.
                   // Serve the same embedded page before filesystem routing.
                   || normalized.EndsWith("modules/youtubeplayer/youtubeembed.html", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeResourceName(string? resourceName)
        {
            var normalized = (resourceName ?? string.Empty)
                .Replace('\\', '/')
                .TrimStart('/')
                .Replace("../", string.Empty, StringComparison.Ordinal);

            var queryStart = normalized.IndexOfAny(new[] { '?', '#' });
            return queryStart >= 0 ? normalized.Substring(0, queryStart) : normalized;
        }

        private static string GetContentType(string? resourceName)
        {
            var normalized = NormalizeResourceName(resourceName);
            return normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                ? "text/html; charset=UTF-8"
                : "application/x-javascript";
        }

        // Full four-part version plus a dashboard patch revision: hotfix deploys can keep
        // the same assembly version, but browsers must still refetch patched modules.
        private static string PluginVersion =>
            typeof(DashboardYouTubePlayerInterceptor).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

        private const string DashboardPatchRevision = "20261223-youtube-web-single-manager-v17";

        private static string PluginCacheQueryPart =>
            $"ytplugin={PluginVersion}&ytpatch={DashboardPatchRevision}";

        private const string PlayerPatchHelpers =
            "function ytPluginPatch20260606(){return 1}"
            + "function ytPluginStartSeconds20260606(params){var raw=params.get(\"start\")||params.get(\"t\");if(!raw)return 0;if(/^\\d+$/.test(raw))return parseInt(raw,10);var match=/^(?:(\\d+)h)?(?:(\\d+)m)?(?:(\\d+)s?)?$/.exec(raw);return match?3600*parseInt(match[1]||\"0\",10)+60*parseInt(match[2]||\"0\",10)+parseInt(match[3]||\"0\",10):0}"
            + "function ytPluginCanPlayItem20260606(item){try{var yt=/^(https?:\\/\\/)?([^\\/]+\\.)?(youtube\\.com|youtu\\.be)\\//i,sources=item&&(item.MediaSources||item.mediaSources)||[];for(var i=0;i<sources.length;i++){var source=sources[i]||{},path=source.Path||source.path||source.DirectStreamUrl||source.directStreamUrl;if(path&&yt.test(path))return!0}var path=item&&(item.Path||item.path);return!!(path&&yt.test(path))}catch(e){return!1}}"
            + "function ytPluginPlayerVars20260822(playerVars,startSeconds){var result=Object.assign({},playerVars,{enablejsapi:1,playsinline:1,controls:1,disablekb:0,cc_load_policy:0,origin:window.location.origin,widget_referrer:window.location.href});delete result.cc_lang_pref;startSeconds>0&&(result.start=startSeconds);return result}"
            + "function ytPluginForceCaptionsOff20260822(player){if(!player||player.ytPluginCaptionForceBusy20260822)return!1;var applied=!1;player.ytPluginCaptionForceBusy20260822=!0;try{try{typeof player.setOption===\"function\"&&(player.setOption(\"captions\",\"track\",{}),applied=!0)}catch(e){}try{typeof player.unloadModule===\"function\"&&(player.unloadModule(\"captions\"),applied=!0)}catch(e){}}finally{player.ytPluginCaptionForceBusy20260822=!1}return applied}"
            + "function ytPluginStopCaptionGuard20260822(instance){try{if(!instance)return;var timers=instance.ytCaptionOffTimers||[];for(var i=0;i<timers.length;i++)clearTimeout(timers[i]);instance.ytCaptionOffTimers=[];instance.ytCaptionOffInterval&&(clearInterval(instance.ytCaptionOffInterval),instance.ytCaptionOffInterval=0);instance.ytCaptionOffPlayer=null}catch(e){}}"
            + "function ytPluginStartCaptionGuard20260822(instance,player){try{if(!instance||!instance.videoDialog||!player)return;ytPluginStopCaptionGuard20260822(instance);instance.ytCaptionOffPlayer=player;var keep=function(){instance.videoDialog&&instance.ytCaptionOffPlayer===player&&instance.currentYoutubePlayer===player&&ytPluginForceCaptionsOff20260822(player)};keep();instance.ytCaptionOffTimers=[100,500,1500,4000].map(function(delay){return setTimeout(keep,delay)});instance.ytCaptionOffInterval=setInterval(keep,2000)}catch(e){}}"
            // Diagnostic beacon: pings the server so the in-webview playback flow is
            // visible in the plugin log as [YT][DIAG] lines (client console is unreachable).
            // The server logs signed-in users only; the token travels in a header, never in the URL.
            + "function ytPluginDiag20260606(m){try{var api=globalThis.ApiClient,token=api&&api.accessToken&&api.accessToken();token&&globalThis.fetch&&fetch(\"modules/youtubeplayer/ytdiag.js?m=\"+encodeURIComponent(m)+\"&t=\"+Date.now(),{headers:{\"X-Emby-Token\":token}}).catch(function(){})}catch(e){}}"
            + "function ytPluginHostOptions20260617(){try{var ua=(globalThis.navigator&&navigator.userAgent)||\"\";if(!/AFT|Fire[ \\/-]?TV|Android[ \\/-]?TV/i.test(ua)&&/Android|SamsungBrowser/i.test(ua)){ytPluginDiag20260606(\"if-host-nocookie\");return{host:\"https://www.youtube-nocookie.com\"}}}catch(e){}return{}}";

        private static object? GetProperty(object source, string name)
        {
            return source.GetType()
                .GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(source);
        }

        private static string? _dashboardPath;

        // Emby 4.10 exposes WebAppService.DashboardUIPath; 4.11 obfuscates the
        // name, so without it no web module was patched at all. Fall back to
        // any string member of the service that names the folder serving
        // app.js, then to the default "dashboard-ui" beside the server binaries.
        private static string? GetDashboardPath(object service)
        {
            var named = GetStringProperty(service, "DashboardUIPath");
            if (!string.IsNullOrWhiteSpace(named))
                return named;
            if (_dashboardPath != null)
                return _dashboardPath;

            static bool IsWebRoot(string? path) =>
                !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path)
                && File.Exists(Path.Combine(path, "app.js")) && File.Exists(Path.Combine(path, "index.html"));

            const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string? found = null;
            try
            {
                found = service.GetType().GetProperties(Members)
                    .Where(property => property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
                    .Select(property => { try { return property.GetValue(service) as string; } catch { return null; } })
                    .Concat(service.GetType().GetFields(Members).Where(field => field.FieldType == typeof(string))
                        .Select(field => field.GetValue(service) as string))
                    .FirstOrDefault(IsWebRoot);
            }
            catch (Exception) { }
            found ??= new[] { Path.Combine(AppContext.BaseDirectory, "dashboard-ui") }.FirstOrDefault(IsWebRoot);
            if (found != null)
            {
                _dashboardPath = found;
                YouTubeChannel.LogPublic("[YT] Dashboard web folder resolved without DashboardUIPath.");
            }
            return found;
        }

        private static string? GetStringProperty(object source, string name)
        {
            return GetProperty(source, name) as string;
        }

        private static object? GetField(object source, string name)
        {
            return source.GetType()
                .GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(source);
        }

        private static Type? FindLoadedType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var type = assembly.GetType(fullName, throwOnError: false);
                    if (type != null)
                        return type;
                }
                catch
                {
                    // Ignore assemblies that cannot be inspected.
                }
            }

            return Type.GetType(fullName, throwOnError: false);
        }

        private static void InvokeHarmonyPatch(object harmony, MethodInfo original, object prefix)
        {
            EmbyPatchSafety.RequirePatchable(new[] { original });
            var patchMethod = harmony.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "Patch")
                        return false;

                    var parameters = m.GetParameters();
                    return parameters.Length >= 2
                           && typeof(MethodBase).IsAssignableFrom(parameters[0].ParameterType)
                           && parameters.Any(p => string.Equals(p.Name, "prefix", StringComparison.OrdinalIgnoreCase));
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
                else
                    args[i] = null;
            }

            patchMethod.Invoke(harmony, args);
        }
    }
}
