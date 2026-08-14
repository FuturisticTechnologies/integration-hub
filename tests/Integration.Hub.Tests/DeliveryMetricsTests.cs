using Integration.Hub.Api.Application;
using Integration.Hub.Api.Domain;
using Xunit;

namespace Integration.Hub.Tests;

public class DeliveryMetricsTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Connection = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static IntegrationEvent Event(
        EventStatus status,
        int attempts = 0,
        int createdMinutesAgo = 5,
        int? nextAttemptInMinutes = null,
        Guid? connectionId = null) => new()
        {
            TenantId = Guid.NewGuid(),
            ConnectionId = connectionId ?? Connection,
            EventType = "pay_run.committed",
            Status = status,
            Attempts = attempts,
            CreatedAt = Now.AddMinutes(-createdMinutesAgo),
            NextAttemptAt = nextAttemptInMinutes is null
                ? null
                : Now.AddMinutes(nextAttemptInMinutes.Value),
        };

    // ------------------------------------------------------------- counting

    [Fact]
    public void EachStatusIsCountedInItsOwnBucket()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Delivered),
            Event(EventStatus.Pending),
            Event(EventStatus.Failed),
            Event(EventStatus.Abandoned),
        ], Now);

        Assert.Equal(2, summary.Delivered);
        Assert.Equal(1, summary.Pending);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Abandoned);
        Assert.Equal(5, summary.Total);
    }

    [Fact]
    public void EventsForOtherConnectionsAreIgnored()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Delivered, connectionId: Other),
            Event(EventStatus.Abandoned, connectionId: Other),
        ], Now);

        Assert.Equal(1, summary.Delivered);
        Assert.Equal(0, summary.Abandoned);
    }

    [Fact]
    public void AnEmptyOutboxIsIdle()
    {
        var summary = DeliveryMetrics.Summarise(Connection, [], Now);

        Assert.Equal(0, summary.Total);
        Assert.Equal(DeliveryHealth.Idle, summary.Health(Now));
        Assert.Null(summary.OldestPendingAt);
    }

    [Fact]
    public void HighestAttemptCountIsReported()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered, attempts: 1),
            Event(EventStatus.Failed, attempts: 4),
        ], Now);

        Assert.Equal(4, summary.MaxAttemptsSeen);
    }

    // --------------------------------------------------------- success rate

    [Fact]
    public void SuccessRateExcludesEventsStillInFlight()
    {
        // 1 delivered, 1 abandoned, 8 pending. In-flight events must not drag
        // the rate down, or a busy connection looks broken.
        var events = new List<IntegrationEvent>
        {
            Event(EventStatus.Delivered),
            Event(EventStatus.Abandoned),
        };
        for (var i = 0; i < 8; i++)
        {
            events.Add(Event(EventStatus.Pending));
        }

        var summary = DeliveryMetrics.Summarise(Connection, events, Now);

        Assert.Equal(0.5, summary.SuccessRate);
    }

    [Fact]
    public void SuccessRateIsOneWhenNothingHasReachedATerminalState()
    {
        var summary = DeliveryMetrics.Summarise(Connection, [Event(EventStatus.Pending)], Now);

        Assert.Equal(1.0, summary.SuccessRate);
    }

    [Fact]
    public void SuccessRateIsZeroWhenEverythingWasAbandoned()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Abandoned),
            Event(EventStatus.Abandoned),
        ], Now);

        Assert.Equal(0.0, summary.SuccessRate);
    }

    // --------------------------------------------------------------- health

    [Fact]
    public void OnlyDeliveredEventsAreHealthy()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Delivered),
        ], Now);

        Assert.Equal(DeliveryHealth.Healthy, summary.Health(Now));
    }

    [Fact]
    public void AnyAbandonedEventMakesTheConnectionFailing()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Abandoned),
        ], Now);

        Assert.Equal(DeliveryHealth.Failing, summary.Health(Now));
    }

    [Fact]
    public void AnOverdueEventMakesTheConnectionFailing()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Pending, nextAttemptInMinutes: -10),
        ], Now);

        Assert.Equal(1, summary.Overdue);
        Assert.Equal(DeliveryHealth.Failing, summary.Health(Now));
    }

    [Fact]
    public void AnEventWaitingForItsNextAttemptIsNotOverdue()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Failed, nextAttemptInMinutes: 5),
        ], Now);

        Assert.Equal(0, summary.Overdue);
    }

    [Fact]
    public void ARetryInProgressIsDegradedNotFailing()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Failed, attempts: 2, nextAttemptInMinutes: 4),
        ], Now);

        Assert.Equal(DeliveryHealth.Degraded, summary.Health(Now));
    }

    [Fact]
    public void ABacklogOlderThanToleranceIsDegraded()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Pending, createdMinutesAgo: 180, nextAttemptInMinutes: 5),
        ], Now);

        Assert.Equal(DeliveryHealth.Degraded, summary.Health(Now));
    }

    // ------------------------------------------------------------- backlog age

    [Fact]
    public void OldestPendingIsTheEarliestInFlightEvent()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Pending, createdMinutesAgo: 10),
            Event(EventStatus.Failed, createdMinutesAgo: 45),
            Event(EventStatus.Delivered, createdMinutesAgo: 500),
        ], Now);

        Assert.Equal(TimeSpan.FromMinutes(45), summary.OldestPendingAge(Now));
    }

    [Fact]
    public void DeliveredEventsDoNotCountTowardBacklogAge()
    {
        var summary = DeliveryMetrics.Summarise(Connection,
        [
            Event(EventStatus.Delivered, createdMinutesAgo: 5000),
        ], Now);

        Assert.Null(summary.OldestPendingAt);
        Assert.Null(summary.OldestPendingAge(Now));
    }

    // ------------------------------------------------------------- aggregate

    [Fact]
    public void SummariseAllCoversEveryConnectionPresent()
    {
        var summaries = DeliveryMetrics.SummariseAll(
        [
            Event(EventStatus.Delivered),
            Event(EventStatus.Abandoned, connectionId: Other),
        ], Now);

        Assert.Equal(2, summaries.Count);
        Assert.Contains(summaries, s => s.ConnectionId == Connection && s.Delivered == 1);
        Assert.Contains(summaries, s => s.ConnectionId == Other && s.Abandoned == 1);
    }

    [Fact]
    public void SummariseAllOnAnEmptySetReturnsNothing()
    {
        Assert.Empty(DeliveryMetrics.SummariseAll([], Now));
    }

    // ------------------------------------------------------------ exhaustion

    [Fact]
    public void ExhaustionRatioReachesOneAtTheAttemptCeiling()
    {
        Assert.Equal(0.0, DeliveryMetrics.ExhaustionRatio(0));
        Assert.Equal(1.0, DeliveryMetrics.ExhaustionRatio(DeliveryPolicy.MaxAttempts));
    }

    [Fact]
    public void ExhaustionRatioIsClampedBeyondTheCeiling()
    {
        Assert.Equal(1.0, DeliveryMetrics.ExhaustionRatio(DeliveryPolicy.MaxAttempts + 5));
    }
}
