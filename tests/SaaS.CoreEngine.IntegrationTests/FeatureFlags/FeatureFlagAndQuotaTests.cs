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

namespace SaaS.CoreEngine.IntegrationTests.FeatureFlags;

/// <summary>
/// Acceptance: the same URL returns different outcomes depending on the
/// active tenant's plan. "acme" (Starter) lacks invoices.export.pdf and a low
/// invoices.per_month quota; "globex" (Pro) has the feature and a much higher
/// quota. Both tenants get their own real Postgres database (Testcontainers),
/// so this also incidentally re-confirms isolation while testing entitlements.
/// </summary>
public sealed class FeatureFlagAndQuotaTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _starterContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_acme")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _proContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_globex")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_starterContainer.StartAsync(), _proContainer.StartAsync());

        var tenantStore = new PlanAwareTestTenantStore(_starterContainer.GetConnectionString(), _proContainer.GetConnectionString());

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

        await MigrateAsync(_starterContainer.GetConnectionString());
        await MigrateAsync(_proContainer.GetConnectionString());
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
        await _starterContainer.DisposeAsync();
        await _proContainer.DisposeAsync();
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

    private async Task<(Guid CustomerId, Guid ProductId)> SeedCustomerAndProductAsync(string tenantKey)
    {
        var customerResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", tenantKey, new
        {
            name = "Test Customer",
            taxId = $"TAX-{tenantKey}",
            email = $"billing@{tenantKey}.example",
        });
        customerResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var customer = await customerResponse.Content.ReadFromJsonAsync<JsonElement>();

        var productResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/products", tenantKey, new
        {
            sku = $"SKU-{tenantKey}",
            name = "Test Product",
            unitPrice = 10.00m,
            currency = "USD",
            taxRate = 0.10m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = await productResponse.Content.ReadFromJsonAsync<JsonElement>();

        return (customer.GetProperty("id").GetGuid(), product.GetProperty("id").GetGuid());
    }

    private async Task<Guid> CreateInvoiceAsync(string tenantKey, Guid customerId, Guid productId, DateOnly issueDate)
    {
        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", tenantKey, new
        {
            customerId,
            issueDate = issueDate.ToString("yyyy-MM-dd"),
            dueDate = issueDate.AddDays(30).ToString("yyyy-MM-dd"),
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Starter_Tenant_Gets_403_With_Required_Plan_On_Export_Endpoint()
    {
        var (customerId, productId) = await SeedCustomerAndProductAsync("acme");
        var invoiceId = await CreateInvoiceAsync("acme", customerId, productId, new DateOnly(2026, 7, 1));

        var response = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/invoices/{invoiceId}/export-pdf", "acme");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("featureKey").GetString().Should().Be("invoices.export.pdf");
        body.GetProperty("requiredPlan").GetString().Should().Be("pro");
    }

    [Fact]
    public async Task Pro_Tenant_Gets_200_On_The_Same_Export_Endpoint()
    {
        var (customerId, productId) = await SeedCustomerAndProductAsync("globex");
        var invoiceId = await CreateInvoiceAsync("globex", customerId, productId, new DateOnly(2026, 7, 1));

        var response = await SendAuthenticatedAsync(HttpMethod.Get, $"/api/invoices/{invoiceId}/export-pdf", "globex");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Starter_Tenant_Exceeding_Monthly_Invoice_Quota_Gets_403()
    {
        // acme's plan quota in this test is configured to 2 invoices/month.
        var (customerId, productId) = await SeedCustomerAndProductAsync("acme");
        var issueDate = new DateOnly(2026, 8, 5);

        await CreateInvoiceAsync("acme", customerId, productId, issueDate);
        await CreateInvoiceAsync("acme", customerId, productId, issueDate);

        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", "acme", new
        {
            customerId,
            issueDate = issueDate.ToString("yyyy-MM-dd"),
            dueDate = issueDate.AddDays(30).ToString("yyyy-MM-dd"),
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("quotaKey").GetString().Should().Be("invoices.per_month");
        body.GetProperty("limit").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Pro_Tenant_With_Unlimited_Quota_Can_Create_More_Invoices_Than_Starters_Limit()
    {
        var (customerId, productId) = await SeedCustomerAndProductAsync("globex");
        var issueDate = new DateOnly(2026, 8, 5);

        // globex's quota in this test is unlimited (-1) - creating more than
        // acme's 2/month cap must still succeed.
        for (var i = 0; i < 3; i++)
        {
            await CreateInvoiceAsync("globex", customerId, productId, issueDate);
        }

        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", "globex", new
        {
            customerId,
            issueDate = issueDate.ToString("yyyy-MM-dd"),
            dueDate = issueDate.AddDays(30).ToString("yyyy-MM-dd"),
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Quota_Cannot_Be_Bypassed_By_Backdating_The_Issue_Date()
    {
        // Regression: usage was counted over the month of the CLIENT-SUPPLIED
        // IssueDate, so a caller who had exhausted the current month simply sent
        // a different month and kept creating. Usage is now attributed to the
        // server clock, so no IssueDate can dodge it.
        var (customerId, productId) = await SeedCustomerAndProductAsync("acme");

        await CreateInvoiceAsync("acme", customerId, productId, new DateOnly(2026, 8, 5));
        await CreateInvoiceAsync("acme", customerId, productId, new DateOnly(2026, 8, 5));

        var backdated = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", "acme", new
        {
            customerId,
            issueDate = "2019-01-15",
            dueDate = "2019-02-15",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });

        backdated.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var futureDated = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", "acme", new
        {
            customerId,
            issueDate = "2031-12-15",
            dueDate = "2032-01-15",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });

        futureDated.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Concurrent_Creates_Cannot_Exceed_The_Monthly_Quota()
    {
        // Regression: the quota check was check-then-act, so N concurrent
        // requests could all observe limit-1 and all commit.
        var (customerId, productId) = await SeedCustomerAndProductAsync("acme");

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", "acme", new
            {
                customerId,
                issueDate = "2026-08-05",
                dueDate = "2026-09-05",
                currency = "USD",
                lineItems = new[] { new { productId, quantity = 1m } },
            })));

        // acme's quota here is 2/month. Serialization failures are legitimate
        // outcomes of the serializable transaction, so the assertion is the
        // invariant that matters: never MORE than the limit.
        attempts.Count(r => r.StatusCode == HttpStatusCode.Created)
            .Should().BeLessThanOrEqualTo(2, "the plan quota must hold under concurrency");
    }

    /// <summary>Fake ITenantStore giving "acme" a Starter entitlement set and "globex" a Pro one.</summary>
    private sealed class PlanAwareTestTenantStore : ITenantStore
    {
        private readonly Dictionary<string, TenantInfo> _tenants;

        public PlanAwareTestTenantStore(string starterConnectionString, string proConnectionString)
        {
            _tenants = new Dictionary<string, TenantInfo>
            {
                ["acme"] = Build("acme", "starter", starterConnectionString,
                    features: new HashSet<string> { "invoices.read", "invoices.write" },
                    quotas: new Dictionary<string, int> { ["invoices.per_month"] = 2 }),
                ["globex"] = Build("globex", "pro", proConnectionString,
                    features: new HashSet<string> { "invoices.read", "invoices.write", "invoices.export.pdf" },
                    quotas: new Dictionary<string, int> { ["invoices.per_month"] = -1 }),
            };
        }

        private static TenantInfo Build(string key, string planCode, string connectionString, HashSet<string> features, Dictionary<string, int> quotas)
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            return new TenantInfo
            {
                Id = TenantId.From(Guid.NewGuid()),
                Key = key,
                Name = key,
                PlanCode = planCode,
                Status = TenantStatus.Active,
                Database = new TenantDatabaseDescriptor
                {
                    Host = builder.Host!,
                    Port = builder.Port,
                    Database = builder.Database!,
                    CredentialRef = "test-container",
                },
                Features = features,
                Quotas = quotas,
            };
        }

        public Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_tenants.GetValueOrDefault(key));

        public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantInfo>>(_tenants.Values.ToList());
    }
}
