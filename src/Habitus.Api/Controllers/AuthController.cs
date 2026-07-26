using Habitus.Application.DTOs.Auth;
using Habitus.Application.Services;
using Habitus.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Habitus.Api.Controllers;

[ApiController]
[Route("api/platform/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AuthService _authService;
    private readonly ISsoOAuthService _ssoOAuthService;

    public AuthController(
        AuthService authService,
        ISsoOAuthService ssoOAuthService)
    {
        _authService = authService;
        _ssoOAuthService = ssoOAuthService;
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        try
        {
            var result = await _authService.RegisterAsync(request);
            if (result == null) return Conflict("Email already registered.");
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        try
        {
            var result = await _authService.LoginAsync(request, GetIpAddress(), GetUserAgent());
            if (result == null) return Unauthorized("Invalid credentials.");
            return Ok(result);
        }
        catch (InactiveCondominiumAccessException)
        {
            return StatusCode(StatusCodes.Status423Locked, new
            {
                code = "condominium_inactive",
                message = "Condominium is inactive. Please contact your condominium administrator."
            });
        }
    }

    [HttpPost("login/2fa")]
    public async Task<IActionResult> CompleteTwoFactorLogin([FromBody] CompleteTwoFactorLoginRequest request)
    {
        try
        {
            var result = await _authService.CompleteTwoFactorLoginAsync(request, GetIpAddress(), GetUserAgent());
            if (result == null) return Unauthorized("Invalid or expired authentication challenge.");
            return Ok(result);
        }
        catch (InactiveCondominiumAccessException)
        {
            return StatusCode(StatusCodes.Status423Locked, new
            {
                code = "condominium_inactive",
                message = "Condominium is inactive. Please contact your condominium administrator."
            });
        }
    }

    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request)
    {
        var result = await _authService.ForgotPasswordAsync(request);
        if (!result) return BadRequest("Email não encontrado.");
        return Ok(new { message = "Email de recuperação de senha enviado. Verifique o seu email." });
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request)
    {
        var result = await _authService.ResetPasswordAsync(request);
        if (!result) return BadRequest("Token de recuperação inválido ou expirado.");
        return Ok(new { message = "Senha redefinida com sucesso." });
    }

    [HttpGet("security")]
    [Authorize]
    public async Task<IActionResult> GetSecurityOverview()
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await _authService.GetTwoFactorSecurityAsync(userId);
        if (result == null) return NotFound();
        return Ok(result);
    }

    [HttpPost("2fa/setup")]
    [Authorize]
    public async Task<IActionResult> SetupTwoFactor()
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await _authService.SetupTwoFactorAsync(userId);
        if (result == null) return NotFound();
        return Ok(result);
    }

    [HttpPost("2fa/verify-setup")]
    [Authorize]
    public async Task<IActionResult> VerifyTwoFactorSetup([FromBody] VerifyTwoFactorSetupRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await _authService.VerifyTwoFactorSetupAsync(userId, request);
        if (result == null) return BadRequest("Código de verificação inválido.");
        return Ok(result);
    }

    [HttpPost("2fa/disable")]
    [Authorize]
    public async Task<IActionResult> DisableTwoFactor([FromBody] DisableTwoFactorRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await _authService.DisableTwoFactorAsync(userId, request);
        if (!result) return BadRequest("Não foi possível desativar a autenticação de dois fatores.");
        return Ok(new { message = "Autenticação de dois fatores desativada." });
    }

    [HttpPost("2fa/recovery-codes/regenerate")]
    [Authorize]
    public async Task<IActionResult> RegenerateRecoveryCodes([FromBody] RegenerateRecoveryCodesRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await _authService.RegenerateRecoveryCodesAsync(userId, request);
        if (result == null) return BadRequest("Unable to regenerate recovery codes.");
        return Ok(result);
    }

    [HttpGet("sso/providers")]
    public async Task<IActionResult> GetAvailableSsoProviders()
    {
        return Ok(await _ssoOAuthService.GetAvailableProvidersAsync(HttpContext.RequestAborted));
    }

    [HttpGet("sso/{provider}/start")]
    public async Task<IActionResult> StartSsoLogin(string provider)
    {
        var result = await _ssoOAuthService.StartAsync(
            provider,
            SsoFlow.Login,
            cancellationToken: HttpContext.RequestAborted);

        if (result.Succeeded)
        {
            return Redirect(result.AuthorizationUrl!);
        }

        return result.ErrorCode == SsoErrorCodes.UnsupportedProvider
            ? BadRequest("Unsupported SSO provider.")
            : Redirect(BuildFrontendErrorRedirect(MapLoginError(result.ErrorCode)));
    }

    [HttpGet("sso/{provider}/callback")]
    public async Task<IActionResult> SsoLoginCallback(string provider, [FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error)
    {
        var callback = await _ssoOAuthService.CompleteAsync(
            provider,
            code,
            state,
            error,
            HttpContext.RequestAborted);

        if (callback.Flow == SsoFlow.Test)
        {
            return Redirect(BuildFrontendSsoTestRedirect(
                callback.Provider,
                callback.ErrorCode ?? "success",
                callback.Email));
        }

        if (!string.IsNullOrWhiteSpace(callback.ErrorCode) || string.IsNullOrWhiteSpace(callback.Email))
        {
            return Redirect(BuildFrontendErrorRedirect(MapLoginError(callback.ErrorCode)));
        }

        AuthResponse? result;
        try
        {
            result = await _authService.LoginWithSsoProviderAsync(callback.Email, GetIpAddress(), GetUserAgent());
        }
        catch (InactiveCondominiumAccessException)
        {
            return Redirect(BuildFrontendInactiveCondominiumRedirect());
        }

        if (result == null)
        {
            return Redirect(BuildFrontendErrorRedirect("external_login_denied"));
        }

        return Redirect(BuildFrontendAuthCallbackRedirect(result));
    }

    [HttpGet("external/{provider}/start")]
    public IActionResult StartExternalLogin(string provider)
    {
        if (!_ssoOAuthService.TryGetProvider(provider, out var providerType))
        {
            return BadRequest("Unsupported external provider.");
        }

        return RedirectToAction(nameof(StartSsoLogin), new { provider = _ssoOAuthService.GetProviderKey(providerType) });
    }

    [HttpGet("external/{provider}/link")]
    [Authorize]
    public IActionResult StartExternalLink(string provider)
    {
        return BadRequest("Linked external accounts are not supported.");
    }

    [HttpDelete("providers/{provider}")]
    [Authorize]
    public async Task<IActionResult> UnlinkExternalProvider(string provider)
    {
        await Task.CompletedTask;
        return BadRequest("Linked external accounts are not supported.");
    }

    private bool TryGetCurrentUserId(out Guid userId)
    {
        userId = Guid.Empty;
        var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(userIdClaim, out userId);
    }

    private string? GetIpAddress()
    {
        return HttpContext.Connection.RemoteIpAddress?.ToString();
    }

    private string? GetUserAgent()
    {
        return Request.Headers.UserAgent.ToString();
    }

    private static string MapLoginError(string? errorCode) => errorCode switch
    {
        SsoErrorCodes.UnsupportedProvider => "unsupported_provider",
        SsoErrorCodes.ProviderDisabled => "sso_provider_disabled",
        SsoErrorCodes.DomainDenied => "sso_domain_denied",
        SsoErrorCodes.MissingEmail or
        SsoErrorCodes.EmailNotVerified or
        SsoErrorCodes.EmailNotTrusted => "external_identity_incomplete",
        _ => "external_auth_failed",
    };

    private string BuildFrontendAuthCallbackRedirect(AuthResponse result)
    {
        var frontendBaseUrl = GetFrontendBaseUrl();
        var queryParams = new List<string>
        {
            $"email={Uri.EscapeDataString(result.Email)}",
            $"name={Uri.EscapeDataString(result.Name)}",
            $"role={result.Role}",
            $"requiresTwoFactor={result.RequiresTwoFactor.ToString().ToLowerInvariant()}"
        };

        if (!string.IsNullOrWhiteSpace(result.Token))
        {
            queryParams.Add($"token={Uri.EscapeDataString(result.Token)}");
        }

        if (!string.IsNullOrWhiteSpace(result.ChallengeId))
        {
            queryParams.Add($"challengeId={Uri.EscapeDataString(result.ChallengeId)}");
        }

        if (result.CondominiumId.HasValue)
        {
            queryParams.Add($"condominiumId={result.CondominiumId.Value}");
        }

        if (result.UnitId.HasValue)
        {
            queryParams.Add($"unitId={result.UnitId.Value}");
        }

        if (result.AccessibleCondominiums.Count > 0)
        {
            queryParams.Add($"accessibleCondominiums={Uri.EscapeDataString(string.Join(',', result.AccessibleCondominiums))}");
        }

        return $"{frontendBaseUrl}/auth/callback?{string.Join("&", queryParams)}";
    }

    private string BuildFrontendErrorRedirect(string errorCode)
    {
        return $"{GetFrontendBaseUrl()}/login?error={Uri.EscapeDataString(errorCode)}";
    }

    private string BuildFrontendInactiveCondominiumRedirect()
    {
        return $"{GetFrontendBaseUrl()}/condominium-inactive";
    }

    private string BuildFrontendSsoTestRedirect(string provider, string result, string? email = null)
    {
        var queryParams = new List<string>
        {
            "tab=platform-sso",
            $"ssoTest={Uri.EscapeDataString(result)}",
            $"provider={Uri.EscapeDataString(provider)}",
        };

        if (!string.IsNullOrWhiteSpace(email))
        {
            queryParams.Add($"email={Uri.EscapeDataString(email)}");
        }

        return $"{GetFrontendBaseUrl()}/settings?{string.Join("&", queryParams)}";
    }

    private string GetFrontendBaseUrl()
    {
        return HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Frontend:BaseUrl"]?.TrimEnd('/')
            ?? "http://localhost:5173";
    }

}
