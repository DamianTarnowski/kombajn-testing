# Test a PostgreSQL upgrade with xUnit

Two workers can both create `invoices` and use primary key `1` in the same disposable database. Each lease supplies a separate schema and sets the search path for its connections.

**Using GitHub release assets?** [Restore the exact release files](../../CONTRIBUTING.md#use-the-release-files) with `--configfile samples/NuGet.Config`. Keep the database setup below, skip the NuGet.org restore and use `--no-restore` when running. The project defaults to the gallery even if a local package exists.

## Run the tests

Use the .NET 11 SDK, both targeting packs and both runtimes. Set `KOMBAJN_TEST_PG` to an Npgsql connection string for an existing local test database, for example `Host=127.0.0.1;Database=test_invoices;Username=test_writer`. The role needs permission to connect and create schemas. Supply credentials through your local secret provider.

Run these commands from the repository root.

```sh
dotnet restore samples/XunitMigrations --configfile ./NuGet.Config
dotnet test samples/XunitMigrations -c Release -f net10.0 --no-restore
dotnet test samples/XunitMigrations -c Release -f net11.0 --no-restore
```

Expect **two passing tests per target**. The project references [Kombajn.Postgres.SchemaPool 0.1.0-preview.2](https://www.nuget.org/packages/Kombajn.Postgres.SchemaPool/0.1.0-preview.2) from NuGet.org and works without building the library. You can also copy the project and source files to a clean directory and run `dotnet test` with NuGet.org enabled. A missing database setting fails the tests with a setup hint.

## What to check in your project

[MigrationTests.cs](MigrationTests.cs) starts from two old tables with the same primary key and different amounts. After adding a column it marks one invoice as paid and reads both rows. Replace `UpgradeAsync` with your own migration. Keep the two original rows and independent reads as assertions.

The second test deliberately inserts a duplicate primary key. It checks the PostgreSQL error code and constraint name, then looks for the released schema using a fresh connection. A cleanup error also fails the test.

Use the connection supplied by the lease, or configure your data layer with its schema name. Close connections and data sources before the callback returns. If your application always writes to `public.invoices`, creates databases, or needs independent user permissions, use a separate test database for each worker. Schemas share the database and privileges of the test role.

The first test holds two leases at once. It uses its own pool with the default limit of four. If you [share a pool](../../USAGE.md#postgresql) across a larger suite, count simultaneous leases, including nested calls. A request over the limit fails immediately.
