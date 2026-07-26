namespace Habitus.Domain.Entities;

public class SsoSettings
{
    public Guid Id { get; set; }
    public ExternalAuthProvider ProviderType { get; set; }
    public bool IsEnabled { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecretEncrypted { get; set; }
    public string? AllowedDomains { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
