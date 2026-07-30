using BuildingBlocks.MultiTenancy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// Acceptance: resolving a Scoped TenantDbContext (or a subclass) from a
/// DI scope where TenantResolverMiddleware never ran (no tenant set on
/// ICurrentTenantContext) must fail with an actionable message pointing at
/// ITenantDbContextFactory, rather than a generic null-reference or a silent
/// connection to nowhere.
/// </summary>
public sealed class TenantDbContextScopeGuardTests
{
    [Fact]
    public void Resolving_TenantDbContext_Without_An_Active_Tenant_Throws_An_Actionable_Message()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        services.AddMultiTenancy(configuration);
        services.AddTenantDbContext<TenantDbContext>(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        // Deliberately do not call ITenantContextSetter.Set(...) - simulates
        // resolving the DbContext outside of TenantResolverMiddleware.

        var act = () => scope.ServiceProvider.GetRequiredService<TenantDbContext>();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*TenantDbContext*")
            .WithMessage("*ITenantDbContextFactory*");
    }
}
