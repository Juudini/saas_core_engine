namespace Tools.DbMigrator;

/// <summary>
/// Command-line options for Tools.DbMigrator.
///  --dry-run              Report pending migrations per tenant without applying them.
///  --tenant &lt;key&gt;         Restrict to a single tenant by its catalog key.
///  --parallelism &lt;n&gt;      Max concurrent tenant migrations (default 4).
///  --tenant-username &lt;u&gt;  Override the tenant database username (else env/default).
///  --tenant-password &lt;p&gt;  Override the tenant database password (else env/default).
/// </summary>
internal sealed class MigratorOptions
{
    public bool DryRun { get; private init; }

    public string? TenantKey { get; private init; }

    public int Parallelism { get; private init; } = 4;

    public string? TenantUsername { get; private init; }

    public string? TenantPassword { get; private init; }

    public static MigratorOptions Parse(string[] args)
    {
        var dryRun = false;
        string? tenantKey = null;
        var parallelism = 4;
        string? tenantUsername = null;
        string? tenantPassword = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--tenant" when i + 1 < args.Length:
                    tenantKey = args[++i];
                    break;
                case "--parallelism" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    parallelism = Math.Max(1, p);
                    i++;
                    break;
                case "--tenant-username" when i + 1 < args.Length:
                    tenantUsername = args[++i];
                    break;
                case "--tenant-password" when i + 1 < args.Length:
                    tenantPassword = args[++i];
                    break;
            }
        }

        return new MigratorOptions
        {
            DryRun = dryRun,
            TenantKey = tenantKey,
            Parallelism = parallelism,
            TenantUsername = tenantUsername,
            TenantPassword = tenantPassword,
        };
    }
}
