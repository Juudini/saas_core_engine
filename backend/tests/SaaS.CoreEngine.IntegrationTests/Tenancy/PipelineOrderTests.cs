using FluentAssertions;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// Structural regression test for the pipeline order described in SDD section 3:
/// UseAuthentication() MUST run before UseTenantResolution(), otherwise
/// HttpContext.User is empty when the middleware reads the tenant_id claim and
/// the header/claim cross-check silently always fails open. The behavioral tests
/// in TenantResolverMiddlewareTests already prove the current wiring is correct;
/// this test guards against someone reordering the calls in Program.cs later
/// without an accompanying behavioral test catching it.
/// </summary>
public sealed class PipelineOrderTests
{
    [Fact]
    public void UseAuthentication_Is_Registered_Before_UseTenantResolution_In_ProgramCs()
    {
        var programCsPath = FindProgramCs();
        var source = File.ReadAllText(programCsPath);

        var authIndex = source.IndexOf("app.UseAuthentication()", StringComparison.Ordinal);
        var tenantResolutionIndex = source.IndexOf("app.UseTenantResolution()", StringComparison.Ordinal);

        authIndex.Should().BeGreaterThan(-1, "Program.cs must call app.UseAuthentication()");
        tenantResolutionIndex.Should().BeGreaterThan(-1, "Program.cs must call app.UseTenantResolution()");
        authIndex.Should().BeLessThan(tenantResolutionIndex,
            "UseAuthentication() must run before UseTenantResolution() so the tenant_id claim " +
            "is available for the header/claim cross-check - see SDD section 3.");
    }

    private static string FindProgramCs()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SaaS.CoreEngine.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("Could not locate solution root to find Program.cs.");
        }

        return Path.Combine(directory.FullName, "src", "Services", "SaaS.CoreEngine.Api", "Program.cs");
    }
}
