using BuildingBlocks.MultiTenancy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// Acceptance: two different tenants get two different NpgsqlDataSource
/// instances (proving connections are not accidentally shared/mixed across
/// tenants), and repeated lookups for the same tenant reuse the cached instance
/// (proving we are not rebuilding pools per-request, which would leak
/// connections - see SDD section 4-B).
/// </summary>
public sealed class PooledTenantDataSourceProviderTests
{
    private static PooledTenantDataSourceProvider CreateSut()
    {
        var credentialOptions = Options.Create(new TenantCredentialOptions
        {
            AllowedHosts = ["localhost"],
            Credentials = new Dictionary<string, TenantCredentialOptions.CredentialEntry>
            {
                ["tenants-cluster"] = new() { Username = "postgres", Password = "postgres" },
            },
        });
        var credentialProvider = new TenantCredentialProvider(credentialOptions);
        var multiTenancyOptions = Options.Create(new MultiTenancyOptions { MaxPoolSizePerTenant = 20 });

        return new PooledTenantDataSourceProvider(credentialProvider, multiTenancyOptions);
    }

    private static TenantInfo CreateTenant(string key, string dbName) => new()
    {
        Id = TenantId.From(Guid.NewGuid()),
        Key = key,
        Name = key,
        PlanCode = "starter",
        Status = TenantStatus.Active,
        Database = new TenantDatabaseDescriptor
        {
            Host = "localhost",
            Port = 5434,
            Database = dbName,
            CredentialRef = "tenants-cluster",
        },
        Features = new HashSet<string>(),
        Quotas = new Dictionary<string, int>(),
    };

    [Fact]
    public void Different_Tenants_Get_Different_Data_Sources()
    {
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");
        var globex = CreateTenant("globex", "tenant_globex");

        var acmeSource = sut.Get(acme);
        var globexSource = sut.Get(globex);

        acmeSource.Should().NotBeSameAs(globexSource);
        acmeSource.ConnectionString.Should().Contain("tenant_acme");
        globexSource.ConnectionString.Should().Contain("tenant_globex");
    }

    [Fact]
    public void Repeated_Lookups_For_The_Same_Tenant_Reuse_The_Cached_Data_Source()
    {
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");

        var first = sut.Get(acme);
        var second = sut.Get(acme);
        var third = sut.Get(acme);

        first.Should().BeSameAs(second);
        second.Should().BeSameAs(third);
    }

    [Fact]
    public void Data_Source_Respects_The_Configured_Max_Pool_Size()
    {
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");

        var dataSource = sut.Get(acme);

        dataSource.ConnectionString.Should().Contain("Maximum Pool Size=20");
    }

    [Fact]
    public void Unknown_Host_Is_Rejected_Before_A_Connection_String_Is_Built()
    {
        using var sut = CreateSut();
        var tenantWithBadHost = CreateTenant("evil", "tenant_evil") with
        {
            Database = new TenantDatabaseDescriptor
            {
                Host = "attacker.example.com",
                Port = 5432,
                Database = "tenant_evil",
                CredentialRef = "tenants-cluster",
            },
        };

        var act = () => sut.Get(tenantWithBadHost);

        act.Should().Throw<InvalidOperationException>().WithMessage("*allowlist*");
    }

    [Fact]
    public void Suspicious_Database_Name_Is_Rejected_Before_A_Connection_String_Is_Built()
    {
        using var sut = CreateSut();
        var tenantWithBadDbName = CreateTenant("evil", "tenant_evil;Options=-c whatever");

        var act = () => sut.Get(tenantWithBadDbName);

        act.Should().Throw<InvalidOperationException>().WithMessage("*DatabaseNamePattern*");
    }

    [Fact]
    public void Descriptor_Change_Swaps_In_A_Fresh_Data_Source()
    {
        // Credential rotation / database move: same TenantId, new coordinates in
        // the catalog. Before the descriptor comparison existed, the first
        // request's coordinates were frozen for the process lifetime.
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");
        var before = sut.Get(acme);

        var moved = acme with
        {
            Database = acme.Database with { Database = "tenant_acme_v2" },
        };
        var after = sut.Get(moved);

        after.Should().NotBeSameAs(before);
        after.ConnectionString.Should().Contain("tenant_acme_v2");
        sut.Get(moved).Should().BeSameAs(after, "the swapped-in source is cached like any other");
    }

    [Fact]
    public void Evicted_Tenant_Gets_A_Fresh_Data_Source_On_Next_Lookup()
    {
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");
        var before = sut.Get(acme);

        sut.Evict(acme.Id);

        sut.Get(acme).Should().NotBeSameAs(before);
    }

    [Fact]
    public async Task Concurrent_First_Lookups_Build_Exactly_One_Data_Source()
    {
        // A bare GetOrAdd(factory) can run the factory on several threads and
        // keep one result - every loser would be a fully constructed, undisposed
        // connection pool. The Lazy entry guarantees a single construction.
        using var sut = CreateSut();
        var acme = CreateTenant("acme", "tenant_acme");
        using var startGate = new ManualResetEventSlim(false);

        var lookups = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            startGate.Wait();
            return sut.Get(acme);
        })).ToArray();

        startGate.Set();
        var sources = await Task.WhenAll(lookups);

        sources.Distinct().Should().HaveCount(1);
    }
}
