using System.Security.Claims;
using Habitus.Api.Services;
using Habitus.Application.DTOs.Auth;
using Habitus.Application.Interfaces;
using Habitus.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Habitus.Api.Controllers;

[ApiController]
[Route("api/platform/sso-settings")]
[Authorize(Roles = "Manager")]
public class SsoSettingsController : ControllerBase
{
    private readonly IRepository<SsoSettings> _repository;
    private readonly IEncryptionService _encryptionService;
    private readonly ISsoOAuthService _ssoOAuthService;
    private readonly ILogger<SsoSettingsController> _logger;

    public SsoSettingsController(
        IRepository<SsoSettings> repository,
        IEncryptionService encryptionService,
        ISsoOAuthService ssoOAuthService,
        ILogger<SsoSettingsController> logger)
    {
        _repository = repository;
        _encryptionService = encryptionService;
        _ssoOAuthService = ssoOAuthService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        try
        {
            var settings = await _repository.GetAllAsync();
            return Ok(new[]
            {
                Map(settings.FirstOrDefault(s => s.ProviderType == ExternalAuthProvider.Google), ExternalAuthProvider.Google),
                Map(settings.FirstOrDefault(s => s.ProviderType == ExternalAuthProvider.Microsoft), ExternalAuthProvider.Microsoft),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving SSO settings");
            return StatusCode(500, new { message = "Erro ao obter configurações de SSO." });
        }
    }

    [HttpPut("{provider}")]
    public async Task<IActionResult> Update(string provider, [FromBody] UpdateSsoProviderSettingsRequest request)
    {
        if (!_ssoOAuthService.TryGetProvider(provider, out var providerType))
        {
            return BadRequest(new { message = "Fornecedor SSO inválido." });
        }

        var clientId = request.ClientId?.Trim();
        if (request.IsEnabled && string.IsNullOrWhiteSpace(clientId))
        {
            return BadRequest(new { message = "Client ID é obrigatório para ativar SSO." });
        }

        try
        {
            var settings = await _repository.FirstOrDefaultAsync(s => s.ProviderType == providerType);
            var isNew = settings == null;
            settings ??= new SsoSettings
            {
                Id = Guid.NewGuid(),
                ProviderType = providerType,
                CreatedAt = DateTime.UtcNow,
            };

            settings.IsEnabled = request.IsEnabled;
            settings.ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId;
            settings.AllowedDomains = _ssoOAuthService.NormalizeDomains(request.AllowedDomains);
            settings.UpdatedAt = DateTime.UtcNow;

            if (!string.IsNullOrWhiteSpace(request.ClientSecret))
            {
                settings.ClientSecretEncrypted = _encryptionService.Encrypt(request.ClientSecret.Trim());
            }

            if (request.IsEnabled && string.IsNullOrWhiteSpace(settings.ClientSecretEncrypted))
            {
                return BadRequest(new { message = "Client Secret é obrigatório para ativar SSO." });
            }

            if (isNew)
            {
                await _repository.AddAsync(settings);
            }
            else
            {
                _repository.Update(settings);
            }

            await _repository.SaveChangesAsync();
            return Ok(Map(settings, providerType));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating SSO settings for {Provider}", provider);
            return StatusCode(500, new { message = "Erro ao guardar configurações de SSO." });
        }
    }

    [HttpPost("{provider}/test/start")]
    public async Task<IActionResult> StartConnectivityTest(string provider)
    {
        var managerIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(managerIdClaim, out var managerId))
        {
            return Unauthorized();
        }

        var result = await _ssoOAuthService.StartAsync(
            provider,
            SsoFlow.Test,
            managerId,
            HttpContext.RequestAborted);

        if (!result.Succeeded)
        {
            return BadRequest(new { message = GetStartErrorMessage(result.ErrorCode) });
        }

        return Ok(new StartSsoConnectivityTestResponse
        {
            AuthorizationUrl = result.AuthorizationUrl!,
        });
    }

    private SsoProviderSettingsDto Map(SsoSettings? settings, ExternalAuthProvider provider) => new()
    {
        Id = settings?.Id ?? Guid.Empty,
        Provider = _ssoOAuthService.GetProviderKey(provider),
        IsEnabled = settings?.IsEnabled ?? false,
        ClientId = settings?.ClientId,
        HasClientSecret = !string.IsNullOrWhiteSpace(settings?.ClientSecretEncrypted),
        AllowedDomains = settings?.AllowedDomains,
        RedirectUri = _ssoOAuthService.GetRedirectUri(provider),
        CreatedAt = settings?.CreatedAt ?? DateTime.UtcNow,
        UpdatedAt = settings?.UpdatedAt ?? DateTime.UtcNow,
    };

    private static string GetStartErrorMessage(string? errorCode) => errorCode switch
    {
        SsoErrorCodes.UnsupportedProvider => "Fornecedor SSO inválido.",
        SsoErrorCodes.ProviderDisabled => "Fornecedor SSO não está ativo.",
        SsoErrorCodes.MissingCredentials => "Credenciais SSO em falta.",
        _ => "Não foi possível iniciar o teste SSO.",
    };
}
