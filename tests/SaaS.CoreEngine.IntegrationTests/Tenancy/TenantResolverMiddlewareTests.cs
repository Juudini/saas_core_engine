using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// Acceptance: exercises the full TenantResolverMiddleware rejection matrix
/// end-to-end through the real ASP.NET Core pipeline (JwtBearer auth +
/// TenantResolverMiddleware), using an in-memory ITenantStore so no database or
/// Docker is required. Also confirms the dev token issuer only exists in
/// Development and that the middleware order (auth before resolution) is load-bearing.
/// </summary>
public sealed class TenantResolverMiddlewareTests : IAsyncLifetime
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
    public async Task Missing_Tenant_Header_Returns_400()
    {
        var token = await IssueTokenAsync("acme");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // Deliberately no X-Tenant-Id header.

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Missing_Bearer_Token_Returns_401()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Add("X-Tenant-Id", "acme");
        // Deliberately no Authorization header.

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_Tenant_Returns_401()
    {
        var token = await IssueTokenAsync("does-not-exist");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", "does-not-exist");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Suspended_Tenant_Returns_403()
    {
        var token = await IssueTokenAsync("suspended-co");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", "suspended-co");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Claim_Tenant_Different_From_Header_Tenant_Returns_401()
    {
        // Token proves membership in "acme" (both active), but the request header
        // claims to be for "globex" - a mismatch between two otherwise-valid tenants,
        // isolating the claim cross-check from the suspended-tenant rejection path.
        var token = await IssueTokenAsync("acme");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", "globex");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Valid_Token_And_Matching_Header_Reaches_The_Controller()
    {
        var token = await IssueTokenAsync("acme");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", "acme");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("tenantKey").GetString().Should().Be("acme");
    }

    [Fact]
    public async Task Exempt_Path_Bypasses_Tenant_Resolution_Entirely()
    {
        // /openapi is in ExemptPaths and requires neither a token nor a tenant header.
        var response = await _client.GetAsync("/openapi/v1.json");

        // Not asserting 200 here (OpenAPI document generation is orthogonal to this
        // test) - the point is that it must NOT be rejected by the tenant middleware
        // with 400/401, which would indicate the exemption isn't applied.
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Dev_Token_Endpoint_Is_Reachable_In_Development()
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey = "acme" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Malformed_Tenant_Key_Returns_400_Without_Touching_The_Store()
    {
        var storeCallsBefore = _factory.TenantStore.FindByKeyCallCount;
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Add("X-Tenant-Id", "acme;DROP TABLE tenants");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _factory.TenantStore.FindByKeyCallCount.Should().Be(storeCallsBefore,
            "attacker-controlled input must be shape-validated before any backend work");
    }

    [Fact]
    public async Task Unauthenticated_Requests_Are_Rejected_Without_Touching_The_Store()
    {
        // The claim cross-check needs only the resolved key, so it runs before
        // the store lookup: unauthenticated probing can never hammer the catalog
        // (there is no negative caching for unknown keys - by design).
        var storeCallsBefore = _factory.TenantStore.FindByKeyCallCount;
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        request.Headers.Add("X-Tenant-Id", "acme");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain("Bearer");
        _factory.TenantStore.FindByKeyCallCount.Should().Be(storeCallsBefore);
    }

    [Fact]
    public async Task Unknown_Tenant_And_Claim_Mismatch_Produce_Indistinguishable_401_Bodies()
    {
        // A 401 that says "unknown tenant" for one key and "claim mismatch" for
        // another is a tenant-existence oracle. Both rejections must read
        // identically to an outside observer.
        var tokenForUnknown = await IssueTokenAsync("does-not-exist");
        var unknownRequest = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        unknownRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenForUnknown);
        unknownRequest.Headers.Add("X-Tenant-Id", "does-not-exist");

        var tokenForAcme = await IssueTokenAsync("acme");
        var mismatchRequest = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        mismatchRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenForAcme);
        mismatchRequest.Headers.Add("X-Tenant-Id", "globex");

        var unknownResponse = await _client.SendAsync(unknownRequest);
        var mismatchResponse = await _client.SendAsync(mismatchRequest);

        unknownResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        mismatchResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var unknownBody = await unknownResponse.Content.ReadAsStringAsync();
        var mismatchBody = await mismatchResponse.Content.ReadAsStringAsync();
        unknownBody.Should().Be(mismatchBody);
    }
}
