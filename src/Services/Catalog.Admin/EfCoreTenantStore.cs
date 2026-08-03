using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Catalog.Admin;

/// <summary>
/// ITenantStore implementation backed by CatalogDbContext (L3 in the three-layer
/// cache described in the SDD). This is the only place in the solution that
/// translates catalog domain entities (Tenant, Plan) into the framework-agnostic
/// TenantInfo shape that BuildingBlocks.MultiTenancy understands.
/// </summary>
public sealed class EfCoreTenantStore : ITenantStore
{
    private readonly CatalogDbContext _db;

    public EfCoreTenantStore(CatalogDbContext db)
    {
        _db = db;
    }

    public async Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        var tenant = await _db.Tenants
            .AsNoTracking()
            .Include(t => t.Plan).ThenInclude(p => p.Features)
            .Include(t => t.Plan).ThenInclude(p => p.Quotas)
            .FirstOrDefaultAsync(t => t.Key == key, cancellationToken);

        return tenant is null ? null : ToTenantInfo(tenant);
    }

    public async Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
    {
        var query = _db.Tenants
            .AsNoTracking()
            .Include(t => t.Plan).ThenInclude(p => p.Features)
            .Include(t => t.Plan).ThenInclude(p => p.Quotas)
            .AsQueryable();

        if (status is not null)
        {
            var domainStatus = (Domain.TenantStatus)(int)status.Value;
            query = query.Where(t => t.Status == domainStatus);
        }

        var tenants = await query.ToListAsync(cancellationToken);
        return tenants.Select(ToTenantInfo).ToList();
    }

    private static TenantInfo ToTenantInfo(Domain.Tenant tenant) => new()
    {
        Id = TenantId.From(tenant.Id),
        Key = tenant.Key,
        Name = tenant.Name,
        PlanCode = tenant.Plan.Code,
        Status = (TenantStatus)(int)tenant.Status,
        Database = new TenantDatabaseDescriptor
        {
            Host = tenant.DbHost,
            Port = tenant.DbPort,
            Database = tenant.DbName,
            CredentialRef = tenant.CredentialRef,
        },
        // Case-insensitive on purpose: every other key in the system (tenant key,
        // header name, claim value) compares case-insensitively, and a feature
        // gate that silently fails on "Invoices.Export.Pdf" vs the seeded
        // lowercase key would read as a plan bug, not a typo.
        Features = tenant.Plan.Features
            .Where(f => f.IsEnabled)
            .Select(f => f.FeatureKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase),
        Quotas = tenant.Plan.Quotas.ToDictionary(
            q => q.QuotaKey, q => q.LimitValue, StringComparer.OrdinalIgnoreCase),
    };
}
