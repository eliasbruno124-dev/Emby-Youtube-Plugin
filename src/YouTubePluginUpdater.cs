using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Services;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.YouTubePlugin
{
    [Route("/YouTubePlugin/Update/Status", "GET", Summary = "Returns the installed and the latest published plugin version.")]
    [Authenticated(Roles = "Admin")]
    public class GetYouTubePluginUpdateStatus : IReturn<YouTubePluginUpdateStatus>
    {
        public bool Refresh { get; set; }
    }

    [Route("/YouTubePlugin/Update/Install", "POST", Summary = "Downloads the latest published plugin release and replaces the plugin file. Takes effect after a server restart.")]
    [Authenticated(Roles = "Admin")]
    public class InstallYouTubePluginUpdate : IReturn<YouTubePluginUpdateStatus>
    {
    }

    [Route("/YouTubePlugin/Update/RestartStatus", "GET", Summary = "Returns a fresh server playback count without an update check.")]
    [Authenticated(Roles = "Admin")]
    public class GetYouTubePluginRestartStatus : IReturn<YouTubePluginRestartStatus>
    {
    }

    public sealed class YouTubePluginRestartStatus
    {
        public string? PendingRestartVersion { get; set; }
        public bool CanSelfRestart { get; set; }
        public int? ActivePlaybacks { get; set; }
    }

    public sealed class YouTubePluginUpdateStatus
    {
        public string InstalledVersion { get; set; } = string.Empty;
        public string? LatestVersion { get; set; }
        public bool UpdateAvailable { get; set; }
        public string? ReleaseUrl { get; set; }
        public string? PublishedAt { get; set; }
        public bool CanInstall { get; set; }
        public string? InstallBlockedReason { get; set; }
        public string? PendingRestartVersion { get; set; }
        public bool CanSelfRestart { get; set; }
        public int? ActivePlaybacks { get; set; }
        public string? CheckedAt { get; set; }
        public string? Error { get; set; }
    }

    public sealed class YouTubePluginUpdateService : IService
    {
        public async Task<object> Get(GetYouTubePluginUpdateStatus request)
        {
            await YouTubePluginUpdater.RefreshAsync(request.Refresh, CancellationToken.None).ConfigureAwait(false);
            return YouTubePluginUpdater.BuildStatus(null);
        }

        public object Get(GetYouTubePluginRestartStatus request)
        {
            return YouTubePluginUpdater.BuildRestartStatus();
        }

        public async Task<object> Post(InstallYouTubePluginUpdate request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var error = await YouTubePluginUpdater.InstallAsync(timeout.Token).ConfigureAwait(false);
            return YouTubePluginUpdater.BuildStatus(error);
        }
    }

    // Update notice and one-click update from the GitHub releases of this
    // repository. The check runs on the server (not in the browser) so the
    // notice also reaches the Emby activity log without anyone opening the
    // settings page. Installing only replaces the plugin file; Emby loads it
    // on its next start, and the admin decides when that is.
    internal static class YouTubePluginUpdater
    {
        private const string Repository = "eliasbruno124-dev/Emby-Youtube-Plugin";
        private const string AssetName = "Emby.YouTubePlugin.dll";
        private const string ExpectedAssemblyName = "Emby.YouTubePlugin";
        private const string DownloadSuffix = ".download";
        private const string ReplacedSuffix = ".replaced";
        private const long MaxAssetBytes = 64L * 1024 * 1024;

        private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(1);
        private static readonly TimeSpan FailureCacheLifetime = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

        private static readonly Version InstalledVersion =
            Normalize(typeof(YouTubePluginUpdater).Assembly.GetName().Version) ?? new Version(0, 0, 0, 0);

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim CheckGate = new(1, 1);
        private static readonly SemaphoreSlim InstallGate = new(1, 1);

        private static Release? _latest;
        private static DateTime _checkedUtc = DateTime.MinValue;
        private static string? _lastError;
        private static DateTime _lastFailureUtc = DateTime.MinValue;
        private static Version? _pendingRestartVersion;
        private static Timer? _timer;

        private sealed record ReleaseCheck(Release? Release, string? Error);

        private sealed record Release(
            Version Version,
            string Tag,
            string? HtmlUrl,
            string? PublishedAt,
            string? AssetUrl,
            long AssetSize,
            string? AssetSha256);

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(YouTubeHttpClientFactory.CreateHandler(
                allowAutoRedirect: true,
                DecompressionMethods.GZip | DecompressionMethods.Deflate))
            {
                Timeout = TimeSpan.FromMinutes(2)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"Emby-YouTube-Plugin/{InstalledVersion}");
            return client;
        }

        internal static void Start()
        {
            RemoveLeftovers();
            _timer?.Dispose();
            _timer = new Timer(_ => _ = PeriodicCheckAsync(), null, FirstCheckDelay, CheckInterval);
        }

        internal static void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private static async Task PeriodicCheckAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                var check = await RefreshReleaseAsync(force: true, timeout.Token, Http).ConfigureAwait(false);
                var latest = check.Release;
                if (latest != null && latest.Version > InstalledVersion)
                    AnnounceOnce(latest);
            }
            catch (Exception ex)
            {
                Log($"[YT] Update check failed: {ex.Message}");
            }
        }

        internal static async Task RefreshAsync(bool force, CancellationToken cancellationToken)
        {
            await RefreshReleaseAsync(force, cancellationToken, Http).ConfigureAwait(false);
        }

        // The returned result belongs to this check, not to the last successful
        // cache entry. In particular, installation must never fall back to that
        // entry when its own forced refresh fails or another caller refreshes.
        private static async Task<ReleaseCheck> RefreshReleaseAsync(bool force, CancellationToken cancellationToken, HttpClient http)
        {
            await CheckGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!force)
                {
                    var now = DateTime.UtcNow;
                    if (_lastError != null)
                    {
                        if (now >= _lastFailureUtc && now - _lastFailureUtc < FailureCacheLifetime)
                            return new ReleaseCheck(null, _lastError);
                    }
                    else if (_latest != null && now >= _checkedUtc && now - _checkedUtc < CacheLifetime)
                    {
                        return new ReleaseCheck(_latest, null);
                    }
                }

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"https://api.github.com/repos/{Repository}/releases/latest");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    Log($"[YT] Update check: GitHub answered {(int)response.StatusCode}");
                    return FailedCheck($"GitHub answered {(int)response.StatusCode}.");
                }

                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
                var release = ParseRelease(doc.RootElement);
                if (release == null)
                    return FailedCheck("The latest GitHub release has no readable version.");

                _latest = release;
                _checkedUtc = DateTime.UtcNow;
                _lastError = null;
                _lastFailureUtc = DateTime.MinValue;
                Log($"[YT] Update check: installed {InstalledVersion}, latest {release.Version}");
                return new ReleaseCheck(release, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
                                           or OperationCanceledException)
            {
                Log($"[YT] Update check failed: {ex.Message}");
                return FailedCheck("GitHub could not be reached.");
            }
            finally
            {
                CheckGate.Release();
            }
        }

        private static ReleaseCheck FailedCheck(string error)
        {
            _lastError = error;
            _lastFailureUtc = DateTime.UtcNow;
            // Keep the last successful version for the status display only.
            return new ReleaseCheck(null, error);
        }

        private static Release? ParseRelease(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                return null;

            var tag = GetString(root, "tag_name");
            var version = ParseVersion(tag);
            if (tag == null || version == null)
                return null;

            string? assetUrl = null;
            string? sha256 = null;
            long size = 0;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object
                        || !string.Equals(GetString(asset, "name"), AssetName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    assetUrl = GetString(asset, "browser_download_url");
                    if (asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number)
                        s.TryGetInt64(out size);
                    var digest = GetString(asset, "digest");
                    if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha256 = digest.Substring("sha256:".Length).Trim().ToLowerInvariant();
                    break;
                }
            }

            return new Release(
                version,
                tag,
                GetString(root, "html_url"),
                GetString(root, "published_at"),
                assetUrl,
                size,
                sha256);
        }

        internal static YouTubePluginUpdateStatus BuildStatus(string? error)
        {
            var latest = _latest;
            var pending = _pendingRestartVersion;
            var host = Plugin.AppHost;
            var status = new YouTubePluginUpdateStatus
            {
                InstalledVersion = InstalledVersion.ToString(4),
                LatestVersion = latest?.Version.ToString(4),
                UpdateAvailable = latest != null && latest.Version > InstalledVersion,
                ReleaseUrl = latest?.HtmlUrl,
                PublishedAt = latest?.PublishedAt,
                PendingRestartVersion = pending?.ToString(4),
                CanSelfRestart = SafeGet(() => host?.CanSelfRestart ?? false),
                ActivePlaybacks = CountActivePlaybacks(),
                CheckedAt = latest == null ? null : _checkedUtc.ToString("o"),
                Error = error ?? _lastError
            };

            status.InstallBlockedReason = status.Error != null
                ? "The update check did not succeed. Retry before installing."
                : InstallBlockedReason(latest, pending);
            status.CanInstall = status.UpdateAvailable && status.InstallBlockedReason == null;
            return status;
        }

        private static string? InstallBlockedReason(Release? latest, Version? pending)
        {
            if (latest == null || latest.Version <= InstalledVersion)
                return null;
            if (pending != null && pending >= latest.Version)
                return "Already installed. Restart Emby to finish the update.";
            if (latest.AssetUrl == null)
                return $"The release has no {AssetName}. Update by hand.";
            if (latest.AssetSha256 == null)
                return "GitHub lists no checksum for this release. Update by hand.";
            if (latest.AssetSize <= 0 || latest.AssetSize > MaxAssetBytes)
                return "The release file has an unexpected size. Update by hand.";
            if (ResolveTargetPath() == null)
                return "The plugin file could not be located. Update by hand.";
            return null;
        }

        internal static Task<string?> InstallAsync(CancellationToken cancellationToken) =>
            InstallAsync(cancellationToken, Http);

        // Explicit transport keeps the forced-check/installation path testable
        // without contacting GitHub or writing any real plugin file.
        private static async Task<string?> InstallAsync(CancellationToken cancellationToken, HttpClient http)
        {
            if (!await InstallGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return "An update is already being installed.";

            string? tempPath = null;
            try
            {
                var releaseCheck = await RefreshReleaseAsync(force: true, cancellationToken, http).ConfigureAwait(false);
                var latest = releaseCheck.Release;
                if (latest == null)
                    return releaseCheck.Error ?? "The latest release could not be read.";
                if (latest.Version <= InstalledVersion)
                    return "This version is already up to date.";
                var blocked = InstallBlockedReason(latest, _pendingRestartVersion);
                if (blocked != null)
                    return blocked;

                var targetPath = ResolveTargetPath()!;
                tempPath = targetPath + DownloadSuffix;
                Log($"[YT] Update: downloading {latest.Tag} to {tempPath}");

                using (var response = await http.GetAsync(latest.AssetUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        return $"Download failed: GitHub answered {(int)response.StatusCode}.";

                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxAssetBytes)
                            return "Download failed: the file is larger than expected.";
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }

                var check = VerifyDownload(tempPath, latest);
                if (check != null)
                {
                    Log($"[YT] Update: rejected download of {latest.Tag}: {check}");
                    return check;
                }

                ReplaceFile(tempPath, targetPath);
                tempPath = null;
                _pendingRestartVersion = latest.Version;
                Log($"[YT] Update: {latest.Version} installed to {targetPath}; restart pending");

                try { Plugin.AppHost?.NotifyPendingRestart(); }
                catch (Exception ex) { Log($"[YT] Update: NotifyPendingRestart failed: {ex.Message}"); }

                CreateActivity(
                    $"YouTube plugin {latest.Version} installed",
                    "Restart Emby Server to finish the update.",
                    "YouTubePluginUpdateInstalled");
                return null;
            }
            catch (OperationCanceledException)
            {
                return "The download took too long and was cancelled.";
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
            {
                Log($"[YT] Update failed: {ex}");
                return $"The update could not be installed: {ex.Message}";
            }
            finally
            {
                if (tempPath != null)
                    TryDelete(tempPath);
                InstallGate.Release();
            }
        }

        private static string? VerifyDownload(string path, Release release)
        {
            var info = new FileInfo(path);
            if (info.Length != release.AssetSize)
                return "Download failed: the file size does not match the release.";

            string actual;
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                actual = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
            if (!string.Equals(actual, release.AssetSha256, StringComparison.Ordinal))
                return "Download failed: the checksum does not match the release.";

            AssemblyName name;
            try { name = AssemblyName.GetAssemblyName(path); }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException)
            {
                return "The downloaded file is not a plugin assembly.";
            }

            if (!string.Equals(name.Name, ExpectedAssemblyName, StringComparison.Ordinal))
                return "The downloaded file is not the YouTube plugin.";
            if (Normalize(name.Version) != release.Version)
                return $"The downloaded file reports version {name.Version}, not {release.Version}.";
            return null;
        }

        // Linux and macOS allow replacing a loaded file directly. Windows may
        // refuse to overwrite a file that is in use but allows renaming it, so
        // the old file is moved aside first and removed on the next start.
        private static void ReplaceFile(string source, string target)
        {
            try
            {
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"[YT] Update: direct replace failed ({ex.Message}); moving the old file aside");
            }

            var aside = target + ReplacedSuffix;
            TryDelete(aside);
            File.Move(target, aside);
            try
            {
                File.Move(source, target);
            }
            catch
            {
                File.Move(aside, target);
                throw;
            }
        }

        private static string? ResolveTargetPath()
        {
            var path = SafeGet(() => Plugin.Instance?.AssemblyFilePath);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;

            path = typeof(YouTubePluginUpdater).Assembly.Location;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;

            var pluginsPath = Plugin.PluginsPath;
            if (!string.IsNullOrWhiteSpace(pluginsPath))
            {
                var candidate = Path.Combine(pluginsPath, AssetName);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private static void RemoveLeftovers()
        {
            var target = ResolveTargetPath();
            if (target == null)
                return;
            TryDelete(target + DownloadSuffix);
            TryDelete(target + ReplacedSuffix);
        }

        private static void AnnounceOnce(Release latest)
        {
            if (_pendingRestartVersion != null && _pendingRestartVersion >= latest.Version)
                return;

            var markerPath = Path.Combine(Plugin.DataPath ?? Path.GetTempPath(), "youtube-update-announced.txt");
            try
            {
                if (File.Exists(markerPath)
                    && string.Equals(File.ReadAllText(markerPath).Trim(), latest.Version.ToString(4), StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (IOException) { }

            CreateActivity(
                $"YouTube plugin update available: {latest.Version.ToString(4)}",
                $"Installed: {InstalledVersion.ToString(4)}. Open the YouTube plugin settings to install it.",
                "YouTubePluginUpdateAvailable");

            try { File.WriteAllText(markerPath, latest.Version.ToString(4)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void CreateActivity(string name, string overview, string type)
        {
            try
            {
                var manager = Plugin.ResolveService<IActivityManager>();
                manager?.Create(new ActivityLogEntry
                {
                    Name = name,
                    ShortOverview = overview,
                    Overview = overview,
                    Type = type,
                    Date = DateTimeOffset.UtcNow,
                    Severity = MediaBrowser.Model.Logging.LogSeverity.Info
                });
            }
            catch (Exception ex)
            {
                Log($"[YT] Update: activity entry failed: {ex.Message}");
            }
        }

        internal static YouTubePluginRestartStatus BuildRestartStatus() => new()
        {
            PendingRestartVersion = _pendingRestartVersion?.ToString(4),
            CanSelfRestart = SafeGet(() => Plugin.AppHost?.CanSelfRestart ?? false),
            ActivePlaybacks = CountActivePlaybacks()
        };

        private static int? CountActivePlaybacks()
        {
            try
            {
                var sessions = Plugin.ResolveService<ISessionManager>()?.Sessions;
                return sessions?.Count(session => session.NowPlayingItem != null);
            }
            catch
            {
                return null;
            }
        }

        private static Version? ParseVersion(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;
            var text = tag.Trim().TrimStart('v', 'V');
            return Version.TryParse(text, out var version) ? Normalize(version) : null;
        }

        private static Version? Normalize(Version? version)
        {
            if (version == null)
                return null;
            return new Version(
                version.Major,
                Math.Max(version.Minor, 0),
                Math.Max(version.Build, 0),
                Math.Max(version.Revision, 0));
        }

        private static string? GetString(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static T SafeGet<T>(Func<T> read)
        {
            try { return read(); }
            catch { return default!; }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void Log(string message) => YouTubeChannel.LogPublic(message);
    }
}
