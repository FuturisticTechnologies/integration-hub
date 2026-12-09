using Integration.Hub.Api.Application;
using Integration.Hub.Api.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Integration.Hub.Tests;

public class ConnectionCircuitBreakerTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Id = Guid.NewGuid();

    private static ConnectionCircuitBreaker Breaker() => new(Options.Create(new ConnectorOptions
    {
        CircuitBreakerFailureThreshold = 3,
        CircuitBreakerCooldownSeconds = 60,
    }));

    [Fact]
    public void Pauses_after_n_consecutive_failures_then_allows_a_probe_after_cooldown()
    {
        var breaker = Breaker();

        Assert.False(breaker.RecordFailure(Id, Now));
        Assert.False(breaker.RecordFailure(Id, Now));
        Assert.True(breaker.RecordFailure(Id, Now));
        Assert.True(breaker.IsOpen(Id, Now.AddSeconds(30)));
        Assert.Single(breaker.Paused(Now.AddSeconds(30)));

        // Cooldown over: probe allowed, and one more failure re-opens at once.
        Assert.False(breaker.IsOpen(Id, Now.AddSeconds(61)));
        Assert.True(breaker.RecordFailure(Id, Now.AddSeconds(61)));
    }

    [Fact]
    public void Success_resets_the_count()
    {
        var breaker = Breaker();
        breaker.RecordFailure(Id, Now);
        breaker.RecordFailure(Id, Now);
        breaker.RecordSuccess(Id);

        Assert.False(breaker.RecordFailure(Id, Now));
        Assert.False(breaker.IsOpen(Id, Now));
    }
}
