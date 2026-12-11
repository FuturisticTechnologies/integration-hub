using Integration.Hub.Api.Application;
using Integration.Hub.Api.Domain;
using Integration.Hub.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Payroll.Platform;
using Xunit;

namespace Integration.Hub.Tests;

/// <summary>
/// Connection and event requests through IntegrationService. Each call gets a
/// fresh context over the same in-memory store, so a test sees what was saved.
///
/// The in-memory store enforces neither column sizes nor unique indexes, and
/// that is the point: anything these requests get past the service here would
/// have reached Postgres, and come back from it as a 500.
/// </summary>
public class IntegrationServiceTests
{
    private readonly DbContextOptions<IntegrationDbContext> _options =
        new DbContextOptionsBuilder<IntegrationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private readonly TenantContext _tenant =
        new() { TenantId = Guid.NewGuid(), UserId = Guid.NewGuid(), IsResolved = true };

    public static TheoryData<CreateConnectionRequest> UnstorableConnections => new()
    {
        Xero() with { Vendor = null! },                                         // was a NullReferenceException
        Xero() with { Vendor = "   " },                                         // was stored as an empty vendor
        Xero() with { Vendor = new string('v', 65) },                           // vendor is varchar(64)
        Xero() with { DisplayName = new string('d', 129) },                     // display_name is varchar(128)
        Xero() with { BaseUrl = "https://api.xero.com/" + new string('p', 500) }, // base_url is varchar(512)
    };

    [Theory]
    [MemberData(nameof(UnstorableConnections))]
    public async Task A_connection_field_the_table_cannot_hold_is_refused(CreateConnectionRequest request)
    {
        var error = await Assert.ThrowsAsync<ApiException>(() => Service().CreateConnectionAsync(request, default));

        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public async Task A_padded_vendor_is_the_vendor_already_registered()
    {
        // Stored trimmed but compared untrimmed, " Xero " missed the existing
        // connection and went on to hit the unique index.
        await Service().CreateConnectionAsync(Xero(), default);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            Service().CreateConnectionAsync(Xero() with { Vendor = " Xero " }, default));

        Assert.Equal(409, error.StatusCode);
    }

    [Theory]
    [InlineData(65, 20)]  // event_type is varchar(64)
    [InlineData(20, 201)] // dedupe_key is varchar(200)
    public async Task An_event_field_the_table_cannot_hold_is_refused(int eventTypeLength, int dedupeKeyLength)
    {
        var connection = await Service().CreateConnectionAsync(Xero(), default);

        var error = await Assert.ThrowsAsync<ApiException>(() => Service().EnqueueAsync(new EnqueueEventRequest
        {
            ConnectionId = connection.Id,
            EventType = new string('e', eventTypeLength),
            DedupeKey = new string('k', dedupeKeyLength),
        }, default));

        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public async Task A_padded_dedupe_key_finds_the_event_it_names()
    {
        // The upstream retry dedupe exists for. Stored trimmed but looked up
        // untrimmed, it missed the original and went on to hit the unique index.
        var connection = await Service().CreateConnectionAsync(Xero(), default);

        var first = await Service().EnqueueAsync(Event(connection.Id, "pay-run-42"), default);
        var retried = await Service().EnqueueAsync(Event(connection.Id, " pay-run-42 "), default);

        Assert.Equal(first.Id, retried.Id);
    }

    [Fact]
    public async Task An_event_left_delivering_by_an_interrupted_dispatch_can_be_replayed()
    {
        // The dispatcher claims an event as Delivering before it calls the
        // vendor. Stopped between the claim and the outcome - a deploy, a
        // crash - it left the event there, and replay refused anything
        // Delivering, so nothing could ever move it again.
        var connection = await Service().CreateConnectionAsync(Xero(), default);
        var evt = await Service().EnqueueAsync(Event(connection.Id, "pay-run-42"), default);
        await ClaimAsync(evt.Id, at: DateTimeOffset.UtcNow.AddHours(-1));

        var replayed = await Service().ReplayAsync(evt.Id, default);

        Assert.Equal(nameof(EventStatus.Pending), replayed.Status);
    }

    [Fact]
    public async Task An_event_still_being_delivered_is_not_replayed()
    {
        // Replaying mid-delivery would post the event to the vendor twice.
        var connection = await Service().CreateConnectionAsync(Xero(), default);
        var evt = await Service().EnqueueAsync(Event(connection.Id, "pay-run-42"), default);
        await ClaimAsync(evt.Id, at: DateTimeOffset.UtcNow);

        var error = await Assert.ThrowsAsync<ApiException>(() => Service().ReplayAsync(evt.Id, default));

        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task Disabling_abandons_pending_events_and_enabling_does_not_resurrect_them()
    {
        var connection = await Service().CreateConnectionAsync(Xero(), default);
        var evt = await Service().EnqueueAsync(Event(connection.Id, "pay-run-1"), default);

        var disabled = await Service().DisableConnectionAsync(connection.Id, default);
        Assert.Equal(nameof(ConnectionStatus.Disabled), disabled.Status);

        var abandoned = await Service().GetEventAsync(evt.Id, default);
        Assert.Equal(nameof(EventStatus.Abandoned), abandoned.Status);
        Assert.False(string.IsNullOrWhiteSpace(abandoned.LastError));

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            Service().EnqueueAsync(Event(connection.Id, "pay-run-2"), default));
        Assert.Equal(409, error.StatusCode);

        await Service().EnableConnectionAsync(connection.Id, default);

        Assert.Equal(nameof(EventStatus.Abandoned), (await Service().GetEventAsync(evt.Id, default)).Status);

        await using var db = new IntegrationDbContext(_options, _tenant);
        Assert.Equal(new[] { "disabled", "enabled" },
            await db.ConnectionAudit.OrderBy(a => a.OccurredAt).Select(a => a.Action).ToArrayAsync());
    }

    [Fact]
    public async Task Update_applies_create_validation_and_audits_the_change()
    {
        var connection = await Service().CreateConnectionAsync(Xero(), default);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            Service().UpdateConnectionAsync(connection.Id, new UpdateConnectionRequest { BaseUrl = "ftp://x" }, default));
        Assert.Equal(400, error.StatusCode);

        var updated = await Service().UpdateConnectionAsync(
            connection.Id, new UpdateConnectionRequest { DisplayName = "Renamed" }, default);
        Assert.Equal("Renamed", updated.DisplayName);

        await using var db = new IntegrationDbContext(_options, _tenant);
        var audit = await db.ConnectionAudit.SingleAsync();
        Assert.Equal(_tenant.UserId, audit.ChangedByUserId);
    }

    /// <summary>What the dispatcher's claim UPDATE does before it calls the vendor.</summary>
    private async Task ClaimAsync(Guid eventId, DateTimeOffset at)
    {
        await using var db = new IntegrationDbContext(_options, _tenant);
        var evt = await db.Events.SingleAsync(e => e.Id == eventId);
        evt.Status = EventStatus.Delivering;
        evt.UpdatedAt = at;
        await db.SaveChangesAsync();
    }

    private IntegrationService Service() =>
        new(new IntegrationDbContext(_options, _tenant), new NoConnectors(), new NoSecrets(), _tenant,
            NullLogger<IntegrationService>.Instance);

    private static CreateConnectionRequest Xero() => new()
    {
        Kind = "Accounting",
        Vendor = "Xero",
        DisplayName = "Xero ledger",
        BaseUrl = "https://api.xero.com",
        CredentialReference = "tenant-a/xero",
    };

    [Fact]
    public async Task Events_page_through_every_row_and_stay_stable_as_new_ones_arrive()
    {
        var connection = await Service().CreateConnectionAsync(Xero(), default);
        for (var i = 0; i < 5; i++)
        {
            await Service().EnqueueAsync(Event(connection.Id, $"run-{i}"), default);
        }

        var first = await Service().ListEventsAsync(null, null, null, null, null, null, null, 2, default);
        await Service().EnqueueAsync(Event(connection.Id, "run-late"), default);   // arrives mid-paging

        var seen = first.Items.Select(e => e.DedupeKey).ToList();
        var cursor = first.NextCursor;
        while (cursor is not null)
        {
            var page = await Service().ListEventsAsync(null, null, null, null, null, null, cursor, 2, default);
            seen.AddRange(page.Items.Select(e => e.DedupeKey));
            cursor = page.NextCursor;
        }

        Assert.Equal(5, seen.Distinct().Count());
        Assert.DoesNotContain("run-late", seen);

        var byKey = await Service().ListEventsAsync(null, null, null, "run-3", null, null, null, null, default);
        Assert.Single(byKey.Items);
    }

    private static EnqueueEventRequest Event(Guid connectionId, string dedupeKey) => new()
    {
        ConnectionId = connectionId,
        EventType = "pay_run.committed",
        DedupeKey = dedupeKey,
    };

    private sealed class NoSecrets : ISecretResolver
    {
        public string? Resolve(Guid tenantId, string credentialReference) => null;
    }

    private sealed class NoConnectors : IConnectorFactory
    {
        public IOutboundConnector For(IntegrationConnection connection) =>
            throw new NotSupportedException("Nothing here delivers or probes.");
    }
}
