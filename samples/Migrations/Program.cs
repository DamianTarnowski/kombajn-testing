using System;
using System.Linq;
using System.Threading.Tasks;
using Kombajn.Postgres;
using Microsoft.EntityFrameworkCore;

var connectionString = Environment.GetEnvironmentVariable("KOMBAJN_TEST_PG")
    ?? throw new InvalidOperationException("Set up a disposable PostgreSQL test database.");

await using var pool = KombajnSchemaPool.FromConnectionString(connectionString);
await using (var left = await pool.LeaseAsync())
await using (var right = await pool.LeaseAsync())
{
    // Keep both leases alive. A single shared history table would suppress the second migration.
    await RunMigrationAsync(left, 17);
    await RunMigrationAsync(right, 29);

    var values = await Task.WhenAll(ReadAsync(left), ReadAsync(right));
    if (!values.SequenceEqual([17, 29]))
        throw new InvalidOperationException("The two contexts did not read their own rows.");
}

if (pool.ActiveLeaseCount != 0 || pool.FailedCleanupSchemas.Count != 0)
    throw new InvalidOperationException("Schema cleanup did not complete.");

Console.WriteLine("Two independent EF Core migrations, two history tables, 17 and 29.");

static BookingContext Open(KombajnSchemaLease lease)
{
    var options = new DbContextOptionsBuilder<BookingContext>()
        .UseNpgsql(lease.GetConnectionString(), npgsql => npgsql.MigrationsHistoryTable(
            KombajnSchemaLease.DefaultMigrationsHistoryTable, lease.MigrationsHistorySchema))
        .Options;
    return new BookingContext(options);
}

static async Task RunMigrationAsync(KombajnSchemaLease lease, int id)
{
    await using var db = Open(lease);
    await db.Database.MigrateAsync();
    db.Add(new Reservation { Id = id });
    await db.SaveChangesAsync();

    var snapshot = await lease.InspectSchemaAsync();
    var applied = await db.Database.GetAppliedMigrationsAsync();
    if (!snapshot.HasMigrationsHistoryTable || !snapshot.Tables.Contains("reservations")
        || !snapshot.AppliedMigrations.SequenceEqual([InitialReservations.MigrationId])
        || !snapshot.AppliedMigrations.SequenceEqual(applied))
        throw new InvalidOperationException("The lease and EF Core disagree about the migration.");
}

static async Task<int> ReadAsync(KombajnSchemaLease lease)
{
    await using var db = Open(lease);
    return await db.Reservations.Select(r => r.Id).SingleAsync();
}

public sealed class Reservation
{
    public int Id { get; set; }
}

public sealed class BookingContext(DbContextOptions<BookingContext> options) : DbContext(options)
{
    public DbSet<Reservation> Reservations => Set<Reservation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<Reservation>();
        entity.ToTable("reservations");
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
    }
}
