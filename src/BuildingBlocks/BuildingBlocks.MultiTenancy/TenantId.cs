namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Strongly-typed identifier for a tenant. Wrapping the underlying Guid prevents
/// accidental mixing with other identifiers at compile time.
/// </summary>
public readonly record struct TenantId
{
    public Guid Value { get; }

    private TenantId(Guid value) => Value = value;

    public static TenantId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}
