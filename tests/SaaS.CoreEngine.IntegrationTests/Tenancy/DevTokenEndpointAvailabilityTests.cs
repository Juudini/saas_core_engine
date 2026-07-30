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
        });
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/dev/token", new { tenantKey = "acme" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the dev token issuer must be unreachable outside Development - see SDD section 8.");
    }
}
