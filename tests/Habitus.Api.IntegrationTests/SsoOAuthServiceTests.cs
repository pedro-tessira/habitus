using System.IdentityModel.Tokens.Jwt;
using System.Linq.Expressions;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Habitus.Api.Options;
using Habitus.Api.Services;
using Habitus.Application.Interfaces;
using Habitus.Domain.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Primitives;
using Moq;

namespace Habitus.Api.IntegrationTests;

public class SsoOAuthServiceTests
{
    private const string ClientId = "client-id";
    private static readonly Guid MicrosoftTenantId = Guid.Parse("9188040d-6c67-4c5b-b112-36a304b66dad");

    [Fact]
    public async Task GoogleCallback_WithVerifiedEmail_ReturnsIdentityAndUsesCanonicalRedirectUri()
    {
        string? tokenRequestBody = null;
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://oauth2.googleapis.com/token")
            {
                tokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return JsonResponse("{\"access_token\":\"google-token\"}");
            }

            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("google-token", request.Headers.Authorization?.Parameter);
            return JsonResponse("{\"email\":\"User@Example.com\",\"email_verified\":true}");
        });
        var service = CreateService(ExternalAuthProvider.Google, handler);

        var start = await service.StartAsync("google", SsoFlow.Login);
        var callback = await CompleteFromStartAsync(service, start);

        Assert.Null(callback.ErrorCode);
        Assert.Equal("User@Example.com", callback.Email);
        Assert.NotNull(tokenRequestBody);
        var tokenForm = QueryHelpers.ParseQuery($"?{tokenRequestBody}");
        Assert.Equal(service.GetRedirectUri(ExternalAuthProvider.Google), tokenForm["redirect_uri"].ToString());
        Assert.Equal(
            service.GetRedirectUri(ExternalAuthProvider.Google),
            GetAuthorizationQuery(start)["redirect_uri"].ToString());
    }

    [Theory]
    [InlineData("{\"email\":\"user@example.com\",\"email_verified\":false}", SsoErrorCodes.EmailNotVerified)]
    [InlineData("{\"email_verified\":true}", SsoErrorCodes.MissingEmail)]
    [InlineData("{\"email\":\"not-an-email\",\"email_verified\":true}", SsoErrorCodes.MissingEmail)]
    public async Task GoogleCallback_RejectsUntrustedOrMissingEmail(string userInfoJson, string expectedError)
    {
        var handler = TokenAndUserInfoHandler("{\"access_token\":\"token\"}", userInfoJson);
        var service = CreateService(ExternalAuthProvider.Google, handler);

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("google", SsoFlow.Login));

        Assert.Equal(expectedError, callback.ErrorCode);
        Assert.Null(callback.Email);
    }

    [Fact]
    public async Task GoogleCallback_WhenTokenExchangeFails_ReturnsSpecificError()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));
        var service = CreateService(ExternalAuthProvider.Google, handler);

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("google", SsoFlow.Test, Guid.NewGuid()));

        Assert.Equal(SsoFlow.Test, callback.Flow);
        Assert.Equal(SsoErrorCodes.TokenExchangeFailed, callback.ErrorCode);
    }

    [Fact]
    public async Task GoogleCallback_WhenUserInfoFails_ReturnsSpecificError()
    {
        var handler = new StubHttpMessageHandler((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post
                ? JsonResponse("{\"access_token\":\"token\"}")
                : new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var service = CreateService(ExternalAuthProvider.Google, handler);

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("google", SsoFlow.Login));

        Assert.Equal(SsoErrorCodes.UserInfoFailed, callback.ErrorCode);
    }

    [Fact]
    public async Task MicrosoftCallback_WithSignedEmailClaim_ReturnsTrustedIdentity()
    {
        using var rsa = RSA.Create(2048);
        var key = CreateSigningKey(rsa);
        var service = CreateMicrosoftService(key, tokenFactory: nonce => CreateMicrosoftToken(key, nonce, email: "user@example.com"));

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("microsoft", SsoFlow.Login));

        Assert.Null(callback.ErrorCode);
        Assert.Equal("user@example.com", callback.Email);
    }

    [Fact]
    public async Task MicrosoftCallback_UsesEmailShapedPreferredUsernameOnlyWhenEmailIsAbsent()
    {
        using var rsa = RSA.Create(2048);
        var key = CreateSigningKey(rsa);
        var service = CreateMicrosoftService(key, tokenFactory: nonce =>
            CreateMicrosoftToken(key, nonce, preferredUsername: "resident@example.com"));

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("microsoft", SsoFlow.Login));

        Assert.Null(callback.ErrorCode);
        Assert.Equal("resident@example.com", callback.Email);
    }

    [Fact]
    public async Task MicrosoftCallback_DoesNotFallBackWhenEmailClaimIsInvalid()
    {
        using var rsa = RSA.Create(2048);
        var key = CreateSigningKey(rsa);
        var service = CreateMicrosoftService(key, tokenFactory: nonce =>
            CreateMicrosoftToken(
                key,
                nonce,
                email: "invalid-email",
                preferredUsername: "resident@example.com"));

        var callback = await CompleteFromStartAsync(
            service,
            await service.StartAsync("microsoft", SsoFlow.Login));

        Assert.Equal(SsoErrorCodes.EmailNotTrusted, callback.ErrorCode);
        Assert.Null(callback.Email);
    }

    [Theory]
    [InlineData("invalid-email", null, SsoErrorCodes.EmailNotTrusted)]
    [InlineData(null, "not-an-email", SsoErrorCodes.EmailNotTrusted)]
    [InlineData(null, null, SsoErrorCodes.MissingEmail)]
    public async Task MicrosoftCallback_RejectsMissingOrUntrustedClaims(
        string? email,
        string? preferredUsername,
        string expectedError)
    {
        using var rsa = RSA.Create(2048);
        var key = CreateSigningKey(rsa);
        var service = CreateMicrosoftService(key, tokenFactory: nonce =>
            CreateMicrosoftToken(key, nonce, email, preferredUsername));

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("microsoft", SsoFlow.Login));

        Assert.Equal(expectedError, callback.ErrorCode);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("nonce")]
    [InlineData("expired")]
    [InlineData("signature")]
    public async Task MicrosoftCallback_RejectsInvalidIdentityToken(string failure)
    {
        using var trustedRsa = RSA.Create(2048);
        using var untrustedRsa = RSA.Create(2048);
        var trustedKey = CreateSigningKey(trustedRsa);
        var signingKey = failure == "signature" ? CreateSigningKey(untrustedRsa) : trustedKey;
        var service = CreateMicrosoftService(trustedKey, tokenFactory: nonce => CreateMicrosoftToken(
            signingKey,
            failure == "nonce" ? "wrong-nonce" : nonce,
            email: "user@example.com",
            issuer: failure == "issuer" ? "https://issuer.invalid/v2.0" : null,
            audience: failure == "audience" ? "wrong-client" : null,
            expires: failure == "expired" ? DateTime.UtcNow.AddMinutes(-5) : null));

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("microsoft", SsoFlow.Login));

        Assert.Equal(SsoErrorCodes.InvalidIdentityToken, callback.ErrorCode);
        Assert.Null(callback.Email);
    }

    [Fact]
    public async Task Callback_RejectsWrongProviderInvalidAndExpiredState()
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        var service = CreateService(
            ExternalAuthProvider.Google,
            TokenAndUserInfoHandler("{\"access_token\":\"token\"}", "{\"email\":\"user@example.com\",\"email_verified\":true}"),
            dataProtection: dataProtection);
        var start = await service.StartAsync("google", SsoFlow.Login);
        var state = GetAuthorizationQuery(start)["state"].ToString();

        var wrongProvider = await service.CompleteAsync("microsoft", "code", state, null);
        var invalid = await service.CompleteAsync("google", "code", "login.invalid", null);
        var protectedPayload = state[(state.IndexOf('.') + 1)..];
        var wrongFlow = await service.CompleteAsync("google", "code", $"test.{protectedPayload}", null);
        var expiredState = ProtectState(dataProtection, "google", SsoFlow.Login, DateTimeOffset.UtcNow.AddMinutes(-1));
        var expired = await service.CompleteAsync("google", "code", expiredState, null);

        Assert.Equal(SsoErrorCodes.InvalidState, wrongProvider.ErrorCode);
        Assert.Equal(SsoErrorCodes.InvalidState, invalid.ErrorCode);
        Assert.Equal(SsoFlow.Test, wrongFlow.Flow);
        Assert.Equal(SsoErrorCodes.InvalidState, wrongFlow.ErrorCode);
        Assert.Equal(SsoErrorCodes.InvalidState, expired.ErrorCode);
    }

    [Fact]
    public async Task Callback_EnforcesExactAllowedDomain()
    {
        var service = CreateService(
            ExternalAuthProvider.Google,
            TokenAndUserInfoHandler("{\"access_token\":\"token\"}", "{\"email\":\"user@sub.example.com\",\"email_verified\":true}"),
            allowedDomains: "example.com");

        var callback = await CompleteFromStartAsync(service, await service.StartAsync("google", SsoFlow.Login));

        Assert.Equal(SsoErrorCodes.DomainDenied, callback.ErrorCode);
    }

    [Fact]
    public void NormalizeDomains_TrimsLowercasesAndDeduplicates()
    {
        var service = CreateService(ExternalAuthProvider.Google, TokenAndUserInfoHandler("{}", "{}"));

        var result = service.NormalizeDomains(" @Example.COM,example.com, tenant.pt ");

        Assert.Equal("example.com,tenant.pt", result);
    }

    private static SsoOAuthService CreateMicrosoftService(
        SecurityKey trustedKey,
        Func<string, string> tokenFactory)
    {
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var nonce = MicrosoftNonceContext.Current ?? throw new InvalidOperationException("Nonce was not captured.");
            return JsonResponse($"{{\"id_token\":\"{tokenFactory(nonce)}\",\"request\":\"{Uri.EscapeDataString(body)}\"}}");
        });
        var configuration = new OpenIdConnectConfiguration();
        configuration.SigningKeys.Add(trustedKey);
        return CreateService(
            ExternalAuthProvider.Microsoft,
            handler,
            microsoftConfiguration: configuration);
    }

    private static SsoOAuthService CreateService(
        ExternalAuthProvider provider,
        HttpMessageHandler handler,
        string? allowedDomains = null,
        IDataProtectionProvider? dataProtection = null,
        OpenIdConnectConfiguration? microsoftConfiguration = null)
    {
        var settings = new SsoSettings
        {
            Id = Guid.NewGuid(),
            ProviderType = provider,
            IsEnabled = true,
            ClientId = ClientId,
            ClientSecretEncrypted = "encrypted-secret",
            AllowedDomains = allowedDomains,
        };

        var repository = new Mock<IRepository<SsoSettings>>();
        repository
            .Setup(item => item.FirstOrDefaultAsync(It.IsAny<Expression<Func<SsoSettings, bool>>>()))
            .ReturnsAsync((Expression<Func<SsoSettings, bool>> predicate) =>
                new[] { settings }.FirstOrDefault(predicate.Compile()));
        repository
            .Setup(item => item.FindAsync(It.IsAny<Expression<Func<SsoSettings, bool>>>()))
            .ReturnsAsync((Expression<Func<SsoSettings, bool>> predicate) =>
                new[] { settings }.Where(predicate.Compile()));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(item => item.Decrypt("encrypted-secret")).Returns("client-secret");

        var httpClient = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(item => item.CreateClient("SsoOAuth")).Returns(httpClient);

        var configurationProvider = new Mock<IMicrosoftOpenIdConfigurationProvider>();
        configurationProvider
            .Setup(item => item.GetConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(microsoftConfiguration ?? new OpenIdConnectConfiguration());

        return new SsoOAuthService(
            repository.Object,
            encryption.Object,
            factory.Object,
            configurationProvider.Object,
            dataProtection ?? new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Options.Options.Create(new SsoOptions
            {
                PublicBaseUrl = "http://localhost:3000",
                StateLifetimeMinutes = 10,
            }),
            NullLogger<SsoOAuthService>.Instance);
    }

    private static async Task<SsoCallbackResult> CompleteFromStartAsync(
        ISsoOAuthService service,
        SsoStartResult start)
    {
        Assert.True(start.Succeeded);
        var query = GetAuthorizationQuery(start);
        var state = query["state"].ToString();
        MicrosoftNonceContext.Current = query["nonce"].ToString();
        try
        {
            return await service.CompleteAsync(start.Provider, "authorization-code", state, null);
        }
        finally
        {
            MicrosoftNonceContext.Current = null;
        }
    }

    private static Dictionary<string, StringValues> GetAuthorizationQuery(SsoStartResult start) =>
        QueryHelpers.ParseQuery(new Uri(start.AuthorizationUrl!).Query);

    private static HttpMessageHandler TokenAndUserInfoHandler(string tokenJson, string userInfoJson) =>
        new StubHttpMessageHandler((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post ? JsonResponse(tokenJson) : JsonResponse(userInfoJson)));

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static RsaSecurityKey CreateSigningKey(RSA rsa) => new(rsa)
    {
        KeyId = Guid.NewGuid().ToString("N"),
    };

    private static string CreateMicrosoftToken(
        SecurityKey signingKey,
        string nonce,
        string? email = null,
        string? preferredUsername = null,
        string? issuer = null,
        string? audience = null,
        DateTime? expires = null)
    {
        var claims = new List<Claim>
        {
            new("tid", MicrosoftTenantId.ToString()),
            new("nonce", nonce),
            new("sub", Guid.NewGuid().ToString()),
        };
        if (email != null)
        {
            claims.Add(new Claim("email", email));
        }
        if (preferredUsername != null)
        {
            claims.Add(new Claim("preferred_username", preferredUsername));
        }

        var expiresAt = expires ?? DateTime.UtcNow.AddMinutes(5);
        var notBefore = expiresAt <= DateTime.UtcNow
            ? expiresAt.AddMinutes(-5)
            : DateTime.UtcNow.AddMinutes(-1);
        var token = new JwtSecurityToken(
            issuer: issuer ?? $"https://login.microsoftonline.com/{MicrosoftTenantId}/v2.0",
            audience: audience ?? ClientId,
            claims: claims,
            notBefore: notBefore,
            expires: expiresAt,
            signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string ProtectState(
        IDataProtectionProvider provider,
        string providerKey,
        SsoFlow flow,
        DateTimeOffset expiresAt)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Provider = providerKey,
            Flow = flow,
            ExpiresAt = expiresAt,
            Nonce = "nonce",
            ReturnTarget = flow == SsoFlow.Test ? "platform-sso" : "auth-callback",
            InitiatedByManagerUserId = flow == SsoFlow.Test ? Guid.NewGuid() : (Guid?)null,
        });
        var protector = provider.CreateProtector("Habitus.SsoState.v2");
        return $"{flow.ToString().ToLowerInvariant()}.{protector.Protect(payload)}";
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => _handler(request, cancellationToken);
    }

    private static class MicrosoftNonceContext
    {
        private static readonly AsyncLocal<string?> Value = new();
        public static string? Current
        {
            get => Value.Value;
            set => Value.Value = value;
        }
    }
}
