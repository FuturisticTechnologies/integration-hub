using Integration.Hub.Api.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Integration.Hub.Tests;

public class SecretResolverTests
{
    [Fact]
    public void A_secret_resolves_only_for_the_tenant_it_belongs_to()
    {
        var owner = Guid.NewGuid();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"Secrets:{owner}:xero"] = "s3cret" })
            .Build();
        var resolver = new ConfigurationSecretResolver(config);

        Assert.Equal("s3cret", resolver.Resolve(owner, "xero"));
        Assert.Null(resolver.Resolve(Guid.NewGuid(), "xero"));
    }
}
