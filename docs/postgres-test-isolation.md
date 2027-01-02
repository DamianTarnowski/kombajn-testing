# Two migrations, one PostgreSQL database

A test creates a table called `reservations`, writes one booking and reads it back. A second test does the same thing with a different booking. Both work alone. In a shared database the second test can find the first table, read the first row or decide it has already applied its migration.

The table name is only part of the problem. A migration tool keeps bookkeeping of its own.

## Start with a question you can test

Can two contexts use the **same table name and the same migration ID** while both schemas are alive?

The [example](../samples/Migrations/Program.cs) starts with an empty test database. It obtains two schema leases, applies the same EF Core migration in each and inserts 17 in one and 29 in the other. It then reads through two fresh contexts. If both contexts point at a shared table, the single-row query cannot return the two expected results.

The contexts need two pieces of information.

```csharp
static BookingContext Open(KombajnSchemaLease lease)
{
    var options = new DbContextOptionsBuilder<BookingContext>()
        .UseNpgsql(lease.GetConnectionString(), npgsql => npgsql.MigrationsHistoryTable(
            KombajnSchemaLease.DefaultMigrationsHistoryTable, lease.MigrationsHistorySchema))
        .Options;
    return new BookingContext(options);
}
```

The connection's [search path](https://www.postgresql.org/docs/current/ddl-schemas.html#DDL-SCHEMAS-PATH) determines where PostgreSQL looks for unqualified names. The example maps the entity to `reservations` without hard-coding a schema. A query that explicitly names `public.reservations` would still target that table.

The second argument of [MigrationsHistoryTable](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/history-table) pins EF's history table to the leased schema. A shared history table can cause the second context to skip work recorded by the first. Keeping `public` out of the default search path also avoids picking up unrelated objects from there.

The example checks history twice. EF returns the migrations it considers applied. A separate read-only transaction inspects the catalog and reads the IDs from the lease's own table. The two lists have to agree.

## Let cleanup fail visibly

Consider an error in the test setup. A view in the second schema now depends on a table in the first. What happens when the first test ends?

[PostgreSQL documents](https://www.postgresql.org/docs/current/sql-dropschema.html) that dropping a schema with `CASCADE` can remove objects in other schemas. That would make the second test fail later, away from the original error.

The [cleanup test](../tests/Kombajn.Postgres.SchemaPool.Tests/IsolationTests.cs) puts a local view in the first schema and a dependent view in the second. Cleanup starts a transaction, checks ownership and tries to remove objects with `RESTRICT`. Dropping the table fails because of the other view. The transaction must roll back. The test queries **both** views afterwards. Reading the local one verifies that an earlier successful drop was rolled back too.

At this point the lease is closed. That says nothing about whether the schema is gone. The caller gets the cleanup exception, and the pool keeps the name in `FailedCleanupSchemas`. The test removes the external dependency before cleaning up its own remaining objects.

## Where the boundary ends

Both schemas still use the same PostgreSQL role and database. They share connection limits, locks and extensions. The example migrates the schemas in sequence and reads in parallel. It makes no claim that parallel migrations would be faster.

This pattern fits trusted integration tests whose SQL can use a configurable search path. A system that requires a fixed schema, changes database-wide settings or tests permissions between roles needs a different boundary.

Try the [two-context example](../CONTRIBUTING.md#run-the-examples-as-package-consumers) against a disposable local database. To explore the failure case, run the test named `AnExternalViewBlocksCleanupAndRestoresObjectsDroppedEarlier`.
