using BuildingBlocks.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Domain;

namespace SaaS.CoreEngine.Api.Infrastructure;

/// <summary>
/// Tenant-scoped DbContext for the billing domain. Extends the framework-agnostic
/// TenantDbContext with the actual business entities - this is the only place in
/// the solution that knows both "resolve per-tenant connection" (from
/// BuildingBlocks.MultiTenancy) and "what an invoice looks like" (domain-specific).
/// No entity here has a TenantId column - isolation is structural, see SDD section 2.
/// </summary>
public sealed class BillingDbContext : TenantDbContext
{
    public BillingDbContext(DbContextOptions<BillingDbContext> options) : base(options)
    {
    }

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Product> Products => Set<Product>();

    public DbSet<Invoice> Invoices => Set<Invoice>();

    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Invoice numbers come from a database sequence, not COUNT()+1: a
        // sequence is race-free under concurrent creates and never re-issues a
        // number after a delete (numbering may have gaps - the acceptable
        // trade-off; duplicate live numbers are not).
        modelBuilder.HasSequence<long>("invoice_number_seq");

        modelBuilder.Entity<Customer>(customer =>
        {
            customer.ToTable("customers");
            customer.HasKey(c => c.Id);
            customer.Property(c => c.Name).HasMaxLength(256).IsRequired();
            customer.Property(c => c.TaxId).HasMaxLength(64).IsRequired();
            customer.HasIndex(c => c.TaxId).IsUnique();
            customer.Property(c => c.Email).HasColumnType("citext").HasMaxLength(256).IsRequired();
            customer.Property(c => c.AddressLine).HasMaxLength(512);
            customer.Property(c => c.City).HasMaxLength(128);
            customer.Property(c => c.CountryCode).HasMaxLength(2);
            // xmin is a PostgreSQL system column that changes on every row update -
            // ideal as a concurrency token with no extra column needed. Modeled as
            // a shadow property rather than UseXminAsConcurrencyToken() (an older
            // Npgsql provider extension not present in this version) - see
            // https://github.com/npgsql/efcore.pg/issues/3270 for the pattern.
            customer.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        });

        modelBuilder.Entity<Product>(product =>
        {
            product.ToTable("products");
            product.HasKey(p => p.Id);
            product.Property(p => p.Sku).HasMaxLength(64).IsRequired();
            product.HasIndex(p => p.Sku).IsUnique();
            product.Property(p => p.Name).HasMaxLength(256).IsRequired();
            product.Property(p => p.UnitPrice).HasColumnType("numeric(18,2)");
            product.Property(p => p.Currency).HasMaxLength(3).IsRequired();
            product.Property(p => p.TaxRate).HasColumnType("numeric(5,4)");
        });

        modelBuilder.Entity<Invoice>(invoice =>
        {
            invoice.ToTable("invoices");
            invoice.HasKey(i => i.Id);
            invoice.Property(i => i.Number).HasMaxLength(64).IsRequired();
            invoice.HasIndex(i => i.Number).IsUnique();
            // IssueDate serves the default list ordering; CreatedAt serves the
            // per-month quota count, which attributes usage by server clock.
            invoice.HasIndex(i => i.IssueDate);
            invoice.HasIndex(i => i.CreatedAt);
            invoice.Property(i => i.Status).HasConversion<string>().HasMaxLength(32);
            invoice.Property(i => i.Currency).HasMaxLength(3).IsRequired();
            invoice.Property(i => i.Subtotal).HasColumnType("numeric(18,2)");
            invoice.Property(i => i.TaxTotal).HasColumnType("numeric(18,2)");
            invoice.Property(i => i.Total).HasColumnType("numeric(18,2)");
            invoice.Property(i => i.Notes).HasMaxLength(2000);
            invoice.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();

            invoice.HasOne(i => i.Customer)
                .WithMany(c => c.Invoices)
                .HasForeignKey(i => i.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InvoiceLineItem>(line =>
        {
            line.ToTable("invoice_line_items");
            line.HasKey(l => l.Id);
            line.Property(l => l.Description).HasMaxLength(512).IsRequired();
            line.Property(l => l.Quantity).HasColumnType("numeric(18,4)");
            line.Property(l => l.UnitPrice).HasColumnType("numeric(18,2)");
            line.Property(l => l.TaxRate).HasColumnType("numeric(5,4)");
            line.Property(l => l.LineTotal).HasColumnType("numeric(18,2)");

            line.HasOne(l => l.Invoice)
                .WithMany(i => i.LineItems)
                .HasForeignKey(l => l.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);

            line.HasOne(l => l.Product)
                .WithMany()
                .HasForeignKey(l => l.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
