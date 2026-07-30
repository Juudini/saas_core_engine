using Catalog.Admin.Domain;
using Microsoft.EntityFrameworkCore;

namespace Catalog.Admin.Infrastructure;

/// <summary>
/// EF Core context for the central catalog database ("saas_catalog"). This is the
/// only database the operator of the SaaS ever queries directly - tenant databases
/// are opaque to it beyond host/port/name/credential-ref.
/// </summary>
public sealed class CatalogDbContext : DbContext
{
    public CatalogDbContext(DbContextOptions<CatalogDbContext> options) : base(options)
    {
    }

    public DbSet<Plan> Plans => Set<Plan>();

    public DbSet<PlanFeature> PlanFeatures => Set<PlanFeature>();

    public DbSet<PlanQuota> PlanQuotas => Set<PlanQuota>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<TenantMigrationHistory> TenantMigrationHistories => Set<TenantMigrationHistory>();

    public DbSet<TenantEvent> TenantEvents => Set<TenantEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("citext");

        modelBuilder.Entity<Plan>(plan =>
        {
            plan.ToTable("plans");
            plan.HasKey(p => p.Id);
            plan.Property(p => p.Id).UseIdentityAlwaysColumn();
            plan.Property(p => p.Code).HasMaxLength(64).IsRequired();
            plan.HasIndex(p => p.Code).IsUnique();
            plan.Property(p => p.Name).HasMaxLength(128).IsRequired();
            plan.Property(p => p.MonthlyPrice).HasColumnType("numeric(18,2)");
        });

        modelBuilder.Entity<PlanFeature>(feature =>
        {
            feature.ToTable("plan_features");
            feature.HasKey(f => new { f.PlanId, f.FeatureKey });
            feature.Property(f => f.FeatureKey).HasMaxLength(128).IsRequired();
            feature.HasOne(f => f.Plan)
                .WithMany(p => p.Features)
                .HasForeignKey(f => f.PlanId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlanQuota>(quota =>
        {
            quota.ToTable("plan_quotas");
            quota.HasKey(q => new { q.PlanId, q.QuotaKey });
            quota.Property(q => q.QuotaKey).HasMaxLength(128).IsRequired();
            quota.HasOne(q => q.Plan)
                .WithMany(p => p.Quotas)
                .HasForeignKey(q => q.PlanId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Tenant>(tenant =>
        {
            tenant.ToTable("tenants");
            tenant.HasKey(t => t.Id);
            tenant.Property(t => t.Key).HasColumnType("citext").HasMaxLength(64).IsRequired();
            tenant.HasIndex(t => t.Key).IsUnique();
            tenant.Property(t => t.Name).HasMaxLength(256).IsRequired();
            tenant.Property(t => t.Status)
                .HasConversion<string>()
                .HasMaxLength(32);
            tenant.Property(t => t.DbHost).HasMaxLength(256).IsRequired();
            tenant.Property(t => t.DbName).HasMaxLength(128).IsRequired();
            // Two tenants pointing at the same physical database would be a silent
            // data leak - the unique constraint makes that impossible by construction.
            tenant.HasIndex(t => t.DbName).IsUnique();
            tenant.Property(t => t.CredentialRef).HasMaxLength(128).IsRequired();
            tenant.Property(t => t.SchemaVersion).HasMaxLength(64);

            // Partial index for the migrator's sweep over active tenants only.
            // The filter references the physical column name; since this model
            // does not use snake_case naming, EF creates "Status" (PascalCase) as
            // the actual column, which requires double-quoting in raw SQL.
            tenant.HasIndex(t => t.Status)
                .HasDatabaseName("ix_tenants_status_active")
                .HasFilter("\"Status\" = 'Active'");

            tenant.HasOne(t => t.Plan)
                .WithMany(p => p.Tenants)
                .HasForeignKey(t => t.PlanId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TenantMigrationHistory>(history =>
        {
            history.ToTable("tenant_migration_history");
            history.HasKey(h => h.Id);
            history.Property(h => h.Id).UseIdentityAlwaysColumn();
            history.Property(h => h.MigrationId).HasMaxLength(256).IsRequired();
            history.Property(h => h.Outcome).HasConversion<string>().HasMaxLength(32);
            history.Property(h => h.ErrorMessage).HasMaxLength(4000);
            history.HasOne(h => h.Tenant)
                .WithMany(t => t.MigrationHistory)
                .HasForeignKey(h => h.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantEvent>(evt =>
        {
            evt.ToTable("tenant_events");
            evt.HasKey(e => e.Id);
            evt.Property(e => e.Id).UseIdentityAlwaysColumn();
            evt.Property(e => e.EventType).HasMaxLength(128).IsRequired();
            evt.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
            evt.HasOne(e => e.Tenant)
                .WithMany(t => t.Events)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
