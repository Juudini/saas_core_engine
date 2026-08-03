using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Resilience;

/// <summary>
/// The rate limiter is a security control, so its two load-bearing properties
/// are pinned rather than assumed:
///
///  1. Health probes must be exempt. They share the anonymous per-IP partition
///     with every other unauthenticated request, so without an exemption an
///     attacker who exhausts that budget starves the load balancer's own probes
///     and gets this instance pulled from rotation - an outage triggered from
///     outside. This also verifies that DisableRateLimiting() genuinely bypasses
///     a GLOBAL limiter, which is framework behavior worth proving rather than
///     trusting.
///
///  2. Partitioning must key on the signed tenant claim, never the
///     client-supplied X-Tenant-Id header. Keying on the header would let anyone
///     drain another tenant's budget by naming them, or dodge their own limit by
///     rotating the value - the limit would be opt-out.
/// </summary>
public sealed class RateLimitingTests : IAsyncLifetime
{
    private const int AnonymousPermitLimit = 5;
    private const int TenantPermitLimit = 8;

    private TenantResolutionTestFactoryWithLimits _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new TenantResolutionTestFactoryWithLimits();
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Health_Probes_Are_Never_Rate_Limited()
    {
        // Far beyond the anonymous budget - every one must still answer.
        for (var i = 0; i < AnonymousPermitLimit * 4; i++)
        {
            var response = await _client.GetAsync("/health/live");
            response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
                $"liveness probe {i + 1} must never be throttled - throttling it hands an outside attacker " +
                "the ability to evict this instance from the load balancer");
        }
    }

    [Fact]
    public async Task Anonymous_Traffic_Is_Throttled_On_Its_Own_Budget()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < AnonymousPermitLimit * 3; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
            request.Headers.Add("X-Tenant-Id", "acme");
            statuses.Add((await _client.SendAsync(request)).StatusCode);
        }

        statuses.Should().Contain(HttpStatusCode.TooManyRequests,
            "unauthenticated floods must be shed rather than reaching tenant resolution");
    }

    [Fact]
    public async Task Spoofing_The_Tenant_Header_Cannot_Drain_Another_Tenants_Budget()
    {
        // An anonymous caller naming "globex" burns only the anonymous per-IP
        // budget. If partitioning keyed on the header, this loop would consume
        // globex's allowance and the authenticated request below would be
        // rejected - a denial of service against a tenant by naming them.
        for (var i = 0; i < AnonymousPermitLimit * 3; i++)
        {
            var spoof = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
            spoof.Headers.Add("X-Tenant-Id", "globex");
            await _client.SendAsync(spoof);
        }

        var token = await IssueTokenAsync("globex");
        var legitimate = new HttpRequestMessage(HttpMethod.Get, "/api/_diagnostics/whoami");
        legitimate.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        legitimate.Headers.Add("X-Tenant-Id", "globex");

        var response = await _client.SendAsync(legitimate);

        response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
            "an anonymous caller must not be able to exhaust a named tenant's rate limit");
    }

    private async Task<string> IssueTokenAsync(string tenantKey)
    {
        // The token endpoint is itself anonymous, so it shares the anonymous
        // budget; retry briefly if a preceding flood consumed the window.
        for (var attempt = 0; ; attempt++)
        {
            var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey });
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                return body.GetProperty("accessToken").GetString()!;
            }

            if (attempt >= 20)
            {
                throw new InvalidOperationException("Could not obtain a dev token within the rate limit window.");
            }

            await Task.Delay(250);
        }
    }

    /// <summary>Test host with small, deterministic rate limits.</summary>
    private sealed class TenantResolutionTestFactoryWithLimits : Tenancy.TenantResolutionTestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("RateLimiting:AnonymousPermitLimit", AnonymousPermitLimit.ToString());
            builder.UseSetting("RateLimiting:PermitLimit", TenantPermitLimit.ToString());
            builder.UseSetting("RateLimiting:WindowSeconds", "2");
            base.ConfigureWebHost(builder);
        }
    }
}
