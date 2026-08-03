using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SaaS.CoreEngine.Api.Infrastructure;

/// <summary>
/// Turns predictable persistence failures into the status codes clients can act
/// on. Every one of these was previously an unhandled 500: a duplicate customer
/// TaxId, a duplicate product SKU, deleting a customer that still has invoices
/// (the FK is DeleteBehavior.Restrict on purpose), or losing an optimistic
/// concurrency race against the xmin token.
///
/// Registered AFTER TenantUnavailableExceptionHandler so genuine tenant-database
/// outages still win and map to 503 - see TenantDatabaseFailureClassifier for
/// how the two are told apart.
/// </summary>
public sealed class PersistenceExceptionHandler : IExceptionHandler
{
    private const string UniqueViolation = "23505";
    private const string ForeignKeyViolation = "23503";
    private const string CheckViolation = "23514";
    private const string NotNullViolation = "23502";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (statusCode, title, detail) = Classify(exception);
        if (statusCode is null)
        {
            return false;
        }

        httpContext.Response.StatusCode = statusCode.Value;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(new
        {
            type = $"https://httpstatuses.io/{statusCode}",
            title,
            status = statusCode,
            detail,
        }, cancellationToken);

        return true;
    }

    private static (int? StatusCode, string Title, string Detail) Classify(Exception exception)
    {
        if (exception is DbUpdateConcurrencyException)
        {
            return (StatusCodes.Status412PreconditionFailed,
                "The resource was modified by another request.",
                "Re-read the resource and retry the update.");
        }

        var postgres = FindPostgresException(exception);
        return postgres?.SqlState switch
        {
            UniqueViolation => (StatusCodes.Status409Conflict,
                "The request conflicts with an existing resource.",
                DescribeUniqueViolation(postgres)),
            ForeignKeyViolation => (StatusCodes.Status409Conflict,
                "The request conflicts with related data.",
                "A referenced record is missing, or the record is still referenced by other data and cannot be removed."),
            CheckViolation or NotNullViolation => (StatusCodes.Status400BadRequest,
                "The request is invalid.",
                "The submitted values violate a data constraint."),
            _ => (null, string.Empty, string.Empty),
        };
    }

    private static string DescribeUniqueViolation(PostgresException? postgres) =>
        // The constraint name is schema metadata, not tenant data, so naming it
        // helps the caller without leaking anything across the isolation boundary.
        string.IsNullOrWhiteSpace(postgres?.ConstraintName)
            ? "A record with the same unique value already exists."
            : $"A record violating '{postgres.ConstraintName}' already exists.";

    private static PostgresException? FindPostgresException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }
}
