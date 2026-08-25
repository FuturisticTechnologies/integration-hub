// ---------------------------------------------------------------------------
// Connection registration and outbox enqueueing.
//
// Enqueue is deliberately cheap and never calls out to the vendor: it writes the
// event and returns. Delivery is the dispatcher's job. That is what stops a slow
// or broken accounting system from holding up a pay run.
// ---------------------------------------------------------------------------
using System.Text.Json;
using Integration.Hub.Api.Domain;
using Integration.Hub.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Payroll.Platform;

namespace Integration.Hub.Api.Application;

// --- Requests / responses ---------------------------------------------------

public sealed record CreateConnectionRequest
{
    public string Kind { get; init; } = string.Empty;
    public string Vendor { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string BaseUrl { get; init; } = string.Empty;
    public string CredentialReference { get; init; } = string.Empty;
    public JsonElement? Settings { get; init; }
}

/// <summary>Every field is optional; only those present are changed.</summary>
public sealed record UpdateConnectionRequest
{
    public string? DisplayName { get; init; }
    public string? BaseUrl { get; init; }
    public string? CredentialReference { get; init; }
    public JsonElement? Settings { get; init; }
}

public sealed record EnqueueEventRequest
{
    public Guid ConnectionId { get; init; }
    public string EventType { get; init; } = string.Empty;
    public string DedupeKey { get; init; } = string.Empty;
    public JsonElement Payload { get; init; }
}

public sealed record ConnectionResponse(
    Guid Id, Guid TenantId, string Kind, string Status, string Vendor, string DisplayName,
    string BaseUrl, string CredentialReference, bool SecretConfigured,
    DateTimeOffset? LastCheckedAt, string? LastCheckError,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record EventResponse(
    Guid Id, Guid TenantId, Guid ConnectionId, string EventType, string Status,
    string DedupeKey, int Attempts, DateTimeOffset? NextAttemptAt, string? LastError,
    DateTimeOffset? DeliveredAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record EventPage(IReadOnlyList<EventResponse> Items, string? NextCursor);

public sealed record AttemptResponse(
    Guid Id, int AttemptNumber, bool Succeeded, int? HttpStatusCode,
    string Detail, int DurationMs, DateTimeOffset OccurredAt);

// --- Service ----------------------------------------------------------------

public sealed class IntegrationService(
    IntegrationDbContext db,
    IConnectorFactory connectors,
    ISecretResolver secrets,
    TenantContext tenant,
    ILogger<IntegrationService> logger)
{
    public async Task<ConnectionResponse> CreateConnectionAsync(
        CreateConnectionRequest request, CancellationToken ct)
    {
        if (!Enum.TryParse<ConnectionKind>(request.Kind, ignoreCase: true, out var kind))
        {
            throw ApiException.BadRequest(
                $"Unknown connection kind '{request.Kind}'. Valid values: " +
                string.Join(", ", Enum.GetNames<ConnectionKind>()));
        }

        ValidateBaseUrl(request.BaseUrl);
        ValidateCredentialReference(request.CredentialReference);

        if (string.IsNullOrWhiteSpace(request.Vendor))
        {
            throw ApiException.BadRequest("Vendor is required.");
        }

        // Checked, compared and stored in the same form. The duplicate check
        // compared the untrimmed vendor with trimmed rows, so " xero" missed
        // its own connection and failed on the unique index instead.
        var vendor = WithinColumn(request.Vendor.Trim(), "Vendor", 64);
        var displayName = WithinColumn(
            string.IsNullOrWhiteSpace(request.DisplayName) ? vendor : request.DisplayName.Trim(),
            "DisplayName", 128);
        var baseUrl = WithinColumn(request.BaseUrl.TrimEnd('/'), "BaseUrl", 512);

        var duplicate = await db.Connections.AnyAsync(
            c => c.Kind == kind && c.Vendor == vendor.ToLowerInvariant(), ct);

        if (duplicate)
        {
            throw ApiException.Conflict(
                $"A {kind} connection for vendor '{vendor}' already exists for this tenant.");
        }

        var connection = new IntegrationConnection
        {
            TenantId = tenant.TenantId,
            Kind = kind,
            Status = ConnectionStatus.Pending,
            Vendor = vendor.ToLowerInvariant(),
            DisplayName = displayName,
            BaseUrl = baseUrl,
            CredentialReference = request.CredentialReference.Trim(),
            Settings = request.Settings?.GetRawText() ?? "{}",
            CreatedByUserId = tenant.UserId,
        };

        db.Connections.Add(connection);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("integration.connection_created {ConnectionId} {Vendor} {Kind}",
            connection.Id, connection.Vendor, connection.Kind);

        return ToResponse(connection);
    }

    /// <summary>Changes the editable fields that are present on the request.</summary>
    public async Task<ConnectionResponse> UpdateConnectionAsync(
        Guid id, UpdateConnectionRequest request, CancellationToken ct)
    {
        var connection = await LoadConnectionAsync(id, ct);
        var changes = new Dictionary<string, object?>();

        if (request.DisplayName is not null)
        {
            if (string.IsNullOrWhiteSpace(request.DisplayName))
            {
                throw ApiException.BadRequest("DisplayName cannot be blank.");
            }

            var displayName = WithinColumn(request.DisplayName.Trim(), "DisplayName", 128);
            Track(changes, "DisplayName", connection.DisplayName, displayName);
            connection.DisplayName = displayName;
        }

        if (request.BaseUrl is not null)
        {
            ValidateBaseUrl(request.BaseUrl);
            var baseUrl = WithinColumn(request.BaseUrl.TrimEnd('/'), "BaseUrl", 512);
            Track(changes, "BaseUrl", connection.BaseUrl, baseUrl);
            connection.BaseUrl = baseUrl;
        }

        if (request.CredentialReference is not null)
        {
            ValidateCredentialReference(request.CredentialReference);
            var reference = request.CredentialReference.Trim();
            Track(changes, "CredentialReference", connection.CredentialReference, reference);
            connection.CredentialReference = reference;
        }

        if (request.Settings is { } settings)
        {
            var raw = settings.GetRawText();
            // Values are not recorded: settings can be large. The fact of the change is.
            Track(changes, "Settings", connection.Settings, raw, recordValues: false);
            connection.Settings = raw;
        }

        if (changes.Count == 0)
        {
            return ToResponse(connection);
        }

        connection.UpdatedAt = DateTimeOffset.UtcNow;
        Audit(connection, "updated", changes);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("integration.connection_updated {ConnectionId} {Fields}",
            connection.Id, string.Join(",", changes.Keys));
        return ToResponse(connection);
    }

    /// <summary>
    /// Stops new events being enqueued and abandons everything still waiting,
    /// with the reason recorded on each event.
    /// </summary>
    public async Task<ConnectionResponse> DisableConnectionAsync(Guid id, CancellationToken ct)
    {
        var connection = await LoadConnectionAsync(id, ct);

        if (connection.Status == ConnectionStatus.Disabled)
        {
            return ToResponse(connection);
        }

        var now = DateTimeOffset.UtcNow;
        var waiting = await db.Events
            .Where(e => e.ConnectionId == connection.Id
                && (e.Status == EventStatus.Pending || e.Status == EventStatus.Failed))
            .ToListAsync(ct);

        foreach (var evt in waiting)
        {
            evt.Status = EventStatus.Abandoned;
            evt.NextAttemptAt = null;
            evt.LastError = "Connection disabled; event abandoned.";
            evt.UpdatedAt = now;
        }

        var previous = connection.Status;
        connection.Status = ConnectionStatus.Disabled;
        connection.UpdatedAt = now;

        Audit(connection, "disabled", new Dictionary<string, object?>
        {
            ["Status"] = new { from = previous.ToString(), to = nameof(ConnectionStatus.Disabled) },
            ["EventsAbandoned"] = waiting.Count,
        });
        await db.SaveChangesAsync(ct);

        logger.LogInformation("integration.connection_disabled {ConnectionId} {Abandoned}",
            connection.Id, waiting.Count);
        return ToResponse(connection);
    }

    /// <summary>
    /// Re-enables a connection as Pending, so it is probed again before it is
    /// trusted. Events abandoned while it was disabled stay abandoned.
    /// </summary>
    public async Task<ConnectionResponse> EnableConnectionAsync(Guid id, CancellationToken ct)
    {
        var connection = await LoadConnectionAsync(id, ct);

        if (connection.Status != ConnectionStatus.Disabled)
        {
            return ToResponse(connection);
        }

        connection.Status = ConnectionStatus.Pending;
        connection.UpdatedAt = DateTimeOffset.UtcNow;

        Audit(connection, "enabled", new Dictionary<string, object?>
        {
            ["Status"] = new { from = nameof(ConnectionStatus.Disabled), to = nameof(ConnectionStatus.Pending) },
        });
        await db.SaveChangesAsync(ct);

        logger.LogInformation("integration.connection_enabled {ConnectionId}", connection.Id);
        return ToResponse(connection);
    }

    public async Task<ConnectionResponse> TestConnectionAsync(Guid id, CancellationToken ct)
    {
        var connection = await LoadConnectionAsync(id, ct);

        if (connection.Status == ConnectionStatus.Disabled)
        {
            throw ApiException.Conflict("Connection is disabled.");
        }

        var result = await connectors.For(connection).TestAsync(connection, ct);

        connection.LastCheckedAt = DateTimeOffset.UtcNow;
        connection.LastCheckError = result.Succeeded ? null : result.Detail;
        connection.Status = result.Succeeded ? ConnectionStatus.Active : ConnectionStatus.Unreachable;
        connection.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        return ToResponse(connection);
    }

    public async Task<IReadOnlyList<ConnectionResponse>> ListConnectionsAsync(CancellationToken ct)
    {
        var rows = await db.Connections.AsNoTracking()
            .OrderBy(c => c.Kind).ThenBy(c => c.Vendor)
            .ToListAsync(ct);

        return rows.Select(ToResponse).ToArray();
    }

    public async Task<ConnectionResponse> GetConnectionAsync(Guid id, CancellationToken ct) =>
        ToResponse(await LoadConnectionAsync(id, ct));

    public async Task<EventResponse> EnqueueAsync(EnqueueEventRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.EventType))
        {
            throw ApiException.BadRequest("EventType is required.");
        }

        if (string.IsNullOrWhiteSpace(request.DedupeKey))
        {
            throw ApiException.BadRequest(
                "DedupeKey is required. It is what prevents the same event being posted twice.");
        }

        // Looked up and stored in the same form. The lookup used the untrimmed
        // key against trimmed rows, so a padded retry missed its own event and
        // failed on the unique index instead of being deduplicated.
        var eventType = WithinColumn(request.EventType.Trim(), "EventType", 64);
        var dedupeKey = WithinColumn(request.DedupeKey.Trim(), "DedupeKey", 200);

        var connection = await LoadConnectionAsync(request.ConnectionId, ct);

        if (connection.Status == ConnectionStatus.Disabled)
        {
            throw ApiException.Conflict("Connection is disabled; events cannot be enqueued for it.");
        }

        var existing = await db.Events.FirstOrDefaultAsync(
            e => e.ConnectionId == connection.Id && e.DedupeKey == dedupeKey, ct);

        if (existing is not null)
        {
            // Enqueueing the same natural key again returns the original event
            // rather than creating a second one. Same reasoning as Idempotency-Key
            // on the payroll API: an upstream retry must not double-post a journal.
            logger.LogInformation("integration.event_deduplicated {EventId} {DedupeKey}",
                existing.Id, existing.DedupeKey);
            return ToResponse(existing);
        }

        var evt = new IntegrationEvent
        {
            TenantId = tenant.TenantId,
            ConnectionId = connection.Id,
            EventType = eventType,
            Status = EventStatus.Pending,
            Payload = request.Payload.ValueKind == JsonValueKind.Undefined
                ? "{}"
                : request.Payload.GetRawText(),
            DedupeKey = dedupeKey,
            NextAttemptAt = DateTimeOffset.UtcNow,
            CreatedByUserId = tenant.UserId,
        };

        db.Events.Add(evt);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent retry with the same key won the race and hit the unique
            // index first. Return the winner's event rather than failing.
            db.Entry(evt).State = EntityState.Detached;
            var winner = await db.Events.AsNoTracking().FirstOrDefaultAsync(
                e => e.ConnectionId == connection.Id && e.DedupeKey == dedupeKey, ct);
            if (winner is null)
            {
                throw;
            }

            logger.LogInformation("integration.event_deduplicated {EventId} {DedupeKey}",
                winner.Id, winner.DedupeKey);
            return ToResponse(winner);
        }

        logger.LogInformation("integration.event_enqueued {EventId} {EventType}", evt.Id, evt.EventType);
        return ToResponse(evt);
    }

    /// <summary>
    /// Newest-first keyset page over (CreatedAt, Id). The cursor is the last row
    /// returned, so events arriving later sort ahead of it and never shift a page.
    /// </summary>
    public async Task<EventPage> ListEventsAsync(
        Guid? connectionId, string? status, string? eventType, string? dedupeKey,
        DateTimeOffset? from, DateTimeOffset? to, string? cursor, int? limit, CancellationToken ct)
    {
        var query = db.Events.AsNoTracking().AsQueryable();

        if (connectionId.HasValue)
        {
            query = query.Where(e => e.ConnectionId == connectionId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<EventStatus>(status, ignoreCase: true, out var parsed))
            {
                throw ApiException.BadRequest(
                    $"Unknown status '{status}'. Valid values: " +
                    string.Join(", ", Enum.GetNames<EventStatus>()));
            }

            query = query.Where(e => e.Status == parsed);
        }

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            var type = eventType.Trim();
            query = query.Where(e => e.EventType == type);
        }

        if (!string.IsNullOrWhiteSpace(dedupeKey))
        {
            var key = dedupeKey.Trim();
            query = query.Where(e => e.DedupeKey == key);
        }

        if (from.HasValue)
        {
            query = query.Where(e => e.CreatedAt >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(e => e.CreatedAt <= to.Value);
        }

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var (at, id) = DecodeCursor(cursor);
            query = query.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var size = Math.Clamp(limit ?? 50, 1, 200);
        var rows = await query
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Take(size + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > size;
        if (hasMore)
        {
            rows.RemoveAt(size);
        }

        var next = hasMore ? EncodeCursor(rows[^1]) : null;
        return new EventPage(rows.Select(ToResponse).ToArray(), next);
    }

    private static string EncodeCursor(IntegrationEvent e) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{e.CreatedAt.UtcTicks}|{e.Id}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTimeOffset At, Guid Id) DecodeCursor(string cursor)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|');
            return (new DateTimeOffset(long.Parse(parts[0]), TimeSpan.Zero), Guid.Parse(parts[1]));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException
                                       or ArgumentException or OverflowException)
        {
            throw ApiException.BadRequest("Invalid cursor.");
        }
    }

    public async Task<EventResponse> GetEventAsync(Guid id, CancellationToken ct) =>
        ToResponse(await LoadEventAsync(id, ct));

    public async Task<IReadOnlyList<AttemptResponse>> GetAttemptsAsync(Guid id, CancellationToken ct)
    {
        _ = await LoadEventAsync(id, ct);

        var rows = await db.DeliveryAttempts.AsNoTracking()
            .Where(a => a.EventId == id)
            .OrderBy(a => a.AttemptNumber)
            .ToListAsync(ct);

        return rows.Select(a => new AttemptResponse(
            a.Id, a.AttemptNumber, a.Succeeded, a.HttpStatusCode,
            a.Detail, a.DurationMs, a.OccurredAt)).ToArray();
    }

    /// <summary>Puts a failed or abandoned event back in the queue, attempts reset.</summary>
    public async Task<EventResponse> ReplayAsync(Guid id, CancellationToken ct)
    {
        var evt = await LoadEventAsync(id, ct);

        if (evt.Status == EventStatus.Delivered)
        {
            throw ApiException.Conflict(
                "Event has already been delivered. Enqueue a new event rather than replaying this one.");
        }

        // A dispatch stopped by a deploy or a crash after claiming the event
        // leaves it Delivering, and nothing else will ever move it. Past the
        // stall window it is as abandoned as any other, so it can be replayed.
        if (evt.Status == EventStatus.Delivering
            && DateTimeOffset.UtcNow - evt.UpdatedAt < DeliveryPolicy.StalledAfter)
        {
            throw ApiException.Conflict("Event is currently being delivered.");
        }

        evt.Status = EventStatus.Pending;
        evt.Attempts = 0;
        evt.NextAttemptAt = DateTimeOffset.UtcNow;
        evt.LastError = null;
        evt.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        logger.LogInformation("integration.event_replayed {EventId}", evt.Id);

        return ToResponse(evt);
    }

    // --- internals ----------------------------------------------------------

    private async Task<IntegrationConnection> LoadConnectionAsync(Guid id, CancellationToken ct) =>
        await db.Connections.FirstOrDefaultAsync(c => c.Id == id, ct)
        ?? throw ApiException.NotFound($"Connection {id} was not found.");

    private async Task<IntegrationEvent> LoadEventAsync(Guid id, CancellationToken ct) =>
        await db.Events.FirstOrDefaultAsync(e => e.Id == id, ct)
        ?? throw ApiException.NotFound($"Event {id} was not found.");

    private static void ValidateBaseUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw ApiException.BadRequest("BaseUrl must be an absolute http or https URL.");
        }
    }

    private static void ValidateCredentialReference(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw ApiException.BadRequest("CredentialReference is required.");
        }

        // Refuse anything that looks like a secret pasted into the reference
        // field. The reference is a lookup key; the secret lives in the store.
        if (reference.Length > 128)
        {
            throw ApiException.BadRequest(
                "CredentialReference must be a lookup key, not a secret value.");
        }
    }

    private static void Track(
        Dictionary<string, object?> changes, string field, string from, string to, bool recordValues = true)
    {
        if (from == to)
        {
            return;
        }

        changes[field] = recordValues ? new { from, to } : new { changed = true };
    }

    private void Audit(IntegrationConnection connection, string action, Dictionary<string, object?> changes) =>
        db.ConnectionAudit.Add(new ConnectionAuditEntry
        {
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            Action = action,
            Changes = JsonSerializer.Serialize(changes),
            ChangedByUserId = tenant.UserId,
        });

    /// <summary>
    /// Holds a field to its column size, so an overlong value is the caller's
    /// 400 rather than a failed insert and a 500.
    /// </summary>
    private static string WithinColumn(string value, string field, int maxLength) =>
        value.Length <= maxLength
            ? value
            : throw ApiException.BadRequest($"{field} must be {maxLength} characters or fewer.");

    private ConnectionResponse ToResponse(IntegrationConnection c) => new(
        c.Id, c.TenantId, c.Kind.ToString(), c.Status.ToString(), c.Vendor, c.DisplayName,
        c.BaseUrl, c.CredentialReference,
        // Tells an operator whether a secret is present without ever returning it.
        secrets.Resolve(c.TenantId, c.CredentialReference) is not null,
        c.LastCheckedAt, c.LastCheckError, c.CreatedAt, c.UpdatedAt);

    private static EventResponse ToResponse(IntegrationEvent e) => new(
        e.Id, e.TenantId, e.ConnectionId, e.EventType, e.Status.ToString(),
        e.DedupeKey, e.Attempts, e.NextAttemptAt, e.LastError,
        e.DeliveredAt, e.CreatedAt, e.UpdatedAt);
}
