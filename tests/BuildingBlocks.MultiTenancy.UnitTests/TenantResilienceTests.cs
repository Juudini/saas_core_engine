using FluentAssertions;
using Microsoft.Extensions.Options;
using Npgsql;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// Pins the two behaviors that decide whether the per-tenant circuit breaker is a
/// bulkhead or a self-inflicted outage machine:
///  1. Classification - only unavailability (network failures, infra SQLSTATEs,
///     timeouts, open circuits) may feed the breaker or map to 503; statement
///     errors like a unique violation prove the database is UP.
///  2. Pipeline order - the breaker is outermost, so attempt timeouts
///     (TimeoutRejectedException) count as failures and eventually trip it.
/// </summary>
public sealed class TenantDatabaseFailureClassifierTests
{
    private static PostgresException Pg(string sqlState) =>
        new("msg", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("23505")] // unique_violation - a duplicate TaxId insert
    [InlineData("23503")] // foreign_key_violation - deleting a customer with invoices
    [InlineData("42601")] // syntax_error
    [InlineData("40001")] // serialization_failure - retryable, but the DB is up
    public void Statement_Level_Postgres_Errors_Are_Not_Availability_Failures(string sqlState)
    {
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(Pg(sqlState)).Should().BeFalse();
    }

    [Theory]
    [InlineData("08006")] // connection_failure
    [InlineData("53300")] // too_many_connections
    [InlineData("57P01")] // admin_shutdown
    [InlineData("58000")] // system_error
    public void Infrastructure_Level_Postgres_Errors_Are_Availability_Failures(string sqlState)
    {
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(Pg(sqlState)).Should().BeTrue();
    }

    [Fact]
    public void Network_Level_NpgsqlException_Is_An_Availability_Failure()
    {
        var ex = new NpgsqlException("Failed to connect", new IOException("socket closed"));
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(ex).Should().BeTrue();
    }

    [Fact]
    public void Wrapped_Failures_Are_Unwrapped_Through_The_InnerException_Chain()
    {
        // Npgsql.EntityFrameworkCore.PostgreSQL wraps transient failures in
        // InvalidOperationException with the real cause inside - SDD section 8.
        var wrappedOutage = new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.",
            new NpgsqlException("Failed to connect"));
        var wrappedStatementError = new InvalidOperationException(
            "wrapper", Pg("23505"));

        TenantDatabaseFailureClassifier.IsAvailabilityFailure(wrappedOutage).Should().BeTrue();
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(wrappedStatementError).Should().BeFalse();
    }

    [Fact]
    public void Resilience_And_Explicit_Tenant_Failures_Are_Availability_Failures()
    {
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(new TimeoutRejectedException()).Should().BeTrue();
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(new BrokenCircuitException()).Should().BeTrue();
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(
            new TenantUnavailableException(TenantId.From(Guid.NewGuid()))).Should().BeTrue();
    }

    [Fact]
    public void Unrelated_Exceptions_Are_Not_Availability_Failures()
    {
        TenantDatabaseFailureClassifier.IsAvailabilityFailure(new InvalidOperationException("boom")).Should().BeFalse();
    }
}

public sealed class TenantResiliencePipelineProviderTests
{
    private static TenantResiliencePipelineProvider CreateSut(
        out TenantCircuitStateTracker tracker)
    {
        tracker = new TenantCircuitStateTracker();
        var options = Options.Create(new MultiTenancyOptions
        {
            Resilience = new TenantResilienceOptions
            {
                AttemptTimeout = TimeSpan.FromMilliseconds(50),
                FailureRatio = 0.5,
                MinimumThroughput = 2,
                SamplingDuration = TimeSpan.FromSeconds(5),
                BreakDuration = TimeSpan.FromSeconds(10),
            },
        });
        return new TenantResiliencePipelineProvider(tracker, options);
    }

    [Fact]
    public async Task Attempt_Timeouts_Trip_The_Circuit_Because_The_Breaker_Is_Outermost()
    {
        // Regression guard for the strategy-order bug: with Timeout outermost,
        // TimeoutRejectedException bypassed the breaker entirely and a
        // black-holed tenant database could never trip its circuit.
        var sut = CreateSut(out var tracker);
        var tenantId = TenantId.From(Guid.NewGuid());
        var pipeline = sut.GetFor(tenantId);

        for (var i = 0; i < 2; i++)
        {
            var act = () => pipeline.ExecuteAsync(
                async ct => await Task.Delay(TimeSpan.FromSeconds(10), ct)).AsTask();
            await act.Should().ThrowAsync<TimeoutRejectedException>();
        }

        tracker.GetState(tenantId).Should().Be(TenantCircuitState.Open);

        var failFast = () => pipeline.ExecuteAsync(_ => ValueTask.CompletedTask).AsTask();
        await failFast.Should().ThrowAsync<BrokenCircuitException>(
            "an open circuit must fail fast without executing the callback");
    }

    [Fact]
    public async Task One_Tenants_Open_Circuit_Leaves_Other_Tenants_Untouched()
    {
        var sut = CreateSut(out var tracker);
        var failing = TenantId.From(Guid.NewGuid());
        var healthy = TenantId.From(Guid.NewGuid());

        var failingPipeline = sut.GetFor(failing);
        for (var i = 0; i < 2; i++)
        {
            try
            {
                await failingPipeline.ExecuteAsync(
                    async ct => await Task.Delay(TimeSpan.FromSeconds(10), ct));
            }
            catch (TimeoutRejectedException)
            {
            }
        }

        tracker.GetState(failing).Should().Be(TenantCircuitState.Open);
        tracker.GetState(healthy).Should().Be(TenantCircuitState.Closed);

        var executed = false;
        await sut.GetFor(healthy).ExecuteAsync(_ =>
        {
            executed = true;
            return ValueTask.CompletedTask;
        });
        executed.Should().BeTrue("the failing tenant's circuit is its own, never shared");
    }
}
