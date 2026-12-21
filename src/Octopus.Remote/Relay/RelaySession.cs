using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Remote.Security;

namespace Octopus.Remote.Relay;

/// <summary>What is kept of a sign-in at a relay: as one value, wherever the device keeps its secrets.</summary>
internal sealed class RelaySessionData
{
    /// <summary>The relay the sign-in belongs to: it is good for no other.</summary>
    public string Url { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string? AccountEmail { get; set; }
    public string? AccountAvatarUrl { get; set; }
    /// <summary>Monotonic rotation counter so a stale stored token (after a failed keychain write) is never mistaken for a newer one.</summary>
    public long Generation { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RelaySessionData))]
internal sealed partial class RelaySessionJsonContext : JsonSerializerContext;

public enum RelaySignInResult
{
    SignedIn,
    /// <summary>The person refused in the browser.</summary>
    Denied,
    /// <summary>Nobody confirmed in time.</summary>
    Expired,
    /// <summary>The account reached its device limit.</summary>
    DeviceLimit,
    Cancelled,
}

/// <summary>Where a device keeps its sign-in: the system's keystore, or a file only its user can read.</summary>
public interface IRelaySessionStore
{
    Task<string?> LoadAsync();
    /// <summary>Keeps the value; null removes it.</summary>
    Task SaveAsync(string? value);

    /// <summary>
    /// Held while a refresh token is spent and its successor kept, where more than one process shares this store (the
    /// desktop's keychain item is the same for every build of the app on the computer): a refresh token works once,
    /// and the relay takes an old one coming back as a stolen one. Default: no lock, for a store only one process uses.
    /// </summary>
    Task<IDisposable> LockAsync(CancellationToken cancellationToken) => Task.FromResult<IDisposable>(NoLock.Instance);

    private sealed class NoLock : IDisposable
    {
        public static readonly NoLock Instance = new();
        public void Dispose() { }
    }
}

/// <summary>What a connection through a relay asks of the sign-in: is there one, and a token that is good right now.</summary>
public interface IRelayGate
{
    /// <summary>True when a relay is set up and this device is signed in to it. Asks for no token.</summary>
    Task<bool> IsUsableAsync();
    /// <summary>See <see cref="RelaySession.GetAsync(bool, CancellationToken)"/>.</summary>
    Task<RelayEndpoint?> GetAsync(bool fresh = false, CancellationToken cancellationToken = default);
    /// <summary>
    /// Refreshes only when the cached access token still matches <paramref name="failedAccessToken"/>, preventing
    /// concurrent 401 callers from triggering a cascade of redundant refresh-token rotations.
    /// </summary>
    Task<RelayEndpoint?> GetAsync(bool fresh, string? failedAccessToken, CancellationToken cancellationToken = default) =>
        GetAsync(fresh, cancellationToken);
}

/// <summary>
/// This device's sign-in at a relay (design/12-远程操作.md §8; the relay's design/03-账号与登录.md): who it is signed in
/// as, the refresh token (kept in <see cref="IRelaySessionStore"/>), and an access token that is replaced before it
/// runs out. The desktop app and the phone app both use this; each brings its own store and its own way to the address.
/// </summary>
/// <param name="url">The relay's address as it is set right now.</param>
/// <param name="kind">What this device says it is when signing in: "desktop" or "phone".</param>
public sealed class RelaySession(Func<string?> url, IRelaySessionStore store, Func<Task<DeviceIdentity>> identity, string kind = "desktop") : IRelayGate
{
    /// <summary>An access token is replaced this long before it runs out: a request under way does not arrive with a dead one.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;
    private bool _lastKeepFailed;
    private RelaySessionData? _session;
    private string? _accessToken;
    private DateTimeOffset _accessExpiresAt;

    /// <summary>The sign-in changed. Raised on the thread that changed it.</summary>
    public event Action? Changed;

    /// <summary>The relay's address as it is set right now (as typed; may be none).</summary>
    public string Url => url() ?? "";

    /// <summary>Who this device is signed in as at the relay; null when it is not (known only after <see cref="LoadAsync"/>).</summary>
    public RelayAccountInfo? Account => _session is { } session ? new RelayAccountInfo(session.AccountId, session.AccountName, session.AccountEmail, session.AccountAvatarUrl) : null;

    /// <summary>
    /// True when the relay ended this device's sign-in (it was removed from the account, signed out everywhere, its
    /// account is gone, or an old refresh token of it was used again) and nobody has signed in again since.
    /// </summary>
    public bool SignInEnded { get; private set; }

    /// <summary>
    /// The picture of the signed-in account changed (the person set or removed it from this device): keeps the new address
    /// so that it shows at once instead of with the next token refresh. Nothing happens when nobody is signed in as that account.
    /// </summary>
    public async Task AdoptAvatarAsync(string accountId, string? avatarUrl)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session is not { } session || session.AccountId != accountId || session.AccountAvatarUrl == avatarUrl) return;
            session.AccountAvatarUrl = avatarUrl;
            await KeepAsync(session).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Reads the kept sign-in once; retries if a transient keystore error occurred.</summary>
    public async Task LoadAsync()
    {
        if (_loaded) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            var (session, readFailed) = await ReadKeptAsync().ConfigureAwait(false);
            if (!readFailed)
            {
                _session = session;
                _loaded = true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The relay with an access token that is good right now; null when no address is set or this device is not
    /// signed in. With <paramref name="fresh"/>, the token is made anew even when the one at hand has not run out (the
    /// relay refused it). Throws <see cref="RelayException"/> when a new token is needed and the relay cannot be reached.
    /// </summary>
    public Task<RelayEndpoint?> GetAsync(bool fresh = false, CancellationToken cancellationToken = default) =>
        GetAsync(fresh, failedAccessToken: null, cancellationToken);

    /// <inheritdoc />
    public async Task<RelayEndpoint?> GetAsync(bool fresh, string? failedAccessToken, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        if (RelayAccountClient.ParseUrl(Url) is not { } url || _session is null) return null;
        var ended = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One refresh at a time: a refresh token works once, and two requests with the same one would end the sign-in.
            if (_session is not { } session) return null;
            if (_accessToken is { } current
                && DateTimeOffset.UtcNow < _accessExpiresAt - Margin
                && (!fresh || (failedAccessToken is not null && !string.Equals(current, failedAccessToken, StringComparison.Ordinal))))
            {
                return new RelayEndpoint(url, current);
            }
            using (await store.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                // Another process of the app may have spent the token this one holds since it was read: the one it kept
                // in its place is the live one. Presenting the old one again would read to the relay as theft.
                session = await NewerKeptAsync(session).ConfigureAwait(false) ?? session;
                // Do not abort an in-flight token rotation on a short caller CancellationToken: once the server
                // rotates the refresh token, dropping the response would leave us holding a spent token.
                var tokens = await RelayAccountClient.RefreshAsync(url, session.RefreshToken, CancellationToken.None).ConfigureAwait(false);
                if (tokens is null && await NewerKeptAsync(session).ConfigureAwait(false) is { } newer)
                {
                    // Spent by a process that did not wait for the lock (an older build): try the one it kept.
                    session = newer;
                    tokens = await RelayAccountClient.RefreshAsync(url, session.RefreshToken, CancellationToken.None).ConfigureAwait(false);
                }
                if (tokens is null)
                {
                    // The relay does not know this sign-in any more: it was removed, signed out everywhere, or its account is gone.
                    (_session, _accessToken, SignInEnded, ended) = (null, null, true, true);
                    await KeepAsync(null).ConfigureAwait(false);
                    return null;
                }
                await AdoptAsync(url, tokens, session.Generation).ConfigureAwait(false);
                return new RelayEndpoint(url, tokens.AccessToken);
            }
        }
        finally
        {
            _gate.Release();
            if (ended) Changed?.Invoke();
        }
    }

    // The sign-in as kept now, when another process rotated a newer refresh token for the same account and relay.
    private async Task<RelaySessionData?> NewerKeptAsync(RelaySessionData session)
    {
        var (kept, readFailed) = await ReadKeptAsync().ConfigureAwait(false);
        if (readFailed || kept is null || kept.AccountId != session.AccountId || kept.RefreshToken == session.RefreshToken)
        {
            return null;
        }
        // If our own last Keychain write failed, storage still holds an older token unless another process wrote a higher generation.
        if (kept.Generation > session.Generation) return kept;
        if (_lastKeepFailed || session.Generation > 0) return null;
        // Legacy records (both Generation == 0) fall back to accepting a different stored token.
        return kept;
    }

    // The kept sign-in, when it is one for the relay set now: a sign-in is good at the relay it was made at, and nowhere else.
    private async Task<(RelaySessionData? Session, bool ReadFailed)> ReadKeptAsync()
    {
        try
        {
            var text = await store.LoadAsync().ConfigureAwait(false);
            var session = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize(text, RelaySessionJsonContext.Default.RelaySessionData);
            var valid = session is { RefreshToken.Length: > 0, AccountId.Length: > 0 } && RelayAccountClient.ParseUrl(session.Url) is { } at && at == RelayAccountClient.ParseUrl(Url) ? session : null;
            return (valid, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return (null, true);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    /// <summary>
    /// Keeps the sign-in alive for as long as the app runs. A refresh token that goes unused runs out at the relay
    /// (30 days), and when no connection goes through the relay nothing else asks for a token: so one is asked for
    /// now, and again every <paramref name="period"/>. A new one is made only when the one at hand is about to run
    /// out, which keeps the refresh token in use at least as often as an access token lasts. Offline, it tries again
    /// next time; it never ends a sign-in the relay has not refused.
    /// </summary>
    public async Task KeepFreshAsync(TimeSpan period, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (RelayException)
            {
                // Offline or busy: next time.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await Task.Delay(period, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The address is about to become another: a sign-in belongs to one relay, so this device is signed out of the one
    /// it has (there, too). To be called before the new address is in place.
    /// </summary>
    public async Task ForgetAsync()
    {
        await LoadAsync().ConfigureAwait(false);
        await SignOutCoreAsync().ConfigureAwait(false);
        SignInEnded = false;
    }

    /// <summary>Queries the sign-in providers enabled on the current server (<c>GET /api/config</c>).</summary>
    public async Task<RelayAuthProviders> GetAuthProvidersAsync(CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        return await RelayAccountClient.GetAuthProvidersAsync(url, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Requests a 6-digit email sign-in code for <paramref name="email"/>.</summary>
    public async Task<RelayEmailStartResult> StartEmailSignInAsync(string email, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        return await RelayAccountClient.StartEmailLoginAsync(url, email, device, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Verifies a 6-digit email code and adopts the resulting device tokens.</summary>
    public async Task VerifyEmailSignInAsync(string email, string code, string deviceName, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var tokens = await RelayAccountClient.VerifyEmailLoginAsync(url, email, code, device, deviceName, kind, cancellationToken).ConfigureAwait(false);
        await AdoptTokensAsync(url, tokens, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a direct third-party OAuth sign-in for this device.</summary>
    public async Task<RelayOAuthLogin> BeginOAuthSignInAsync(string provider, string deviceName, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        return await RelayAccountClient.StartOAuthLoginAsync(url, provider, device, deviceName, kind, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for a third-party OAuth sign-in to complete, waking immediately if <paramref name="callbackSignal"/>
    /// completes (e.g. from the <c>octopus://auth-callback</c> deep link) while still polling as a fallback.
    /// </summary>
    public async Task<RelaySignInResult> CompleteOAuthSignInAsync(RelayOAuthLogin login, Task? callbackSignal = null, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var interval = PollInterval ?? login.Interval;
        var unreachable = 0;
        var callbackObserved = false;
        try
        {
            while (DateTimeOffset.UtcNow < login.ExpiresAt)
            {
                if (callbackSignal is not null && !callbackObserved)
                {
                    var delay = Task.Delay(interval, cancellationToken);
                    var winner = await Task.WhenAny(delay, callbackSignal).ConfigureAwait(false);
                    if (ReferenceEquals(winner, callbackSignal))
                    {
                        callbackObserved = true;
                    }
                    else
                    {
                        await delay.ConfigureAwait(false);
                    }
                }
                else
                {
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                RelayLoginStatus status;
                RelayTokens? tokens;
                try
                {
                    (status, tokens) = await RelayAccountClient.PollOAuthLoginAsync(url, login, device, cancellationToken).ConfigureAwait(false);
                    unreachable = 0;
                }
                catch (RelayException e) when (e.Failure == RelayFailure.Unreachable && ++unreachable < 5)
                {
                    continue;
                }

                switch (status)
                {
                    case RelayLoginStatus.SignedIn:
                        await AdoptTokensAsync(url, tokens!, cancellationToken).ConfigureAwait(false);
                        return RelaySignInResult.SignedIn;
                    case RelayLoginStatus.Denied:
                        return RelaySignInResult.Denied;
                    case RelayLoginStatus.DeviceLimit:
                        return RelaySignInResult.DeviceLimit;
                    case RelayLoginStatus.Expired:
                        return RelaySignInResult.Expired;
                    case RelayLoginStatus.SlowDown:
                        interval += TimeSpan.FromSeconds(PollInterval is null ? 5 : 0.05);
                        break;
                }
            }

            return RelaySignInResult.Expired;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return RelaySignInResult.Cancelled;
        }
    }

    /// <summary>Signs this device in using a native iOS Sign in with Apple credential.</summary>
    public async Task SignInWithAppleAsync(string identityToken, string? authorizationCode, string? fullName, string deviceName, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var tokens = await RelayAccountClient.SignInWithAppleAsync(url, identityToken, authorizationCode, fullName, device, deviceName, kind, cancellationToken).ConfigureAwait(false);
        await AdoptTokensAsync(url, tokens, cancellationToken).ConfigureAwait(false);
    }

    private async Task AdoptTokensAsync(Uri url, RelayTokens tokens, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AdoptAsync(url, tokens).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        SignInEnded = false;
        Changed?.Invoke();
    }

    /// <summary>
    /// Starts signing this device in: the code to show and the page to open. Throws <see cref="RelayException"/>
    /// (and <see cref="InvalidOperationException"/> when no address is set).
    /// </summary>
    public async Task<RelayDeviceLogin> BeginSignInAsync(string deviceName, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        return await RelayAccountClient.StartLoginAsync(url, await identity().ConfigureAwait(false), deviceName, kind, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Signs this device in directly at a self-hosted relay using an Access Key (no browser step).
    /// Throws <see cref="RelayException"/> (and <see cref="InvalidOperationException"/> when no address is set).
    /// </summary>
    public async Task SignInWithKeyAsync(string accessKey, string deviceName, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var tokens = await RelayAccountClient.SignInWithKeyAsync(url, accessKey, device, deviceName, kind, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AdoptAsync(url, tokens).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        SignInEnded = false;
        Changed?.Invoke();
    }

    /// <summary>
    /// Enrolls a cloud host at the relay using a single-use enrollment token (no browser step).
    /// Throws <see cref="RelayException"/> (and <see cref="InvalidOperationException"/> when no address is set).
    /// </summary>
    public async Task EnrollCloudAsync(string enrollToken, string? deviceName = null, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var tokens = await RelayAccountClient.EnrollCloudAsync(url, enrollToken, device, deviceName, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AdoptAsync(url, tokens).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        SignInEnded = false;
        Changed?.Invoke();
    }

    /// <summary>
    /// Waits for the person to confirm the code in a browser, asking the relay at the pace it set. Throws
    /// <see cref="RelayException"/> when the relay cannot be reached for good or refuses this device's key.
    /// </summary>
    public async Task<RelaySignInResult> CompleteSignInAsync(RelayDeviceLogin login, CancellationToken cancellationToken = default)
    {
        var url = RelayAccountClient.ParseUrl(Url) ?? throw new InvalidOperationException("No relay address is set.");
        var device = await identity().ConfigureAwait(false);
        var interval = PollInterval ?? login.Interval;
        var unreachable = 0;
        try
        {
            while (DateTimeOffset.UtcNow < login.ExpiresAt)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                RelayLoginStatus status;
                RelayTokens? tokens;
                try
                {
                    (status, tokens) = await RelayAccountClient.PollLoginAsync(url, login, device, cancellationToken).ConfigureAwait(false);
                    unreachable = 0;
                }
                catch (RelayException e) when (e.Failure == RelayFailure.Unreachable && ++unreachable < 5)
                {
                    // A hiccup of the network while the person is in the browser: the code is still good.
                    continue;
                }
                switch (status)
                {
                    case RelayLoginStatus.SignedIn:
                        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try { await AdoptAsync(url, tokens!).ConfigureAwait(false); }
                        finally { _gate.Release(); }
                        SignInEnded = false;
                        Changed?.Invoke();
                        return RelaySignInResult.SignedIn;
                    case RelayLoginStatus.Denied:
                        return RelaySignInResult.Denied;
                    case RelayLoginStatus.DeviceLimit:
                        return RelaySignInResult.DeviceLimit;
                    case RelayLoginStatus.Expired:
                        return RelaySignInResult.Expired;
                    case RelayLoginStatus.SlowDown:
                        interval += TimeSpan.FromSeconds(PollInterval is null ? 5 : 0.05);
                        break;
                }
            }
            return RelaySignInResult.Expired;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return RelaySignInResult.Cancelled;
        }
    }

    /// <summary>How often the relay is asked while a sign-in waits; null: as the relay says. Shortened in tests.</summary>
    public TimeSpan? PollInterval { get; set; }

    /// <summary>Signs this device out: at the relay (when it can be reached) and here.</summary>
    public async Task SignOutAsync()
    {
        await LoadAsync().ConfigureAwait(false);
        await SignOutCoreAsync().ConfigureAwait(false);
        SignInEnded = false;
        Changed?.Invoke();
    }

    /// <summary>Permanently deletes the signed-in account at the server (<c>DELETE /v1/me</c>) and clears local credentials.</summary>
    public async Task DeleteAccountAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        var endpoint = await GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new RelayException(RelayFailure.Unauthorized, "Not signed in.");
        try
        {
            await RelayAccountClient.DeleteAccountAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            var fresh = await GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException(RelayFailure.Unauthorized, "Sign-in has ended.");
            await RelayAccountClient.DeleteAccountAsync(fresh, cancellationToken).ConfigureAwait(false);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (_session, _accessToken) = (null, null);
            await KeepAsync(null).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        SignInEnded = false;
        Changed?.Invoke();
    }

    private async Task SignOutCoreAsync()
    {
        RelaySessionData? session;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            session = _session;
            (_session, _accessToken) = (null, null);
            await KeepAsync(null).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        if (session is not null && RelayAccountClient.ParseUrl(session.Url) is { } url) await RelayAccountClient.RevokeAsync(url, session.RefreshToken).ConfigureAwait(false);
    }

    // Under the gate. The new refresh token is kept before the access token is used: the one before it is dead already.
    private async Task AdoptAsync(Uri url, RelayTokens tokens, long? previousGeneration = null)
    {
        var nextGeneration = Math.Max(previousGeneration ?? _session?.Generation ?? 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (previousGeneration is { } prev && nextGeneration <= prev)
        {
            nextGeneration = prev + 1;
        }
        var session = new RelaySessionData
        {
            Url = url.ToString(),
            RefreshToken = tokens.RefreshToken,
            AccountId = tokens.Account.Id,
            AccountName = tokens.Account.Name,
            AccountEmail = tokens.Account.Email,
            AccountAvatarUrl = tokens.Account.AvatarUrl,
            Generation = nextGeneration,
        };
        (_session, _accessToken, _accessExpiresAt, _loaded) = (session, tokens.AccessToken, tokens.AccessExpiresAt, true);
        await KeepAsync(session).ConfigureAwait(false);
    }

    // What cannot be written is still good for as long as the app runs: failing here must not lose a sign-in that works.
    private async Task KeepAsync(RelaySessionData? session)
    {
        try
        {
            await store.SaveAsync(session is null ? null : JsonSerializer.Serialize(session, RelaySessionJsonContext.Default.RelaySessionData)).ConfigureAwait(false);
            _lastKeepFailed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            _lastKeepFailed = true;
        }
    }

    /// <summary>True when a relay address is set and this device is signed in there. Asks for no token.</summary>
    public async Task<bool> IsUsableAsync()
    {
        await LoadAsync().ConfigureAwait(false);
        return _session is not null && RelayAccountClient.ParseUrl(Url) is not null;
    }
}
