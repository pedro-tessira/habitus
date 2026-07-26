namespace Habitus.Application.DTOs.Auth;

public class SsoProviderSettingsDto
{
    public Guid Id { get; set; }
    public string Provider { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public string? ClientId { get; set; }
    public bool HasClientSecret { get; set; }
    public string? AllowedDomains { get; set; }
    public string RedirectUri { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class UpdateSsoProviderSettingsRequest
{
    public bool IsEnabled { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? AllowedDomains { get; set; }
}

public class StartSsoConnectivityTestResponse
{
    public string AuthorizationUrl { get; set; } = string.Empty;
}

public class SsoProviderAvailabilityDto
{
    public string Provider { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
}
