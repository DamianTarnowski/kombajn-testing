# Reproduce a duplicate booking in PostgreSQL

A booking service commits a reservation, but the client never receives the response. The client sends the same request again. Does the database contain one booking or two?

This example uses [Kombajn.Scenarios](https://www.nuget.org/packages/Kombajn.Scenarios/0.1.0-preview.2) to find the shortest failing sequence for this case. [Kombajn.Postgres.SchemaPool](https://www.nuget.org/packages/Kombajn.Postgres.SchemaPool/0.1.0-preview.2) gives **every trial a fresh schema** in the same PostgreSQL test database. Both references are pinned to `0.1.0-preview.2`.

**Using GitHub release assets?** [Restore the exact release files](../../CONTRIBUTING.md#use-the-release-files) with `--configfile samples/NuGet.Config`. Keep the database setup below, skip the NuGet.org restore and use `--no-restore` when running. The project defaults to the gallery even if a local package exists.

## Run from the repository root

1. Use the .NET 11 SDK selected by [global.json](../../global.json). Install the .NET 10 targeting pack and runtime to try both targets.
2. Use an empty, disposable PostgreSQL database such as `test_bookings`. The default pool requires a loopback host or local socket and a [test database name](../../src/Kombajn.Postgres.SchemaPool/README.md). Give the test role permission to create schemas in that database. Supply its connection string in `KOMBAJN_TEST_PG` through your local secret provider. Keep credentials out of the repository, shell history and command arguments.
3. Restore from NuGet.org using the root configuration. The project selects that file by default in this checkout because the parent [samples configuration](../NuGet.Config) expects a local package build.

```sh
dotnet restore samples/PostgresRetry --configfile ./NuGet.Config
dotnet run --project samples/PostgresRetry -c Release -f net11.0 --no-restore
dotnet run --project samples/PostgresRetry -c Release -f net10.0 --no-restore
```

With only the .NET 11 runtime, run the first two commands. To use packages built from this checkout instead, follow [Build packages](../../CONTRIBUTING.md#build-packages) and replace `./NuGet.Config` with `samples/NuGet.Config`.

### Expected output

```text
Reduced 5 steps to 2 (reserve, retry).
Reproduced duplicate-booking with seed 17.
The fix passed the replay and the full scenario. All schemas released.
```

## What the example checks

The [program](Program.cs) starts with five writes. Three use unrelated request IDs. Both `reserve` and `retry` use `17-aisle`. The first table accepts both inserts, so the invariant reports `duplicate-booking`.

The runner confirms the failure on a fresh baseline, then tries removing steps. The reduced replay keeps the seed and the two relevant step IDs. The sample checks the invariant ID and failure key again on another empty schema. A database error or failed cleanup cannot count as a successful reproduction.

The corrected table has a primary key on `request_id`. Its insert uses `ON CONFLICT (request_id) DO NOTHING`. Both the same replay and the full five-step scenario must now pass. The invariant also compares the stored IDs with the requested IDs, so discarding every write would fail.

If the variable is missing, the program prints a setup hint and exits with code 2. If the initial attempt cannot reproduce the bug, the exception includes the first available diagnostic or the actual rule violation. The sample exits successfully only if it observes the intended failure, verifies the correction and releases the schemas. The two attempts are sequential. A production service also needs a policy for concurrent requests or different payloads that reuse a key.
