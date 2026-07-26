namespace Habitus.Api.Options;

public sealed class SsoOptions
{
    public const string SectionName = "Sso";

    public string PublicBaseUrl { get; set; } = string.Empty;
    public int StateLifetimeMinutes { get; set; } = 10;
}
