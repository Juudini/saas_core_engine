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

namespace SaaS.CoreEngine.IntegrationTests.Isolation;

/// <summary>
/// Acceptance - the central criterion of the whole engine: with two real,
/// separate tenant databases (Testcontainers), data created under one tenant
/// must be completely invisible to the other - not just absent from listings,
/// but a 404 on a direct GET by the exact GUID. This is what "Database per
/// Tenant" isolation actually proves: not a query filter that could be forgotten
/// or bypassed with IgnoreQueryFilters(), but two physically separate databases
/// that the second tenant's connection simply cannot reach.
/// </summary>
public sealed class ZeroLeakageIsolationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _acmeContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_acme")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _globexContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_globex")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_acmeContainer.StartAsync(), _globexContainer.StartAsync());

        var tenantStore = new TwoTenantTestStore(_acmeContainer.GetConnectionString(), _globexContainer.GetConnectionString());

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

        await MigrateAsync(_acmeContainer.GetConnectionString());
        await MigrateAsync(_globexContainer.GetConnectionString());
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
        await _acmeContainer.DisposeAsync();
        await _globexContainer.DisposeAsync();
    }

    private async Task<string> IssueTokenAsync(string tenantKey)
    {
        var response = await _client.PostAsJsonAsync("/api/dev/token", new { tenantKey });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(HttpMethod method, string url, string tenantKey, object? body = null)
    {
        var token = await IssueTokenAsync(tenantKey);
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", tenantKey);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await _client.SendAsync(request);
    }

    private async Task<Guid> CreateCustomerAsync(string tenantKey, string name, string taxId)
    {
        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", tenantKey, new
        {
            name,
            taxId,
            email = $"{taxId.ToLowerInvariant()}@example.com",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetGuid();
    }

    private async Task<Guid> CreateProductAndInvoiceAsync(string tenantKey, Guid customerId)
    {
        var productResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/products", tenantKey, new
        {
            sku = $"SKU-{tenantKey}",
            name = "Isolation Test Product",
            unitPrice = 42.00m,
            currency = "USD",
            taxRate = 0.10m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = await productResponse.Content.ReadFromJsonAsync<JsonElement>();
        var productId = product.GetProperty("id").GetGuid();

        var invoiceResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", tenantKey, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });
        invoiceResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var invoice = await invoiceResponse.Content.ReadFromJsonAsync<JsonElement>();
        return invoice.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Customer_Created_Under_Acme_Is_Invisible_To_Globex()
    {
        var acmeCustomerId = await CreateCustomerAsync("acme", "Wayne Enterprises", "TAX-ACME-1");

        // Not in Globex's list.
        var globexListResponse = await SendAuthenticatedAsync(HttpMethod.Get, "/api/customers", "globex");
        globexListResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var globexList = await globexListResponse.Content.ReadFromJsonAsync<JsonElement>();
        globexList.GetProperty("items").EnumerateArray().Should().BeEmpty();
        globexList.GetProperty("totalCount").GetInt32().Should().Be(0,
            "the count must not leak the existence of another tenant's rows either");

        // Not reachable by exact GUID either - a direct GET must 404, not 403 or
        // "empty result": Globex's connection cannot see acme's database at all.
        var globexGetResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/customers/{acmeCustomerId}", "globex");
        globexGetResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Sanity check: acme itself can still see its own customer.
        var acmeGetResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/customers/{acmeCustomerId}", "acme");
        acmeGetResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Invoice_Created_Under_Acme_Is_Invisible_To_Globex_In_List_And_By_Id()
    {
        var acmeCustomerId = await CreateCustomerAsync("acme", "Acme Billing Contact", "TAX-ACME-2");
        var acmeInvoiceId = await CreateProductAndInvoiceAsync("acme", acmeCustomerId);

        var globexListResponse = await SendAuthenticatedAsync(HttpMethod.Get, "/api/invoices", "globex");
        globexListResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var globexInvoices = await globexListResponse.Content.ReadFromJsonAsync<JsonElement>();
        globexInvoices.GetProperty("items").EnumerateArray().Should().BeEmpty();
        globexInvoices.GetProperty("totalCount").GetInt32().Should().Be(0);

        var globexGetResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/invoices/{acmeInvoiceId}", "globex");
        globexGetResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Both_Tenants_Can_Independently_Create_Data_With_The_Same_Business_Keys_Without_Collision()
    {
        // Same SKU/TaxId reused across tenants must not collide - each tenant's
        // uniqueness constraints apply only within its own isolated database.
        var acmeCustomerId = await CreateCustomerAsync("acme", "Shared Name Corp", "TAX-SHARED-001");
        var globexCustomerId = await CreateCustomerAsync("globex", "Shared Name Corp", "TAX-SHARED-001");

        acmeCustomerId.Should().NotBe(globexCustomerId);

        var acmeGetResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/customers/{acmeCustomerId}", "acme");
        acmeGetResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var globexGetResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/customers/{globexCustomerId}", "globex");
        globexGetResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // And cross-tenant access to the other's record is still a 404.
        var crossResponse = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/customers/{acmeCustomerId}", "globex");
        crossResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Fake ITenantStore routing "acme" and "globex" at two separate Testcontainers Postgres instances.</summary>
    private sealed class TwoTenantTestStore : ITenantStore
    {
        private readonly Dictionary<string, TenantInfo> _tenants;

        public TwoTenantTestStore(string acmeConnectionString, string globexConnectionString)
        {
            _tenants = new Dictionary<string, TenantInfo>
            {
                ["acme"] = Build("acme", acmeConnectionString),
                ["globex"] = Build("globex", globexConnectionString),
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
