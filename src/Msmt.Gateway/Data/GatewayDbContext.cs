using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Msmt.Gateway.Data;

public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options)
{
    public DbSet<OutboundMessage> OutboundMessages => Set<OutboundMessage>();

    public DbSet<InboundMessage> InboundMessages => Set<InboundMessage>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // SQLite cannot compare or order DateTimeOffset in SQL; store UTC ticks so the outbox query runs in the database.
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
        configurationBuilder.Properties<Enum>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboundMessage>(e =>
        {
            e.HasIndex(m => new { m.Status, m.NextAttemptAt });
            e.Property(m => m.Destination).IsRequired();
            e.Property(m => m.Body).IsRequired();
            e.Property(m => m.Precedence).HasConversion<int>(); // numeric so the outbox can order by it
        });

        modelBuilder.Entity<InboundMessage>(e =>
        {
            e.HasIndex(m => new { m.SenderSubject, m.BodySha256 });
            e.Property(m => m.Body).IsRequired();
        });
    }

    private sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
}
