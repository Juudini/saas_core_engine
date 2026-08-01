using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Resilience;

/// <summary>
/// Acceptance: /health/live never depends on any database (a tenant DB
/// outage must not affect it), and is exempt from tenant resolution entirely.
/// </summary>
public sealed class HealthCheckTests
{
    [Fact]
    public async Task Health_Live_Returns_200_Without_Any_Tenant_Header_Or_Auth()
    {
        // /health/live must never depend on the catalog - disable the startup
        // seeder so this test proves that independently of catalog reachability.
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("SeedCatalogOnStartup", "false"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
