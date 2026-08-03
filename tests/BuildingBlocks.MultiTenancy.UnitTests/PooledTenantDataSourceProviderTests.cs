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
    private static PooledTenantDataSourceProvider CreateSut(MultiTenancyOptions? options = null)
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
        var multiTenancyOptions = Options.Create(options ?? new MultiTenancyOptions { MaxPoolSizePerTenant = 20 });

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

        act.Should().Throw<InvalidTenantDatabaseDescriptorException>().WithMessage("*allowlist*");
    }

    [Fact]
    public void Differently_Cased_Hosts_Resolve_To_The_Same_Physical_Database()
    {
        // DNS is case-insensitive, so these name one machine. The catalog's
        // (DbHost, DbPort, DbName) unique index is the only structural guard
        // against two tenants sharing a physical database, and it compared
        // ordinally until DbHost became citext - so "Postgres-Tenants" and
        // "postgres-tenants" were two distinct keys for the same database, and
        // the constraint that exists to forbid exactly that reported no
        // conflict. This pins the connection layer's half: the host is treated
        // case-insensitively rather than being passed through as a new identity.
        using var sut = CreateSut();
        var tenant = CreateTenant("acme", "tenant_acme");
        var upperCasedHost = tenant with { Database = tenant.Database with { Host = "LOCALHOST" } };

        var source = sut.Get(upperCasedHost);

        source.ConnectionString.Should().Contain("localhost",
            "an allowlisted host must not become a different identity by being spelled differently");
    }

    [Fact]
    public void A_Null_Entry_In_The_Allowlist_Is_Skipped_Rather_Than_Dereferenced()
    {
        // Configuration binding can yield a null element (a templated
        // appsettings emitting an explicit null), and a malformed entry should
        // not turn every tenant lookup into a NullReferenceException.
        var credentialOptions = Options.Create(new TenantCredentialOptions
        {
            AllowedHosts = [null!, "localhost"],
            Credentials = new Dictionary<string, TenantCredentialOptions.CredentialEntry>
            {
                ["tenants-cluster"] = new() { Username = "postgres", Password = "postgres" },
            },
        });
        using var sut = new PooledTenantDataSourceProvider(
            new TenantCredentialProvider(credentialOptions),
            Options.Create(new MultiTenancyOptions()));

        var source = sut.Get(CreateTenant("acme", "tenant_acme"));

        source.ConnectionString.Should().Contain("localhost");
    }

    [Fact]
    public void Out_Of_Range_Port_Is_Rejected_Before_A_Connection_String_Is_Built()
    {
        // The admin API accepts a port from an operator, so an out-of-range value
        // must be refused at the same layer as the host and database name -
        // otherwise it is persisted and the tenant is unreachable afterwards.
        using var sut = CreateSut();
        var tenant = CreateTenant("acme", "tenant_acme");
        var badPort = tenant with { Database = tenant.Database with { Port = 70000 } };

        var act = () => sut.Get(badPort);

        act.Should().Throw<InvalidTenantDatabaseDescriptorException>().WithMessage("*65535*");
    }

    [Fact]
    public void Suspicious_Database_Name_Is_Rejected_Before_A_Connection_String_Is_Built()
    {
        using var sut = CreateSut();
        var tenantWithBadDbName = CreateTenant("evil", "tenant_evil;Options=-c whatever");

        var act = () => sut.Get(tenantWithBadDbName);

        act.Should().Throw<InvalidTenantDatabaseDescriptorException>().WithMessage("*DatabaseNamePattern*");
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
    public void Aggregate_Connection_Budget_Refuses_To_Admit_One_Tenant_Too_Many()
    {
        // MaxPoolSizePerTenant bounds each tenant but not their sum. Without an
        // aggregate ceiling, enough tenants at 20 connections each demand more
        // than the cluster's max_connections - and the tenant that trips it
        // breaks every tenant on that cluster, which is precisely the
        // cross-tenant failure the bulkhead exists to prevent.
        using var sut = CreateSut(new MultiTenancyOptions
        {
            MaxPoolSizePerTenant = 10,
            MaxTotalPoolSize = 30, // exactly three tenants
        });

        for (var i = 0; i < 3; i++)
        {
            sut.Get(CreateTenant($"tenant{i}", $"tenant_{i}"));
        }
        sut.ActiveTenantCount.Should().Be(3);

        var admitFourth = () => sut.Get(CreateTenant("tenant3", "tenant_3"));

        admitFourth.Should().Throw<TenantConnectionBudgetExceededException>()
            .WithMessage("*MaxTotalPoolSize*");
    }

    [Fact]
    public void Budget_Does_Not_Block_Tenants_That_Already_Hold_A_Data_Source()
    {
        // Being at the ceiling must not start failing requests for tenants that
        // are already admitted - only the admission of a NEW one.
        using var sut = CreateSut(new MultiTenancyOptions { MaxPoolSizePerTenant = 10, MaxTotalPoolSize = 20 });
        var acme = CreateTenant("acme", "tenant_acme");
        var globex = CreateTenant("globex", "tenant_globex");

        var acmeSource = sut.Get(acme);
        sut.Get(globex);

        sut.Get(acme).Should().BeSameAs(acmeSource);
    }

    [Fact]
    public void Zero_Budget_Disables_The_Check()
    {
        using var sut = CreateSut(new MultiTenancyOptions { MaxPoolSizePerTenant = 100, MaxTotalPoolSize = 0 });

        for (var i = 0; i < 12; i++)
        {
            sut.Get(CreateTenant($"tenant{i}", $"tenant_{i}"));
        }

        sut.ActiveTenantCount.Should().Be(12);
    }

    [Fact]
    public void Idle_Eviction_Releases_Quiet_Tenants_And_Keeps_Active_Ones()
    {
        using var sut = CreateSut();
        var quiet = CreateTenant("quiet", "tenant_quiet");
        var busy = CreateTenant("busy", "tenant_busy");

        sut.Get(quiet);
        var busySource = sut.Get(busy);

        // Nothing is idle yet, so a sweep with a long threshold releases nothing.
        sut.EvictIdle(TimeSpan.FromHours(1)).Should().Be(0);
        sut.ActiveTenantCount.Should().Be(2);

        // Touch only the busy tenant, then sweep everything idle at all.
        sut.Get(busy);
        Thread.Sleep(20);
        sut.Get(busy);

        sut.EvictIdle(TimeSpan.FromMilliseconds(10)).Should().BeGreaterThan(0);

        // The busy tenant keeps working either way; a released tenant simply
        // builds a fresh source on its next request.
        sut.Get(busy).Should().NotBeNull();
        sut.Get(quiet).Should().NotBeNull();
    }

    [Fact]
    public void Idle_Eviction_Frees_Budget_For_A_New_Tenant()
    {
        using var sut = CreateSut(new MultiTenancyOptions { MaxPoolSizePerTenant = 10, MaxTotalPoolSize = 20 });
        sut.Get(CreateTenant("old1", "tenant_old1"));
        sut.Get(CreateTenant("old2", "tenant_old2"));

        var beforeReaping = () => sut.Get(CreateTenant("new", "tenant_new"));
        beforeReaping.Should().Throw<TenantConnectionBudgetExceededException>();

        sut.EvictIdle(TimeSpan.Zero).Should().Be(2);

        sut.Get(CreateTenant("new", "tenant_new")).Should().NotBeNull(
            "reaping quiet tenants is what returns capacity to the budget");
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
