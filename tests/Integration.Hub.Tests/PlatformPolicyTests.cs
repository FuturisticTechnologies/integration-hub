using System.Security.Claims;
using Integration.Hub.Api.Endpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Payroll.Platform;
using Xunit;

namespace Integration.Hub.Tests;

/// <summary>
/// How this service's policies map onto the permission codes the payroll API
/// puts in its tokens.
///
/// Tested through the real appsettings.json because that is where it broke.
/// The policy names contain a colon ("integrations:read"), and .NET
/// configuration reads a colon in a key as a section separator, so a JSON
/// object keyed by policy name never bound. Every policy then fell back to
/// demanding its own name as a permission, which no platform token carries,
/// and every call was refused with 403 - including the superuser's.
/// </summary>
public class PlatformPolicyTests
{
    [Theory]
    [InlineData(IntegrationEndpoints.ReadPolicy, "payroll:read")]
    [InlineData(IntegrationEndpoints.ManagePolicy, "tenants:manage")]
    public async Task A_platform_permission_satisfies_the_policy(string policy, string permission)
    {
        Assert.True(await Authorises(policy, permission));
    }

    [Theory]
    [InlineData(IntegrationEndpoints.ManagePolicy, "payroll:run")]
    [InlineData(IntegrationEndpoints.ReadPolicy, "employees:read")]
    public async Task An_unrelated_permission_does_not(string policy, string permission)
    {
        // Managing a connection is an administrative act: a payroll admin who
        // can run payroll still must not be able to repoint a vendor endpoint.
        Assert.False(await Authorises(policy, permission));
    }

    [Fact]
    public void Refuses_to_start_with_a_policy_nothing_grants()
    {
        // The silent fallback is what hid the bug: a policy with no mapping
        // should stop the service at boot, not 403 every request in production.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PlatformAuth:SecretKey"] = new string('x', 32),
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddPlatformAuth(configuration, [IntegrationEndpoints.ReadPolicy]));

        Assert.Contains(IntegrationEndpoints.ReadPolicy, error.Message);
    }

    [Fact]
    public async Task A_route_without_an_explicit_policy_fails_closed()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(AppSettingsPath(), optional: false)
            .Build();
        var services = new ServiceCollection().AddLogging();
        services.AddPlatformAuth(configuration, [IntegrationEndpoints.ReadPolicy]);
        var provider = services.BuildServiceProvider().GetRequiredService<IAuthorizationPolicyProvider>();

        var fallback = await provider.GetFallbackPolicyAsync();
        var defaults = await provider.GetDefaultPolicyAsync();

        Assert.NotNull(fallback);
        Assert.Contains(fallback!.Requirements, r => r is PermissionRequirement { PolicyName: "" });
        Assert.Contains(defaults.Requirements, r => r is PermissionRequirement { PolicyName: "" });
        Assert.False(await Authorises(string.Empty, "payroll:read"));
    }

    private static async Task<bool> Authorises(string policy, string permission)
    {
        var handler = new PermissionHandler(Options.Create(LoadOptions()));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(PlatformClaims.Permissions, permission)], authenticationType: "Bearer"));
        var context = new AuthorizationHandlerContext(
            [new PermissionRequirement(policy)], user, resource: null);

        await handler.HandleAsync(context);
        return context.HasSucceeded;
    }

    private static PlatformAuthOptions LoadOptions() =>
        new ConfigurationBuilder()
            .AddJsonFile(AppSettingsPath(), optional: false)
            .Build()
            .GetSection(PlatformAuthOptions.SectionName)
            .Get<PlatformAuthOptions>()
        ?? throw new InvalidOperationException("appsettings.json has no PlatformAuth section.");

    private static string AppSettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Integration.Hub.Api", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("Could not find src/Integration.Hub.Api/appsettings.json above the test output.");
    }
}
