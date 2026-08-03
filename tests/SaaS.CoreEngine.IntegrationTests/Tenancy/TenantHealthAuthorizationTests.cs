using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// Acceptance: /health/tenants enumerates every tenant key and status - the
/// SaaS's entire customer list - and sits under the tenant-resolution-exempt
/// /health prefix, so the operator authorization policy is the only thing
/// between it and the internet. Anonymous and plain-tenant callers must be
/// rejected; only a token carrying the saas_operator claim may read it.
/// </summary>
public sealed class TenantHealthAuthorizationTests : IAsyncLifetime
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

    private async Task<string> IssueTokenAsync(string tenantKey, bool asOperator = false)
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey, @operator = asOperator });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task Anonymous_Request_Is_Rejected()
    {
        var response = await _client.GetAsync("/health/tenants");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Plain_Tenant_Token_Is_Rejected()
    {
        var token = await IssueTokenAsync("acme");
        var request = new HttpRequestMessage(HttpMethod.Get, "/health/tenants");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a tenant's token must not read the cross-tenant fleet overview");
    }

    [Fact]
    public async Task Operator_Token_Reads_The_Fleet_Overview()
    {
        var token = await IssueTokenAsync("acme", asOperator: true);
        var request = new HttpRequestMessage(HttpMethod.Get, "/health/tenants");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.EnumerateArray().Select(t => t.GetProperty("tenantKey").GetString())
            .Should().Contain(["acme", "globex", "suspended-co"]);
    }
}
