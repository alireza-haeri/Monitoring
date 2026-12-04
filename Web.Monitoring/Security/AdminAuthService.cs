using System.Security.Cryptography;

namespace Web.Monitoring.Security;

/// <summary>
/// Who may use the admin panel: the first account, the lockout policy, the session cookie and the
/// token that proves a request came from the panel rather than from another site.
/// <para>
/// Three things are enforced together, because each one alone is insufficient. The password is
/// hashed and stored, so the file on disk does not carry a credential. Failed attempts are counted
/// in the database and lock the account, so a restart cannot be used to keep guessing. And every
/// state-changing request must carry a token derived from the session, so a page on someone
/// else's site cannot drive the panel with the operator's cookie.
/// </para>
/// </summary>
public sealed class AdminAuthService
{
    /// <summary>The cookie the session travels in.</summary>
    public const string CookieName = "Monitoring.AdminSession";

    /// <summary>
    /// The header a state-changing request must carry. A cross-site form post cannot set it, which
    /// is what makes it a proof the request came from the panel.
    /// </summary>
    public const string CsrfHeaderName = "X-Monitoring-Csrf";

    private const string SessionSecretName = "admin-session-key";
    private const int AddressWindowMinutes = 5;
    private const int UsernameWindowMinutes = 15;

    private readonly ConfigStore _store;
    private readonly IOptions<AdminOptions> _options;
    private readonly ProjectRegistry _registry;
    private readonly ILogger<AdminAuthService> _logger;
    private readonly SlidingWindowRateLimiter _byAddress;
    private readonly SlidingWindowRateLimiter _byUsername;

    private byte[] _sessionKey = Array.Empty<byte>();

    public AdminAuthService(
        ConfigStore store,
        IOptions<AdminOptions> options,
        ProjectRegistry registry,
        ILogger<AdminAuthService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _byAddress = new SlidingWindowRateLimiter(1_000, TimeSpan.FromMinutes(AddressWindowMinutes));
        _byUsername = new SlidingWindowRateLimiter(1_000, TimeSpan.FromMinutes(UsernameWindowMinutes));
    }

    /// <summary>True when the panel is switched on and an account exists to log into.</summary>
    public bool Enabled => _options.Value.Enabled;

    /// <summary>
    /// Loads the session key and makes sure there is an account to log into. Called once at
    /// start-up; never throws, because a panel that cannot be reached must not stop the probes.
    /// </summary>
    public async Task InitialiseAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Value.Enabled)
        {
            return;
        }

        try
        {
            await LoadSessionKeyAsync(cancellationToken);
            await EnsureFirstUserAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "The admin panel could not be initialised, so it will refuse every sign-in. The probes are unaffected.");
        }
    }

    /// <summary>
    /// Checks a login attempt against the address, the account and the lockout, and returns a
    /// session token when it passes. A wrong username and a wrong password answer the same way:
    /// the panel must not tell an attacker which usernames exist.
    /// </summary>
    public async Task<LoginOutcome> LoginAsync(
        string username,
        string password,
        string address,
        CancellationToken cancellationToken = default)
    {
        var host = _registry.Host;
        var now = DateTimeOffset.UtcNow;

        if (_byAddress.Count(address, now) >= host.EffectiveLoginMaxAttemptsPerAddress)
        {
            var retry = _byAddress.RetryAfter(address, now);
            _logger.LogWarning("A sign-in was refused from {Address}: it has exceeded {Limit} attempts in the window.", address, host.EffectiveLoginMaxAttemptsPerAddress);

            return LoginOutcome.Refused($"too many attempts from this address; try again after {retry:HH:mm} UTC");
        }

        _byAddress.TryHit(address, now);

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return LoginOutcome.Refused("the username or the password is wrong");
        }

        var user = await _store.FindUserAsync(username, cancellationToken);

        if (user is null)
        {
            // Recorded anyway, so a username that does not exist still burns the address allowance.
            _byUsername.TryHit(username, now);
            return LoginOutcome.Refused("the username or the password is wrong");
        }

        if (user.IsLocked)
        {
            return LoginOutcome.Refused(
                $"this account is locked after {user.FailedAttempts} failed attempts; it unlocks at {user.LockedUntilUtc:u}");
        }

        if (!PasswordHasher.Verify(password, user.PasswordHash, user.Salt, user.Iterations))
        {
            _byUsername.TryHit(user.Username, now);

            await _store.RecordFailedLoginAsync(
                user.Username, host.EffectiveLoginMaxAttempts, host.EffectiveLoginLockMinutes, cancellationToken);

            await _store.WriteAuditAsync(user.Username, "login-failed", $"from {address}", cancellationToken);

            _logger.LogWarning("A sign-in failed for {Username} from {Address}.", user.Username, address);
            return LoginOutcome.Refused("the username or the password is wrong");
        }

        _byUsername.Reset(user.Username);
        _byAddress.Reset(address);

        await _store.RecordSuccessfulLoginAsync(user.Username, cancellationToken);

        var expiresAt = now.Add(host.SessionLifetime);
        await _store.WriteAuditAsync(user.Username, "login", $"session until {expiresAt:u}", cancellationToken);

        _logger.LogInformation("{Username} signed in from {Address}; the session lasts until {Expires:u}.", user.Username, address, expiresAt);

        return LoginOutcome.Granted(user.Username, AccessToken.Issue(user.Username, expiresAt, _sessionKey), expiresAt);
    }

    /// <summary>Checks a session token. False means the caller is not signed in, and says why.</summary>
    public bool TryValidateSession(string? token, out string username, out string reason) =>
        AccessToken.TryValidate(token, _sessionKey, out username, out _, out reason);

    /// <summary>
    /// The token a state-changing request must send. Derived from the session rather than stored,
    /// so there is nothing to lose on a restart and nothing to leak in a response.
    /// </summary>
    public string CsrfTokenFor(string username, string sessionToken)
    {
        var payload = "csrf|" + username + "|" + sessionToken;

        using var hmac = new HMACSHA256(_sessionKey);
        return Convert.ToBase64String(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>Replaces an account's password. The old one stops working immediately.</summary>
    public async Task<bool> ChangePasswordAsync(string username, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
        {
            throw new ArgumentException("A password must be at least eight characters.", nameof(newPassword));
        }

        var user = await _store.FindUserAsync(username, cancellationToken);
        if (user is null || !PasswordHasher.Verify(currentPassword, user.PasswordHash, user.Salt, user.Iterations))
        {
            return false;
        }

        var hash = PasswordHasher.Hash(newPassword, out var salt);

        if (!await _store.ReplacePasswordAsync(
                user.Username, hash, salt, PasswordHasher.DefaultIterations, cancellationToken))
        {
            return false;
        }

        await _store.WriteAuditAsync(user.Username, "password-changed", null, cancellationToken);
        _logger.LogInformation("{Username} changed their password.", user.Username);
        return true;
    }

    private async Task LoadSessionKeyAsync(CancellationToken cancellationToken)
    {
        var stored = await _store.ReadSecretAsync(SessionSecretName, cancellationToken);

        if (!string.IsNullOrWhiteSpace(stored))
        {
            try
            {
                _sessionKey = Convert.FromBase64String(stored);
                return;
            }
            catch (FormatException)
            {
                _logger.LogWarning("The stored admin session key could not be read; a new one is being generated.");
            }
        }

        _sessionKey = AccessToken.NewKey();
        await _store.WriteSecretAsync(SessionSecretName, Convert.ToBase64String(_sessionKey), cancellationToken);
    }

    /// <summary>
    /// Creates the first account. The password comes from configuration when one is set, and is
    /// generated - and logged once, loudly - when it is not.
    /// </summary>
    private async Task EnsureFirstUserAsync(CancellationToken cancellationToken)
    {
        var username = _options.Value.EffectiveUsername;
        var existing = await _store.FindUserAsync(username, cancellationToken);

        if (existing is not null)
        {
            return;
        }

        var configured = _options.Value.Password;
        var generated = string.IsNullOrWhiteSpace(configured);
        var password = generated ? GeneratePassword() : configured!;

        if (!await _store.CreateUserAsync(username, password, cancellationToken))
        {
            return;
        }

        await _store.WriteAuditAsync(username, "account-created", generated ? "password generated at start-up" : "password from configuration", cancellationToken);

        if (generated)
        {
            _logger.LogWarning(
                "No admin password was configured, so the account '{Username}' was created with the generated password '{Password}'. "
                + "Sign in with it, change it under Settings, and set Monitoring__Admin__Password in the environment for the next deployment.",
                username, password);
        }
        else
        {
            _logger.LogInformation("The admin account '{Username}' was created from the configured password.", username);
        }
    }

    private static string GeneratePassword()
    {
        // Six bytes of entropy per character group, base64 without the padding: long enough to
        // guess nothing, short enough to be typed once and then changed.
        var bytes = RandomNumberGenerator.GetBytes(18);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>The result of a sign-in attempt: either a session, or the reason there is not one.</summary>
/// <param name="Success">True when a session token was issued.</param>
/// <param name="Username">The account that signed in; empty on failure.</param>
/// <param name="Token">The session token, or null on failure.</param>
/// <param name="ExpiresAtUtc">When the session ends, or <see cref="DateTimeOffset.MinValue"/> on failure.</param>
/// <param name="Message">Why it failed, in words an operator can act on.</param>
public sealed record LoginOutcome(
    bool Success,
    string Username,
    string? Token,
    DateTimeOffset ExpiresAtUtc,
    string Message)
{
    /// <summary>
    /// Named <c>Granted</c> rather than <c>Success</c>: the record already has a property called
    /// <see cref="Success"/>, and a factory cannot wear the name of the thing it builds.
    /// </summary>
    public static LoginOutcome Granted(string username, string token, DateTimeOffset expiresAtUtc) =>
        new(true, username, token, expiresAtUtc, "signed in");

    public static LoginOutcome Refused(string message) =>
        new(false, string.Empty, null, DateTimeOffset.MinValue, message);
}