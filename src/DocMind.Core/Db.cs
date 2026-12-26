using DocMind.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Core;

/// Documents, conversations and daily usage. The same model runs on SQLite (laptop) and
/// Cosmos DB (Azure); only the mapping below differs.
public sealed class DocMindDb(DbContextOptions<DocMindDb> options) : DbContext(options)
{
    public DbSet<DocumentRecord> Documents => Set<DocumentRecord>();
    public DbSet<ConversationTurn> Turns => Set<ConversationTurn>();
    public DbSet<UsageDay> Usage => Set<UsageDay>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<DocumentRecord>().Property(d => d.Status).HasConversion<string>();
        if (Database.IsCosmos())
        {
            // Three containers, all inside the free tier's 1000 RU/s (shared at database level in Bicep).
            b.Entity<DocumentRecord>().ToContainer("documents").HasPartitionKey(d => d.Id).HasNoDiscriminator();
            b.Entity<ConversationTurn>().ToContainer("turns").HasPartitionKey(t => t.ConversationId).HasNoDiscriminator()
             .Property(t => t.Ttl).ToJsonProperty("ttl");     // per-item time to live
            b.Entity<UsageDay>().ToContainer("usage").HasPartitionKey(u => u.Id).HasNoDiscriminator();
        }
        else
        {
            b.Entity<ConversationTurn>().HasIndex(t => t.ConversationId);
            // SQLite can't ORDER BY a DateTimeOffset column: store it as ticks.
            b.Entity<DocumentRecord>().Property(d => d.UploadedAt).HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
            b.Entity<ConversationTurn>().Property(t => t.CreatedAt).HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        }
    }
}
