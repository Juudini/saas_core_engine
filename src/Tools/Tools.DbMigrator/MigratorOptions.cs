namespace Tools.DbMigrator;

/// <summary>
/// Command-line options for Tools.DbMigrator.
///  --dry-run              Report pending migrations per tenant without applying them.
///  --tenant &lt;key&gt;         Restrict to a single tenant by its catalog key.
///  --parallelism &lt;n&gt;      Max concurrent tenant migrations (default 4).
///  --lock-timeout &lt;s&gt;     Seconds to wait for another migrator's advisory lock (default 30).
///  --command-timeout &lt;s&gt;  Seconds a single migration statement may run (default 300).
///
/// Credentials are NOT accepted here. They are resolved through the same
/// TenantCredentials configuration the API uses (environment variables, user
/// secrets, or a secret store), so this tool cannot connect to a host the API
/// would refuse - and a password never appears in shell history or `ps` output.
/// </summary>
internal sealed class MigratorOptions
{
    public bool DryRun { get; private init; }

    public string? TenantKey { get; private init; }

    public int Parallelism { get; private init; } = 4;

    public TimeSpan LockTimeout { get; private init; } = TimeSpan.FromSeconds(30);

    public TimeSpan CommandTimeout { get; private init; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// Parses argv, rejecting anything unrecognized. Silently ignoring unknown
    /// flags meant a typo like "--dry-runn" performed a REAL migration of every
    /// tenant while the operator believed they were doing a dry run.
    /// </summary>
    public static MigratorOptions Parse(string[] args)
    {
        var dryRun = false;
        string? tenantKey = null;
        var parallelism = 4;
        var lockTimeout = TimeSpan.FromSeconds(30);
        var commandTimeout = TimeSpan.FromSeconds(300);

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--tenant":
                    tenantKey = RequireValue(args, ref i);
                    break;
                case "--parallelism":
                    parallelism = Math.Max(1, RequireInt(args, ref i));
                    break;
                case "--lock-timeout":
                    lockTimeout = TimeSpan.FromSeconds(Math.Max(1, RequireInt(args, ref i)));
                    break;
                case "--command-timeout":
                    commandTimeout = TimeSpan.FromSeconds(Math.Max(1, RequireInt(args, ref i)));
                    break;
                default:
                    // Configuration providers also read argv (ConnectionStrings, ...),
                    // so key=value and --key value pairs bound by IConfiguration are
                    // not errors - only unknown dash-prefixed switches are.
                    if (args[i].StartsWith('-') && !args[i].Contains('=', StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"Unknown option '{args[i]}'. Run with no arguments to migrate every active tenant, " +
                            "or see MigratorOptions for the supported switches.");
                    }

                    break;
            }
        }

        return new MigratorOptions
        {
            DryRun = dryRun,
            TenantKey = tenantKey,
            Parallelism = parallelism,
            LockTimeout = lockTimeout,
            CommandTimeout = commandTimeout,
        };
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Option '{args[index]}' requires a value.");
        }

        return args[++index];
    }

    private static int RequireInt(string[] args, ref int index)
    {
        var raw = RequireValue(args, ref index);
        return int.TryParse(raw, out var value)
            ? value
            : throw new ArgumentException($"Option '{args[index - 1]}' requires an integer value, got '{raw}'.");
    }
}
