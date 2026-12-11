using Integration.Hub.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Payroll.Platform;

namespace Integration.Hub.Api.Infrastructure;

/// <summary>
/// Lives in the `integration` schema of the shared payroll database, alongside
/// `payroll`, `audit`, `reference` and the RTI service's `rti`.
///
/// Tenant isolation is enforced by row-level security in the migration; the
/// global query filters here are defence in depth, not the primary control.
/// </summary>
public sealed class IntegrationDbContext(
    DbContextOptions<IntegrationDbContext> options, TenantContext tenant) : DbContext(options)
{
    public const string Schema = "integration";

    public DbSet<IntegrationConnection> Connections => Set<IntegrationConnection>();
    public DbSet<IntegrationEvent> Events => Set<IntegrationEvent>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();

    public DbSet<ConnectionAuditEntry> ConnectionAudit => Set<ConnectionAuditEntry>();

    /// <summary>
    /// Set by the background dispatcher, which works across all tenants and so
    /// cannot use the per-request tenant filter.
    /// </summary>
    public bool SuppressTenantFilter { get; set; }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);

        b.Entity<IntegrationConnection>(e =>
        {
            e.ToTable("integration_connections");
            e.HasKey(x => x.Id);

            e.Property(x => x.TenantId).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            e.Property(x => x.Vendor).HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.BaseUrl).HasMaxLength(512).IsRequired();
            e.Property(x => x.CredentialReference).HasMaxLength(256).IsRequired();
            e.Property(x => x.Settings).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.LastCheckError).HasMaxLength(2000);

            // One connection per vendor per kind per tenant.
            e.HasIndex(x => new { x.TenantId, x.Kind, x.Vendor }).IsUnique();

            e.HasQueryFilter(x => SuppressTenantFilter || x.TenantId == tenant.TenantId);
        });

        b.Entity<IntegrationEvent>(e =>
        {
            e.ToTable("integration_events");
            e.HasKey(x => x.Id);

            e.Property(x => x.TenantId).IsRequired();
            e.Property(x => x.EventType).HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            e.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.DedupeKey).HasMaxLength(200).IsRequired();
            e.Property(x => x.LastError).HasMaxLength(2000);

            // The guarantee that a pay run cannot be posted to the same ledger twice.
            e.HasIndex(x => new { x.TenantId, x.ConnectionId, x.DedupeKey }).IsUnique();

            // Drives the dispatcher's "what is due now" query.
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });

            // Drives the events list: newest-first keyset paging, optionally by type.
            e.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt, x.Id });
            e.HasIndex(x => new { x.TenantId, x.ConnectionId, x.EventType, x.CreatedAt });

            e.HasOne<IntegrationConnection>()
                .WithMany()
                .HasForeignKey(x => x.ConnectionId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasQueryFilter(x => SuppressTenantFilter || x.TenantId == tenant.TenantId);
        });

        b.Entity<DeliveryAttempt>(e =>
        {
            e.ToTable("delivery_attempts");
            e.HasKey(x => x.Id);

            e.Property(x => x.TenantId).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(2000).IsRequired();

            e.HasIndex(x => new { x.EventId, x.AttemptNumber });

            e.HasOne<IntegrationEvent>()
                .WithMany()
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasQueryFilter(x => SuppressTenantFilter || x.TenantId == tenant.TenantId);
        });

        b.Entity<ConnectionAuditEntry>(e =>
        {
            e.ToTable("connection_audit");
            e.HasKey(x => x.Id);

            e.Property(x => x.TenantId).IsRequired();
            e.Property(x => x.Action).HasMaxLength(16).IsRequired();
            e.Property(x => x.Changes).HasColumnType("jsonb").IsRequired();

            e.HasIndex(x => new { x.ConnectionId, x.OccurredAt });

            e.HasOne<IntegrationConnection>()
                .WithMany()
                .HasForeignKey(x => x.ConnectionId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasQueryFilter(x => SuppressTenantFilter || x.TenantId == tenant.TenantId);
        });

        base.OnModelCreating(b);
    }
}
