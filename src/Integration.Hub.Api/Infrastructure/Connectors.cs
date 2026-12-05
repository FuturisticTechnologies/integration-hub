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

public sealed record DeliveryResult(bool Succeeded, int? HttpStatusCode, string Detail, int DurationMs)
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

    private async Task<DeliveryResult> SendAsync(
        IntegrationConnection connection, string path, string body, string idempotencyKey,
        CancellationToken ct)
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
                return new DeliveryResult(true, (int)response.StatusCode, "Delivered.", duration);
            }

            logger.LogWarning("connector.rejected {ConnectionId} {StatusCode}",
                connection.Id, (int)response.StatusCode);

            return new DeliveryResult(false, (int)response.StatusCode,
                $"Remote returned {(int)response.StatusCode}: {Truncate(responseBody, 500)}", duration);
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

    private static DeliveryResult Fail(long started, string detail) =>
        new(false, null, detail, ElapsedMs(started));

    private static int ElapsedMs(long started) =>
        (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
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
}

public interface IConnectorFactory
{
    IOutboundConnector For(IntegrationConnection connection);
}

public sealed class ConnectorFactory(
    RestOutboundConnector rest,
    SimulatedOutboundConnector simulated,
    ISecretResolver secrets,
    IOptions<ConnectorOptions> options) : IConnectorFactory
{
    public IOutboundConnector For(IntegrationConnection connection)
    {
        var hasSecret = secrets.Resolve(connection.TenantId, connection.CredentialReference) is not null;

        if (hasSecret)
        {
            return rest;
        }

        return options.Value.SimulateWhenUnconfigured
            ? simulated
            // No secret and simulation disabled: return the real connector so the
            // attempt fails with a clear "no secret configured" message rather
            // than reporting a success that did not happen.
            : rest;
    }
}
