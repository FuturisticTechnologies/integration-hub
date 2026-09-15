using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Integration.Hub.Api.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Payroll.Platform;
using Xunit;

namespace Integration.Hub.Tests;

/// <summary>
/// A retried create must get back the document the first attempt got.
///
/// The store serialised the response with its own web defaults - camelCase,
/// nulls included - while the endpoint writes snake_case without nulls. So the
/// first call answered connection_id and the retry answered connectionId, and a
/// client that read one shape broke on exactly the path idempotency exists for.
/// </summary>
public class IdempotencyReplayTests
{
    [Fact]
    public async Task A_replay_is_byte_for_byte_the_original_response()
    {
        var services = new ServiceCollection()
            .AddLogging()
            // The wire format Program.cs configures.
            .ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
                options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            })
            .BuildServiceProvider();

        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();

        var now = DateTimeOffset.UtcNow;
        var result = new EventResponse(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "pay_run.committed", "Pending",
            "pay-run-42", Attempts: 0, NextAttemptAt: now, LastError: null,
            DeliveredAt: null, CreatedAt: now, UpdatedAt: now);

        await Results.Accepted($"/api/v1/integrations/events/{result.Id}", result).ExecuteAsync(http);
        var original = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());

        var replayed = IdempotencyStore.ResponseBody(http.Request, result);

        Assert.Equal(original, replayed);
    }
}
