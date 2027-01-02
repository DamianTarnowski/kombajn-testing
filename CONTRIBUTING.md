# Contributing to Kombajn

For a bug report, include the smallest scenario or migration that still fails, the expected result and the actual result. Give the package, .NET and PostgreSQL versions that matter. Remove personal data and connection strings. A failing test that runs on a disposable database is especially useful.

For changes to the libraries, keep both target frameworks working. Run the tests relevant to the change, add a focused regression test and update the package README if usage changes. Keep source examples independent of private infrastructure.

## Build packages

For local development, use a Git clone of `https://github.com/DamianTarnowski/kombajn-testing.git` and the .NET 11 SDK with the .NET 10 targeting pack. To run both test targets, install the .NET 10 and .NET 11 runtimes. Run these commands from the repository root.

```sh
dotnet restore Kombajn.Testing.slnx
dotnet pack src/Kombajn.Scenarios -c Release --no-restore -o artifacts/packages -p:DeterministicTimestamp=1798848000
dotnet pack src/Kombajn.Postgres.SchemaPool -c Release --no-restore -o artifacts/packages -p:DeterministicTimestamp=1798848000
```

Each package contains the two target frameworks, XML documentation, a package icon and its own README. Packaging also compares the public API with 0.1.0-preview.1. Matching symbol packages contain portable PDBs. Release builds from the official Git checkout include [Source Link](https://learn.microsoft.com/en-us/dotnet/standard/library-guidance/sourcelink) for the exact commit.

The commands use the same [NuGet timestamp](https://learn.microsoft.com/en-us/nuget/create-packages/deterministic-packages) for this preview (2027-01-02 00:00 UTC). Use the same Git commit, SDK, dependency files and timestamp when comparing unsigned build outputs. NuGet.org adds a repository signature to published packages.

## Use the release files

You can use the [release assets](https://github.com/DamianTarnowski/kombajn-testing/releases/tag/v0.1.0-preview.2) without building the libraries. From a matching checkout, save the two `.nupkg` files, both `.snupkg` files and `SHA256SUMS.txt` under `artifacts/packages/`. Verify the files before restoring.

```sh
(cd artifacts/packages && sha256sum --check SHA256SUMS.txt)
dotnet restore samples/PostgresRetry --configfile samples/NuGet.Config
dotnet restore samples/XunitMigrations --configfile samples/NuGet.Config
```

This configuration maps the two Kombajn package IDs to the local directory. Dependencies come from NuGet.org. Both projects default to the gallery in a checkout, even when local packages are present. Keep the explicit `--configfile` above, follow the database setup in each sample and run its commands with `--no-restore`. Use a fresh package cache to rule out an earlier restore of the same version. To use the NuGet.org distribution, select the root `NuGet.Config` once the version is indexed. The repository signature can change the archive hash.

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
