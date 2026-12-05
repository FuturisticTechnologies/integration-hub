using Payroll.Platform;
using Xunit;

namespace Integration.Hub.Tests;

public class MigratorAndIdempotencyTests
{
    [Fact]
    public void Pending_skips_applied_files_and_orders_by_name()
    {
        var applied = new HashSet<string> { "0001_a" };
        var pending = SqlMigrator.Pending(["m/0002_c.sql", "m/0001_a.sql", "m/0001_b.sql"], applied);

        Assert.Equal(["m/0001_b.sql", "m/0002_c.sql"], pending);
        Assert.Empty(SqlMigrator.Pending(pending, new HashSet<string> { "0001_b", "0002_c" }));
    }

    [Fact]
    public void Same_key_same_body_replays_and_different_body_is_409()
    {
        var replay = IdempotencyStore.Resolve("h1", "h1", 202, "{}");
        Assert.Equal(202, replay.StatusCode);

        var ex = Assert.Throws<ApiException>(() => IdempotencyStore.Resolve("h1", "h2", 202, "{}"));
        Assert.Equal(409, ex.StatusCode);
    }
}
