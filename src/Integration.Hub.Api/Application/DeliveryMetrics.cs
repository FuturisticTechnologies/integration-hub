// ---------------------------------------------------------------------------
// Delivery health summary, per connection.
//
// The dispatcher already logs every attempt and the attempts table already
// records them. Neither answers the question the payroll team actually asks,
// which is "is this integration working?" - and answering it by reading the
// attempts table means knowing that Abandoned is terminal, that a Pending event
// with a NextAttemptAt in the past is overdue rather than merely waiting, and
// that a high attempt count on a delivered event is still a problem.
//
// So it is computed in one place, with the judgement calls stated, rather than
// re-derived slightly differently by the API, the UI and whoever is on call.
//
// Pure functions over already-loaded events: no queries here, so it is testable
// without a database and cannot accidentally become an N+1.
// ---------------------------------------------------------------------------
namespace Integration.Hub.Api.Application;

using Integration.Hub.Api.Domain;

/// <summary>Overall health of one connection's outbox.</summary>
public enum DeliveryHealth
{
    /// <summary>Nothing queued and nothing abandoned.</summary>
    Idle,

    /// <summary>Delivering normally.</summary>
    Healthy,

    /// <summary>Retrying, or a backlog is building. Worth watching.</summary>
    Degraded,

    /// <summary>Events have been abandoned, or the backlog is overdue.</summary>
    Failing,
}

/// <summary>Point-in-time delivery summary for one connection.</summary>
public sealed record DeliverySummary(
    Guid ConnectionId,
    int Pending,
    int Delivered,
    int Failed,
    int Abandoned,
    int Overdue,
    DateTimeOffset? OldestPendingAt,
    int MaxAttemptsSeen)
{
    public int Total => Pending + Delivered + Failed + Abandoned;

    /// <summary>
    /// Delivered as a fraction of everything that reached a terminal state.
    /// Events still in flight are excluded - counting them as failures would
    /// make a healthy connection look broken the moment it got busy.
    /// </summary>
    public double SuccessRate
    {
        get
        {
            var terminal = Delivered + Abandoned;
            return terminal == 0 ? 1.0 : (double)Delivered / terminal;
        }
    }

    public TimeSpan? OldestPendingAge(DateTimeOffset now) =>
        OldestPendingAt is null ? null : now - OldestPendingAt.Value;

    public DeliveryHealth Health(DateTimeOffset now)
    {
        if (Abandoned > 0 || Overdue > 0)
        {
            return DeliveryHealth.Failing;
        }

        if (Total == 0 || (Pending == 0 && Failed == 0))
        {
            return Delivered == 0 ? DeliveryHealth.Idle : DeliveryHealth.Healthy;
        }

        // A retry in progress is normal. A backlog older than the longest
        // backoff means retries are not clearing it.
        var stale = OldestPendingAge(now) > DeliveryMetrics.BacklogTolerance;
        return Failed > 0 || stale ? DeliveryHealth.Degraded : DeliveryHealth.Healthy;
    }
}

public static class DeliveryMetrics
{
    /// <summary>
    /// How long a pending event may sit before the backlog counts as stale.
    /// Twice the maximum backoff: one full cycle can legitimately elapse
    /// without delivery, two means retries are not winning.
    /// </summary>
    public static readonly TimeSpan BacklogTolerance = TimeSpan.FromMinutes(60);

    /// <summary>Summarise one connection's events.</summary>
    public static DeliverySummary Summarise(
        Guid connectionId,
        IEnumerable<IntegrationEvent> events,
        DateTimeOffset now)
    {
        var pending = 0;
        var delivered = 0;
        var failed = 0;
        var abandoned = 0;
        var overdue = 0;
        var maxAttempts = 0;
        DateTimeOffset? oldestPending = null;

        foreach (var evt in events)
        {
            if (evt.ConnectionId != connectionId)
            {
                continue;
            }

            maxAttempts = Math.Max(maxAttempts, evt.Attempts);

            if (evt.Status == EventStatus.Delivered)
            {
                delivered++;
                continue;
            }

            if (evt.Status == EventStatus.Abandoned)
            {
                abandoned++;
                continue;
            }

            // Pending and Failed are both still in flight: Failed just means the
            // last attempt did not land, and the dispatcher will pick it up again.
            if (evt.Status == EventStatus.Failed)
            {
                failed++;
            }
            else
            {
                pending++;
            }

            if (evt.CreatedAt < (oldestPending ?? DateTimeOffset.MaxValue))
            {
                oldestPending = evt.CreatedAt;
            }

            // Due in the past and still not delivered.
            if (evt.NextAttemptAt is { } next && next < now)
            {
                overdue++;
            }
        }

        return new DeliverySummary(
            ConnectionId: connectionId,
            Pending: pending,
            Delivered: delivered,
            Failed: failed,
            Abandoned: abandoned,
            Overdue: overdue,
            OldestPendingAt: oldestPending,
            MaxAttemptsSeen: maxAttempts);
    }

    /// <summary>Summarise every connection present in the event set.</summary>
    public static IReadOnlyList<DeliverySummary> SummariseAll(
        IEnumerable<IntegrationEvent> events,
        DateTimeOffset now)
    {
        var materialised = events as IReadOnlyList<IntegrationEvent> ?? events.ToList();

        return materialised
            .Select(e => e.ConnectionId)
            .Distinct()
            .OrderBy(id => id)
            .Select(id => Summarise(id, materialised, now))
            .ToList();
    }

    /// <summary>
    /// How close an event is to being abandoned, as a fraction. Used to warn
    /// before the outbox gives up rather than after.
    /// </summary>
    public static double ExhaustionRatio(int attempts) =>
        DeliveryPolicy.MaxAttempts == 0
            ? 1.0
            : Math.Clamp((double)attempts / DeliveryPolicy.MaxAttempts, 0.0, 1.0);
}
