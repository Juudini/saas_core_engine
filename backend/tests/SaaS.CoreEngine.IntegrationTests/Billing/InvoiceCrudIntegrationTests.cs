using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SaaS.CoreEngine.Api.Infrastructure;
using Testcontainers.PostgreSql;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Billing;

/// <summary>
/// Acceptance: end-to-end CRUD through real HTTP against a real PostgreSQL
/// tenant database (Testcontainers) - create a customer, a product, and an
/// invoice, and confirm the computed totals persist and round-trip correctly.
/// Uses a real Postgres rather than the EF Core InMemory provider: Microsoft
/// itself discourages InMemory for tests since it does not enforce real
/// constraints (uniqueness, FKs, column types) - see the EF Core docs.
/// </summary>
public sealed class InvoiceCrudIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_acme")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        var tenantStore = new BillingTestTenantStore(_container.GetConnectionString());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // This test provisions its own Testcontainers catalog-equivalent via a
            // fake ITenantStore below - disable the startup seeder, which would
            // otherwise require a real catalog database.
            builder.UseSetting("SeedCatalogOnStartup", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CatalogDbContext>();
                services.RemoveAll<DbContextOptions<CatalogDbContext>>();
                services.RemoveAll<ITenantStore>();
                services.AddSingleton<ITenantStore>(tenantStore);

                // The Testcontainers Postgres uses postgres/postgres regardless of
                // the "test-container" CredentialRef the fake tenant declares -
                // configure that ref so ITenantCredentialProvider can resolve it.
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

        // Apply the BillingDbContext migration to the Testcontainers database
        // before any request touches it.
        using var scope = _factory.Services.CreateScope();
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseNpgsql(_container.GetConnectionString())
            .Options;
        await using var db = new BillingDbContext(options);
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _container.DisposeAsync();
    }

    private async Task<string> IssueTokenAsync(string tenantKey)
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", "acme");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await _client.SendAsync(request);
    }

    [Fact]
    public async Task Create_Customer_Product_And_Invoice_Persists_Correct_Totals()
    {
        var token = await IssueTokenAsync("acme");

        var customerResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", token, new
        {
            name = "Wayne Enterprises",
            taxId = "TAX-001",
            email = "billing@wayne.example",
            addressLine = "1007 Mountain Drive",
            city = "Gotham",
            countryCode = "US",
        });
        customerResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var customer = await customerResponse.Content.ReadFromJsonAsync<JsonElement>();
        var customerId = customer.GetProperty("id").GetGuid();

        var productResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/products", token, new
        {
            sku = "WIDGET-1",
            name = "Widget",
            unitPrice = 10.00m,
            currency = "USD",
            taxRate = 0.21m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = await productResponse.Content.ReadFromJsonAsync<JsonElement>();
        var productId = product.GetProperty("id").GetGuid();

        var invoiceResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "USD",
            notes = "Integration test invoice",
            lineItems = new[] { new { productId, quantity = 2m } },
        });

        invoiceResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var invoice = await invoiceResponse.Content.ReadFromJsonAsync<JsonElement>();

        invoice.GetProperty("subtotal").GetDecimal().Should().Be(20.00m);
        invoice.GetProperty("taxTotal").GetDecimal().Should().Be(4.20m);
        invoice.GetProperty("total").GetDecimal().Should().Be(24.20m);
        invoice.GetProperty("lineItems").GetArrayLength().Should().Be(1);
    }

    /// <summary>Fake ITenantStore that routes the "acme" tenant at the Testcontainers connection details.</summary>
    private sealed class BillingTestTenantStore : ITenantStore
    {
        private readonly TenantInfo _acme;

        public BillingTestTenantStore(string connectionString)
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);

            _acme = new TenantInfo
            {
                Id = TenantId.From(Guid.NewGuid()),
                Key = "acme",
                Name = "Acme Corp",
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
            => Task.FromResult(key == "acme" ? _acme : null);

        public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantInfo>>(new List<TenantInfo> { _acme });
    }
}
