# Kombajn.Postgres.SchemaPool

```sh
dotnet add package Kombajn.Postgres.SchemaPool --version 0.1.0-preview.1
```

[Examples and usage guide](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.1/USAGE.md) · [Apache 2.0 license](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.1/LICENSE)

Give each integration test a fresh schema in one existing PostgreSQL test database. Two tests can create the same unqualified table name at the same time. The only direct NuGet dependency is Npgsql. The package targets .NET 10 and .NET 11.

## Use your own connection string

Pass the string directly to `KombajnSchemaPool.FromConnectionString(connectionString)`. You can obtain it from your test configuration, a secret store or a local environment variable. The library needs neither a test farm nor a database container.

Start with an **empty, disposable test database** owned by a non-administrative test role. The role needs permission to connect and create schemas. The library does not create databases or roles. By default the target must be local and the database name must start with `test_` or `kombajn_`, or end in `_test`, `_tests` or `_sandbox`. Never use a production or shared application database.

## Try two simultaneous leases

The console below reads the connection string from `KOMBAJN_TEST_PG` so it stays out of source code and process arguments. It opens two leases at once, writes separate values to identically named tables and waits for both schemas to be cleaned up.

```csharp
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
```

Expected output is `Two schemas, two independent values, no active leases.`

## Pick a lifetime

- `RunInSchemaAsync` scopes a callback to one lease and cleans up even if the operation fails. If the callback and cleanup both fail, the resulting aggregate contains both errors.
- `LeaseAsync` accepts an optional initializer with a connection and schema name. `LeaseWithAsync` passes the whole lease to your initializer. Explicit leases require `await using`.
- `OpenConnectionAsync` returns a connection you must close. `CreateDataSource` registers a source for disposal with the lease. Stop your application and close connections before disposing the lease.
- `GetConnectionString()` supplies a scoped string for an ORM. It may contain credentials. Never write it to test output.

## What the schema isolates

The default search path contains only the generated schema. Schema-qualified SQL, fixed ORM mappings and explicitly shared objects can still reach other schemas. Use this tool with trusted tests. A schema is a namespace within the same database and role.

`InspectSchemaAsync` reads catalog information and optional EF Core migration IDs in a read-only repeatable-read transaction. Set EF Core's migrations history schema to `lease.MigrationsHistorySchema` if you use EF Core. Budget for each distinct Npgsql pool, concurrent migrations and the database role's connection limit. The package does not provide an EF Core adapter.

The defaults allow four simultaneous leases, four physical connections **per Npgsql pool**, one registered data source per lease and two concurrent management operations. Opening connections from both a connection string and a separate data source can create two pools. The concurrency limit rejects excess leases immediately.

## Cleanup

On disposal, the library checks the database, schema owner and lease marker. It uses a bounded transactional plan with [PostgreSQL RESTRICT](https://www.postgresql.org/docs/current/sql-dropschema.html). Unsupported objects or external dependencies can prevent cleanup. Treat the exception as a failed test and inspect the disposable database.

`ActiveLeaseCount` counts active leases. Check `FailedCleanupSchemas` for names involved in earlier cleanup failures, even when the active count is zero. Disposing a failed lease again returns the original failure. The pool does not retry destructive operations on a failed lease. If the callback and cleanup can both fail, prefer `RunInSchemaAsync` to preserve both causes.

The default omits `public`. Enable `IncludePublicInSearchPath` only if you control that schema and need its objects. Review [PostgreSQL search path semantics](https://www.postgresql.org/docs/current/ddl-schemas.html#DDL-SCHEMAS-PATH) before doing so.
