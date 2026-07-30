using Catalog.Admin.Domain;
using Microsoft.EntityFrameworkCore;

namespace Catalog.Admin.Infrastructure;

/// <summary>
/// Idempotent seed data for local development: 3 plans and 2 tenants
/// (acme -> Starter, globex -> Pro). Safe to call multiple times against
/// the same database.
/// </summary>
public static class CatalogSeeder
{
    public static async Task SeedAsync(CatalogDbContext db, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;

        var starter = await GetOrAddPlanAsync(db, "starter", "Starter", 29.00m, now, cancellationToken);
        var pro = await GetOrAddPlanAsync(db, "pro", "Pro", 99.00m, now, cancellationToken);
        var enterprise = await GetOrAddPlanAsync(db, "enterprise", "Enterprise", 299.00m, now, cancellationToken);

        await EnsureFeatureAsync(db, starter.Id, "invoices.read", cancellationToken);
        await EnsureFeatureAsync(db, starter.Id, "invoices.write", cancellationToken);

        await EnsureFeatureAsync(db, pro.Id, "invoices.read", cancellationToken);
        await EnsureFeatureAsync(db, pro.Id, "invoices.write", cancellationToken);
        await EnsureFeatureAsync(db, pro.Id, "invoices.export.pdf", cancellationToken);

        await EnsureFeatureAsync(db, enterprise.Id, "invoices.read", cancellationToken);
        await EnsureFeatureAsync(db, enterprise.Id, "invoices.write", cancellationToken);
        await EnsureFeatureAsync(db, enterprise.Id, "invoices.export.pdf", cancellationToken);

        await EnsureQuotaAsync(db, starter.Id, "invoices.per_month", 50, cancellationToken);
        await EnsureQuotaAsync(db, pro.Id, "invoices.per_month", 1000, cancellationToken);
        await EnsureQuotaAsync(db, enterprise.Id, "invoices.per_month", -1, cancellationToken);

        await GetOrAddTenantAsync(
            db,
            key: "acme",
            name: "Acme Corp",
            planId: starter.Id,
            dbHost: "localhost",
            dbPort: 5434,
            dbName: "tenant_acme",
            credentialRef: "tenants-cluster",
            now,
            cancellationToken);

        await GetOrAddTenantAsync(
            db,
            key: "globex",
            name: "Globex Inc",
            planId: pro.Id,
            dbHost: "localhost",
            dbPort: 5434,
            dbName: "tenant_globex",
            credentialRef: "tenants-cluster",
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<Plan> GetOrAddPlanAsync(
        CatalogDbContext db,
        string code,
        string name,
        decimal monthlyPrice,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await db.Plans.FirstOrDefaultAsync(p => p.Code == code, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var plan = new Plan
        {
            Code = code,
            Name = name,
            MonthlyPrice = monthlyPrice,
            IsActive = true,
            CreatedAt = now,
        };
        db.Plans.Add(plan);
        await db.SaveChangesAsync(cancellationToken);
        return plan;
    }

    private static async Task EnsureFeatureAsync(
        CatalogDbContext db,
        int planId,
        string featureKey,
        CancellationToken cancellationToken)
    {
        var exists = await db.PlanFeatures.AnyAsync(
            f => f.PlanId == planId && f.FeatureKey == featureKey, cancellationToken);
        if (exists)
        {
            return;
        }

        db.PlanFeatures.Add(new PlanFeature { PlanId = planId, FeatureKey = featureKey, IsEnabled = true });
    }

    private static async Task EnsureQuotaAsync(
        CatalogDbContext db,
        int planId,
        string quotaKey,
        int limitValue,
        CancellationToken cancellationToken)
    {
        var exists = await db.PlanQuotas.AnyAsync(
            q => q.PlanId == planId && q.QuotaKey == quotaKey, cancellationToken);
        if (exists)
        {
            return;
        }

        db.PlanQuotas.Add(new PlanQuota { PlanId = planId, QuotaKey = quotaKey, LimitValue = limitValue });
    }

    private static async Task<Tenant> GetOrAddTenantAsync(
        CatalogDbContext db,
        string key,
        string name,
        int planId,
        string dbHost,
        int dbPort,
        string dbName,
        string credentialRef,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await db.Tenants.FirstOrDefaultAsync(t => t.Key == key, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            Key = key,
            Name = name,
            PlanId = planId,
            Status = TenantStatus.Active,
            DbHost = dbHost,
            DbPort = dbPort,
            DbName = dbName,
            CredentialRef = credentialRef,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(cancellationToken);
        return tenant;
    }
}
