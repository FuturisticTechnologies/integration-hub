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

    [Fact]
    public void Stops_retrying_at_the_attempt_ceiling()
    {
        Assert.True(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts - 1));
        Assert.False(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts));
        Assert.False(DeliveryPolicy.ShouldRetry(DeliveryPolicy.MaxAttempts + 1));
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
