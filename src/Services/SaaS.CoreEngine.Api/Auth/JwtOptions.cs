namespace SaaS.CoreEngine.Api.Auth;

/// <summary>
/// Symmetric JWT signing configuration for local development. Bound from the
/// "Jwt" configuration section. In production this key must come from a proper
/// secret store, never from appsettings.json.
/// </summary>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public required string Issuer { get; set; }

    public required string Audience { get; set; }

    public required string SigningKey { get; set; }

    public int ExpirationMinutes { get; set; } = 60;
}
