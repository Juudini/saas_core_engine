using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests;

public class ApiBootsTests
{
    [Fact]
    public async Task Api_Host_Builds_Successfully()
    {
        // Minimal smoke test : confirms the WebApplicationFactory can construct
        // the host. Full HTTP assertions arrive with the middleware pipeline.
        // Disables the Program.cs startup seeder - this smoke test only cares that
        // the host builds, not that a catalog database is reachable.
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseSetting("SeedCatalogOnStartup", "false"));
        using var client = factory.CreateClient();
        Assert.NotNull(client);
    }
}
