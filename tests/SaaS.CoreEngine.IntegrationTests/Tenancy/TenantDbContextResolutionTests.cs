using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// Acceptance: two different tenants resolve to two different physical
/// databases through the dynamic TenantDbContext, proving the connection is
/// actually routed per-tenant rather than shared. Requires a real Postgres
/// tenant cluster reachable at the configured host/port, so these tests are
/// grouped separately from the pure-middleware tests and may need Testcontainers
/// or a running docker-compose stack to pass.
/// </summary>
public sealed class TenantDbContextResolutionTests : IAsyncLifetime
{
    private TenantResolutionTestFactory _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new TenantResolutionTestFactory();
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string> IssueTokenAsync(string tenantKey)
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task Different_Tenants_Resolve_To_Different_Physical_Databases()
    {
        var acmeToken = await IssueTokenAsync("acme");
        var acmeRequest = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/db");
        acmeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acmeToken);
        acmeRequest.Headers.Add("X-Tenant-Id", "acme");
        var acmeResponse = await _client.SendAsync(acmeRequest);
        acmeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var acmeBody = await acmeResponse.Content.ReadFromJsonAsync<JsonElement>();

        var globexToken = await IssueTokenAsync("globex");
        var globexRequest = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/db");
        globexRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", globexToken);
        globexRequest.Headers.Add("X-Tenant-Id", "globex");
        var globexResponse = await _client.SendAsync(globexRequest);
        globexResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var globexBody = await globexResponse.Content.ReadFromJsonAsync<JsonElement>();

        acmeBody.GetProperty("currentDatabase").GetString().Should().Be("tenant_acme");
        globexBody.GetProperty("currentDatabase").GetString().Should().Be("tenant_globex");
        acmeBody.GetProperty("currentDatabase").GetString()
            .Should().NotBe(globexBody.GetProperty("currentDatabase").GetString());
    }
}
