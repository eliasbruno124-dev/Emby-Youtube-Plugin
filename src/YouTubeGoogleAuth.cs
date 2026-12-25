using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Emby.YouTubePlugin;

/// <summary>
/// Optional Google sign-in through the OAuth 2.0 device authorization flow
/// (client type "TV and Limited Input devices"). A home server has no public
/// redirect URL, so the user enters a short code at google.com/device on any
/// phone or PC while the server polls Google's token endpoint. Scope is
/// youtube.readonly only, which Google allows for this flow. Refresh tokens
/// live in the encrypted YouTubePersonalProfiles store; access tokens only in
/// memory. Tokens never appear in logs, URLs or API responses.
/// </summary>
internal static class YouTubeGoogleAuth
{
    internal const string Scope = "https://www.googleapis.com/auth/youtube.readonly";
    private const string DeviceCodeEndpoint = "https://oauth2.googleapis.com/device/code";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    private const string ChannelEndpoint = "https://www.googleapis.com/youtube/v3/channels?part=snippet&mine=true";
    private static readonly Regex ClientIdPattern = new(@"\A[A-Za-z0-9._-]{1,180}\.apps\.googleusercontent\.com\z", RegexOptions.CultureInvariant);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(5);

    private static readonly HttpClient Http = new(YouTubeHttpClientFactory.CreateHandler(
        allowAutoRedirect: false, automaticDecompression: DecompressionMethods.All))
    {
        Timeout = RequestTimeout,
        DefaultRequestHeaders = { { "User-Agent", "EmbyYouTubePlugin/1.0" }, { "Accept", "application/json" } }
    };

    private static readonly ConcurrentDictionary<Guid, Pending> PendingSignIns = new();
    private static readonly ConcurrentDictionary<Guid, AccessToken> AccessTokens = new();
    // Sign-ins Google ended (invalid_grant), as fingerprint of refresh token and
    // client: the user must sign in again. Google also answers this for a token
    // of another client, so a corrected client ID is asked again. Kept in
    // memory; a restart retries once and re-learns it.
    private static readonly ConcurrentDictionary<Guid, string> Rejected = new();
    private static readonly SemaphoreSlim RenewGate = new(1, 1);
    private static CancellationTokenSource _lifetime = new();

    private sealed record AccessToken(string Fingerprint, string Token, DateTime ExpiresUtc);

    private sealed class Pending
    {
        internal string UserCode = "";
        internal string VerificationUrl = "";
        internal DateTime ExpiresUtc;
        internal volatile string State = "Pending";
        internal CancellationTokenSource Cancel = new();
    }

    internal sealed class Status
    {
        public string State { get; set; } = "SignedOut";
        public string? AccountName { get; set; }
        public string? UserCode { get; set; }
        public string? VerificationUrl { get; set; }
        public int ExpiresInSeconds { get; set; }
    }

    internal static bool ValidClientId(string value) => value.Length == 0 || ClientIdPattern.IsMatch(value);

    internal static bool ValidClientSecret(string value) =>
        value.Length <= 200 && value.All(c => c > 32 && c < 127);

    internal static bool IsConfigured(PluginConfiguration config) =>
        config.EnableGoogleSignIn
        && !string.IsNullOrWhiteSpace(config.GoogleOAuthClientId) && ValidClientId(config.GoogleOAuthClientId.Trim())
        && !string.IsNullOrWhiteSpace(config.GoogleOAuthClientSecret);

    internal static bool HasAccount(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config) =>
        IsConfigured(config) && !string.IsNullOrEmpty(profile.GoogleRefreshToken);

    private static string Fingerprint(string refreshToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));

    private static bool IsRejected(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config) =>
        Rejected.TryGetValue(profile.UserId, out var rejected) && rejected == Attempt(profile, config);

    private static string Attempt(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config) =>
        Fingerprint(config.GoogleOAuthClientId.Trim() + "|" + profile.GoogleRefreshToken);

    internal static Status GetStatus(YouTubePersonalProfiles.Snapshot profile, PluginConfiguration config)
    {
        // A kept sign-in stays visible (and removable) while the feature is off.
        var saved = string.IsNullOrEmpty(profile.GoogleRefreshToken) ? null : profile.GoogleAccountName ?? "your Google account";
        if (!config.EnableGoogleSignIn) return new Status { State = "Disabled", AccountName = saved };
        if (!IsConfigured(config)) return new Status { State = "NotConfigured", AccountName = saved };
        if (PendingSignIns.TryGetValue(profile.UserId, out var pending))
        {
            var state = pending.State;
            if (state == "Pending" && DateTime.UtcNow >= pending.ExpiresUtc) state = "Expired";
            if (state == "Pending")
                return new Status
                {
                    State = state, UserCode = pending.UserCode, VerificationUrl = pending.VerificationUrl,
                    ExpiresInSeconds = (int)Math.Max(0, (pending.ExpiresUtc - DateTime.UtcNow).TotalSeconds)
                };
            if (state != "Done" && string.IsNullOrEmpty(profile.GoogleRefreshToken))
                return new Status { State = state };
        }
        if (string.IsNullOrEmpty(profile.GoogleRefreshToken)) return new Status { State = "SignedOut" };
        return new Status { State = IsRejected(profile, config) ? "SignInExpired" : "SignedIn", AccountName = profile.GoogleAccountName };
    }

    /// <summary>Requests a device code and starts polling in the background.</summary>
    internal static async Task StartAsync(Guid userId, PluginConfiguration config, CancellationToken ct)
    {
        if (!IsConfigured(config)) throw new UnauthorizedAccessException("Google sign-in is disabled.");
        var clientId = config.GoogleOAuthClientId.Trim();
        var clientSecret = config.GoogleOAuthClientSecret.Trim();
        using var document = await PostFormAsync(DeviceCodeEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["scope"] = Scope
        }, ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (!root.TryGetProperty("device_code", out var deviceCodeValue) || deviceCodeValue.GetString() is not { Length: > 0 } deviceCode
            || !root.TryGetProperty("user_code", out var userCode) || userCode.GetString() is not { Length: > 0 and <= 64 } code)
            throw new InvalidDataException("Google returned no device code: " + ErrorCode(root));
        var url = root.TryGetProperty("verification_url", out var verification) ? verification.GetString() : null;
        if (url == null && root.TryGetProperty("verification_uri", out var verificationUri)) url = verificationUri.GetString();
        // Show only Google's own page; never render an arbitrary URL.
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != "https"
            || !(parsed.Host == "google.com" || parsed.Host.EndsWith(".google.com", StringComparison.Ordinal)))
            url = "https://www.google.com/device";
        var expiresIn = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds) ? Math.Clamp(seconds, 60, 1800) : 900;
        var interval = root.TryGetProperty("interval", out var intervalValue) && intervalValue.TryGetInt32(out var wait) ? Math.Clamp(wait, 5, 60) : 5;
        var pending = new Pending { UserCode = code, VerificationUrl = url, ExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn) };
        if (PendingSignIns.TryRemove(userId, out var previous)) previous.Cancel.Cancel();
        PendingSignIns[userId] = pending;
        var token = CancellationTokenSource.CreateLinkedTokenSource(pending.Cancel.Token, _lifetime.Token).Token;
        _ = Task.Run(() => PollAsync(userId, pending, deviceCode, clientId, clientSecret, interval, token));
    }

    private static async Task PollAsync(Guid userId, Pending pending, string deviceCode, string clientId,
        string clientSecret, int interval, CancellationToken ct)
    {
        try
        {
            while (DateTime.UtcNow < pending.ExpiresUtc)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
                JsonDocument response;
                try
                {
                    response = await PostFormAsync(TokenEndpoint, new Dictionary<string, string>
                    {
                        ["client_id"] = clientId, ["client_secret"] = clientSecret, ["device_code"] = deviceCode,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
                    }, ct).ConfigureAwait(false);
                }
                // A network hiccup must not end a sign-in the user is completing.
                catch (Exception error) when (error is HttpRequestException or JsonException or InvalidDataException
                    || error is TaskCanceledException && !ct.IsCancellationRequested)
                { continue; }
                using var document = response;
                var root = document.RootElement;
                switch (ErrorCode(root))
                {
                    case "authorization_pending": continue;
                    case "slow_down": interval = Math.Min(interval + 5, 60); continue;
                    case "access_denied": pending.State = "Denied"; return;
                    case "expired_token": pending.State = "Expired"; return;
                    case "": break;
                    default:
                        pending.State = "Failed";
                        YouTubeChannel.LogPublic("[YT] Google sign-in failed (" + ErrorCode(root) + ").");
                        return;
                }
                var refresh = root.TryGetProperty("refresh_token", out var refreshValue) ? refreshValue.GetString() : null;
                var access = root.TryGetProperty("access_token", out var accessValue) ? accessValue.GetString() : null;
                if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(access))
                {
                    pending.State = "Failed";
                    YouTubeChannel.LogPublic("[YT] Google sign-in returned no refresh token.");
                    return;
                }
                var lifetime = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds) ? seconds : 3600;
                var (name, channelId) = await ReadChannelAsync(access, ct).ConfigureAwait(false);
                var config = Plugin.Instance?.Options;
                var store = YouTubePersonalProfiles.Current;
                if (config == null || store == null || !IsConfigured(config) || config.GoogleOAuthClientId.Trim() != clientId)
                {
                    pending.State = "Failed";
                    return;
                }
                ct.ThrowIfCancellationRequested();
                Rejected.TryRemove(userId, out _);
                AccessTokens[userId] = new AccessToken(Fingerprint(refresh), access, DateTime.UtcNow.AddSeconds(lifetime));
                store.SetGoogleAccount(userId, refresh, name, channelId);
                pending.State = "Done";
                YouTubeChannel.LogPublic("[YT] Google account connected for a user.");
                return;
            }
            pending.State = "Expired";
        }
        catch (OperationCanceledException) { if (pending.State == "Pending") pending.State = "Expired"; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            pending.State = "Failed";
            YouTubeChannel.LogPublic("[YT] Google sign-in failed (" + error.GetType().Name + ").");
        }
    }

    // One channels.list call (1 unit) for the folder name. A Google account
    // without a YouTube channel still signs in; it only has no name here.
    private static async Task<(string? Name, string? ChannelId)> ReadChannelAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ChannelEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (null, null);
            QuotaTracker.RecordCall(ChannelEndpoint);
            using var document = JsonDocument.Parse(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() == 0) return (null, null);
            var item = items[0];
            var id = item.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
            var title = item.TryGetProperty("snippet", out var snippet) && snippet.TryGetProperty("title", out var titleValue)
                ? titleValue.GetString() : null;
            if (title is { Length: > 200 }) title = title.Substring(0, 200);
            if (id != null && !YouTubeChannel.IsCanonicalChannelId(id)) id = null;
            return (title, id);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidDataException
            || error is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// A valid access token for the profile's stored refresh token, renewed
    /// when it expires within five minutes or when YouTube refused it. Null when
    /// Google ended the sign-in (revoked, unused for six months); the caller
    /// shows a message instead of using another key. Any other failure throws:
    /// the folder then keeps its content until the next refresh.
    /// </summary>
    internal static async Task<string?> GetAccessTokenAsync(YouTubePersonalProfiles.Snapshot profile,
        PluginConfiguration config, CancellationToken ct, string? refused = null)
    {
        if (!HasAccount(profile, config) || IsRejected(profile, config)) return null;
        var refresh = profile.GoogleRefreshToken!;
        var fingerprint = Fingerprint(refresh);
        string? Cached() => AccessTokens.TryGetValue(profile.UserId, out var cached) && cached.Fingerprint == fingerprint
            && cached.Token != refused && cached.ExpiresUtc - RenewMargin > DateTime.UtcNow ? cached.Token : null;
        if (Cached() is { } current) return current;
        await RenewGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Cached() is { } renewed) return renewed;
            string reason;
            try
            {
                using var document = await PostFormAsync(TokenEndpoint, new Dictionary<string, string>
                {
                    ["client_id"] = config.GoogleOAuthClientId.Trim(), ["client_secret"] = config.GoogleOAuthClientSecret.Trim(),
                    ["refresh_token"] = refresh, ["grant_type"] = "refresh_token"
                }, ct).ConfigureAwait(false);
                var root = document.RootElement;
                reason = ErrorCode(root);
                if (reason == "invalid_grant")
                {
                    Rejected[profile.UserId] = Attempt(profile, config);
                    AccessTokens.TryRemove(profile.UserId, out _);
                    YouTubeChannel.LogPublic("[YT] Google sign-in of a user is no longer valid (" + reason + "); the user must sign in again.");
                    return null;
                }
                var access = root.TryGetProperty("access_token", out var accessValue) ? accessValue.GetString() : null;
                if (reason.Length == 0 && !string.IsNullOrEmpty(access))
                {
                    var lifetime = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds) ? seconds : 3600;
                    AccessTokens[profile.UserId] = new AccessToken(fingerprint, access, DateTime.UtcNow.AddSeconds(lifetime));
                    return access;
                }
                if (reason.Length == 0) reason = "no token";
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidDataException
                || error is TaskCanceledException && !ct.IsCancellationRequested)
            { reason = error.GetType().Name; }
            // A wrong client ID or secret is the administrator's mistake. The
            // sign-ins go on as soon as it is corrected.
            YouTubeChannel.LogPublic("[YT] Google token renewal failed (" + reason + ")." + (reason is "invalid_client" or "unauthorized_client"
                ? " Check the OAuth client ID and secret in the plugin settings; the users stay signed in." : ""));
            throw new HttpRequestException("Google token renewal failed.");
        }
        finally { RenewGate.Release(); }
    }

    /// <summary>A new access token after YouTube answered 401 to <paramref name="refused"/>.</summary>
    internal static async Task<string?> RenewAccessTokenAsync(Guid userId, string refused, CancellationToken ct) =>
        Plugin.Instance?.Options is { } config && YouTubePersonalProfiles.Current is { } store
            ? await GetAccessTokenAsync(store.Get(userId), config, ct, refused).ConfigureAwait(false) : null;

    /// <summary>Forgets the sign-in locally and revokes it at Google (best effort).</summary>
    internal static void SignOut(Guid userId, YouTubePersonalProfiles store) =>
        End(userId, store, () => store.SetGoogleAccount(userId, null, null, null), true);

    /// <summary>Forgets the sign-in together with the whole profile of a deleted user.</summary>
    internal static void RemoveUser(Guid userId, YouTubePersonalProfiles store, bool revoke) =>
        End(userId, store, () => store.Remove(userId), revoke);

    private static void End(Guid userId, YouTubePersonalProfiles store, Action remove, bool revoke)
    {
        if (PendingSignIns.TryRemove(userId, out var pending)) pending.Cancel.Cancel();
        AccessTokens.TryRemove(userId, out _);
        Rejected.TryRemove(userId, out _);
        var profile = store.Get(userId);
        remove();
        var refresh = profile.GoogleRefreshToken;
        if (!revoke || string.IsNullOrEmpty(refresh)) return;
        // Revoking ends the app's access to the whole Google account. When
        // another user of this server is signed in with the same one, or with
        // one that cannot be told apart, forgetting the token has to do.
        if (store.List().Any(other => !string.IsNullOrEmpty(other.GoogleRefreshToken)
            && other.GoogleChannelId == profile.GoogleChannelId)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var revoked = await PostFormAsync(RevokeEndpoint,
                    new Dictionary<string, string> { ["token"] = refresh }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                YouTubeChannel.LogPublic("[YT] Google sign-out could not revoke the token at Google (" + error.GetType().Name
                    + "). Remove the app under myaccount.google.com/permissions if needed.");
            }
        });
    }

    internal static void Shutdown()
    {
        var old = Interlocked.Exchange(ref _lifetime, new CancellationTokenSource());
        old.Cancel();
        foreach (var pending in PendingSignIns.Values) pending.Cancel.Cancel();
        PendingSignIns.Clear();
        AccessTokens.Clear();
        Rejected.Clear();
    }

    private static string ErrorCode(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            ? new string((error.GetString() ?? "").Where(c => c is >= 'a' and <= 'z' or '_').Take(64).ToArray())
            : "";

    // Google answers errors (400/401/403/428) with a JSON body naming the
    // error, so every status with a JSON body is returned to the caller.
    private static async Task<JsonDocument> PostFormAsync(string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await Http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
        var body = await ReadLimitedAsync(response, ct).ConfigureAwait(false);
        try { return JsonDocument.Parse(body); }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        { throw new HttpRequestException("Google returned HTTP " + (int)response.StatusCode + "."); }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > 256 * 1024) throw new InvalidDataException("Google response exceeded its limit.");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Google response exceeded its limit.");
        return bytes;
    }
}
