![Kombajn. Shrink a failing test. Replay it on fresh data. Testing for .NET 10 and 11.](docs/assets/kombajn.png)

[![Kombajn.Scenarios on NuGet](https://img.shields.io/nuget/vpre/Kombajn.Scenarios?label=Scenarios&color=ffb725&labelColor=102739)](https://www.nuget.org/packages/Kombajn.Scenarios/)
[![Kombajn.Postgres.SchemaPool on NuGet](https://img.shields.io/nuget/vpre/Kombajn.Postgres.SchemaPool?label=SchemaPool&color=57e5c5&labelColor=102739)](https://www.nuget.org/packages/Kombajn.Postgres.SchemaPool/)
[![Apache License 2.0](https://img.shields.io/badge/license-Apache%202.0-495d70?labelColor=102739)](LICENSE)

# One booking. Two rows. Which steps caused it?

A reservation succeeds, but the reply never gets back to the client. The test also books three other seats. When the client retries, the aisle seat is booked twice.

**[Download Replay Lab](https://github.com/DamianTarnowski/kombajn-testing/releases/download/v0.1.0-preview.2/Kombajn.ReplayLab.html)** (994 KiB). Open the HTML file offline and toggle the five requests. Which two are enough to book the seat twice? Compare all 32 recorded outcomes before and after the fix. No SDK or database required.

**Kombajn** gives you two independent .NET libraries. **Scenarios** cuts the failing sequence down to `reserve` and `retry`. **SchemaPool** lets each attempt start with fresh tables in its own PostgreSQL schema.

[Run the example](#run-the-example) · [Choose a package](#choose-a-package) · [Test an EF Core migration](docs/postgres-test-isolation.md) · [Usage guide](USAGE.md)

## Run the example

With the .NET 11 SDK, run the [single-file demo](demo/Booking.cs) straight from a checkout. It uses the library source and runs entirely in memory.

```sh
git clone https://github.com/DamianTarnowski/kombajn-testing.git
cd kombajn-testing
dotnet run --file demo/Booking.cs
```

```text
Reduced 5 steps to 2 (reserve, retry).
Reproduced duplicate-booking with seed 17.
The fix passed the replay and the full scenario.
```

The example first proves the bug, then runs the two steps again on fresh state. It accepts a reduction only when **the same rule fails for the same reason**. The fix must keep every requested booking and store each request exactly once.

Try the [PostgreSQL version](samples/PostgresRetry/README.md) to see the same failure in a database. The fix uses a primary key and `ON CONFLICT DO NOTHING`. Both versions verify the replay and the original five steps.

## Choose a package

**Preview 2** is available as [release files](https://github.com/DamianTarnowski/kombajn-testing/releases/tag/v0.1.0-preview.2) with symbols and SHA-256 checksums. The badges above track NuGet.org. If the gallery shows an earlier version, [use the release files as a local feed](CONTRIBUTING.md#use-the-release-files).

| If you need to… | Install | Start here |
| --- | --- | --- |
| Find the operations that reproduce a failure | [**Kombajn.Scenarios**](https://www.nuget.org/packages/Kombajn.Scenarios/) | [Replay a duplicate booking](src/Kombajn.Scenarios/README.md) |
| Use the same table names in parallel tests | [**Kombajn.Postgres.SchemaPool**](https://www.nuget.org/packages/Kombajn.Postgres.SchemaPool/) | [Open two schemas](src/Kombajn.Postgres.SchemaPool/README.md) |
| Check an upgrade and cleanup in xUnit | SchemaPool | [Copy a two-file test project](samples/XunitMigrations/README.md) |
| Reproduce a retry with real SQL writes | Both packages | [Run the five-step example](samples/PostgresRetry/README.md) |

Both packages target **.NET 10 and 11**. Scenarios has no package dependencies. SchemaPool depends directly on **Npgsql 10.0.4 or later**. No container, hosted service or particular test framework is required.

## What makes a reproduction trustworthy?

### A shorter sequence can be the wrong answer

Deleting a prerequisite might turn a duplicate booking into a missing booking. Scenarios keeps the invariant ID and failure key together. A different failure cannot replace the original. If a candidate throws or cleanup fails, reduction stops as incomplete.

```csharp
var original = await runner.RunAsync(scenario);
var reduced = await runner.ReduceAsync(scenario, original);
reduced.ThrowIfNotComplete();

var replay = await runner.ReplayAsync(scenario, reduced.Best.Replay);
```

A completed reduction rules out every single-step deletion. A shorter sequence may still exist. You supply the steps, the state factory and the checks. The [usage guide](USAGE.md#scenarios) covers replay, cancellation and reproducibility.

### The second migration should actually run

Two tests both create `items` in the same database. One inserts **17** and the other **29**. Each test must see only its own row and its own migration history. A shared history table can otherwise make the second migration appear finished before it runs.

[Walk through the two migrations](docs/postgres-test-isolation.md), then see why a view in another schema can make cleanup roll back. SchemaPool uses transactional `RESTRICT` cleanup and reports the dependency.

Use a disposable test database and trusted test code. Schema names isolate unqualified SQL within a shared database role. For fixed `public` mappings, separate roles or database-wide changes, use separate databases. For a test confined to a single connection, a transaction rollback may be enough.

## Work with the project

- [Build the packages and run the test suites](CONTRIBUTING.md)
- [Run all examples as package consumers](CONTRIBUTING.md#run-the-examples-as-package-consumers)
- [Check the release notes](CHANGELOG.md) or [report a reproducible problem](https://github.com/DamianTarnowski/kombajn-testing/issues/new)

*Kombajn* is Polish for a combine harvester. These libraries grew out of testing .NET and Blazor applications where the hardest part of a bug was finding the few actions that made it happen again.

[Apache License 2.0](LICENSE) · [Notice](NOTICE)
