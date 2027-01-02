# Choosing a test boundary

## PostgreSQL

Create the pool once per suite. Set parallelism to match the number of tests that can hold leases at the same time. A fifth simultaneous request against the default four-lease limit fails immediately. There is no queue for new leases.

The following configuration illustrates a budget for a small test process. Pass the connection string through your own configuration. Never include it in test output.

```csharp
using System;
using Kombajn.Postgres;

var connectionString = Environment.GetEnvironmentVariable("KOMBAJN_TEST_PG")
    ?? throw new InvalidOperationException("Set up a disposable PostgreSQL test database.");

var options = new KombajnSchemaPoolOptions
{
    MaxConcurrentLeases = 4,
    MaxPoolSizePerLease = 4,
    MaxDataSourcesPerLease = 1,
    MaxConcurrentAdminOperations = 2,
    CleanupTimeout = TimeSpan.FromSeconds(30),
    IncludePublicInSearchPath = false
};

await using var pool = KombajnSchemaPool.FromConnectionString(connectionString, options);
```

With a single Npgsql pool per lease, four leases with four connections each can demand 16 application connections and up to two concurrent management connections. Using an independent data source **and** connections created from a connection string can double the application part. Add capacity for other processes and for connections created outside these limits. An EF Core context factory can own pools of its own.

| Setting | Contract |
|---|---|
| `SchemaPrefix` | Use a lowercase ASCII letter first and then letters, digits or underscores. The total length is 2 to 21 characters. The `pg_` prefix is reserved. |
| `MaxLeases` | Lifetime budget across the whole pool, including leases already returned. Default 4096. |
| `MaxConcurrentLeases` | Counts active and initializing leases. Match the parallelism of the test runner to this limit. |
| `MaxPoolSizePerLease` | Upper bound on each connection pool, independent of how many such pools a consumer creates. |
| `MaxDataSourcesPerLease` | Applies to data sources created through the lease. An application owns and closes sources it creates by other means. |
| `MaxConcurrentAdminOperations` | Limits simultaneous management connections. These run as the supplied test role. |
| `CleanupTimeout` | Applies to individual operations. Waiting for a management slot and draining outstanding work have their own budgets. |
| `IncludePublicInSearchPath` | Disabled by default. Review where extensions and shared objects live before enabling it. |
| `RequireLoopbackHost` | Enabled by default. For a remote CI database, first verify that the role and database exist for disposable tests only. |
| `AllowNonStandardDatabaseName` | Disabled by default. System database names remain prohibited. Prefer a standard name such as `test_bookings`. |

The connection string must name the database explicitly. The pool rejects nonempty `Options`, including options that set the search path. Do not enable multiplexing. Npgsql 11 no longer accepts that setting, even when set to false.

### When cleanup reports an error

1. Preserve the exception. Prefer `RunInSchemaAsync` when you need both an operation error and a cleanup error.
2. Check `FailedCleanupSchemas`. The names describe the history of the pool. Repeating disposal of a failed lease reports that failure again.
3. Close contexts, commands, streams and application-owned data sources. Inspect dependencies in the disposable database. Resolve only the objects owned by your test, then verify the affected schema explicitly.
4. Keep cleanup failures visible in the test result. Zero active leases alone does not confirm that all objects are gone.

See [the two-context example](samples/Migrations/Program.cs) and [the rollback test](tests/Kombajn.Postgres.SchemaPool.Tests/IsolationTests.cs).

## Scenarios

`RunAsync` checks the initial state, then checks each completed operation. Its replay lists the **requested** steps. A violation can leave an unexecuted suffix. Reduction tests subsequences of the requested replay, so a candidate may omit a necessary setup step or reach a different operation. When the original sequence contains steps you do not want to run, first verify the executed prefix and the exact failure identity. See [the executable test](tests/Kombajn.Scenarios.Tests/ScenarioRunnerTests.cs).

`Inconclusive` includes a null state from a factory, an invalid check, a failed setup or cleanup, exceptions, caller cancellation and a healthy replay with no operations. An inconclusive candidate stops reduction. An empty candidate with a healthy initial state is the special case used to test whether the last operation is necessary.

A delegate can time out independently of the caller. The diagnostic records an exception when the caller's token was still active. If cancellation has already been requested, a cancellation exception during cleanup can coincide with that request. Inspect the stage and cleanup result as well as the cancellation flag. The report cannot infer who caused an individual timeout.

`Complete` means that no single deletion reproduced the same invariant ID and failure key within the checked candidates. Always treat an exhausted budget as an incomplete reduction.

## Turn three steps into a two-step failure

A checkout charges a customer twice after a retry. Did refreshing the page matter?

Start in an empty directory outside this repository. Use the .NET 10 or 11 SDK and the console template's default implicit usings.

```sh
dotnet new console -n Checkout
cd Checkout
dotnet add package Kombajn.Scenarios --version 0.1.0-preview.2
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

## Install from a local feed

To use the [checkout example](#turn-three-steps-into-a-two-step-failure) with a locally built package, [build both packages](CONTRIBUTING.md#build-packages) first. Use Bash in the repository root and an unused sibling directory named `Checkout`.

```sh
dotnet new console --no-restore --output ../Checkout
cp samples/Checkout.NuGet.Config ../Checkout/NuGet.Config
mkdir ../Checkout/feed
cp artifacts/packages/Kombajn.Scenarios.0.1.0-preview.2.nupkg ../Checkout/feed/
cd ../Checkout
dotnet add package Kombajn.Scenarios --version 0.1.0-preview.2 --no-restore
dotnet restore --configfile NuGet.Config
```

Copy the 15 lines from the quick start into `Program.cs` and run `dotnet run --no-restore`. Expect `pay, retry`. The console project maps the scenario package to a relative folder. Move `feed/` and `NuGet.Config` with the project, including the package inside it. You can leave `bin/` and `obj/` behind. The script above applies only to local builds.

The first `dotnet restore --configfile NuGet.Config` selects that configuration explicitly. Subsequent implicit restores, such as a plain `dotnet run`, also read [inherited NuGet settings](https://learn.microsoft.com/en-us/nuget/consume-packages/configuring-nuget-behavior). If an installation restricts sources, requires signed packages or supplies fallback folders, check its policy before using unsigned local builds. You do not need to change global settings or clear a shared cache. A warm cache can retain the original package path after a move.

## Repeat the package build

To compare two builds of this preview on Linux, use the [manual build script](eng/repeat-pack.sh). It requires Bash, GNU core utilities, findutils, `cmp`, the .NET 11 SDK and the .NET 10 targeting pack. A local PostgreSQL installation is unnecessary for this check. Use a clean Git clone with `origin` pointing to the official GitHub repository. The script builds the files committed at `HEAD`. Give it a private work directory outside the repository. Choose a new directory whose parent already exists.

```sh
work="$HOME/kombajn-package-trial"
bash eng/repeat-pack.sh prepare "$work"
```

Preparation uses NuGet.org. It runs a restore for both library projects, generates dependency [lock files](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files#locking-dependencies) and checks the signatures of the downloaded packages with [dotnet nuget verify](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify). Review the output and `prepare/checkout/signatures.log` before proceeding. Keep signature and certificate checks enabled. Protect this work directory as you would your source tree. Its checksums detect changes but cannot authenticate a modified directory.

```sh
bash eng/repeat-pack.sh first "$work"
bash eng/repeat-pack.sh second "$work"
```

Each build starts with a copy of the **expanded global packages folder** from preparation, including the original archives. The local package source points at that same directory. The script compares the contents of the expanded files, archives, SDK version, lock files and project inputs before and after each build. This tests repeatability with a prepared cache. A restore into a completely empty cache from signed archives is a different test and can involve certificate checks.

The copies use locked mode and the same [timestamp](https://learn.microsoft.com/en-us/nuget/create-packages/deterministic-packages) during packing. Each copy's `NuGet.Config` selects the local directory during restore and pack. The original checkout stays unchanged.

Compare `first/checkout/outputs.sha256` and `second/checkout/outputs.sha256`. The last command also does this automatically. A match covers two package archives and two symbol archives. It says nothing about packages built from a different dependency snapshot or SDK. These lock files describe this build and do not pin downstream applications.

Before distributing a build, check that its commit and release tag are public and that each Source Link URL points to the expected source file. The comparison script does not publish packages or check remote tags.

The script does not enforce network isolation. To test that property, run the two build commands under an independent network policy and check the connection counters for each command. A successful build alone cannot prove that the tools made no connection attempts. Preparing fresh dependencies can require network access even with a local package source.

Every phase requires a fresh directory. If one fails, inspect the output and start a new trial at a new path. Keep the four packages you need and discard the work directory when finished.
