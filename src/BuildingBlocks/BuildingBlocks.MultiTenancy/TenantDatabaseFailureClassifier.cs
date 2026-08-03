using Npgsql;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Single authority on the question "does this exception mean the tenant's
/// database is unavailable?" - consumed by both TenantUnavailableExceptionHandler
/// (503 vs. ordinary error mapping) and TenantResilienceConnectionInterceptor
/// (what feeds the per-tenant circuit breaker).
///
/// The distinction matters because PostgresException derives from NpgsqlException:
/// a unique-constraint violation or bad SQL is proof the database is UP and
/// responding, yet a naive "is NpgsqlException" check classifies it as an outage.
/// Before this classifier existed, a handful of ordinary duplicate-key inserts
/// could trip a tenant's circuit breaker and take that tenant offline for the
/// break duration, and the API answered constraint violations with 503+Retry-After,
/// inviting clients to retry requests that can never succeed.
///
/// Walks the InnerException chain because Npgsql.EntityFrameworkCore.PostgreSQL
/// wraps transient failures in InvalidOperationException (and EF in
/// DbUpdateException) with the real cause inside - see SDD section 8.
/// </summary>
public static class TenantDatabaseFailureClassifier
{
    public static bool IsAvailabilityFailure(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            switch (current)
            {
                case TenantUnavailableException or BrokenCircuitException or TimeoutRejectedException or TimeoutException:
                    return true;

                // Capacity, not an outage - but from the caller's side it is the
                // same "this tenant cannot be served right now, retry later"
                // situation, and 503 + Retry-After is the honest answer. Without
                // this it escaped as a bare 500 despite documenting otherwise.
                case TenantConnectionBudgetExceededException:
                    return true;

                // Order matters: PostgresException IS an NpgsqlException, so the
                // server-responded case must be matched first.
                case PostgresException postgres:
                    return IsAvailabilitySqlState(postgres.SqlState);

                // A non-Postgres NpgsqlException means the failure happened below
                // the protocol level (socket, TLS, pool exhaustion, timeout) - the
                // server never answered, so treat it as unavailability.
                case NpgsqlException:
                    return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    /// <summary>
    /// SQLSTATE classes that indicate the server (or the path to it) is in
    /// trouble, as opposed to the statement being wrong: 08 connection exception,
    /// 53 insufficient resources, 57 operator intervention (e.g. 57P01
    /// admin_shutdown), 58 system error. Everything else (23 integrity violation,
    /// 42 syntax/access, 40 transaction rollback, ...) is a healthy database
    /// rejecting a statement.
    /// </summary>
    private static bool IsAvailabilitySqlState(string sqlState) =>
        sqlState.StartsWith("08", StringComparison.Ordinal) ||
        sqlState.StartsWith("53", StringComparison.Ordinal) ||
        sqlState.StartsWith("57", StringComparison.Ordinal) ||
        sqlState.StartsWith("58", StringComparison.Ordinal);
}
