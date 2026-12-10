// ---------------------------------------------------------------------------
// Integration hub domain.
//
// Covers requirement 2.3: "Integration capability with external HRMS and
// accounting platforms." Outbound work uses the outbox pattern - an event is
// recorded first and delivered afterwards, so a connector being down never
// blocks or rolls back a pay run.
// ---------------------------------------------------------------------------
namespace Integration.Hub.Api.Domain;

public enum ConnectionKind
{
    /// <summary>Inbound: starters, leavers and employee changes.</summary>
    Hrms = 1,

    /// <summary>Outbound: payroll journals and liabilities.</summary>
    Accounting = 2,

    /// <summary>Outbound: pension contribution schedules to a scheme provider.</summary>
    Pension = 3,
}

public enum ConnectionStatus
{
    /// <summary>Registered but never successfully reached.</summary>
    Pending = 0,
    Active = 1,

    /// <summary>Last check failed. Deliveries still queue, they do not vanish.</summary>
    Unreachable = 2,

    /// <summary>Disabled by an operator. Deliveries are refused outright.</summary>
    Disabled = 3,
}

public enum EventStatus
{
    Pending = 0,
    Delivering = 1,
    Delivered = 2,

    /// <summary>Retryable. NextAttemptAt carries the backoff.</summary>
    Failed = 3,

    /// <summary>Out of attempts. Needs a human, will not retry on its own.</summary>
    Abandoned = 4,
}

/// <summary>
/// A tenant's link to one external system.
///
/// Note what is NOT stored here: the credential itself. Only a reference to it
/// is held, resolved at delivery time from the secret store. Each tenant gets
/// its own principal rather than a shared pool connection - the constraint
/// Kamini raised when RLS was chosen back in M0.
/// </summary>
public sealed class IntegrationConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }

    public ConnectionKind Kind { get; set; }
    public ConnectionStatus Status { get; set; } = ConnectionStatus.Pending;

    /// <summary>Free-form vendor key, e.g. "xero", "sage", "bamboohr".</summary>
    public string Vendor { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Lookup key in the secret store. Never the secret.</summary>
    public string CredentialReference { get; set; } = string.Empty;

    /// <summary>Vendor-specific settings as JSON, e.g. ledger account codes.</summary>
    public string Settings { get; set; } = "{}";

    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? LastCheckError { get; set; }

    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>One thing that happened and needs telling to an external system.</summary>
public sealed class IntegrationEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }

    /// <summary>e.g. "pay_run.committed", "employee.starter", "employee.leaver".</summary>
    public string EventType { get; set; } = string.Empty;

    public EventStatus Status { get; set; } = EventStatus.Pending;
    public string Payload { get; set; } = "{}";

    /// <summary>
    /// Caller-supplied natural key. Unique per tenant + connection, so the same
    /// pay run cannot be posted to the same ledger twice however many times the
    /// upstream retries.
    /// </summary>
    public string DedupeKey { get; set; } = string.Empty;

    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }

    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Append-only record of every delivery attempt. Insert and read only - this is
/// the evidence trail for "we did tell your accounting system, here is when and
/// what it said back".
/// </summary>
public sealed class DeliveryAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public Guid TenantId { get; set; }

    public int AttemptNumber { get; set; }
    public int? HttpStatusCode { get; set; }
    public bool Succeeded { get; set; }

    /// <summary>Truncated response or error, safe to show a payroll admin.</summary>
    public string Detail { get; set; } = string.Empty;

    public int DurationMs { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Append-only record of who changed a connection and what changed. Insert and
/// read only. Never holds a secret: credential references are lookup keys.
/// </summary>
public sealed class ConnectionAuditEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }

    /// <summary>"updated", "disabled" or "enabled".</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>JSON object of field name to { from, to }, plus any detail.</summary>
    public string Changes { get; set; } = "{}";

    public Guid ChangedByUserId { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class DeliveryPolicy
{
    public const int MaxAttempts = 6;

    /// <summary>
    /// How long an event may sit in Delivering before it counts as interrupted.
    /// An attempt finishes within the connector's HTTP timeout (30 seconds by
    /// default); still Delivering long after that, the dispatch stopped between
    /// claiming the event and recording the outcome.
    /// </summary>
    public static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Exponential backoff capped at 30 minutes: 1, 2, 4, 8, 16, 30.
    /// Capped because an accounting system that has been down for half an hour
    /// is an incident, not something to keep quietly retrying into next week.
    /// </summary>
    /// <remarks>
    /// The attempt is clamped before the subtraction. Clamping
    /// <c>attempt - 1</c> instead overflows for a sufficiently negative
    /// attempt: int.MinValue - 1 wraps to int.MaxValue, clamps to the top of
    /// the range and returns the longest delay, which is the opposite of what
    /// a floor on an unset attempt is meant to do.
    /// </remarks>
    public static TimeSpan BackoffFor(int attempt)
    {
        var minutes = Math.Pow(2, Math.Clamp(attempt, 1, MaxAttempts) - 1);
        return TimeSpan.FromMinutes(Math.Min(minutes, 30));
    }

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Delay before the next attempt: the schedule with +/-20% jitter, raised to
    /// the vendor's Retry-After hint if that is longer, and never above the cap.
    /// <paramref name="jitter"/> is a value in [0,1); it is injectable for tests.
    /// </summary>
    public static TimeSpan NextDelay(int attempt, TimeSpan? retryAfter = null, double? jitter = null)
    {
        var factor = 0.8 + 0.4 * (jitter ?? Random.Shared.NextDouble());
        var delay = BackoffFor(attempt) * factor;
        if (retryAfter is { } hint && hint > delay)
        {
            delay = hint;
        }

        return delay > MaxBackoff ? MaxBackoff : delay;
    }

    public static bool ShouldRetry(int attempts) => attempts < MaxAttempts;
}
