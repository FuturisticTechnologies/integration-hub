// ---------------------------------------------------------------------------
// Azure Key Vault-backed ISecretResolver for staging and production.
//
// Secrets are named "{tenantId:N}-{reference}" so a lookup can only ever reach
// the calling tenant's namespace. Results (including misses) are cached for a
// short TTL, so a rotated secret is picked up without a restart.
// ---------------------------------------------------------------------------
using System.Collections.Concurrent;
using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Options;

namespace Integration.Hub.Api.Infrastructure;

public sealed class VaultOptions
{
    public const string SectionName = "Vault";

    /// <summary>e.g. https://my-vault.vault.azure.net/</summary>
    public string VaultUri { get; set; } = string.Empty;

    /// <summary>How long a resolved (or missing) secret is cached. Rotation takes effect within this window.</summary>
    public int CacheTtlSeconds { get; set; } = 60;
}

public sealed class VaultSecretResolver : ISecretResolver
{
    private readonly Func<string, string?> _fetch;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (string? Value, DateTimeOffset Expires)> _cache = new();

    public VaultSecretResolver(IOptions<VaultOptions> options, TimeProvider? clock = null)
        : this(CreateFetcher(options.Value), TimeSpan.FromSeconds(options.Value.CacheTtlSeconds), clock)
    {
    }

    public VaultSecretResolver(Func<string, string?> fetch, TimeSpan ttl, TimeProvider? clock = null)
    {
        _fetch = fetch;
        _ttl = ttl;
        _clock = clock ?? TimeProvider.System;
    }

    public string? Resolve(Guid tenantId, string credentialReference)
    {
        if (string.IsNullOrWhiteSpace(credentialReference))
        {
            return null;
        }

        var name = SecretName(tenantId, credentialReference);
        var now = _clock.GetUtcNow();

        if (_cache.TryGetValue(name, out var hit) && hit.Expires > now)
        {
            return hit.Value;
        }

        var value = _fetch(name);
        value = string.IsNullOrWhiteSpace(value) ? null : value;
        _cache[name] = (value, now + _ttl);
        return value;
    }

    /// <summary>Key Vault names allow only letters, digits and dashes.</summary>
    internal static string SecretName(Guid tenantId, string reference) =>
        $"{tenantId:N}-{new string(reference.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())}";

    private static Func<string, string?> CreateFetcher(VaultOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.VaultUri))
        {
            throw new InvalidOperationException("Vault:VaultUri must be set outside Development.");
        }

        var client = new SecretClient(new Uri(options.VaultUri), new DefaultAzureCredential());
        return name =>
        {
            try
            {
                return client.GetSecret(name).Value.Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        };
    }
}
