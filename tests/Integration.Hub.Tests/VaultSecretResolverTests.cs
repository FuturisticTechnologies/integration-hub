using Integration.Hub.Api.Infrastructure;
using Xunit;

namespace Integration.Hub.Tests;

public class VaultSecretResolverTests
{
    [Fact]
    public void Resolve_scopes_by_tenant_and_caches_until_ttl_expires()
    {
        var calls = new List<string>();
        var value = "v1";
        var resolver = new VaultSecretResolver(n => { calls.Add(n); return value; }, TimeSpan.FromSeconds(0.2));
        var tenantA = Guid.NewGuid();

        Assert.Equal("v1", resolver.Resolve(tenantA, "ref"));
        value = "v2";
        Assert.Equal("v1", resolver.Resolve(tenantA, "ref")); // cached
        Thread.Sleep(300);
        Assert.Equal("v2", resolver.Resolve(tenantA, "ref")); // rotated, no restart

        resolver.Resolve(Guid.NewGuid(), "ref");
        Assert.Equal(3, calls.Count);
        Assert.Equal(2, calls.Distinct().Count()); // different tenant => different vault name
    }

    [Fact]
    public void Resolve_returns_null_when_secret_missing()
    {
        var resolver = new VaultSecretResolver(_ => null, TimeSpan.FromSeconds(1));
        Assert.Null(resolver.Resolve(Guid.NewGuid(), "ref"));
    }
}
