using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using Habitus.Api.Options;
using Habitus.Application.DTOs.Auth;
using Habitus.Application.Interfaces;
using Habitus.Domain.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Habitus.Api.Services;

public enum SsoFlow
{
    Login,
    Test,
}

public static class SsoErrorCodes
{
    public const string UnsupportedProvider = "unsupported_provider";
    public const string ProviderError = "provider_error";
    public const string InvalidCallback = "invalid_callback";
    public const string InvalidState = "invalid_state";
    public const string ProviderDisabled = "provider_disabled";
    public const string MissingCredentials = "missing_credentials";
    public const string TokenExchangeFailed = "token_exchange_failed";
    public const string UserInfoFailed = "userinfo_failed";
    public const string InvalidIdentityToken = "invalid_identity_token";
    public const string EmailNotVerified = "email_not_verified";
    public const string EmailNotTrusted = "email_not_trusted";
    public const string MissingEmail = "missing_email";
    public const string DomainDenied = "domain_denied";
    public const string ConnectivityFailed = "connectivity_failed";
}

public sealed record SsoStartResult(
    bool Succeeded,
    string Provider,
    string? AuthorizationUrl = null,
    string? ErrorCode = null);

public sealed record SsoCallbackResult(
    SsoFlow Flow,
    string Provider,
    string? Email = null,
    string? ErrorCode = null,
    Guid? InitiatedByManagerUserId = null);

public interface ISsoOAuthService
{
    Task<IReadOnlyList<SsoProviderAvailabilityDto>> GetAvailableProvidersAsync(CancellationToken cancellationToken = default);
    Task<SsoStartResult> StartAsync(
        string provider,
        SsoFlow flow,
        Guid? initiatedByManagerUserId = null,
        CancellationToken cancellationToken = default);
    Task<SsoCallbackResult> CompleteAsync(
        string provider,
        string? code,
        string? state,
        string? error,
        CancellationToken cancellationToken = default);
    bool TryGetProvider(string provider, out ExternalAuthProvider providerType);
    string GetProviderKey(ExternalAuthProvider provider);
    string GetRedirectUri(ExternalAuthProvider provider);
    string? NormalizeDomains(string? value);
}

public interface IMicrosoftOpenIdConfigurationProvider
{
    Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancellationToken);
}

public sealed class MicrosoftOpenIdConfigurationProvider : IMicrosoftOpenIdConfigurationProvider
{
    private const string MetadataAddress =
        "https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration";

    private readonly ConfigurationManager<OpenIdConnectConfiguration> _configurationManager =
        new(MetadataAddress, new OpenIdConnectConfigurationRetriever());

    public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancellationToken) =>
        _configurationManager.GetConfigurationAsync(cancellationToken);
}

public sealed class SsoOAuthService : ISsoOAuthService
{
    private const string StateProtectorPurpose = "Habitus.SsoState.v2";
    private const string LoginReturnTarget = "auth-callback";
    private const string TestReturnTarget = "platform-sso";

    private readonly IRepository<SsoSettings> _settingsRepository;
    private readonly IEncryptionService _encryptionService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMicrosoftOpenIdConfigurationProvider _microsoftConfigurationProvider;
    private readonly IDataProtector _stateProtector;
    private readonly SsoOptions _options;
    private readonly ILogger<SsoOAuthService> _logger;

    public SsoOAuthService(
        IRepository<SsoSettings> settingsRepository,
        IEncryptionService encryptionService,
        IHttpClientFactory httpClientFactory,
        IMicrosoftOpenIdConfigurationProvider microsoftConfigurationProvider,
        IDataProtectionProvider dataProtectionProvider,
        IOptions<SsoOptions> options,
        ILogger<SsoOAuthService> logger)
    {
        _settingsRepository = settingsRepository;
        _encryptionService = encryptionService;
        _httpClientFactory = httpClientFactory;
        _microsoftConfigurationProvider = microsoftConfigurationProvider;
        _stateProtector = dataProtectionProvider.CreateProtector(StateProtectorPurpose);
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SsoProviderAvailabilityDto>> GetAvailableProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = await _settingsRepository.FindAsync(s =>
            s.IsEnabled &&
            !string.IsNullOrWhiteSpace(s.ClientId) &&
            !string.IsNullOrWhiteSpace(s.ClientSecretEncrypted));

        return settings
            .OrderBy(s => s.ProviderType)
            .Select(s => new SsoProviderAvailabilityDto
            {
                Provider = GetProviderKey(s.ProviderType),
                IsEnabled = true,
            })
            .ToList();
    }

    public async Task<SsoStartResult> StartAsync(
        string provider,
        SsoFlow flow,
        Guid? initiatedByManagerUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetProvider(provider, out var providerType))
        {
            return new SsoStartResult(false, provider.ToLowerInvariant(), ErrorCode: SsoErrorCodes.UnsupportedProvider);
        }

        var providerKey = GetProviderKey(providerType);
        var settings = await _settingsRepository.FirstOrDefaultAsync(s => s.ProviderType == providerType);
        if (settings == null || !settings.IsEnabled)
        {
            return new SsoStartResult(false, providerKey, ErrorCode: SsoErrorCodes.ProviderDisabled);
        }

        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecretEncrypted))
        {
            return new SsoStartResult(false, providerKey, ErrorCode: SsoErrorCodes.MissingCredentials);
        }

        if (flow == SsoFlow.Test && !initiatedByManagerUserId.HasValue)
        {
            return new SsoStartResult(false, providerKey, ErrorCode: SsoErrorCodes.InvalidState);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var state = new SsoFlowState(
            providerKey,
            flow,
            DateTimeOffset.UtcNow.AddMinutes(_options.StateLifetimeMinutes),
            nonce,
            flow == SsoFlow.Test ? TestReturnTarget : LoginReturnTarget,
            initiatedByManagerUserId);

        var protectedState = ProtectState(state);
        var authorizationUrl = BuildAuthorizationUrl(
            providerType,
            settings.ClientId,
            GetRedirectUri(providerType),
            protectedState,
            nonce);

        return new SsoStartResult(true, providerKey, authorizationUrl);
    }

    public async Task<SsoCallbackResult> CompleteAsync(
        string provider,
        string? code,
        string? state,
        string? error,
        CancellationToken cancellationToken = default)
    {
        var hintedFlow = GetFlowHint(state);
        if (!TryGetProvider(provider, out var providerType))
        {
            return new SsoCallbackResult(hintedFlow, provider.ToLowerInvariant(), ErrorCode: SsoErrorCodes.UnsupportedProvider);
        }

        var providerKey = GetProviderKey(providerType);
        if (string.IsNullOrWhiteSpace(state))
        {
            return new SsoCallbackResult(hintedFlow, providerKey, ErrorCode: SsoErrorCodes.InvalidCallback);
        }

        if (!TryUnprotectState(state, out var flowState) ||
            flowState.Flow != hintedFlow ||
            !string.Equals(flowState.Provider, providerKey, StringComparison.Ordinal) ||
            flowState.ExpiresAt <= DateTimeOffset.UtcNow ||
            !HasExpectedReturnTarget(flowState) ||
            (flowState.Flow == SsoFlow.Test && !flowState.InitiatedByManagerUserId.HasValue))
        {
            return new SsoCallbackResult(hintedFlow, providerKey, ErrorCode: SsoErrorCodes.InvalidState);
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: SsoErrorCodes.ProviderError,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: SsoErrorCodes.InvalidCallback,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        var settings = await _settingsRepository.FirstOrDefaultAsync(s => s.ProviderType == providerType);
        if (settings == null || !settings.IsEnabled)
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: SsoErrorCodes.ProviderDisabled,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecretEncrypted))
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: SsoErrorCodes.MissingCredentials,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        var identity = await ResolveIdentityAsync(providerType, code, flowState, settings, cancellationToken);
        if (!identity.Succeeded)
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: identity.ErrorCode,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        if (!IsAllowedDomain(identity.Email!, settings.AllowedDomains))
        {
            return new SsoCallbackResult(
                flowState.Flow,
                providerKey,
                ErrorCode: SsoErrorCodes.DomainDenied,
                InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
        }

        return new SsoCallbackResult(
            flowState.Flow,
            providerKey,
            identity.Email,
            InitiatedByManagerUserId: flowState.InitiatedByManagerUserId);
    }

    public bool TryGetProvider(string provider, out ExternalAuthProvider providerType)
    {
        providerType = ExternalAuthProvider.Google;
        if (provider.Equals("google", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (provider.Equals("microsoft", StringComparison.OrdinalIgnoreCase))
        {
            providerType = ExternalAuthProvider.Microsoft;
            return true;
        }

        return false;
    }

    public string GetProviderKey(ExternalAuthProvider provider) => provider switch
    {
        ExternalAuthProvider.Google => "google",
        ExternalAuthProvider.Microsoft => "microsoft",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported SSO provider."),
    };

    public string GetRedirectUri(ExternalAuthProvider provider) =>
        $"{_options.PublicBaseUrl.TrimEnd('/')}/api/platform/auth/sso/{GetProviderKey(provider)}/callback";

    public string? NormalizeDomains(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var domains = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(domain => domain.Trim().TrimStart('@').ToLowerInvariant())
            .Where(domain => !string.IsNullOrWhiteSpace(domain))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return domains.Count == 0 ? null : string.Join(',', domains);
    }

    private async Task<SsoIdentityResult> ResolveIdentityAsync(
        ExternalAuthProvider provider,
        string code,
        SsoFlowState flowState,
        SsoSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            var tokenResult = await ExchangeCodeAsync(provider, code, settings, cancellationToken);
            if (!tokenResult.Succeeded)
            {
                return new SsoIdentityResult(false, ErrorCode: tokenResult.ErrorCode);
            }

            return provider == ExternalAuthProvider.Google
                ? await ResolveGoogleIdentityAsync(tokenResult.AccessToken, cancellationToken)
                : await ResolveMicrosoftIdentityAsync(tokenResult.IdToken, settings.ClientId!, flowState.Nonce, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to complete SSO callback for {Provider}", provider);
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.ConnectivityFailed);
        }
    }

    private async Task<SsoTokenResult> ExchangeCodeAsync(
        ExternalAuthProvider provider,
        string code,
        SsoSettings settings,
        CancellationToken cancellationToken)
    {
        var tokenEndpoint = provider == ExternalAuthProvider.Google
            ? "https://oauth2.googleapis.com/token"
            : "https://login.microsoftonline.com/common/oauth2/v2.0/token";

        var clientSecret = _encryptionService.Decrypt(settings.ClientSecretEncrypted!);
        var client = _httpClientFactory.CreateClient("SsoOAuth");
        using var response = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId!,
            ["client_secret"] = clientSecret,
            ["code"] = code,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = GetRedirectUri(provider),
        }), cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("SSO token exchange failed for {Provider} with status {StatusCode}", provider, response.StatusCode);
            return new SsoTokenResult(false, ErrorCode: SsoErrorCodes.TokenExchangeFailed);
        }

        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var accessToken = ReadString(json.RootElement, "access_token");
            var idToken = ReadString(json.RootElement, "id_token");
            var hasRequiredToken = provider == ExternalAuthProvider.Google
                ? !string.IsNullOrWhiteSpace(accessToken)
                : !string.IsNullOrWhiteSpace(idToken);

            return hasRequiredToken
                ? new SsoTokenResult(true, accessToken, idToken)
                : new SsoTokenResult(false, ErrorCode: provider == ExternalAuthProvider.Microsoft
                    ? SsoErrorCodes.InvalidIdentityToken
                    : SsoErrorCodes.TokenExchangeFailed);
        }
        catch (JsonException)
        {
            return new SsoTokenResult(false, ErrorCode: SsoErrorCodes.TokenExchangeFailed);
        }
    }

    private async Task<SsoIdentityResult> ResolveGoogleIdentityAsync(
        string? accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.TokenExchangeFailed);
        }

        var client = _httpClientFactory.CreateClient("SsoOAuth");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Google SSO user-info request failed with status {StatusCode}", response.StatusCode);
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.UserInfoFailed);
        }

        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            if (!root.TryGetProperty("email_verified", out var verified) || verified.ValueKind != JsonValueKind.True)
            {
                return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.EmailNotVerified);
            }

            var email = ReadString(root, "email");
            return IsEmailAddress(email)
                ? new SsoIdentityResult(true, email!.Trim())
                : new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.MissingEmail);
        }
        catch (JsonException)
        {
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.UserInfoFailed);
        }
    }

    private async Task<SsoIdentityResult> ResolveMicrosoftIdentityAsync(
        string? idToken,
        string clientId,
        string expectedNonce,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.InvalidIdentityToken);
        }

        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var unvalidatedToken = handler.ReadJwtToken(idToken);
            var tenantId = unvalidatedToken.Claims.FirstOrDefault(claim => claim.Type == "tid")?.Value;
            if (!Guid.TryParse(tenantId, out _))
            {
                return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.InvalidIdentityToken);
            }

            var configuration = await _microsoftConfigurationProvider.GetConfigurationAsync(cancellationToken);
            var expectedIssuer = $"https://login.microsoftonline.com/{tenantId}/v2.0";
            var principal = handler.ValidateToken(idToken, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = configuration.SigningKeys,
                RequireSignedTokens = true,
                ValidateIssuer = true,
                ValidIssuer = expectedIssuer,
                ValidateAudience = true,
                ValidAudience = clientId,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromMinutes(2),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            }, out _);

            var nonce = principal.FindFirst("nonce")?.Value;
            if (!string.Equals(nonce, expectedNonce, StringComparison.Ordinal))
            {
                return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.InvalidIdentityToken);
            }

            var emailClaim = principal.FindFirst("email");
            if (emailClaim != null)
            {
                return IsEmailAddress(emailClaim.Value)
                    ? new SsoIdentityResult(true, emailClaim.Value.Trim())
                    : new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.EmailNotTrusted);
            }

            var preferredUsername = principal.FindFirst("preferred_username")?.Value;
            if (string.IsNullOrWhiteSpace(preferredUsername))
            {
                return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.MissingEmail);
            }

            return IsEmailAddress(preferredUsername)
                ? new SsoIdentityResult(true, preferredUsername.Trim())
                : new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.EmailNotTrusted);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            _logger.LogWarning(ex, "Microsoft SSO identity token validation failed");
            return new SsoIdentityResult(false, ErrorCode: SsoErrorCodes.InvalidIdentityToken);
        }
    }

    private string ProtectState(SsoFlowState state)
    {
        var flowPrefix = state.Flow == SsoFlow.Test ? "test" : "login";
        return $"{flowPrefix}.{_stateProtector.Protect(JsonSerializer.Serialize(state))}";
    }

    private bool TryUnprotectState(string state, out SsoFlowState flowState)
    {
        flowState = new SsoFlowState(string.Empty, SsoFlow.Login, DateTimeOffset.MinValue, string.Empty, string.Empty, null);
        var separatorIndex = state.IndexOf('.');
        if (separatorIndex <= 0 || separatorIndex == state.Length - 1)
        {
            return false;
        }

        try
        {
            var json = _stateProtector.Unprotect(state[(separatorIndex + 1)..]);
            var parsed = JsonSerializer.Deserialize<SsoFlowState>(json);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.Nonce))
            {
                return false;
            }

            flowState = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static SsoFlow GetFlowHint(string? state) =>
        state?.StartsWith("test.", StringComparison.Ordinal) == true ? SsoFlow.Test : SsoFlow.Login;

    private static bool HasExpectedReturnTarget(SsoFlowState state) =>
        state.Flow == SsoFlow.Test
            ? string.Equals(state.ReturnTarget, TestReturnTarget, StringComparison.Ordinal)
            : string.Equals(state.ReturnTarget, LoginReturnTarget, StringComparison.Ordinal);

    private static bool IsAllowedDomain(string email, string? allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(allowedDomains))
        {
            return true;
        }

        var atIndex = email.LastIndexOf('@');
        if (atIndex < 0 || atIndex == email.Length - 1)
        {
            return false;
        }

        var emailDomain = email[(atIndex + 1)..];
        return allowedDomains
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(domain => string.Equals(domain.Trim().TrimStart('@'), emailDomain, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEmailAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        MailAddress.TryCreate(value.Trim(), out var address) &&
        string.Equals(address.Address, value.Trim(), StringComparison.OrdinalIgnoreCase) &&
        value.Contains('@', StringComparison.Ordinal);

    private static string BuildAuthorizationUrl(
        ExternalAuthProvider provider,
        string clientId,
        string redirectUri,
        string state,
        string nonce)
    {
        var baseUrl = provider == ExternalAuthProvider.Google
            ? "https://accounts.google.com/o/oauth2/v2/auth"
            : "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";

        return BuildUrl(baseUrl, new Dictionary<string, string?>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid email profile",
            ["state"] = state,
            ["nonce"] = nonce,
            ["prompt"] = "select_account",
        });
    }

    private static string BuildUrl(string baseUrl, IReadOnlyDictionary<string, string?> query)
    {
        var queryString = string.Join('&', query
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value!)}"));

        return $"{baseUrl}?{queryString}";
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record SsoFlowState(
        string Provider,
        SsoFlow Flow,
        DateTimeOffset ExpiresAt,
        string Nonce,
        string ReturnTarget,
        Guid? InitiatedByManagerUserId);

    private sealed record SsoTokenResult(
        bool Succeeded,
        string? AccessToken = null,
        string? IdToken = null,
        string? ErrorCode = null);

    private sealed record SsoIdentityResult(
        bool Succeeded,
        string? Email = null,
        string? ErrorCode = null);
}
