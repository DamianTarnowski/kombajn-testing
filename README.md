# Kombajn Testing

Run parallel PostgreSQL tests in **one database without Docker**. Each test gets its own schema and EF Core migration history. Transactional `RESTRICT` cleanup exposes dependencies between tests.

**Shrink a failing scenario and replay it with the original seed.** Keep the same failure while removing unnecessary steps. The scenario runner has no package dependencies.

**.NET 10 and 11** · [PostgreSQL walkthrough](docs/postgres-test-isolation.md) · [Usage guide](USAGE.md) · [Apache 2.0](LICENSE)

[![Kombajn.Scenarios on NuGet](https://img.shields.io/nuget/vpre/Kombajn.Scenarios?label=Kombajn.Scenarios)](https://www.nuget.org/packages/Kombajn.Scenarios/)
[![Kombajn.Postgres.SchemaPool on NuGet](https://img.shields.io/nuget/vpre/Kombajn.Postgres.SchemaPool?label=Kombajn.Postgres.SchemaPool)](https://www.nuget.org/packages/Kombajn.Postgres.SchemaPool/)

These two independent libraries grew out of a QA platform that has tested more than a dozen .NET and Blazor applications.

## Turn three steps into a two-step failure

A checkout charges a customer twice after a retry. Did refreshing the page matter?

Start in an empty directory outside this repository. Use the .NET 10 or 11 SDK and the console template's default implicit usings.

```sh
dotnet new console -n Checkout
cd Checkout
dotnet add package Kombajn.Scenarios --version 0.1.0-preview.1
```

Replace `Program.cs` with these 15 lines.

```csharp
using Kombajn.Scenarios;

static ScenarioStep<StringWriter> Record(string step, string entry) =>
    new(step, (log, _) => new ValueTask(log.WriteLineAsync(entry)));

var checkout = new Scenario<StringWriter>("checkout", seed: 17,
    [Record("pay", "charged"), Record("refresh", "viewed"), Record("retry", "charged")],
    [new("charge-once", (log, _) => ValueTask.FromResult(
        log.ToString().Split(Environment.NewLine).Count(e => e == "charged") <= 1
            ? InvariantCheck.Passed() : InvariantCheck.Violated("double-charge")))]);
var runner = new ScenarioRunner<StringWriter>((_, _) => ValueTask.FromResult(new StringWriter()));
var failure = await runner.RunAsync(checkout);
var reduced = await runner.ReduceAsync(checkout, failure);
reduced.ThrowIfNotComplete();
Console.WriteLine(string.Join(", ", reduced.Best.ExecutedStepIds));
```

Run `dotnet run --no-restore`. The output is **`pay, retry`**. The runner removed `refresh` and reproduced the same `double-charge` violation. Each candidate gets a fresh event log.

The [full example](samples/Replay/Program.cs) also replays the reduced sequence and checks the failure identity.

## Reproduce the retry in PostgreSQL

The [combined example](samples/PostgresRetry/README.md) runs five writes against PostgreSQL. It shrinks a duplicate booking to `reserve, retry` and replays those two steps on a fresh schema. After adding a primary key and handling the conflict, both the replay and the original scenario must pass.

The sample uses both published packages directly from NuGet.org. It also checks that no booking was lost and that every schema was released.

## Choose a package

| Package | What you can do | Direct package dependencies |
| --- | --- | --- |
| [Kombajn.Scenarios](src/Kombajn.Scenarios/README.md) | Remove unnecessary operations from a failing scenario. Replay the remaining steps with the original seed. | None |
| [Kombajn.Postgres.SchemaPool](src/Kombajn.Postgres.SchemaPool/README.md) | Run tests against separate schemas in one disposable PostgreSQL database and inspect the schema before cleanup. | Npgsql 10.0.4 minimum |

To try the PostgreSQL package, add it to your test project and supply a connection string for an empty, disposable database. Use a test role that can create schemas.

```sh
dotnet add package Kombajn.Postgres.SchemaPool --version 0.1.0-preview.1
```

Both packages are previews. See the [release notes](CHANGELOG.md) for the scope of this version.

In [Two migrations, one PostgreSQL database](docs/postgres-test-isolation.md), two live schemas use the same table and migration ID. They return 17 and 29. A second test shows what happens when one schema depends on the other and cleanup has to roll back.

## Build packages

For local development, use a Git clone of `https://github.com/DamianTarnowski/kombajn-testing.git` and the .NET 11 SDK with the .NET 10 targeting pack. To run both test targets, install the .NET 10 and .NET 11 runtimes. Run these commands from the repository root.

```sh
dotnet restore Kombajn.Testing.slnx
dotnet pack src/Kombajn.Scenarios -c Release --no-restore -o artifacts/packages -p:DeterministicTimestamp=1798243200
dotnet pack src/Kombajn.Postgres.SchemaPool -c Release --no-restore -o artifacts/packages -p:DeterministicTimestamp=1798243200
```

Each package contains the two target frameworks, XML documentation and its own README. Matching symbol packages contain portable PDBs. Release builds from the official Git checkout include [Source Link](https://learn.microsoft.com/en-us/dotnet/standard/library-guidance/sourcelink) for the exact commit.

The commands use the same [NuGet timestamp](https://learn.microsoft.com/en-us/nuget/create-packages/deterministic-packages) for this preview (2026-12-26 00:00 UTC). Use the same Git commit, SDK, dependency files and timestamp when comparing unsigned build outputs. NuGet.org adds a repository signature to published packages.

## Run the examples as package consumers

Build the local packages first. The [replay example](samples/Replay/Program.cs) demonstrates a duplicate reservation. It needs no database. The sample project uses an exact package version. Its NuGet configuration selects the local package directory for both preview IDs and NuGet.org for third-party dependencies.

```sh
dotnet restore samples/Replay --configfile samples/NuGet.Config
dotnet run --project samples/Replay -c Release -f net11.0 --no-restore
```

It prints `duplicate after reserve, retry`. If you change how the operation handles repeated requests, update the example's expected result as well.

For the [schema example](samples/Schemas/Program.cs), set `KOMBAJN_TEST_PG` through your local secret provider to the connection string of an empty, disposable database such as `test_bookings`. Keep the credentials out of the command line and version control. The role needs permission to create schemas. An ordinary local PostgreSQL installation is sufficient.

```sh
dotnet restore samples/Schemas --configfile samples/NuGet.Config
dotnet run --project samples/Schemas -c Release -f net11.0 --no-restore
```

It prints `Two schemas, two independent values, no active leases.`

The [EF Core example](samples/Migrations/Program.cs) applies a [real migration](samples/Migrations/InitialReservations.cs) twice. Each context gets its own search path and migrations history schema. The same migration ID should appear in both schemas, with one different row per schema. EF Core and its PostgreSQL provider are dependencies of this example only.

```sh
dotnet restore samples/Migrations --configfile samples/NuGet.Config
dotnet run --project samples/Migrations -c Release -f net11.0 --no-restore
```

Use `-f net10.0` for the .NET 10 variant of any example. You can also copy a single sample's source files and project file outside this tree. Point NuGet at the local packages and use `-p:TargetFrameworks=net10.0` on both restore and build if that machine has only the .NET 10 SDK.

To use a locally built package in the checkout example, see [Install from a local feed](USAGE.md#install-from-a-local-feed). For two independent builds from one verified set of dependencies, follow [Repeat the package build](USAGE.md#repeat-the-package-build).

## Test the libraries

```sh
dotnet test tests/Kombajn.Scenarios.Tests -c Release --no-restore
dotnet test tests/Kombajn.Postgres.SchemaPool.Tests -c Release -f net10.0 --no-restore
dotnet test tests/Kombajn.Postgres.SchemaPool.Tests -c Release -f net11.0 --no-restore
```

The PostgreSQL tests require the same variable and a dedicated local test database. Use a test role that can also create temporary test objects in the `public` schema. The tests include parallel leases, dependencies between schemas, cancellation during initialization and cleanup after an exception. Run the PostgreSQL targets one at a time when they use the same database. A missing database setting fails the integration tests.

Review [the cleanup contract](src/Kombajn.Postgres.SchemaPool/README.md#cleanup) before adopting the pool. Explicit database names and credentials belong to the caller. No application deployment or background service is part of these packages.

## License

Kombajn Testing is licensed under the [Apache License, Version 2.0](LICENSE). See [NOTICE](NOTICE) for attribution.
