// ---------------------------------------------------------------------------
// Outbound delivery to external systems.
//
// Two things worth knowing:
//
// 1. Credentials are resolved per tenant at delivery time from a secret store,
//    keyed by the connection's CredentialReference. The database holds the
//    reference, never the secret - so a database dump is not a credential leak.
//
// 2. Every request is HMAC-signed over the exact body sent, with a timestamp,
//    so the receiving system can verify the payload came from us unaltered and
//    reject replays.
// ---------------------------------------------------------------------------
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Integration.Hub.Api.Domain;
using Microsoft.Extensions.Options;

namespace Integration.Hub.Api.Infrastructure;

public sealed record DeliveryResult(
    bool Succeeded, int? HttpStatusCode, string Detail, int DurationMs, TimeSpan? RetryAfter = null)
{
    /// <summary>
    /// A 4xx that is not auth or rate-limiting means the payload is wrong;
    /// replaying it unchanged will fail identically, so do not burn attempts.
    /// </summary>
    public bool IsPermanent =>
        HttpStatusCode is >= 400 and < 500 && HttpStatusCode is not (401 or 403 or 408 or 429);
}

public interface IOutboundConnector
{
    Task<DeliveryResult> DeliverAsync(
        IntegrationConnection connection, IntegrationEvent evt, CancellationToken ct);

    Task<DeliveryResult> TestAsync(IntegrationConnection connection, CancellationToken ct);
}

// --- Secrets ---------------------------------------------------------------

public interface ISecretResolver
{
    /// <summary>
    /// Returns null when the tenant has no secret for the reference. Lookups are
    /// scoped to the tenant, so one tenant cannot name another's credential.
    /// </summary>
    string? Resolve(Guid tenantId, string credentialReference);
}

/// <summary>
/// Development-grade resolver: reads Secrets:{reference} from configuration,
/// which includes environment variables. Keys are Secrets:{tenantId}:{reference}. Swap for a vault-backed implementation
/// in staging and production - the interface is the seam for exactly that.
/// </summary>
public sealed class ConfigurationSecretResolver(IConfiguration configuration) : ISecretResolver
{
    public string? Resolve(Guid tenantId, string credentialReference)
    {
        if (string.IsNullOrWhiteSpace(credentialReference))
        {
            return null;
        }

        var value = configuration[$"Secrets:{tenantId}:{credentialReference}"];
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

// --- REST connector --------------------------------------------------------

public sealed class RestOutboundConnector(
    HttpClient http,
    ISecretResolver secrets,
    ILogger<RestOutboundConnector> logger) : IOutboundConnector
{
    public const string SignatureHeader = "X-Payroll-Signature";
    public const string TimestampHeader = "X-Payroll-Timestamp";

    public async Task<DeliveryResult> DeliverAsync(
        IntegrationConnection connection, IntegrationEvent evt, CancellationToken ct)
    {
        var path = evt.EventType.Replace('.', '/');
        return await SendAsync(connection, $"/{path}", evt.Payload, evt.DedupeKey, ct);
    }

    public async Task<DeliveryResult> TestAsync(IntegrationConnection connection, CancellationToken ct) =>
        await SendAsync(connection, "/ping", """{"probe":"connection-test"}""",
            $"probe-{connection.Id}", ct);

    internal async Task<DeliveryResult> SendAsync(
        IntegrationConnection connection, string path, string body, string idempotencyKey,
        CancellationToken ct, bool includeReceipt = false)
    {
        var started = Stopwatch.GetTimestamp();
        var secret = secrets.Resolve(connection.TenantId, connection.CredentialReference);

        if (secret is null)
        {
            return Fail(started,
                $"No secret is configured for credential reference '{connection.CredentialReference}'.");
        }

        var url = $"{connection.BaseUrl.TrimEnd('/')}{path}";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp);
        request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(secret, timestamp, body));
        // Lets the receiver deduplicate too, if it chooses to.
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await http.SendAsync(request, ct);
            var responseBody = await response.Content.ReadAsStringAsync(ct);
            var duration = ElapsedMs(started);

            if (response.IsSuccessStatusCode)
            {
                // Pension providers answer with a receipt; keep it as delivery evidence.
                var detail = includeReceipt && responseBody.Length > 0
                    ? $"Delivered. Provider receipt: {Truncate(responseBody, 500)}"
                    : "Delivered.";
                return new DeliveryResult(true, (int)response.StatusCode, detail, duration);
            }

            logger.LogWarning("connector.rejected {ConnectionId} {StatusCode}",
                connection.Id, (int)response.StatusCode);

            return new DeliveryResult(false, (int)response.StatusCode,
                $"Remote returned {(int)response.StatusCode}: {Truncate(responseBody, 500)}", duration,
                RetryAfterFor(response));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "connector.transport_failed {ConnectionId}", connection.Id);
            return Fail(started, $"Transport failure: {ex.Message}");
        }
    }

    /// <summary>
    /// sha256=HEX( HMAC(secret, "{timestamp}.{body}") ). The timestamp is inside
    /// the signed material, so a captured request cannot be replayed later
    /// against a receiver that enforces a freshness window.
    /// </summary>
    public static string Sign(string secret, string timestamp, string body)
    {
        var material = Encoding.UTF8.GetBytes($"{timestamp}.{body}");
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), material);
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>Vendor's Retry-After hint, honoured only on 429 and 503.</summary>
    private static TimeSpan? RetryAfterFor(HttpResponseMessage response)
    {
        if (response.StatusCode is not (System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.ServiceUnavailable))
        {
            return null;
        }

        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        return wait is { } w && w > TimeSpan.Zero ? w : null;
    }

    private static DeliveryResult Fail(long started, string detail) =>
        new(false, null, detail, ElapsedMs(started));

    private static int ElapsedMs(long started) =>
        (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}

// --- Pension provider adapter ----------------------------------------------

/// <summary>What a pension provider's API expects for one contribution schedule.</summary>
public sealed record PensionProviderRequest(string Path, string Body);

/// <summary>
/// The common interface every pension provider sits behind. A provider whose API
/// differs from the generic shape adds an adapter keyed by its Vendor.
/// </summary>
public interface IPensionProviderAdapter
{
    /// <summary>Vendor key this adapter serves; null for the generic fallback.</summary>
    string? Vendor { get; }

    PensionProviderRequest Build(IntegrationEvent evt);
}

public sealed class GenericPensionProviderAdapter : IPensionProviderAdapter
{
    public string? Vendor => null;

    public PensionProviderRequest Build(IntegrationEvent evt) =>
        new("/contributions/schedules", evt.Payload);
}

/// <summary>
/// Delivers contribution schedules through the adapter for the connection's
/// vendor. Reuses the REST connector, so signing, secrets and the outbox's
/// attempt trail apply unchanged.
/// </summary>
public sealed class PensionOutboundConnector(
    RestOutboundConnector rest, IEnumerable<IPensionProviderAdapter> adapters) : IOutboundConnector
{
    public Task<DeliveryResult> DeliverAsync(
        IntegrationConnection connection, IntegrationEvent evt, CancellationToken ct)
    {
        var adapter = adapters.FirstOrDefault(a => string.Equals(a.Vendor, connection.Vendor,
                          StringComparison.OrdinalIgnoreCase))
                      ?? adapters.First(a => a.Vendor is null);
        var request = adapter.Build(evt);
        return rest.SendAsync(connection, request.Path, request.Body, evt.DedupeKey, ct, includeReceipt: true);
    }

    public Task<DeliveryResult> TestAsync(IntegrationConnection connection, CancellationToken ct) =>
        rest.TestAsync(connection, ct);
}

// --- Simulated connector ---------------------------------------------------

/// <summary>
/// Used when a connection has no secret configured and simulation is enabled,
/// so the full outbox lifecycle is exercisable without a real vendor sandbox.
/// </summary>
public sealed class SimulatedOutboundConnector(ILogger<SimulatedOutboundConnector> logger)
    : IOutboundConnector
{
    public Task<DeliveryResult> DeliverAsync(
        IntegrationConnection connection, IntegrationEvent evt, CancellationToken ct)
    {
        logger.LogWarning("connector.simulated {ConnectionId} {EventType} {DedupeKey}",
            connection.Id, evt.EventType, evt.DedupeKey);

        return Task.FromResult(new DeliveryResult(
            true, 200, $"Simulated delivery to {connection.Vendor} ({connection.Kind}).", 1));
    }

    public Task<DeliveryResult> TestAsync(IntegrationConnection connection, CancellationToken ct) =>
        Task.FromResult(new DeliveryResult(
            true, 200, $"Simulated connection test for {connection.Vendor}.", 1));
}

// --- Selection -------------------------------------------------------------

public sealed class ConnectorOptions
{
    public const string SectionName = "Connectors";

    /// <summary>
    /// Falls back to the simulated connector when a connection has no secret.
    /// Turn this off in production so a missing credential fails loudly instead
    /// of silently pretending the journal was posted.
    /// </summary>
    public bool SimulateWhenUnconfigured { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>How often the dispatcher looks for due events.</summary>
    public int DispatchIntervalSeconds { get; set; } = 15;

    /// <summary>Events claimed per dispatch tick.</summary>
    public int DispatchBatchSize { get; set; } = 25;

    /// <summary>Connections delivered to in parallel. Events of one connection are always sequential.</summary>
    public int DispatchMaxParallelConnections { get; set; } = 8;

    /// <summary>
    /// Event types delivered in strict creation order per connection: a later
    /// event is held back until every earlier one of these types has finished.
    /// </summary>
    public string[] OrderedEventTypes { get; set; } = ["pay_run.committed", "pay_run.reversed"];

    /// <summary>Consecutive transient failures before a connection is paused.</summary>
    public int CircuitBreakerFailureThreshold { get; set; } = 5;

    /// <summary>How long a tripped connection stays paused before a probe delivery.</summary>
    public int CircuitBreakerCooldownSeconds { get; set; } = 120;
}

public interface IConnectorFactory
{
    IOutboundConnector For(IntegrationConnection connection);
}

public sealed class ConnectorFactory(
    RestOutboundConnector rest,
    PensionOutboundConnector pension,
    SimulatedOutboundConnector simulated,
    ISecretResolver secrets,
    IOptions<ConnectorOptions> options) : IConnectorFactory
{
    public IOutboundConnector For(IntegrationConnection connection)
    {
        var hasSecret = secrets.Resolve(connection.TenantId, connection.CredentialReference) is not null;

        var real = connection.Kind == ConnectionKind.Pension ? pension : (IOutboundConnector)rest;

        if (hasSecret)
        {
            return real;
        }

        return options.Value.SimulateWhenUnconfigured
            ? simulated
            // No secret and simulation disabled: return the real connector so the
            // attempt fails with a clear "no secret configured" message rather
            // than reporting a success that did not happen.
            : real;
    }
}
