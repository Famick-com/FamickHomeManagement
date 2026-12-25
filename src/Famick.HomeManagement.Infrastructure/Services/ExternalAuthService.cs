using Famick.HomeManagement.Core.Helpers;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.Core.DTOs.ExternalAuth;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Service for handling external authentication providers (Google, Apple, OIDC)
/// </summary>
public class ExternalAuthService : IExternalAuthService
{
    private readonly HomeManagementDbContext _context;
    private readonly ITokenService _tokenService;
    private readonly IConfiguration _configuration;
    private readonly IMultiTenancyOptions _multiTenancyOptions;
    private readonly IContactService _contactService;
    private readonly IMemoryCache _cache;
    private readonly IOneTimeStore _stateStore;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ExternalAuthSettings _settings;
    private readonly ILocalServerResolver? _localServerResolver;
    private readonly IExternalSignupHandler? _signupHandler;
    private readonly ILogger<ExternalAuthService> _logger;

    private const int StateExpirationMinutes = 10;
    private const int NativeNonceExpirationMinutes = 10;

    public ExternalAuthService(
        HomeManagementDbContext context,
        ITokenService tokenService,
        IConfiguration configuration,
        IMultiTenancyOptions multiTenancyOptions,
        IContactService contactService,
        IMemoryCache cache,
        IOneTimeStore stateStore,
        IHttpClientFactory httpClientFactory,
        IOptions<ExternalAuthSettings> settings,
        ILogger<ExternalAuthService> logger,
        ILocalServerResolver? localServerResolver = null,
        IExternalSignupHandler? signupHandler = null)
    {
        _signupHandler = signupHandler;
        _context = context;
        _tokenService = tokenService;
        _configuration = configuration;
        _multiTenancyOptions = multiTenancyOptions;
        _contactService = contactService;
        _cache = cache;
        _stateStore = stateStore;
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _localServerResolver = localServerResolver;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<List<ExternalAuthProviderDto>> GetEnabledProvidersAsync(CancellationToken cancellationToken = default)
    {
        var providers = new List<ExternalAuthProviderDto>();

        if (_settings.Google.IsConfigured)
        {
            providers.Add(new ExternalAuthProviderDto
            {
                Provider = "Google",
                DisplayName = "Sign in with Google",
                IsEnabled = true
            });
        }

        if (_settings.Apple.IsConfigured)
        {
            providers.Add(new ExternalAuthProviderDto
            {
                Provider = "Apple",
                DisplayName = "Sign in with Apple",
                IsEnabled = true
            });
        }

        if (_settings.OpenIdConnect.IsConfigured)
        {
            providers.Add(new ExternalAuthProviderDto
            {
                Provider = "OIDC",
                DisplayName = _settings.OpenIdConnect.DisplayName,
                IsEnabled = true
            });
        }

        return Task.FromResult(providers);
    }

    /// <inheritdoc />
    public async Task<ExternalAuthChallengeResponse> GetAuthorizationUrlAsync(
        string provider,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        return await BeginAuthorizationAsync(provider, redirectUri, linkUserId: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ExternalAuthChallengeResponse> GetLinkAuthorizationUrlAsync(
        Guid userId,
        string provider,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        return await BeginAuthorizationAsync(provider, redirectUri, linkUserId: userId, cancellationToken);
    }

    /// <summary>
    /// Builds the provider's authorization URL and stores what the callback needs to finish it:
    /// the PKCE verifier, the redirect URI, the nonce the ID token must echo, and, for a link,
    /// the user who asked for it.
    /// </summary>
    /// <remarks>
    /// Stored in <see cref="IOneTimeStore"/>, which a multi-instance host shares, because the
    /// provider's callback can reach a different server instance from the one that started the
    /// sign-in.
    /// </remarks>
    private async Task<ExternalAuthChallengeResponse> BeginAuthorizationAsync(
        string provider,
        string redirectUri,
        Guid? linkUserId,
        CancellationToken cancellationToken)
    {
        provider = CanonicalProvider(provider);

        var state = GenerateState();
        var nonce = GenerateState();
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);

        var authUrl = provider.ToUpperInvariant() switch
        {
            "GOOGLE" => BuildGoogleAuthUrl(redirectUri, state, codeChallenge, nonce),
            "APPLE" => BuildAppleAuthUrl(redirectUri, state, codeChallenge, nonce),
            "OIDC" => await BuildOidcAuthUrlAsync(redirectUri, state, codeChallenge, nonce, cancellationToken),
            _ => throw new ArgumentException($"Unknown provider: {provider}")
        };

        await _stateStore.SetAsync(
            StateKey(state),
            JsonSerializer.Serialize(new OAuthStateData
            {
                Provider = provider,
                RedirectUri = redirectUri,
                CodeVerifier = codeVerifier,
                Nonce = nonce,
                LinkUserId = linkUserId,
                IsLinkOperation = linkUserId.HasValue
            }),
            TimeSpan.FromMinutes(StateExpirationMinutes),
            cancellationToken);

        return new ExternalAuthChallengeResponse
        {
            AuthorizationUrl = authUrl,
            State = state
        };
    }

    /// <summary>
    /// Reads and removes the stored state, so each one finishes at most one sign-in or link.
    /// </summary>
    private async Task<OAuthStateData> TakeStateAsync(string? state, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(state))
        {
            throw new InvalidCredentialsException("Invalid or expired OAuth state");
        }

        var json = await _stateStore.TakeAsync(StateKey(state), cancellationToken);
        if (json is null)
        {
            _logger.LogWarning("Invalid or expired OAuth state");
            throw new InvalidCredentialsException("Invalid or expired OAuth state");
        }

        return JsonSerializer.Deserialize<OAuthStateData>(json)
            ?? throw new InvalidCredentialsException("Invalid or expired OAuth state");
    }

    private static string StateKey(string state) => $"oauth_state_{state}";

    private Task<ExternalUserInfo> ExchangeCodeAsync(
        string provider,
        string code,
        OAuthStateData stateData,
        CancellationToken cancellationToken) => provider.ToUpperInvariant() switch
    {
        "GOOGLE" => ExchangeGoogleCodeAsync(code, stateData.RedirectUri, stateData.CodeVerifier, stateData.Nonce, cancellationToken),
        "APPLE" => ExchangeAppleCodeAsync(code, stateData.RedirectUri, stateData.CodeVerifier, stateData.Nonce, cancellationToken),
        "OIDC" => ExchangeOidcCodeAsync(code, stateData.RedirectUri, stateData.CodeVerifier, stateData.Nonce, cancellationToken),
        _ => throw new ArgumentException($"Unknown provider: {provider}")
    };

    /// <inheritdoc />
    public async Task<LoginResponse> ProcessCallbackAsync(
        string provider,
        ExternalAuthCallbackRequest request,
        string redirectUri,
        string ipAddress,
        string deviceInfo,
        CancellationToken cancellationToken = default)
    {
        provider = CanonicalProvider(provider);

        var stateData = await TakeStateAsync(request.State, cancellationToken);

        if (!stateData.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("OAuth provider mismatch: expected {Expected}, got {Got}", stateData.Provider, provider);
            throw new InvalidCredentialsException("OAuth provider mismatch");
        }

        // A state started from account settings finishes as a link, for the user who started it.
        if (stateData.IsLinkOperation)
        {
            _logger.LogWarning("OAuth state for a link was presented as a sign-in");
            throw new InvalidCredentialsException("Invalid or expired OAuth state");
        }

        // The code is exchanged against the redirect URI stored at the challenge, which must match exactly.
        var userInfo = await ExchangeCodeAsync(provider, request.Code, stateData, cancellationToken);

        // Find or create user
        var user = await FindOrCreateUserAsync(provider, userInfo, ipAddress, cancellationToken);

        // Generate tokens
        return await GenerateLoginResponseAsync(user, ipAddress, deviceInfo, request.RememberMe, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<LinkedAccountDto> LinkProviderAsync(
        Guid userId,
        string provider,
        ExternalAuthLinkRequest request,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        provider = CanonicalProvider(provider);

        var stateData = await TakeStateAsync(request.State, cancellationToken);

        // Only a link challenge started by this same user, for this same provider, can finish
        // here. Anything else is refused before the code is exchanged.
        if (!stateData.IsLinkOperation
            || stateData.LinkUserId != userId
            || !stateData.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("OAuth state presented for a link was not issued for this user's {Provider} link", provider);
            throw new InvalidCredentialsException("Invalid or expired OAuth state");
        }

        var userInfo = await ExchangeCodeAsync(provider, request.Code, stateData, cancellationToken);

        var providerKey = provider.ToUpperInvariant();

        // Check if this provider account is already linked to another user
        var existingLink = await _context.UserExternalLogins
            .FirstOrDefaultAsync(uel =>
                uel.Provider.ToUpper() == providerKey &&
                uel.ProviderUserId == userInfo.ProviderId &&
                uel.UserId != userId,
                cancellationToken);

        if (existingLink != null)
        {
            throw new DuplicateEntityException("ExternalLogin", "Provider", $"{provider} account is already linked to another user");
        }

        // Check if user already has this provider linked
        var userLink = await _context.UserExternalLogins
            .FirstOrDefaultAsync(uel => uel.UserId == userId && uel.Provider.ToUpper() == providerKey, cancellationToken);

        if (userLink != null)
        {
            throw new DuplicateEntityException("ExternalLogin", "Provider", $"{provider} is already linked to your account");
        }

        // Get user
        var user = await _context.Users.FindAsync([userId], cancellationToken);
        if (user == null)
        {
            throw new EntityNotFoundException("User", userId);
        }

        // Create link
        var externalLogin = new UserExternalLogin
        {
            Id = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = userId,
            Provider = provider,
            ProviderUserId = userInfo.ProviderId,
            ProviderDisplayName = userInfo.Name,
            ProviderEmail = userInfo.Email,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.UserExternalLogins.Add(externalLogin);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Linked {Provider} account to user {UserId}", provider, userId);

        return new LinkedAccountDto
        {
            Id = externalLogin.Id,
            Provider = provider,
            ProviderDisplayName = GetProviderDisplayName(provider),
            ProviderEmail = userInfo.Email,
            LinkedAt = externalLogin.CreatedAt,
            LastUsedAt = null
        };
    }

    /// <inheritdoc />
    public async Task UnlinkProviderAsync(
        Guid userId,
        string provider,
        CancellationToken cancellationToken = default)
    {
        provider = CanonicalProvider(provider);
        var providerKey = provider.ToUpperInvariant();

        // Older rows can hold the same provider under two spellings; unlinking removes both.
        var externalLogins = await _context.UserExternalLogins
            .Where(uel => uel.UserId == userId && uel.Provider.ToUpper() == providerKey)
            .ToListAsync(cancellationToken);

        if (externalLogins.Count == 0)
        {
            throw new InvalidOperationException($"{provider} is not linked to user {userId}");
        }

        // Check that user still has a way to log in
        var user = await _context.Users
            .Include(u => u.ExternalLogins)
            .Include(u => u.PasskeyCredentials)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user == null)
        {
            throw new EntityNotFoundException("User", userId);
        }

        var hasPassword = !string.IsNullOrEmpty(user.PasswordHash);
        var otherExternalLogins = user.ExternalLogins.Count(el => el.Provider.ToUpperInvariant() != providerKey);
        var hasPasskeys = user.PasskeyCredentials.Count > 0;

        if (!hasPassword && otherExternalLogins == 0 && !hasPasskeys)
        {
            throw new InvalidOperationException("Cannot unlink the last authentication method. Please add a password or another login method first.");
        }

        _context.UserExternalLogins.RemoveRange(externalLogins);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Unlinked {Provider} account from user {UserId}", provider, userId);
    }

    /// <inheritdoc />
    public async Task<List<LinkedAccountDto>> GetLinkedAccountsAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var externalLogins = await _context.UserExternalLogins
            .Where(uel => uel.UserId == userId)
            .OrderBy(uel => uel.Provider)
            .ToListAsync(cancellationToken);

        return externalLogins.Select(el => new LinkedAccountDto
        {
            Id = el.Id,
            Provider = el.Provider,
            ProviderDisplayName = GetProviderDisplayName(el.Provider),
            ProviderEmail = el.ProviderEmail,
            LinkedAt = el.CreatedAt,
            LastUsedAt = el.LastUsedAt
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<LoginResponse> ProcessNativeAppleSignInAsync(
        NativeAppleSignInRequest request,
        string ipAddress,
        string deviceInfo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.IdentityToken))
        {
            throw new InvalidCredentialsException("Identity token is required");
        }

        var userInfo = await ValidateAppleIdentityTokenAsync(request, cancellationToken);
        var user = await FindOrCreateUserAsync("Apple", userInfo, ipAddress, cancellationToken);
        return await GenerateLoginResponseAsync(user, ipAddress, deviceInfo, request.RememberMe, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<LoginResponse> ProcessNativeGoogleSignInAsync(
        NativeGoogleSignInRequest request,
        string ipAddress,
        string deviceInfo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.IdToken))
        {
            throw new InvalidCredentialsException("ID token is required");
        }

        var userInfo = await ValidateGoogleIdTokenAsync(request.IdToken, request.Nonce, cancellationToken);
        var user = await FindOrCreateUserAsync("Google", userInfo, ipAddress, cancellationToken);
        return await GenerateLoginResponseAsync(user, ipAddress, deviceInfo, request.RememberMe, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<LoginResponse> SignInLinkedUserAsync(
        Guid userId,
        string provider,
        string providerUserId,
        bool rememberMe,
        string ipAddress,
        string deviceInfo,
        CancellationToken cancellationToken = default)
    {
        var providerKey = CanonicalProvider(provider).ToUpperInvariant();
        var link = await _context.UserExternalLogins
            .IgnoreQueryFilters()
            .Include(uel => uel.User)
            .FirstOrDefaultAsync(uel =>
                uel.UserId == userId &&
                uel.Provider.ToUpper() == providerKey &&
                uel.ProviderUserId == providerUserId,
                cancellationToken);

        if (link is null)
        {
            throw new InvalidCredentialsException("This sign-in is not linked to the account");
        }

        link.LastUsedAt = DateTime.UtcNow;
        return await GenerateLoginResponseAsync(link.User, ipAddress, deviceInfo, rememberMe, cancellationToken);
    }

    private async Task<ExternalUserInfo> ValidateAppleIdentityTokenAsync(
        NativeAppleSignInRequest request,
        CancellationToken cancellationToken)
    {
        if (!_settings.Apple.Enabled)
        {
            throw new InvalidCredentialsException("Sign in with Apple is not enabled");
        }

        var jwt = await ValidateProviderIdTokenAsync(
            "Apple",
            request.IdentityToken,
            AppleJwksUri,
            [AppleIssuer],
            [_settings.Apple.ClientId, _settings.Apple.BundleId],
            cancellationToken);

        await RequireNativeNonceAsync("Apple", jwt, request.Nonce, cancellationToken);

        var providerId = jwt.Subject;

        if (!string.IsNullOrEmpty(request.UserIdentifier) && request.UserIdentifier != providerId)
        {
            _logger.LogWarning("Apple user identifier does not match the token subject");
            throw new InvalidCredentialsException("User identifier mismatch");
        }

        // Apple only sends the name to the device, and only on first sign-in, so it has to come
        // from the request. It is display data. The email is not: it decides which account the
        // token signs in to, so it comes from the signed token or not at all.
        var givenName = request.FullName?.GivenName;
        var familyName = request.FullName?.FamilyName;

        return new ExternalUserInfo
        {
            ProviderId = providerId,
            Email = VerifiedEmail("Apple", jwt),
            Name = string.IsNullOrEmpty(givenName) ? null : $"{givenName} {familyName}".Trim(),
            GivenName = givenName,
            FamilyName = familyName
        };
    }

    private async Task<ExternalUserInfo> ValidateGoogleIdTokenAsync(
        string idToken,
        string? nonce,
        CancellationToken cancellationToken)
    {
        if (!_settings.Google.Enabled)
        {
            throw new InvalidCredentialsException("Google sign-in is not enabled");
        }

        var jwt = await ValidateProviderIdTokenAsync(
            "Google",
            idToken,
            GoogleJwksUri,
            GoogleIssuers,
            [_settings.Google.ClientId, _settings.Google.IosClientId, _settings.Google.AndroidClientId],
            cancellationToken);

        await RequireNativeNonceAsync("Google", jwt, nonce, cancellationToken);

        return new ExternalUserInfo
        {
            ProviderId = jwt.Subject,
            Email = VerifiedEmail("Google", jwt),
            Name = ClaimValue(jwt, "name"),
            GivenName = ClaimValue(jwt, "given_name"),
            FamilyName = ClaimValue(jwt, "family_name")
        };
    }

    /// <inheritdoc />
    public async Task<ExternalAuthNonceResponse> IssueNativeNonceAsync(CancellationToken cancellationToken = default)
    {
        var nonce = GenerateState();
        var lifetime = TimeSpan.FromMinutes(NativeNonceExpirationMinutes);

        await _stateStore.SetAsync(NativeNonceKey(nonce), "1", lifetime, cancellationToken);

        return new ExternalAuthNonceResponse
        {
            Nonce = nonce,
            ExpiresAt = DateTime.UtcNow.Add(lifetime)
        };
    }

    /// <summary>
    /// Binds a native ID token to a nonce this server issued, and spends the nonce.
    /// </summary>
    /// <remarks>
    /// The token's <c>nonce</c> claim may hold the issued value itself or its lowercase hex SHA-256:
    /// Sign in with Apple on iOS takes the hash, Google's SDKs take the value. Either way the
    /// request must carry the issued value, and the server must still hold it.
    /// <para>
    /// A token that carries a nonce is always checked, so a request cannot opt out by leaving
    /// <paramref name="nonce"/> off. A token without one is what older app builds send; it is
    /// accepted with a warning until <see cref="ExternalAuthSettings.RequireNativeNonce"/> is on.
    /// </para>
    /// </remarks>
    private async Task RequireNativeNonceAsync(
        string provider,
        JsonWebToken jwt,
        string? nonce,
        CancellationToken cancellationToken)
    {
        var claim = ClaimValue(jwt, "nonce");

        if (string.IsNullOrEmpty(claim) && string.IsNullOrEmpty(nonce))
        {
            if (_settings.RequireNativeNonce)
            {
                _logger.LogWarning("Rejected {Provider} ID token: no nonce", provider);
                throw new InvalidCredentialsException("Invalid identity token");
            }

            _logger.LogWarning("Accepted {Provider} ID token without a nonce", provider);
            return;
        }

        if (string.IsNullOrEmpty(claim) || string.IsNullOrEmpty(nonce)
            || !(FixedTimeEquals(claim, nonce) || FixedTimeEquals(claim, Sha256Hex(nonce))))
        {
            _logger.LogWarning("Rejected {Provider} ID token: nonce does not match", provider);
            throw new InvalidCredentialsException("Invalid identity token");
        }

        if (await _stateStore.TakeAsync(NativeNonceKey(nonce), cancellationToken) is null)
        {
            _logger.LogWarning("Rejected {Provider} ID token: nonce unknown, expired or already used", provider);
            throw new InvalidCredentialsException("Invalid identity token");
        }
    }

    /// <summary>
    /// Keyed by a hash so the cache never holds a usable nonce.
    /// </summary>
    private static string NativeNonceKey(string nonce) => $"oauth_native_nonce_{Sha256Hex(nonce)}";

    private static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>
    /// The id_token from a code exchange must echo the nonce sent in the authorization request.
    /// Every provider used here returns it when asked (OIDC Core 3.1.2.1), so a missing one is
    /// refused rather than tolerated.
    /// </summary>
    private void RequireCodeExchangeNonce(string provider, JsonWebToken jwt, string expectedNonce)
    {
        var claim = ClaimValue(jwt, "nonce");
        if (string.IsNullOrEmpty(expectedNonce) || string.IsNullOrEmpty(claim) || !FixedTimeEquals(claim, expectedNonce))
        {
            _logger.LogWarning("Rejected {Provider} ID token from code exchange: nonce does not match", provider);
            throw new InvalidCredentialsException("Invalid identity token");
        }
    }

    // ---------------------------------------------------------------------
    // ID token verification for the native endpoints.
    //
    // These tokens arrive in a request body from the device, so nothing about their transport
    // vouches for them. Issuer, audience and expiry are all public or forgeable; only the
    // provider's RS256 signature proves the token came from Google or Apple. The browser
    // code-exchange paths are different: they receive the id_token from the provider's token
    // endpoint over TLS, which is why they still only parse it.
    // ---------------------------------------------------------------------

    public const string GoogleJwksUri = "https://www.googleapis.com/oauth2/v3/certs";
    public const string AppleJwksUri = "https://appleid.apple.com/auth/keys";
    private const string AppleIssuer = "https://appleid.apple.com";
    private static readonly string[] GoogleIssuers = ["https://accounts.google.com", "accounts.google.com"];

    private static readonly TimeSpan JwksCacheDuration = TimeSpan.FromHours(6);

    // An unknown kid triggers one refetch, so a key rotation is picked up without a restart.
    // The floor stops a stream of tokens with made-up kids from turning into a request to the
    // provider apiece.
    private static readonly TimeSpan JwksMinRefreshInterval = TimeSpan.FromMinutes(5);

    private async Task<JsonWebToken> ValidateProviderIdTokenAsync(
        string provider,
        string token,
        string jwksUri,
        IReadOnlyCollection<string> validIssuers,
        IEnumerable<string?> audiences,
        CancellationToken cancellationToken)
    {
        var validAudiences = audiences.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!).ToList();
        if (validAudiences.Count == 0)
        {
            _logger.LogError("{Provider} sign-in is enabled but no client id is configured", provider);
            throw new InvalidCredentialsException($"{provider} sign-in is not configured");
        }

        var handler = new JsonWebTokenHandler();
        var keys = await GetProviderSigningKeysAsync(jwksUri, forceRefresh: false, cancellationToken);
        var result = await handler.ValidateTokenAsync(token, BuildValidationParameters(validIssuers, validAudiences, keys));

        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            keys = await GetProviderSigningKeysAsync(jwksUri, forceRefresh: true, cancellationToken);
            result = await handler.ValidateTokenAsync(token, BuildValidationParameters(validIssuers, validAudiences, keys));
        }

        if (!result.IsValid)
        {
            _logger.LogWarning("Rejected {Provider} ID token: {Reason}",
                provider, result.Exception?.GetType().Name ?? "invalid");
            throw new InvalidCredentialsException("Invalid identity token");
        }

        var jwt = (JsonWebToken)result.SecurityToken;
        if (string.IsNullOrEmpty(jwt.Subject))
        {
            throw new InvalidCredentialsException("Invalid identity token");
        }

        _logger.LogInformation("Validated {Provider} ID token for subject {ProviderId}", provider, jwt.Subject);
        return jwt;
    }

    private static TokenValidationParameters BuildValidationParameters(
        IReadOnlyCollection<string> validIssuers,
        IReadOnlyCollection<string> validAudiences,
        IReadOnlyCollection<SecurityKey> keys) => new()
    {
        ValidateIssuer = true,
        ValidIssuers = validIssuers,
        ValidateAudience = true,
        ValidAudiences = validAudiences,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromMinutes(2),
        ValidateIssuerSigningKey = true,
        RequireSignedTokens = true,
        IssuerSigningKeys = keys,
        // Pinned: both providers sign with RS256, and accepting anything else is how alg
        // confusion (HS256 keyed with a public key, or "none") gets in.
        ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        TryAllIssuerSigningKeys = false,
    };

    private async Task<IReadOnlyCollection<SecurityKey>> GetProviderSigningKeysAsync(
        string jwksUri,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"provider_jwks_{jwksUri}";
        var forcedAtKey = $"provider_jwks_forced_{jwksUri}";

        if (_cache.TryGetValue<IReadOnlyCollection<SecurityKey>>(cacheKey, out var cached) && cached is not null)
        {
            if (!forceRefresh || _cache.TryGetValue<DateTime>(forcedAtKey, out _))
            {
                return cached;
            }

            _cache.Set(forcedAtKey, DateTime.UtcNow, JwksMinRefreshInterval);
        }

        var client = _httpClientFactory.CreateClient();
        using var response = await client.GetAsync(jwksUri, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Fetching signing keys from {JwksUri} failed with {Status}", jwksUri, (int)response.StatusCode);
            if (cached is not null) return cached;
            throw new InvalidOperationException($"Could not fetch signing keys from {jwksUri}");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        IReadOnlyCollection<SecurityKey> keys = new JsonWebKeySet(json).GetSigningKeys().ToList();

        _cache.Set(cacheKey, keys, JwksCacheDuration);
        return keys;
    }

    /// <summary>
    /// The token's email, but only when the provider says it is verified. An unverified email
    /// is treated as absent, so the token can still sign in through an existing
    /// (provider, subject) link but cannot claim an account by address.
    /// </summary>
    /// <remarks>
    /// Shared by the native and browser paths. <paramref name="trustUnverified"/> is the
    /// self-hosted OIDC opt-in (<see cref="OidcAuthSettings.TrustUnverifiedEmail"/>) for providers
    /// that never send the claim; Google and Apple always send it.
    /// </remarks>
    private string? VerifiedEmail(string provider, JsonWebToken jwt, bool trustUnverified = false)
    {
        var email = ClaimValue(jwt, "email");
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        // Google sends a JSON boolean; Apple has sent both a boolean and the string "true".
        // The opt-in only covers a provider that leaves the claim out, never an explicit false.
        var verified = ClaimValue(jwt, "email_verified");
        if (string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase)
            || (trustUnverified && verified is null))
        {
            return email;
        }

        _logger.LogWarning("{Provider} ID token carries an unverified email; ignoring it", provider);
        return null;
    }

    private static string? ClaimValue(JsonWebToken jwt, string type) =>
        jwt.TryGetClaim(type, out var claim) ? claim.Value : null;

    /// <inheritdoc />
    public async Task<LinkedAccountDto> LinkNativeAppleAsync(
        Guid userId,
        NativeAppleSignInRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.IdentityToken))
        {
            throw new InvalidCredentialsException("Identity token is required");
        }

        var userInfo = await ValidateAppleIdentityTokenAsync(request, cancellationToken);
        return await LinkNativeProviderAsync(userId, "Apple", userInfo, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<LinkedAccountDto> LinkNativeGoogleAsync(
        Guid userId,
        NativeGoogleSignInRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.IdToken))
        {
            throw new InvalidCredentialsException("ID token is required");
        }

        var userInfo = await ValidateGoogleIdTokenAsync(request.IdToken, request.Nonce, cancellationToken);
        return await LinkNativeProviderAsync(userId, "Google", userInfo, cancellationToken);
    }

    private async Task<LinkedAccountDto> LinkNativeProviderAsync(
        Guid userId,
        string provider,
        ExternalUserInfo userInfo,
        CancellationToken cancellationToken)
    {
        var providerKey = provider.ToUpperInvariant();

        // Check if this provider account is already linked to another user
        var existingLink = await _context.UserExternalLogins
            .FirstOrDefaultAsync(uel =>
                uel.Provider.ToUpper() == providerKey &&
                uel.ProviderUserId == userInfo.ProviderId &&
                uel.UserId != userId,
                cancellationToken);

        if (existingLink != null)
        {
            throw new DuplicateEntityException("ExternalLogin", "Provider", $"{provider} account is already linked to another user");
        }

        // Check if user already has this provider linked
        var userLink = await _context.UserExternalLogins
            .FirstOrDefaultAsync(uel => uel.UserId == userId && uel.Provider.ToUpper() == providerKey, cancellationToken);

        if (userLink != null)
        {
            throw new DuplicateEntityException("ExternalLogin", "Provider", $"{provider} is already linked to your account");
        }

        // Get user
        var user = await _context.Users.FindAsync([userId], cancellationToken);
        if (user == null)
        {
            throw new EntityNotFoundException("User", userId);
        }

        // Create link
        var externalLogin = new UserExternalLogin
        {
            Id = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = userId,
            Provider = provider,
            ProviderUserId = userInfo.ProviderId,
            ProviderDisplayName = userInfo.Name,
            ProviderEmail = userInfo.Email,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.UserExternalLogins.Add(externalLogin);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Linked {Provider} account (native) to user {UserId}", provider, userId);

        return new LinkedAccountDto
        {
            Id = externalLogin.Id,
            Provider = provider,
            ProviderDisplayName = GetProviderDisplayName(provider),
            ProviderEmail = userInfo.Email,
            LinkedAt = externalLogin.CreatedAt,
            LastUsedAt = null
        };
    }

    #region Helper Methods

    private string BuildGoogleAuthUrl(string redirectUri, string state, string codeChallenge, string nonce)
    {
        var scopes = "openid email profile";
        var authUrl = "https://accounts.google.com/o/oauth2/v2/auth"
            + $"?client_id={Uri.EscapeDataString(_settings.Google.ClientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&response_type=code"
            + $"&scope={Uri.EscapeDataString(scopes)}"
            + $"&state={Uri.EscapeDataString(state)}"
            + $"&nonce={Uri.EscapeDataString(nonce)}"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&code_challenge_method=S256"
            + $"&access_type=offline"
            + $"&prompt=select_account";

        return authUrl;
    }

    private string BuildAppleAuthUrl(string redirectUri, string state, string codeChallenge, string nonce)
    {
        var scopes = "name email";
        // PKCE (Apple supports code_challenge_method=S256 on /auth/authorize
        // since 2020). Matches Google + OIDC. The state cache already stores
        // the code_verifier; ExchangeAppleCodeAsync sends it back at the
        // /auth/token exchange to satisfy the challenge.
        var authUrl = "https://appleid.apple.com/auth/authorize"
            + $"?client_id={Uri.EscapeDataString(_settings.Apple.ClientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&response_type=code"
            + $"&scope={Uri.EscapeDataString(scopes)}"
            + $"&state={Uri.EscapeDataString(state)}"
            + $"&nonce={Uri.EscapeDataString(nonce)}"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&code_challenge_method=S256"
            + $"&response_mode=form_post";

        return authUrl;
    }

    private async Task<string> BuildOidcAuthUrlAsync(string redirectUri, string state, string codeChallenge, string nonce, CancellationToken cancellationToken)
    {
        // Fetch the OIDC discovery document to get the authorization endpoint
        var discovery = await GetOidcDiscoveryDocumentAsync(cancellationToken);

        var scopes = "openid profile email";
        if (_settings.OpenIdConnect.Scopes.Length > 0)
        {
            scopes = string.Join(" ", _settings.OpenIdConnect.Scopes);
        }

        var authUrl = discovery.AuthorizationEndpoint
            + $"?client_id={Uri.EscapeDataString(_settings.OpenIdConnect.ClientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&response_type=code"
            + $"&scope={Uri.EscapeDataString(scopes)}"
            + $"&state={Uri.EscapeDataString(state)}"
            + $"&nonce={Uri.EscapeDataString(nonce)}"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&code_challenge_method=S256";

        return authUrl;
    }

    private async Task<ExternalUserInfo> ExchangeGoogleCodeAsync(
        string code,
        string redirectUri,
        string codeVerifier,
        string nonce,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient();

        // Exchange code for tokens
        var tokenRequest = new Dictionary<string, string>
        {
            ["client_id"] = _settings.Google.ClientId,
            ["client_secret"] = _settings.Google.ClientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        };

        var tokenResponse = await client.PostAsync(
            "https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(tokenRequest),
            cancellationToken);

        var tokenContent = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);

        if (!tokenResponse.IsSuccessStatusCode)
        {
            _logger.LogError("Google token exchange failed: {Response}", tokenContent);
            throw new InvalidCredentialsException("Failed to exchange authorization code");
        }

        var tokenData = JsonSerializer.Deserialize<JsonElement>(tokenContent);
        var idToken = tokenData.GetProperty("id_token").GetString()!;

        var jwt = ReadCodeExchangeIdToken(idToken);
        RequireCodeExchangeNonce("Google", jwt, nonce);

        return new ExternalUserInfo
        {
            ProviderId = jwt.Subject,
            Email = VerifiedEmail("Google", jwt),
            Name = ClaimValue(jwt, "name"),
            GivenName = ClaimValue(jwt, "given_name"),
            FamilyName = ClaimValue(jwt, "family_name")
        };
    }

    private async Task<ExternalUserInfo> ExchangeAppleCodeAsync(
        string code,
        string redirectUri,
        string codeVerifier,
        string nonce,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient();

        // Generate client secret (JWT signed with Apple private key)
        var clientSecret = GenerateAppleClientSecret();

        // PKCE — code_verifier must match the SHA-256 challenge sent at
        // /auth/authorize. Required now that BuildAppleAuthUrl always
        // includes code_challenge.
        var tokenRequest = new Dictionary<string, string>
        {
            ["client_id"] = _settings.Apple.ClientId,
            ["client_secret"] = clientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
            ["grant_type"] = "authorization_code"
        };

        var tokenResponse = await client.PostAsync(
            "https://appleid.apple.com/auth/token",
            new FormUrlEncodedContent(tokenRequest),
            cancellationToken);

        var tokenContent = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);

        if (!tokenResponse.IsSuccessStatusCode)
        {
            _logger.LogError("Apple token exchange failed: {Response}", tokenContent);
            throw new InvalidCredentialsException("Failed to exchange authorization code");
        }

        var tokenData = JsonSerializer.Deserialize<JsonElement>(tokenContent);
        var idToken = tokenData.GetProperty("id_token").GetString()!;

        var jwt = ReadCodeExchangeIdToken(idToken);
        RequireCodeExchangeNonce("Apple", jwt, nonce);

        return new ExternalUserInfo
        {
            ProviderId = jwt.Subject,
            Email = VerifiedEmail("Apple", jwt),
            // Apple provides name only on first authentication
            Name = null,
            GivenName = null,
            FamilyName = null
        };
    }

    private async Task<ExternalUserInfo> ExchangeOidcCodeAsync(
        string code,
        string redirectUri,
        string codeVerifier,
        string nonce,
        CancellationToken cancellationToken)
    {
        // Fetch the OIDC discovery document to get the token endpoint
        var discovery = await GetOidcDiscoveryDocumentAsync(cancellationToken);

        var client = _httpClientFactory.CreateClient();

        var tokenRequest = new Dictionary<string, string>
        {
            ["client_id"] = _settings.OpenIdConnect.ClientId,
            ["client_secret"] = _settings.OpenIdConnect.ClientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        };

        var tokenResponse = await client.PostAsync(
            discovery.TokenEndpoint,
            new FormUrlEncodedContent(tokenRequest),
            cancellationToken);

        var tokenContent = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);

        if (!tokenResponse.IsSuccessStatusCode)
        {
            _logger.LogError("OIDC token exchange failed: {Response}", tokenContent);
            throw new InvalidCredentialsException("Failed to exchange authorization code");
        }

        var tokenData = JsonSerializer.Deserialize<JsonElement>(tokenContent);
        var idToken = tokenData.GetProperty("id_token").GetString()!;

        var jwt = ReadCodeExchangeIdToken(idToken);
        RequireCodeExchangeNonce("OIDC", jwt, nonce);

        return new ExternalUserInfo
        {
            ProviderId = jwt.Subject,
            Email = VerifiedEmail("OIDC", jwt, _settings.OpenIdConnect.TrustUnverifiedEmail),
            Name = ClaimValue(jwt, "name"),
            GivenName = ClaimValue(jwt, "given_name"),
            FamilyName = ClaimValue(jwt, "family_name")
        };
    }

    /// <summary>
    /// Reads the id_token a code exchange returned. It came straight from the provider's token
    /// endpoint over TLS, which is what vouches for it here (OIDC Core 3.1.3.7); the native
    /// endpoints, whose tokens arrive from the device, verify the signature instead.
    /// </summary>
    private static JsonWebToken ReadCodeExchangeIdToken(string idToken)
    {
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(idToken);
        if (string.IsNullOrEmpty(jwt.Subject))
        {
            throw new InvalidCredentialsException("Invalid identity token");
        }

        return jwt;
    }

    private string GenerateAppleClientSecret()
    {
        // Load the private key
        var privateKey = _settings.Apple.PrivateKey;

        // Create the key
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKey);

        var securityKey = new ECDsaSecurityKey(ecdsa) { KeyId = _settings.Apple.KeyId };
        var signingCredentials = new SigningCredentials(securityKey, SecurityAlgorithms.EcdsaSha256);

        var now = DateTime.UtcNow;
        var handler = new JwtSecurityTokenHandler();

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Issuer = _settings.Apple.TeamId,
            Audience = "https://appleid.apple.com",
            Subject = new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim("sub", _settings.Apple.ClientId)
            }),
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = signingCredentials
        };

        var token = handler.CreateToken(tokenDescriptor);
        return handler.WriteToken(token);
    }

    private async Task<User> FindOrCreateUserAsync(
        string provider,
        ExternalUserInfo userInfo,
        string ipAddress,
        CancellationToken cancellationToken)
    {
        // An existing (provider, subject) link is the account, whatever the token's email says
        // today. Look it up first, so an email change at the provider or a token without one
        // never falls through to the email match.
        var providerKey = provider.ToUpperInvariant();
        var existingExternalLogin = await _context.UserExternalLogins
            .Include(uel => uel.User)
            .FirstOrDefaultAsync(uel =>
                uel.Provider.ToUpper() == providerKey &&
                uel.ProviderUserId == userInfo.ProviderId,
                cancellationToken);

        if (existingExternalLogin != null)
        {
            // Update last used
            existingExternalLogin.LastUsedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("User {UserId} logged in via {Provider}", existingExternalLogin.UserId, provider);
            return existingExternalLogin.User;
        }

        if (string.IsNullOrEmpty(userInfo.Email))
        {
            throw new InvalidCredentialsException("Email is required for authentication");
        }

        var email = EmailAddress.Normalize(userInfo.Email);

        // Check if user exists with this email
        var existingUser = await _context.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.Email == email, cancellationToken);

        if (existingUser != null)
        {
            // An account that can already sign in some other way is its owner's to extend: a
            // matching email, even a verified one, attaches a new way in without a step from
            // them. They sign in as usual and link the provider from settings. An account whose
            // only way in is another provider has nothing to sign in with but a provider, so a
            // verified email is what links it.
            var hasPasskey = await _context.UserPasskeyCredentials
                .IgnoreQueryFilters()
                .AnyAsync(p => p.UserId == existingUser.Id, cancellationToken);
            if (!string.IsNullOrEmpty(existingUser.PasswordHash) || hasPasskey)
            {
                _logger.LogWarning(
                    "{Provider} sign-in matched user {UserId} by email; not linking an account that has a password or passkey",
                    provider, existingUser.Id);
                throw new InvalidCredentialsException(
                    $"An account with this email already exists. Sign in with your password or passkey, " +
                    $"then link {GetProviderDisplayName(provider)} from your profile settings.");
            }

            // Link external login to an existing user. The tenant comes from the user, not from
            // configuration: SelfHosted:TenantId is unset on a multi-tenant host, so reading it
            // here stamped every link row with the single-tenant fallback id rather than the
            // user's own household. Nothing complained, because this callback runs on a request
            // whose tenant is usually unresolved and the global filter then matches every row —
            // right up until something does resolve a tenant, at which point the row vanishes
            // behind the filter. Same silent failure a mismatched passkey credential had before
            // the PasskeyService fix.
            var externalLogin = new UserExternalLogin
            {
                Id = Guid.NewGuid(),
                TenantId = existingUser.TenantId,
                UserId = existingUser.Id,
                Provider = provider,
                ProviderUserId = userInfo.ProviderId,
                ProviderDisplayName = userInfo.Name,
                ProviderEmail = userInfo.Email,
                LastUsedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _context.UserExternalLogins.Add(externalLogin);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Linked {Provider} to existing user {UserId}", provider, existingUser.Id);
            return existingUser;
        }

        // Check if this is the first user (initial setup) - only then allow auto-creation
        var isFirstUser = !await _context.Users.AnyAsync(cancellationToken);

        if (!isFirstUser)
        {
            // A host that offers signup gets the verified identity instead of a refusal. Every
            // branch above has already run, so an existing account is never handed over here.
            if (_signupHandler is not null)
            {
                var offer = await _signupHandler.OfferAsync(
                    new VerifiedExternalIdentity
                    {
                        Provider = provider,
                        ProviderUserId = userInfo.ProviderId,
                        Email = email,
                        DisplayName = userInfo.Name,
                        GivenName = userInfo.GivenName,
                        FamilyName = userInfo.FamilyName
                    },
                    ipAddress,
                    cancellationToken);

                if (offer is not null)
                {
                    _logger.LogInformation("Offering signup for an unknown {Provider} identity", provider);
                    throw new ExternalSignupRequiredException(offer);
                }
            }

            // Not initial setup - user must already exist
            _logger.LogWarning("OAuth login attempted for non-existent user: {Email} via {Provider}", email, provider);
            throw new InvalidCredentialsException("No account exists with this email address. Please contact your administrator to create an account.");
        }

        // Initial setup - create the first user as Admin
        _logger.LogInformation("Creating first user via OAuth: {Email} via {Provider}", email, provider);

        // First run only, per the isFirstUser check above, which is what makes configuration a
        // sound source for the tenant here. No silent fallback though: a host that failed to set
        // the key would write the household into a tenant nothing else resolves to, and the
        // account would sign in to an app that is empty forever rather than fail. Program.cs
        // asserts in Production that this agrees with FixedTenantId, and every shipped
        // self-hosted deployment asset sets it explicitly — including the Home Assistant add-on,
        // which generates a random per-install UUID and so would be actively misfiled by the
        // old fallback.
        if (!Guid.TryParse(_configuration["SelfHosted:TenantId"], out var tenantId))
        {
            throw new InvalidOperationException(
                "SelfHosted:TenantId is not configured, so a new user cannot be assigned to " +
                "a household. Set it to the same value as FixedTenantId.");
        }

        var firstName = userInfo.GivenName ?? userInfo.Name?.Split(' ').FirstOrDefault() ?? "User";
        var lastName = userInfo.FamilyName ?? userInfo.Name?.Split(' ').LastOrDefault() ?? "";

        var user = new User
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Email = email,
            Username = email,
            FirstName = firstName,
            LastName = lastName,
            PasswordHash = string.Empty, // No password for external auth users
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Users.Add(user);

        var userRole = new UserRole
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = user.Id,
            Role = Role.Admin, // First user is always Admin
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.UserRoles.Add(userRole);

        // Create external login record
        var newExternalLogin = new UserExternalLogin
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = user.Id,
            Provider = provider,
            ProviderUserId = userInfo.ProviderId,
            ProviderDisplayName = userInfo.Name,
            ProviderEmail = userInfo.Email,
            LastUsedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.UserExternalLogins.Add(newExternalLogin);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created first user {UserId} via {Provider} as Admin", user.Id, provider);

        // Create contact for the user
        try
        {
            await _contactService.CreateContactForUserAsync(user, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create contact for user {UserId}", user.Id);
        }

        return user;
    }

    private async Task<LoginResponse> GenerateLoginResponseAsync(
        User user,
        string ipAddress,
        string deviceInfo,
        bool rememberMe,
        CancellationToken cancellationToken)
    {
        // Load user with permissions and roles
        var loadedUser = await _context.Users
            .Include(u => u.UserPermissions)
                .ThenInclude(up => up.Permission)
            .Include(u => u.UserRoles)
            .FirstAsync(u => u.Id == user.Id, cancellationToken);

        // Check user is active
        if (!loadedUser.IsActive)
        {
            throw new AccountInactiveException();
        }

        // Get permissions and roles
        var permissions = loadedUser.UserPermissions.Select(up => up.Permission.Name).ToList();
        var roles = loadedUser.UserRoles.Select(ur => ur.Role).ToList();

        // Same terms gate as password login: the claim goes into the access token so
        // MustAcceptTermsMiddleware holds, and the flag into the response so the client
        // routes to accept-terms instead of hitting a 403 on its first call.
        var mustAcceptTerms = LoginResponseHelper.MustAcceptTerms(loadedUser, _multiTenancyOptions, _configuration);

        // Generate tokens
        // First-factor authentication completed now; the refresh token's family
        // records the same auth_time the access token carries.
        var authTime = DateTime.UtcNow;
        var refreshTokenString = _tokenService.GenerateRefreshToken();
        var refreshTokenHash = HashToken(refreshTokenString);

        var defaultExpirationDays = _configuration.GetValue("JwtSettings:RefreshTokenExpirationDays", 7);
        var extendedExpirationDays = _configuration.GetValue("JwtSettings:RefreshTokenExtendedExpirationDays", 30);
        var refreshTokenExpirationDays = rememberMe ? extendedExpirationDays : defaultExpirationDays;

        var refreshToken = RefreshToken.StartFamily(
            loadedUser.Id, loadedUser.TenantId, refreshTokenHash,
            expiresAt: DateTime.UtcNow.AddDays(refreshTokenExpirationDays),
            authTime,
            deviceInfo, ipAddress, rememberMe);
        var accessToken = _tokenService.GenerateAccessToken(
            loadedUser, permissions, roles, mustAcceptTerms, authTime: authTime, sessionId: refreshToken.FamilyId);
        var accessTokenExpiration = _tokenService.GetTokenExpiration();

        _context.RefreshTokens.Add(refreshToken);

        loadedUser.LastLoginAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        var userDto = AuthenticationMapper.ToDto(loadedUser);
        var tenantDto = await LoginResponseHelper.BuildTenantInfoAsync(_context, loadedUser, _multiTenancyOptions, cancellationToken);

        // Phase 4 chunk 4.D — same local-server hydration as password login.
        var localServer = _localServerResolver is null
            ? null
            : await _localServerResolver.ResolveAndAuditAsync(loadedUser, ipAddress: null, userAgent: null, cancellationToken);

        return new LoginResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshTokenString,
            ExpiresAt = accessTokenExpiration,
            MustAcceptTerms = mustAcceptTerms,
            User = userDto,
            Tenant = tenantDto,
            LocalServer = localServer
        };
    }

    private static string GenerateState()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").Replace("=", "");
    }

    private static string GenerateCodeVerifier()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").Replace("=", "");
    }

    private static string GenerateCodeChallenge(string codeVerifier)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(codeVerifier));
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").Replace("=", "");
    }

    private static string HashToken(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// The one spelling a provider is stored and cached under. The web routes arrive lower-case
    /// and the native endpoints pass "Google" and "Apple", so every entry point canonicalizes
    /// first. Rows written before this kept whatever spelling arrived, so lookups also ignore case.
    /// </summary>
    private static string CanonicalProvider(string provider) => provider.ToUpperInvariant() switch
    {
        "GOOGLE" => "Google",
        "APPLE" => "Apple",
        "OIDC" => "OIDC",
        _ => provider
    };

    private string GetProviderDisplayName(string provider)
    {
        return provider.ToUpperInvariant() switch
        {
            "GOOGLE" => "Google",
            "APPLE" => "Apple",
            "OIDC" => _settings.OpenIdConnect.DisplayName,
            _ => provider
        };
    }

    #endregion

    #region Helper Classes

    private class OAuthStateData
    {
        public string Provider { get; set; } = string.Empty;
        public string RedirectUri { get; set; } = string.Empty;
        public string CodeVerifier { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public Guid? LinkUserId { get; set; }
        public bool IsLinkOperation { get; set; }
    }

    private class ExternalUserInfo
    {
        public string ProviderId { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Name { get; set; }
        public string? GivenName { get; set; }
        public string? FamilyName { get; set; }
    }

    private class OidcDiscoveryDocument
    {
        public string AuthorizationEndpoint { get; set; } = string.Empty;
        public string TokenEndpoint { get; set; } = string.Empty;
        public string? UserinfoEndpoint { get; set; }
        public string? JwksUri { get; set; }
        public string? Issuer { get; set; }
    }

    #endregion

    #region OIDC Discovery

    private async Task<OidcDiscoveryDocument> GetOidcDiscoveryDocumentAsync(CancellationToken cancellationToken = default)
    {
        var cacheKey = $"oidc_discovery_{_settings.OpenIdConnect.Authority}";

        if (_cache.TryGetValue<OidcDiscoveryDocument>(cacheKey, out var cached) && cached != null)
        {
            return cached;
        }

        var client = _httpClientFactory.CreateClient();
        var discoveryUrl = $"{_settings.OpenIdConnect.Authority.TrimEnd('/')}/.well-known/openid-configuration";

        _logger.LogDebug("Fetching OIDC discovery document from {Url}", discoveryUrl);

        var response = await client.GetAsync(discoveryUrl, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to fetch OIDC discovery document from {Url}: {StatusCode} - {Content}",
                discoveryUrl, response.StatusCode, content);
            throw new InvalidOperationException($"Failed to fetch OIDC discovery document: {response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var doc = JsonSerializer.Deserialize<JsonElement>(json);

        var discovery = new OidcDiscoveryDocument
        {
            AuthorizationEndpoint = doc.GetProperty("authorization_endpoint").GetString() ?? throw new InvalidOperationException("Missing authorization_endpoint"),
            TokenEndpoint = doc.GetProperty("token_endpoint").GetString() ?? throw new InvalidOperationException("Missing token_endpoint"),
            UserinfoEndpoint = doc.TryGetProperty("userinfo_endpoint", out var userinfo) ? userinfo.GetString() : null,
            JwksUri = doc.TryGetProperty("jwks_uri", out var jwks) ? jwks.GetString() : null,
            Issuer = doc.TryGetProperty("issuer", out var issuer) ? issuer.GetString() : null
        };

        // Cache for 1 hour
        _cache.Set(cacheKey, discovery, TimeSpan.FromHours(1));

        _logger.LogDebug("OIDC discovery: authorization_endpoint={AuthEndpoint}, token_endpoint={TokenEndpoint}",
            discovery.AuthorizationEndpoint, discovery.TokenEndpoint);

        return discovery;
    }

    #endregion
}
