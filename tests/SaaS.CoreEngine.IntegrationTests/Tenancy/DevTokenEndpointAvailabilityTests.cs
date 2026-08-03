using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// SDD section 8 risk: "/api/dev/token filtrándose a producción". This test proves
/// the endpoint is gated by IHostEnvironment.IsDevelopment() in Program.cs by
/// booting the host with the Production environment and confirming the route
/// does not exist (404), rather than merely returning an error response.
/// </summary>
public sealed class DevTokenEndpointAvailabilityTests
{
    [Fact]
    public async Task Dev_Token_Endpoint_Does_Not_Exist_In_Production()
    {
        await using var factory = new TenantResolutionTestFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            // Production refuses to boot on a missing/dev-default signing key or
            // catalog connection string (fail-fast guards in Program.cs), so give
            // the host what a real deployment would have.
            builder.UseSetting("Jwt:SigningKey", "integration-test-production-signing-key-32-bytes-minimum!");
            builder.UseSetting("ConnectionStrings:Catalog",
                "Host=catalog.internal;Port=5432;Database=saas_catalog;Username=app;Password=test-only");
        });
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/dev/token", new { tenantKey = "acme" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the dev token issuer must be unreachable outside Development - see SDD section 8.");
    }

    [Fact]
    public void Production_Refuses_To_Boot_With_The_Committed_Dev_Signing_Key()
    {
        // The dev key is committed to this repository; a deployment that ships it
        // (or ships no key at all) must die at startup, not serve traffic that
        // anyone on the internet can mint valid tokens for.
        var boot = () =>
        {
            using var factory = new TenantResolutionTestFactory().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Catalog",
                    "Host=catalog.internal;Port=5432;Database=saas_catalog;Username=app;Password=test-only");
            });
            _ = factory.CreateClient();
        };

        boot.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:SigningKey*");
    }
}
