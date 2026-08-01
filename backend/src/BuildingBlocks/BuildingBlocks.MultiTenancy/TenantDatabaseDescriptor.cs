namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Connection coordinates for a tenant's physical database. Deliberately does NOT
/// include credentials - those are assembled separately by ITenantCredentialProvider
/// from configuration/secrets, never stored alongside the descriptor. See SDD section 4-C.
/// </summary>
public sealed record TenantDatabaseDescriptor
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string Database { get; init; }

    public required string CredentialRef { get; init; }
}
