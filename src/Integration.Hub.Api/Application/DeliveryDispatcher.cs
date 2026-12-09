// ---------------------------------------------------------------------------
// Outbox dispatcher.
//
// Polls for due events and delivers them, with exponential backoff and a hard
// attempt ceiling. Runs across all tenants, so it authenticates to Postgres as a
// superuser session rather than a tenant session - that is the one place in
// either service where the RLS tenant predicate is deliberately bypassed, and it
// is a background job with no request principal, not a user-facing path.
//
// Claiming uses a conditional UPDATE and checks rows-affected, so two instances
// of this service cannot deliver the same event twice.
// ---------------------------------------------------------------------------
using Integration.Hub.Api.Domain;
using Integration.Hub.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payroll.Platform;

namespace Integration.Hub.Api.Application;

public sealed class DeliveryDispatcher(
    IServiceProvider services,
    IOptions<ConnectorOptions> options,
    ILogger<DeliveryDispatcher> logger) : BackgroundService
{
    private readonly ConnectorOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _options.DispatchIntervalSeconds));
        logger.LogInformation("dispatcher.started {IntervalSeconds}", interval.TotalSeconds);

        // Let the app finish starting (and migrations finish) before the first tick.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delivered = await DispatchDueAsync(stoppingToken);
                if (delivered > 0)
                {
                    logger.LogInformation("dispatcher.tick_complete {Processed}", delivered);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let one bad tick kill the dispatcher - the queue would
                // silently stop draining and nothing would say so.
                logger.LogError(ex, "dispatcher.tick_failed");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("dispatcher.stopped");
    }

    internal async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
        var connectors = scope.ServiceProvider.GetRequiredService<IConnectorFactory>();

        // Background work spans tenants: superuser session, filters suppressed.
        await TenantSession.ApplyAsync(db, Guid.Empty, isSuperuser: true, ct);
        db.SuppressTenantFilter = true;

        var now = DateTimeOffset.UtcNow;

        var due = await db.Events.AsNoTracking()
            .Where(e => (e.Status == EventStatus.Pending || e.Status == EventStatus.Failed)
                        && (e.NextAttemptAt == null || e.NextAttemptAt <= now))
            .OrderBy(e => e.NextAttemptAt)
            .Take(Math.Max(1, _options.DispatchBatchSize))
            .Select(e => e.Id)
            .ToListAsync(ct);

        var processed = 0;

        foreach (var eventId in due)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (!await TryClaimAsync(db, eventId, ct))
            {
                continue; // another instance got there first
            }

            await DeliverClaimedAsync(db, connectors, eventId, ct);
            processed++;
        }

        return processed;
    }

    /// <summary>
    /// Conditional claim. Rows-affected of 1 means we own this event; 0 means
    /// another dispatcher instance claimed it between our read and our write.
    /// </summary>
    private static async Task<bool> TryClaimAsync(
        IntegrationDbContext db, Guid eventId, CancellationToken ct)
    {
        // $$ so {{...}} interpolates and the single-braced {0} stays a literal
        // ADO.NET parameter placeholder.
        var affected = await db.Database.ExecuteSqlRawAsync(
            $$"""
              UPDATE {{IntegrationDbContext.Schema}}.integration_events
              SET status = 'Delivering', updated_at = now()
              WHERE id = {0} AND status IN ('Pending', 'Failed')
              """,
            [eventId], ct);

        return affected == 1;
    }

    private async Task DeliverClaimedAsync(
        IntegrationDbContext db, IConnectorFactory connectors, Guid eventId, CancellationToken ct)
    {
        var evt = await db.Events.FirstOrDefaultAsync(e => e.Id == eventId, ct);
        if (evt is null)
        {
            return;
        }

        var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == evt.ConnectionId, ct);

        if (connection is null || connection.Status == ConnectionStatus.Disabled)
        {
            Finalise(db, evt, EventStatus.Abandoned, attemptNumber: evt.Attempts + 1,
                new DeliveryResult(false, null,
                    "Connection is missing or disabled; not retrying.", 0));
            await db.SaveChangesAsync(ct);
            return;
        }

        evt.Attempts += 1;
        var result = await connectors.For(connection).DeliverAsync(connection, evt, ct);

        if (result.Succeeded)
        {
            evt.DeliveredAt = DateTimeOffset.UtcNow;
            evt.LastError = null;
            evt.NextAttemptAt = null;
            Finalise(db, evt, EventStatus.Delivered, evt.Attempts, result);
        }
        else if (result.IsPermanent)
        {
            // The payload is wrong. Retrying it unchanged wastes attempts and
            // delays the operator finding out, so stop now.
            evt.LastError = result.Detail;
            evt.NextAttemptAt = null;
            Finalise(db, evt, EventStatus.Abandoned, evt.Attempts, result);
        }
        else if (DeliveryPolicy.ShouldRetry(evt.Attempts))
        {
            evt.LastError = result.Detail;
            evt.NextAttemptAt = DateTimeOffset.UtcNow.Add(
                DeliveryPolicy.NextDelay(evt.Attempts, result.RetryAfter));
            Finalise(db, evt, EventStatus.Failed, evt.Attempts, result);
        }
        else
        {
            evt.LastError = result.Detail;
            evt.NextAttemptAt = null;
            Finalise(db, evt, EventStatus.Abandoned, evt.Attempts, result);
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation("dispatcher.delivered {EventId} {Status} {Attempts} {DurationMs}",
            evt.Id, evt.Status, evt.Attempts, result.DurationMs);
    }

    /// <summary>Sets the terminal state and appends the delivery attempt together.</summary>
    private static void Finalise(
        IntegrationDbContext db, IntegrationEvent evt, EventStatus status,
        int attemptNumber, DeliveryResult result)
    {
        evt.Status = status;
        evt.UpdatedAt = DateTimeOffset.UtcNow;

        // DeliveryAttempt is append-only for seven years: redact before it is written.
        var detail = SafeDetail(result.Detail);
        if (evt.LastError is not null)
        {
            evt.LastError = detail;
        }

        db.DeliveryAttempts.Add(new DeliveryAttempt
        {
            EventId = evt.Id,
            TenantId = evt.TenantId,
            AttemptNumber = attemptNumber,
            HttpStatusCode = result.HttpStatusCode,
            Succeeded = result.Succeeded,
            Detail = detail,
            DurationMs = result.DurationMs,
        });
    }

    /// <summary>Redacts a vendor response or error (JSON-aware), then truncates it.</summary>
    private static string SafeDetail(string? detail)
    {
        var text = detail?.TrimStart() ?? string.Empty;
        var redacted = text.StartsWith('{') || text.StartsWith('[')
            ? PayloadRedaction.RedactJson(text)
            : PayloadRedaction.RedactText(text);
        return redacted.Length <= 2000 ? redacted : redacted[..2000];
    }
}
