using System.Security.Cryptography;
using System.Text;

namespace Emby.YouTubePlugin;

/// <summary>Explicit profile work, never a process-wide current browser user.</summary>
internal sealed class YouTubePersonalRequestContext : IDisposable
{
    private static readonly AsyncLocal<YouTubePersonalRequestContext?> Slot = new();
    private readonly YouTubePersonalRequestContext? _previous;
    private readonly Func<bool> _isCurrent;
    internal static YouTubePersonalRequestContext? Current => Slot.Value;
    // Owner and credential decide what Google answers. The profile revision is
    // no part of it: with it, adding one channel paid quota for all the others.
    internal string CacheNamespace { get; }
    // A request in flight ends with the settings it was started under, so only
    // callers of the same revision may share it.
    internal long Revision { get; }
    internal bool UsesPersonalKey { get; }
    // Google sign-in: requests carry this OAuth access token instead of an
    // API key. The cache namespace stays bound to the stored refresh token, so
    // an hourly access-token renewal keeps the cached pages of this account.
    internal string? BearerToken { get; private set; }
    private readonly Guid _owner;
    private int _disposed;

    internal YouTubePersonalRequestContext(Guid owner, long revision, string credential,
        bool usesPersonalKey, Func<bool> isCurrent) : this(owner, revision, credential, usesPersonalKey, null, isCurrent) { }

    internal YouTubePersonalRequestContext(Guid owner, long revision, string credential,
        bool usesPersonalKey, string? bearerToken, Func<bool> isCurrent)
    {
        if (owner == Guid.Empty || string.IsNullOrWhiteSpace(credential))
            throw new ArgumentException("A valid personal metadata context is required.");
        _owner = owner;
        _isCurrent = isCurrent;
        UsesPersonalKey = usesPersonalKey;
        BearerToken = bearerToken;
        Revision = revision;
        CacheNamespace = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            owner.ToString("N") + "|" + credential)));
        _previous = Slot.Value;
        Slot.Value = this;
    }

    internal void EnsureCurrent()
    {
        // A coalesced request can outlive its first waiter while another waiter
        // with the same owner/revision/key still needs it. Scope disposal only
        // restores AsyncLocal; profile validity and shared-flight cancellation
        // decide whether the work may continue.
        if (!_isCurrent())
            throw new OperationCanceledException("Personal YouTube settings changed; refresh the page.");
    }

    // Several requests of one folder can fail with the same token; the first
    // renews it and the others get that one.
    internal async Task<bool> RenewBearerAsync(string refused, CancellationToken ct)
    {
        var renewed = await YouTubeGoogleAuth.RenewAccessTokenAsync(_owner, refused, ct).ConfigureAwait(false);
        if (renewed == null) return false;
        BearerToken = renewed;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) Slot.Value = _previous;
    }
}
