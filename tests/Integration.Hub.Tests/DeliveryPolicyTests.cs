using Integration.Hub.Api.Domain;
using Integration.Hub.Api.Infrastructure;
using Xunit;

namespace Integration.Hub.Tests;

public class DeliveryPolicyTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]   // capped
    [InlineData(50, 30)]  // still capped, never unbounded
    public void Backs_off_exponentially_then_caps(int attempt, double expectedMinutes) =>
        Assert.Equal(expectedMinutes, DeliveryPolicy.BackoffFor(attempt).TotalMinutes);

    [Fact]
    public void Backoff_is_never_negative_or_zero()
    {
        // Attempt 0 should not produce an instant-retry loop.
        foreach (var attempt in new[] { 0, 1, 2, 10 })
        {
            Assert.True(DeliveryPolicy.BackoffFor(attempt) > TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    [InlineData(int.MinValue)]
    public void Treats_a_non_positive_attempt_as_the_first(int attempt)
    {
        // The floor has to hold at the extreme too. Clamping after subtracting
        // would overflow here and return the 30 minute cap - the longest delay
        // for the input most likely to mean "attempt not set".
        Assert.Equal(TimeSpan.FromMinutes(1), DeliveryPolicy.BackoffFor(attempt));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MaxValue - 1)]
    public void Stays_capped_at_the_top_of_the_int_range(int attempt) =>
        Assert.Equal(TimeSpan.FromMinutes(30), DeliveryPolicy.BackoffFor(attempt));

    [Fact]
    public void Backoff_never_decreases_as_attempts_rise()
    {
        var previous = TimeSpan.Zero;
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var delay = DeliveryPolicy.BackoffFor(attempt);
            Assert.True(delay >= previous,
                $"attempt {attempt} backed off less than attempt {attempt - 1}");
            previous = delay;
        }
    }

    [Fact]
    public void Total_wait_across_the_attempt_ceiling_is_just_over_an_hour()
    {
        // 1 + 2 + 4 + 8 + 16 + 30 = 61 minutes. The assertion is really about
        // the upper bound: an event either lands or reaches an operator within
        // about an hour, rather than retrying into the next working day.
        var total = TimeSpan.Zero;
        for (var attempt = 1; attempt <= DeliveryPolicy.MaxAttempts; attempt++)
        {
            total += DeliveryPolicy.BackoffFor(attempt);
        }

        Assert.Equal(TimeSpan.FromMinutes(61), total);
        Assert.True(total < TimeSpan.FromHours(2));
    }

    [Fact]
    public void Stops_retrying_at_the_attempt_ceiling()
    {
        Assert.True(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts - 1));
        Assert.False(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts));
        Assert.False(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts + 1));
    }
}

public class DeliveryPolicyRetryAfterTests
{
    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(0.5, 1.0)]
    [InlineData(0.999, 1.2)]
    public void Jitters_the_schedule_by_twenty_percent(double jitter, double factor) =>
        Assert.Equal(4 * factor, DeliveryPolicy.NextDelay(3, null, jitter).TotalMinutes, 2);

    [Fact]
    public void Honours_a_longer_vendor_retry_after()
    {
        var delay = DeliveryPolicy.NextDelay(1, TimeSpan.FromSeconds(600), 0.0);
        Assert.True(delay >= TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Caps_the_delay_even_with_jitter_or_a_huge_hint()
    {
        Assert.Equal(DeliveryPolicy.MaxBackoff, DeliveryPolicy.NextDelay(6, null, 0.999));
        Assert.Equal(DeliveryPolicy.MaxBackoff, DeliveryPolicy.NextDelay(1, TimeSpan.FromHours(5), 0.5));
    }
}

public class DeliveryResultTests
{
    [Theory]
    [InlineData(400)]  // malformed payload
    [InlineData(404)]  // wrong endpoint
    [InlineData(422)]  // rejected on business grounds
    public void Treats_client_errors_as_permanent(int status)
    {
        // Replaying these unchanged fails identically, so retrying only delays
        // the operator finding out.
        var result = new DeliveryResult(false, status, "rejected", 10);
        Assert.True(result.IsPermanent);
    }

    [Theory]
    [InlineData(401)]  // credential may be rotated/refreshed
    [InlineData(403)]
    [InlineData(408)]  // timeout
    [InlineData(429)]  // rate limited - the whole point is to come back later
    [InlineData(500)]
    [InlineData(503)]
    public void Treats_auth_throttling_and_server_errors_as_retryable(int status)
    {
        var result = new DeliveryResult(false, status, "failed", 10);
        Assert.False(result.IsPermanent);
    }

    [Fact]
    public void Transport_failure_with_no_status_is_retryable()
    {
        // Connection refused: no HTTP status at all. Must not be classed permanent.
        var result = new DeliveryResult(false, null, "Transport failure", 10);
        Assert.False(result.IsPermanent);
    }
}

public class WebhookSigningTests
{
    private const string Secret = "tenant-a-shared-secret";

    [Fact]
    public void Signature_is_deterministic_for_the_same_inputs()
    {
        var a = RestOutboundConnector.Sign(Secret, "1755000000", """{"amount":100}""");
        var b = RestOutboundConnector.Sign(Secret, "1755000000", """{"amount":100}""");

        Assert.Equal(a, b);
        Assert.StartsWith("sha256=", a);
    }

    [Fact]
    public void Signature_changes_when_the_body_is_altered()
    {
        var original = RestOutboundConnector.Sign(Secret, "1755000000", """{"amount":100}""");
        var tampered = RestOutboundConnector.Sign(Secret, "1755000000", """{"amount":1000}""");

        Assert.NotEqual(original, tampered);
    }

    [Fact]
    public void Signature_changes_with_the_timestamp()
    {
        // The timestamp is inside the signed material, so a captured request
        // cannot be replayed later against a receiver enforcing freshness.
        var t1 = RestOutboundConnector.Sign(Secret, "1755000000", """{"amount":100}""");
        var t2 = RestOutboundConnector.Sign(Secret, "1755000060", """{"amount":100}""");

        Assert.NotEqual(t1, t2);
    }

    [Fact]
    public void Signature_changes_with_the_tenant_secret()
    {
        // Per-tenant credentials: one tenant's signature must not verify for another.
        var tenantA = RestOutboundConnector.Sign("secret-a", "1755000000", """{"x":1}""");
        var tenantB = RestOutboundConnector.Sign("secret-b", "1755000000", """{"x":1}""");

        Assert.NotEqual(tenantA, tenantB);
    }
}
