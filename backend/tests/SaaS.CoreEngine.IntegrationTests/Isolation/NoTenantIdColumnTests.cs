using System.Reflection;
using FluentAssertions;
using SaaS.CoreEngine.Api.Domain;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Isolation;

/// <summary>
/// Acceptance: guards the structural isolation guarantee described in the
/// SDD - no domain entity may ever declare a TenantId property. Isolation here
/// comes from Database per Tenant, not from a query filter that could be
/// forgotten, misconfigured, or bypassed with IgnoreQueryFilters(). If someone
/// adds a TenantId column later (e.g. copying a pattern from a different,
/// shared-database multi-tenancy design), this test fails immediately instead of
/// silently degrading the isolation model.
/// </summary>
public sealed class NoTenantIdColumnTests
{
    [Theory]
    [InlineData(typeof(Customer))]
    [InlineData(typeof(Product))]
    [InlineData(typeof(Invoice))]
    [InlineData(typeof(InvoiceLineItem))]
    public void Domain_Entity_Does_Not_Declare_A_TenantId_Property(Type entityType)
    {
        var tenantIdProperty = entityType.GetProperty("TenantId", BindingFlags.Public | BindingFlags.Instance);

        tenantIdProperty.Should().BeNull(
            $"{entityType.Name} must never have a TenantId property - isolation in this " +
            "engine is structural (Database per Tenant), and a TenantId column would " +
            "suggest a query-filter-based isolation model this codebase does not use.");
    }

    [Fact]
    public void All_Domain_Types_In_The_Billing_Namespace_Are_Covered_By_This_Guard()
    {
        // Meta-test: if a new entity is added to the Domain namespace and forgotten
        // here, this fails loudly instead of the guard silently going stale.
        var domainAssembly = typeof(Customer).Assembly;
        var domainTypes = domainAssembly.GetTypes()
            .Where(t => t.Namespace == "SaaS.CoreEngine.Api.Domain" && t.IsClass && !t.IsAbstract)
            .Where(t => !t.IsNested) // exclude the LineInput/LineResult records nested in InvoiceCalculator
            .Where(t => t != typeof(InvoiceCalculator))
            .ToList();

        var coveredTypes = new[] { typeof(Customer), typeof(Product), typeof(Invoice), typeof(InvoiceLineItem) };

        domainTypes.Should().BeEquivalentTo(coveredTypes,
            "every entity class in the Domain namespace must be covered by " +
            "Domain_Entity_Does_Not_Declare_A_TenantId_Property - add it to the [InlineData] list above.");
    }
}
