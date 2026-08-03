namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Strongly-typed identifier for a tenant. Wrapping the underlying Guid prevents
/// accidental mixing with other identifiers at compile time.
/// </summary>
public readonly record struct TenantId
{
    public Guid Value { get; }

    private TenantId(Guid value) => Value = value;

    /// <summary>
    /// Rejects Guid.Empty: it is the value a zeroed struct or an unset column
    /// produces, and a data-source cache or circuit breaker keyed on it would
    /// silently merge every such "tenant" into one entry.
    /// </summary>
    public static TenantId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("A tenant id cannot be the empty GUID.", nameof(value))
        : new(value);

    public override string ToString() => Value.ToString();
}
