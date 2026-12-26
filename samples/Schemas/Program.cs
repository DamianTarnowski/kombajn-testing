using System;
using System.Linq;
using System.Threading.Tasks;
using Kombajn.Postgres;

var connectionString = Environment.GetEnvironmentVariable("KOMBAJN_TEST_PG")
    ?? throw new InvalidOperationException("Supply the connection string of a disposable test database.");

await using var pool = KombajnSchemaPool.FromConnectionString(connectionString);
await using (var first = await pool.LeaseAsync())
await using (var second = await pool.LeaseAsync())
{
    if (first.SchemaName == second.SchemaName)
        throw new InvalidOperationException("Expected two different schemas.");

    var values = await Task.WhenAll(StoreAsync(first, 17), StoreAsync(second, 29));
    if (!values.SequenceEqual([17, 29]))
        throw new InvalidOperationException("The test data crossed a schema boundary.");
}

if (pool.ActiveLeaseCount != 0 || pool.FailedCleanupSchemas.Count != 0)
    throw new InvalidOperationException("Schema cleanup did not complete.");

Console.WriteLine("Two schemas, two independent values, no active leases.");

static async Task<int> StoreAsync(KombajnSchemaLease lease, int value)
{
    await using var connection = await lease.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "CREATE TABLE items (id integer PRIMARY KEY)";
    await command.ExecuteNonQueryAsync();

    command.CommandText = "INSERT INTO items VALUES ($1)";
    command.Parameters.AddWithValue(value);
    await command.ExecuteNonQueryAsync();

    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM items";
    return (int)(await command.ExecuteScalarAsync())!;
}
