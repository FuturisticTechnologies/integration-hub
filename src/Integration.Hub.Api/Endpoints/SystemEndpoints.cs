// ---------------------------------------------------------------------------
// Liveness, readiness and meta - same contract as the Python service and the
// RTI service, so one probe configuration works across the whole platform.
// ---------------------------------------------------------------------------
using Integration.Hub.Api.Application;
using Integration.Hub.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payroll.Platform;

namespace Integration.Hub.Api.Endpoints;

public static class SystemEndpoints
{
    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1").WithTags("system").AllowAnonymous();

        group.MapGet("/health", (IHostEnvironment env) => Results.Ok(new
        {
            status = "ok",
            service = ServiceInfo.Name,
            version = ServiceInfo.Version,
            environment = env.EnvironmentName.ToLowerInvariant(),
        }))
        .WithName("Health")
        .WithSummary("Liveness probe. Does not touch external services.");

        group.MapGet("/health/ready", async (IntegrationDbContext db, CancellationToken ct) =>
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
            }
            catch (Exception)
            {
                return ProblemWriter.Problem(
                    StatusCodes.Status503ServiceUnavailable, "Database is not reachable");
            }

            return Results.Ok(new { status = "ready", database = "ok" });
        })
        .WithName("Readiness")
        .WithSummary("Readiness probe. Returns 503 when the database is unreachable.");

        group.MapGet("/meta", (IHostEnvironment env, IOptions<ConnectorOptions> connectors, ConnectionCircuitBreaker breaker) => Results.Ok(new
        {
            service = ServiceInfo.Name,
            version = ServiceInfo.Version,
            environment = env.EnvironmentName.ToLowerInvariant(),
            purpose = "Outbound and inbound integration with external HRMS and accounting platforms.",
            dispatcher = new
            {
                intervalSeconds = connectors.Value.DispatchIntervalSeconds,
                batchSize = connectors.Value.DispatchBatchSize,
                maxParallelConnections = connectors.Value.DispatchMaxParallelConnections,
                // Connections the circuit breaker has paused right now.
                pausedConnectionCount = breaker.Paused(DateTimeOffset.UtcNow).Count,
                pausedConnections = breaker.Paused(DateTimeOffset.UtcNow),
                maxAttempts = Domain.DeliveryPolicy.MaxAttempts,
                // Visible so an operator can tell whether deliveries are real.
                simulateWhenUnconfigured = connectors.Value.SimulateWhenUnconfigured,
            },
        }))
        .WithName("Meta")
        .WithSummary("Service identity and dispatcher configuration.");

        return app;
    }
}

public static class ServiceInfo
{
    public const string Name = "integration-hub";
    public const string Version = "0.1.0";
}
