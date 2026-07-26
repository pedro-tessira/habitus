using System.IdentityModel.Tokens.Jwt;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Habitus.Application.Interfaces;
using Habitus.Domain.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Habitus.Api.IntegrationTests;

public class SsoSettingsAuthorizationTests : IClassFixture<SsoApiFactory>
{
    private const string SecretKey = "habitus-super-secret-key-for-development-only";
    private const string Issuer = "habitus";
    private const string Audience = "habitus-users";

    private readonly SsoApiFactory _factory;

    public SsoSettingsAuthorizationTests(SsoApiFactory factory)
    {
        _factory = factory;
        _factory.Repository.Reset();
    }

    [Fact]
    public async Task SsoSettings_WithoutToken_Returns401()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/platform/sso-settings");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Resident")]
    public async Task SsoSettings_WithNonManagerRole_DeniesReadUpdateAndTestStart(string role)
    {
        using var client = CreateAuthenticatedClient(role);

        var getResponse = await client.GetAsync("/api/platform/sso-settings");
        var updateResponse = await client.PutAsJsonAsync("/api/platform/sso-settings/google", new
        {
            isEnabled = false,
            clientId = "client-id",
        });
        var startResponse = await client.PostAsync("/api/platform/sso-settings/google/test/start", null);

        Assert.Equal(HttpStatusCode.Forbidden, getResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, updateResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, startResponse.StatusCode);
    }

    [Fact]
    public async Task ManagerGet_ReturnsBothProvidersWithCanonicalRedirectUrisAndNoSecret()
    {
        _factory.Repository.Seed(EnabledSettings(ExternalAuthProvider.Google));
        using var client = CreateAuthenticatedClient("Manager");

        var response = await client.GetAsync("/api/platform/sso-settings");

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var providers = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, providers.Count);
        var google = providers.Single(item => item.GetProperty("provider").GetString() == "google");
        Assert.True(google.GetProperty("hasClientSecret").GetBoolean());
        Assert.Equal(
            "http://localhost:5173/api/platform/auth/sso/google/callback",
            google.GetProperty("redirectUri").GetString());
        Assert.False(google.TryGetProperty("clientSecret", out _));
        Assert.False(google.TryGetProperty("clientSecretEncrypted", out _));
    }

    [Fact]
    public async Task ManagerUpdate_EncryptsSecretNormalizesDomainsAndReturnsMaskedResponse()
    {
        using var client = CreateAuthenticatedClient("Manager");

        var response = await client.PutAsJsonAsync("/api/platform/sso-settings/google", new
        {
            isEnabled = true,
            clientId = " google-client ",
            clientSecret = " top-secret ",
            allowedDomains = " @Example.COM, example.com, tenant.pt ",
        });

        response.EnsureSuccessStatusCode();
        var saved = Assert.Single(_factory.Repository.Items);
        Assert.Equal("google-client", saved.ClientId);
        Assert.Equal("encrypted:top-secret", saved.ClientSecretEncrypted);
        Assert.Equal("example.com,tenant.pt", saved.AllowedDomains);
        Assert.Equal(1, _factory.Repository.SaveChangesCount);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("hasClientSecret").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("clientSecret", out _));
        Assert.False(json.RootElement.TryGetProperty("clientSecretEncrypted", out _));
    }

    [Fact]
    public async Task SsoTestStart_WithUnsupportedDisabledOrIncompleteProvider_Returns400()
    {
        using var client = CreateAuthenticatedClient("Manager");

        var unsupported = await client.PostAsync("/api/platform/sso-settings/unsupported/test/start", null);
        var disabled = await client.PostAsync("/api/platform/sso-settings/google/test/start", null);
        _factory.Repository.Seed(new SsoSettings
        {
            Id = Guid.NewGuid(),
            ProviderType = ExternalAuthProvider.Google,
            IsEnabled = true,
        });
        var incomplete = await client.PostAsync("/api/platform/sso-settings/google/test/start", null);

        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
    }

    [Fact]
    public async Task SsoTestStart_WithSavedConfiguration_UsesCanonicalCallbackAndDoesNotWrite()
    {
        _factory.Repository.Seed(EnabledSettings(ExternalAuthProvider.Google));
        using var client = CreateAuthenticatedClient("Manager");

        var response = await client.PostAsync("/api/platform/sso-settings/google/test/start", null);

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var authorizationUrl = new Uri(json.RootElement.GetProperty("authorizationUrl").GetString()!);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizationUrl.Query);
        Assert.Equal(
            "http://localhost:5173/api/platform/auth/sso/google/callback",
            query["redirect_uri"].ToString());
        Assert.StartsWith("test.", query["state"].ToString());
        Assert.Equal(0, _factory.Repository.SaveChangesCount);
    }

    [Fact]
    public async Task CanonicalTestCallback_ReportsProviderCancellationAndDoesNotWrite()
    {
        _factory.Repository.Seed(EnabledSettings(ExternalAuthProvider.Google));
        using var managerClient = CreateAuthenticatedClient("Manager");
        var startResponse = await managerClient.PostAsync("/api/platform/sso-settings/google/test/start", null);
        using var startJson = JsonDocument.Parse(await startResponse.Content.ReadAsStringAsync());
        var authorizationUrl = new Uri(startJson.RootElement.GetProperty("authorizationUrl").GetString()!);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizationUrl.Query)["state"].ToString();
        using var callbackClient = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var response = await callbackClient.GetAsync(
            $"/api/platform/auth/sso/google/callback?state={Uri.EscapeDataString(state)}&error=access_denied");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        Assert.Contains("/settings?tab=platform-sso", response.Headers.Location!.ToString());
        Assert.Contains("ssoTest=provider_error", response.Headers.Location.ToString());
        Assert.Contains("provider=google", response.Headers.Location.ToString());
        Assert.Equal(0, _factory.Repository.SaveChangesCount);
    }

    [Fact]
    public async Task RemovedSettingsCallback_Returns404_AndCanonicalCallbackHandlesInvalidState()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var removed = await client.GetAsync(
            "/api/platform/sso-settings/google/test/callback?code=test-code&state=test.invalid");
        var canonical = await client.GetAsync(
            "/api/platform/auth/sso/google/callback?code=test-code&state=test.invalid");

        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, canonical.StatusCode);
        Assert.NotNull(canonical.Headers.Location);
        Assert.Contains("ssoTest=invalid_state", canonical.Headers.Location!.ToString());
        Assert.Contains("provider=google", canonical.Headers.Location.ToString());
    }

    private HttpClient CreateAuthenticatedClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(role));
        return client;
    }

    private static SsoSettings EnabledSettings(ExternalAuthProvider provider) => new()
    {
        Id = Guid.NewGuid(),
        ProviderType = provider,
        IsEnabled = true,
        ClientId = "client-id",
        ClientSecretEncrypted = "encrypted:client-secret",
    };

    private static string CreateToken(string role)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(ClaimTypes.Role, role),
        };

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SecretKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public class SsoConfigurationValidationTests
{
    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("http://habitus.example.com")]
    public void ProductionStartup_RejectsMissingInvalidOrInsecurePublicBaseUrl(string publicBaseUrl)
    {
        using var factory = CreateProductionFactory(publicBaseUrl);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.True(ContainsException<OptionsValidationException>(exception));
    }

    [Fact]
    public void ProductionStartup_AcceptsHttpsPublicBaseUrl()
    {
        using var factory = CreateProductionFactory("https://habitus.example.com");

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    private static WebApplicationFactory<Program> CreateProductionFactory(string publicBaseUrl) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Sso:PublicBaseUrl", publicBaseUrl);
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });

    private static bool ContainsException<TException>(Exception exception) where TException : Exception =>
        exception is TException ||
        exception.InnerException != null && ContainsException<TException>(exception.InnerException);
}

public sealed class SsoApiFactory : WebApplicationFactory<Program>
{
    public InMemorySsoSettingsRepository Repository { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IRepository<SsoSettings>>();
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton<IRepository<SsoSettings>>(Repository);
            services.AddSingleton<IEncryptionService, TestEncryptionService>();
        });
    }
}

public sealed class InMemorySsoSettingsRepository : IRepository<SsoSettings>
{
    private readonly List<SsoSettings> _items = [];

    public IReadOnlyList<SsoSettings> Items => _items;
    public int SaveChangesCount { get; private set; }

    public void Reset()
    {
        _items.Clear();
        SaveChangesCount = 0;
    }

    public void Seed(SsoSettings settings)
    {
        _items.RemoveAll(item => item.ProviderType == settings.ProviderType);
        _items.Add(settings);
    }

    public Task<SsoSettings?> GetByIdAsync(Guid id) =>
        Task.FromResult(_items.SingleOrDefault(item => item.Id == id));

    public Task<SsoSettings?> GetByIdWithIncludesAsync(Guid id, params string[] includes) => GetByIdAsync(id);

    public Task<IEnumerable<SsoSettings>> GetAllAsync() =>
        Task.FromResult<IEnumerable<SsoSettings>>(_items.ToList());

    public Task<SsoSettings?> FirstOrDefaultAsync(Expression<Func<SsoSettings, bool>> predicate) =>
        Task.FromResult(_items.FirstOrDefault(predicate.Compile()));

    public Task<SsoSettings?> FirstOrDefaultNoTrackingAsync(Expression<Func<SsoSettings, bool>> predicate) =>
        FirstOrDefaultAsync(predicate);

    public Task<bool> ExistsAsync(Expression<Func<SsoSettings, bool>> predicate) =>
        Task.FromResult(_items.Any(predicate.Compile()));

    public Task<IEnumerable<SsoSettings>> FindAsync(Expression<Func<SsoSettings, bool>> predicate) =>
        Task.FromResult<IEnumerable<SsoSettings>>(_items.Where(predicate.Compile()).ToList());

    public Task<IEnumerable<SsoSettings>> FindWithIncludesAsync(
        Expression<Func<SsoSettings, bool>> predicate,
        params string[] includes) => FindAsync(predicate);

    public Task AddAsync(SsoSettings entity)
    {
        _items.Add(entity);
        return Task.CompletedTask;
    }

    public void Update(SsoSettings entity) { }

    public void Remove(SsoSettings entity) => _items.Remove(entity);

    public Task<int> SaveChangesAsync()
    {
        SaveChangesCount++;
        return Task.FromResult(1);
    }
}

public sealed class TestEncryptionService : IEncryptionService
{
    public string Encrypt(string plaintext) => $"encrypted:{plaintext}";

    public string Decrypt(string ciphertext) => ciphertext.StartsWith("encrypted:", StringComparison.Ordinal)
        ? ciphertext["encrypted:".Length..]
        : ciphertext;

    public bool IsEncrypted(string value) => value.StartsWith("encrypted:", StringComparison.Ordinal);
}
