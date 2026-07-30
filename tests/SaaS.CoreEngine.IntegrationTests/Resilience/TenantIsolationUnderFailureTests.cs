using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SaaS.CoreEngine.Api.Infrastructure;
using Testcontainers.PostgreSql;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Resilience;

/// <summary>
/// Acceptance: if one tenant's database goes offline, only that tenant's
/// requests fail (503 with Retry-After), while a healthy tenant on a separate
/// database keeps working normally. This is proven by actually stopping a real
/// Postgres container mid-test (docker stop equivalent via Testcontainers),
/// not by mocking a failure - the interceptor + circuit breaker must handle a
/// genuine connection refusal.
/// </summary>
public sealed class TenantIsolationUnderFailureTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _healthyContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_acme")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _failingContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_globex")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_healthyContainer.StartAsync(), _failingContainer.StartAsync());

        var tenantStore = new TwoTenantTestStore(_healthyContainer.GetConnectionString(), _failingContainer.GetConnectionString());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SeedCatalogOnStartup", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CatalogDbContext>();
                services.RemoveAll<DbContextOptions<CatalogDbContext>>();
                services.RemoveAll<ITenantStore>();
                services.AddSingleton<ITenantStore>(tenantStore);

                services.Configure<TenantCredentialOptions>(options =>
                {
                    options.AllowedHosts = ["localhost", "127.0.0.1"];
                    options.Credentials["test-container"] = new TenantCredentialOptions.CredentialEntry
                    {
                        Username = "postgres",
                        Password = "postgres",
                    };
                });
            });
        });

        _client = _factory.CreateClient();

        await MigrateAsync(_healthyContainer.GetConnectionString());
        await MigrateAsync(_failingContainer.GetConnectionString());
    }

    private static async Task MigrateAsync(string connectionString)
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new BillingDbContext(options);
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _healthyContainer.DisposeAsync();
        // _failingContainer was already stopped mid-test; DisposeAsync on an
        // already-stopped Testcontainers container is safe.
        await _failingContainer.DisposeAsync();
    }

    private async Task<string> IssueTokenAsync(string tenantKey)
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> GetCustomersAsync(string tenantKey)
    {
        var token = await IssueTokenAsync(tenantKey);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/customers");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", tenantKey);
        return await _client.SendAsync(request);
    }

    [Fact]
    public async Task Tenant_With_Stopped_Database_Gets_503_While_The_Other_Tenant_Stays_Healthy()
    {
        // Confirm both tenants work before the failure.
        var healthyBefore = await GetCustomersAsync("acme");
        healthyBefore.StatusCode.Should().Be(HttpStatusCode.OK);

        var failingBefore = await GetCustomersAsync("globex");
        failingBefore.StatusCode.Should().Be(HttpStatusCode.OK);

        // Actually stop the container backing "globex" - a real connection
        // refusal, not a simulated one.
        await _failingContainer.StopAsync();

        var failingAfter = await GetCustomersAsync("globex");
        failingAfter.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        failingAfter.Headers.RetryAfter.Should().NotBeNull();

        // The healthy tenant must be completely unaffected by globex's outage.
        var healthyAfter = await GetCustomersAsync("acme");
        healthyAfter.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Fake ITenantStore routing "acme" and "globex" at two separate Testcontainers Postgres instances.</summary>
    private sealed class TwoTenantTestStore : ITenantStore
    {
        private readonly Dictionary<string, TenantInfo> _tenants;

        public TwoTenantTestStore(string healthyConnectionString, string failingConnectionString)
        {
            _tenants = new Dictionary<string, TenantInfo>
            {
                ["acme"] = Build("acme", healthyConnectionString),
                ["globex"] = Build("globex", failingConnectionString),
            };
        }

        private static TenantInfo Build(string key, string connectionString)
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            return new TenantInfo
            {
                Id = TenantId.From(Guid.NewGuid()),
                Key = key,
                Name = key,
                PlanCode = "starter",
                Status = TenantStatus.Active,
                Database = new TenantDatabaseDescriptor
                {
                    Host = builder.Host!,
                    Port = builder.Port,
                    Database = builder.Database!,
                    CredentialRef = "test-container",
                },
                Features = new HashSet<string> { "invoices.read", "invoices.write" },
                Quotas = new Dictionary<string, int> { ["invoices.per_month"] = 1000 },
            };
        }

        public Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_tenants.GetValueOrDefault(key));

        public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantInfo>>(_tenants.Values.ToList());
    }
}
