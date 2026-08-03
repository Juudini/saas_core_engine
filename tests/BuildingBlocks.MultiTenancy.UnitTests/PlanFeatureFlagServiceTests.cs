using FluentAssertions;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// Entitlement evaluation decides who gets billed for what, and its edge cases
/// (the -1 unlimited sentinel, an absent quota, the exact boundary) had no
/// coverage at all. A wrong boundary here either blocks a paying customer or
/// gives away the product.
/// </summary>
public sealed class PlanFeatureFlagServiceTests
{
    private static PlanFeatureFlagService CreateSut(
        IReadOnlySet<string>? features = null,
        IReadOnlyDictionary<string, int>? quotas = null)
    {
        var context = new CurrentTenantContext();
        context.Set(new TenantInfo
        {
            Id = TenantId.From(Guid.NewGuid()),
            Key = "acme",
            Name = "Acme",
            PlanCode = "starter",
            Status = TenantStatus.Active,
            Database = new TenantDatabaseDescriptor
            {
                Host = "localhost", Port = 5434, Database = "tenant_acme", CredentialRef = "tenants-cluster",
            },
            Features = features ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "invoices.read" },
            Quotas = quotas ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["invoices.per_month"] = 50 },
        });

        return new PlanFeatureFlagService(context);
    }

    [Fact]
    public void Enabled_Feature_Passes_And_Missing_Feature_Throws_With_The_Key()
    {
        var sut = CreateSut();

        sut.IsEnabled("invoices.read").Should().BeTrue();
        sut.IsEnabled("invoices.export.pdf").Should().BeFalse();

        sut.Invoking(s => s.EnsureEnabled("invoices.read")).Should().NotThrow();
        sut.Invoking(s => s.EnsureEnabled("invoices.export.pdf"))
            .Should().Throw<FeatureNotAvailableException>()
            .Which.FeatureKey.Should().Be("invoices.export.pdf");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(48)]
    [InlineData(49)]
    public void Usage_Below_The_Limit_Is_Allowed(int currentUsage)
    {
        var sut = CreateSut();

        sut.Invoking(s => s.EnsureWithinQuota("invoices.per_month", currentUsage)).Should().NotThrow();
    }

    [Theory]
    [InlineData(50)]
    [InlineData(51)]
    public void Usage_At_Or_Above_The_Limit_Is_Rejected(int currentUsage)
    {
        // The boundary is "would adding one more exceed the limit?" - at 50 of
        // 50 the tenant has consumed its allowance, so the 51st must fail.
        var sut = CreateSut();

        var exception = sut.Invoking(s => s.EnsureWithinQuota("invoices.per_month", currentUsage))
            .Should().Throw<QuotaExceededException>().Which;

        exception.QuotaKey.Should().Be("invoices.per_month");
        exception.Limit.Should().Be(50);
        exception.CurrentUsage.Should().Be(currentUsage);
    }

    [Fact]
    public void Minus_One_Means_Unlimited()
    {
        var sut = CreateSut(quotas: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["invoices.per_month"] = -1,
        });

        sut.GetQuota("invoices.per_month").Should().Be(-1);
        sut.Invoking(s => s.EnsureWithinQuota("invoices.per_month", int.MaxValue)).Should().NotThrow();
    }

    [Fact]
    public void An_Unconfigured_Quota_Is_Unlimited_Rather_Than_Zero()
    {
        // Treating "no row in plan_quotas" as a limit of 0 would block every
        // create for a plan that simply does not meter that resource.
        var sut = CreateSut();

        sut.GetQuota("api.calls_per_day").Should().BeNull();
        sut.Invoking(s => s.EnsureWithinQuota("api.calls_per_day", 1_000_000)).Should().NotThrow();
    }

    [Fact]
    public void Feature_And_Quota_Keys_Compare_Case_Insensitively()
    {
        // Every other key in the system (tenant key, header, claim) is
        // case-insensitive; a case-sensitive entitlement check reads as a plan
        // bug rather than a typo.
        var sut = CreateSut();

        sut.IsEnabled("Invoices.Read").Should().BeTrue();
        sut.GetQuota("Invoices.Per_Month").Should().Be(50);
    }
}
