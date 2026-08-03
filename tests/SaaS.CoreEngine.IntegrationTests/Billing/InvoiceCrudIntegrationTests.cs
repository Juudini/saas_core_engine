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

    [Fact]
    public async Task Deleting_A_Draft_Then_Creating_Another_Does_Not_Reuse_Its_Number()
    {
        // Regression: numbers came from COUNT(*)+1, so deleting an invoice made
        // the count go backwards and the NEXT create collided with an existing
        // number - a tenant could permanently break invoice creation by deleting
        // a single invoice. A sequence never re-issues.
        var token = await IssueTokenAsync("acme");
        var (customerId, productId) = await SeedCustomerAndProductAsync(token, "DEL-001", "DEL-SKU");

        var first = await CreateInvoiceAsync(token, customerId, productId);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstInvoice = await first.Content.ReadFromJsonAsync<JsonElement>();
        var firstId = firstInvoice.GetProperty("id").GetGuid();
        var firstNumber = firstInvoice.GetProperty("number").GetString();

        var second = await CreateInvoiceAsync(token, customerId, productId);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var secondNumber = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("number").GetString();

        (await SendAuthenticatedAsync(HttpMethod.Delete, $"/api/invoices/{firstId}", token))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var third = await CreateInvoiceAsync(token, customerId, productId);
        third.StatusCode.Should().Be(HttpStatusCode.Created,
            "creating after a delete must not collide with an existing invoice number");
        var thirdNumber = (await third.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("number").GetString();

        new[] { firstNumber, secondNumber, thirdNumber }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Concurrent_Creates_Produce_Distinct_Invoice_Numbers()
    {
        // The other half of the COUNT(*)+1 bug: concurrent creates read the same
        // count and produced the same number, hitting the unique index as a 500.
        var token = await IssueTokenAsync("acme");
        var (customerId, productId) = await SeedCustomerAndProductAsync(token, "CONC-001", "CONC-SKU");

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => CreateInvoiceAsync(token, customerId, productId)));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);

        var numbers = new List<string>();
        foreach (var response in responses)
        {
            numbers.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("number").GetString()!);
        }

        numbers.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Duplicate_Customer_TaxId_Is_A_Conflict_Not_A_Server_Error()
    {
        var token = await IssueTokenAsync("acme");
        var payload = new { name = "Dup Co", taxId = "DUP-TAX-1", email = "dup@example.com" };

        (await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", token, payload))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var duplicate = await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", token, payload);

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "a unique-constraint violation is a client conflict, not an unhandled 500");
    }

    [Fact]
    public async Task Issued_Invoices_Cannot_Be_Deleted_But_Can_Be_Voided()
    {
        var token = await IssueTokenAsync("acme");
        var (customerId, productId) = await SeedCustomerAndProductAsync(token, "LIFE-001", "LIFE-SKU");

        var created = await CreateInvoiceAsync(token, customerId, productId);
        var invoiceId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var issued = await SendAuthenticatedAsync(
            HttpMethod.Post, $"/api/invoices/{invoiceId}/status", token, new { status = "Issued" });
        issued.StatusCode.Should().Be(HttpStatusCode.OK);

        var delete = await SendAuthenticatedAsync(HttpMethod.Delete, $"/api/invoices/{invoiceId}", token);
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "deleting an issued invoice destroys a financial record");

        var backToDraft = await SendAuthenticatedAsync(
            HttpMethod.Post, $"/api/invoices/{invoiceId}/status", token, new { status = "Draft" });
        backToDraft.StatusCode.Should().Be(HttpStatusCode.Conflict, "Issued -> Draft is not a legal transition");

        var voided = await SendAuthenticatedAsync(
            HttpMethod.Post, $"/api/invoices/{invoiceId}/status", token, new { status = "Void" });
        voided.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Invalid_Invoice_Payloads_Are_Rejected_With_400()
    {
        var token = await IssueTokenAsync("acme");
        var (customerId, productId) = await SeedCustomerAndProductAsync(token, "VAL-001", "VAL-SKU");

        // Unknown product id (all-zero) previously slipped past the missing-product
        // check because Guid.Empty doubled as the "nothing missing" sentinel.
        var unknownProduct = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "USD",
            lineItems = new[] { new { productId = Guid.Empty, quantity = 1m } },
        });
        unknownProduct.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badCurrency = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "DOLLARS",
            lineItems = new[] { new { productId, quantity = 1m } },
        });
        badCurrency.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badQuantity = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 0m } },
        });
        badQuantity.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var backwardsDates = await SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-08-29",
            dueDate = "2026-07-30",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });
        backwardsDates.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<(Guid CustomerId, Guid ProductId)> SeedCustomerAndProductAsync(string token, string taxId, string sku)
    {
        var customerResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/customers", token, new
        {
            name = $"Customer {taxId}",
            taxId,
            email = $"{taxId.ToLowerInvariant()}@example.com",
        });
        customerResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var customerId = (await customerResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var productResponse = await SendAuthenticatedAsync(HttpMethod.Post, "/api/products", token, new
        {
            sku,
            name = $"Product {sku}",
            unitPrice = 10.00m,
            currency = "USD",
            taxRate = 0.21m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var productId = (await productResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        return (customerId, productId);
    }

    private Task<HttpResponseMessage> CreateInvoiceAsync(string token, Guid customerId, Guid productId) =>
        SendAuthenticatedAsync(HttpMethod.Post, "/api/invoices", token, new
        {
            customerId,
            issueDate = "2026-07-30",
            dueDate = "2026-08-29",
            currency = "USD",
            lineItems = new[] { new { productId, quantity = 1m } },
        });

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
