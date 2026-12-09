using Integration.Hub.Api.Domain;
using Integration.Hub.Api.Infrastructure;
using Xunit;

namespace Integration.Hub.Tests;

public class PensionProviderAdapterTests
{
    [Fact]
    public void Generic_adapter_posts_the_schedule_payload_unchanged()
    {
        var evt = new IntegrationEvent { Payload = """{"total":1}""" };

        var request = new GenericPensionProviderAdapter().Build(evt);

        Assert.Equal("/contributions/schedules", request.Path);
        Assert.Equal(evt.Payload, request.Body);
    }
}
