// ---------------------------------------------------------------------------
// Integration API surface. Path-versioned at /api/v1, permission-gated per
// operation, and honouring Idempotency-Key on creates - the same conventions as
// the payroll API in docs/06-api-design.md.
// ---------------------------------------------------------------------------
using Integration.Hub.Api.Application;
using Integration.Hub.Api.Infrastructure;
using Payroll.Platform;

namespace Integration.Hub.Api.Endpoints;

public static class IntegrationEndpoints
{
    public const string ReadPolicy = "integrations:read";
    public const string ManagePolicy = "integrations:manage";

    public static IEndpointRouteBuilder MapIntegrationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations").WithTags("integrations").RequireAuthorization();

        // --- Connections ----------------------------------------------------

        group.MapGet("/connections", async (IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.ListConnectionsAsync(ct)))
            .RequireAuthorization(ReadPolicy)
            .WithName("ListConnections")
            .WithSummary("Registered HRMS and accounting connections for the current tenant.");

        group.MapPost("/connections", async (
                CreateConnectionRequest request,
                HttpContext http,
                IntegrationService service,
                IntegrationDbContext db,
                IdempotencyStore idempotency,
                TenantContext tenant,
                CancellationToken ct) =>
            {
                var replay = await idempotency.TryReplayAsync(db, http.Request, tenant.TenantId, request, ct);
                if (replay is not null)
                {
                    return Results.Content(replay.Body, "application/json", statusCode: replay.StatusCode);
                }

                var result = await service.CreateConnectionAsync(request, ct);

                await idempotency.RecordAsync(
                    db, http.Request, tenant.TenantId, request, StatusCodes.Status201Created, result, ct);

                return Results.Created($"/api/v1/integrations/connections/{result.Id}", result);
            })
            .RequireAuthorization(ManagePolicy)
            .WithName("CreateConnection")
            .WithSummary("Register a connection. Stores a credential reference, never the secret.");

        group.MapGet("/connections/{id:guid}", async (
                Guid id, IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.GetConnectionAsync(id, ct)))
            .RequireAuthorization(ReadPolicy)
            .WithName("GetConnection");

        group.MapMethods("/connections/{id:guid}", ["PATCH"], async (
                Guid id,
                UpdateConnectionRequest request,
                HttpContext http,
                IntegrationService service,
                IntegrationDbContext db,
                IdempotencyStore idempotency,
                TenantContext tenant,
                CancellationToken ct) =>
                await Idempotent(http, db, idempotency, tenant, request, ct,
                    () => service.UpdateConnectionAsync(id, request, ct)))
            .RequireAuthorization(ManagePolicy)
            .WithName("UpdateConnection")
            .WithSummary("Change display name, base URL, credential reference or settings.");

        group.MapPost("/connections/{id:guid}/disable", async (
                Guid id,
                HttpContext http,
                IntegrationService service,
                IntegrationDbContext db,
                IdempotencyStore idempotency,
                TenantContext tenant,
                CancellationToken ct) =>
                await Idempotent(http, db, idempotency, tenant, new { }, ct,
                    () => service.DisableConnectionAsync(id, ct)))
            .RequireAuthorization(ManagePolicy)
            .WithName("DisableConnection")
            .WithSummary("Stop new events and abandon pending ones, recording the reason.");

        group.MapPost("/connections/{id:guid}/enable", async (
                Guid id,
                HttpContext http,
                IntegrationService service,
                IntegrationDbContext db,
                IdempotencyStore idempotency,
                TenantContext tenant,
                CancellationToken ct) =>
                await Idempotent(http, db, idempotency, tenant, new { }, ct,
                    () => service.EnableConnectionAsync(id, ct)))
            .RequireAuthorization(ManagePolicy)
            .WithName("EnableConnection")
            .WithSummary("Re-enable a disabled connection. Abandoned events are not resurrected.");

        group.MapPost("/connections/{id:guid}/test", async (
                Guid id, IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.TestConnectionAsync(id, ct)))
            .RequireAuthorization(ManagePolicy)
            .WithName("TestConnection")
            .WithSummary("Probe the remote system and record the outcome on the connection.");

        // --- Events ---------------------------------------------------------

        group.MapPost("/events", async (
                EnqueueEventRequest request,
                HttpContext http,
                IntegrationService service,
                IntegrationDbContext db,
                IdempotencyStore idempotency,
                TenantContext tenant,
                CancellationToken ct) =>
            {
                var replay = await idempotency.TryReplayAsync(db, http.Request, tenant.TenantId, request, ct);
                if (replay is not null)
                {
                    return Results.Content(replay.Body, "application/json", statusCode: replay.StatusCode);
                }

                var result = await service.EnqueueAsync(request, ct);

                await idempotency.RecordAsync(
                    db, http.Request, tenant.TenantId, request, StatusCodes.Status202Accepted, result, ct);

                // 202: recorded, not yet delivered. Delivery is the dispatcher's job.
                return Results.Accepted($"/api/v1/integrations/events/{result.Id}", result);
            })
            .RequireAuthorization(ManagePolicy)
            .WithName("EnqueueEvent")
            .WithSummary("Enqueue an outbound event. Returns immediately; delivery is asynchronous.");

        group.MapGet("/events", async (
                IntegrationService service,
                CancellationToken ct,
                Guid? connectionId = null,
                string? status = null,
                string? eventType = null,
                string? dedupeKey = null,
                DateTimeOffset? from = null,
                DateTimeOffset? to = null,
                string? cursor = null,
                int? limit = null) =>
                Results.Ok(await service.ListEventsAsync(
                    connectionId, status, eventType, dedupeKey, from, to, cursor, limit, ct)))
            .RequireAuthorization(ReadPolicy)
            .WithName("ListEvents")
            .WithSummary("Events newest first, cursor-paginated.")
            .WithDescription(
                "Filters: connectionId, status, eventType, dedupeKey (exact), from/to (createdAt, inclusive). " +
                "limit is 1-200 (default 50). The response is { items, nextCursor }; pass nextCursor back as " +
                "'cursor' for the next page. nextCursor is null on the last page. Pages stay stable while new " +
                "events arrive because the cursor anchors on the last row returned.");

        group.MapGet("/events/{id:guid}", async (
                Guid id, IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.GetEventAsync(id, ct)))
            .RequireAuthorization(ReadPolicy)
            .WithName("GetEvent");

        group.MapGet("/events/{id:guid}/attempts", async (
                Guid id, IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.GetAttemptsAsync(id, ct)))
            .RequireAuthorization(ReadPolicy)
            .WithName("GetEventAttempts")
            .WithSummary("Append-only record of every delivery attempt and what the remote said.");

        group.MapPost("/events/{id:guid}/replay", async (
                Guid id, IntegrationService service, CancellationToken ct) =>
                Results.Ok(await service.ReplayAsync(id, ct)))
            .RequireAuthorization(ManagePolicy)
            .WithName("ReplayEvent")
            .WithSummary("Reset a failed or abandoned event and re-queue it.");

        return app;
    }

    /// <summary>Idempotency-Key handling shared by the connection change endpoints.</summary>
    private static async Task<IResult> Idempotent(
        HttpContext http, IntegrationDbContext db, IdempotencyStore idempotency, TenantContext tenant,
        object payload, CancellationToken ct, Func<Task<ConnectionResponse>> action)
    {
        var replay = await idempotency.TryReplayAsync(db, http.Request, tenant.TenantId, payload, ct);
        if (replay is not null)
        {
            return Results.Content(replay.Body, "application/json", statusCode: replay.StatusCode);
        }

        var result = await action();

        await idempotency.RecordAsync(
            db, http.Request, tenant.TenantId, payload, StatusCodes.Status200OK, result, ct);

        return Results.Ok(result);
    }
}
