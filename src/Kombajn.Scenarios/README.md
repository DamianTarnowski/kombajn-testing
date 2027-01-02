![Scenarios. Five operations reduce to reserve and retry with seed 17.](https://raw.githubusercontent.com/DamianTarnowski/kombajn-testing/v0.1.0-preview.2/docs/assets/scenarios.png)

# Kombajn.Scenarios

A client retries a booking and gets two reservations. Which operations do you need to repeat? **Kombajn.Scenarios** removes unrelated steps while preserving the original failure.

**.NET 10 and 11** · No NuGet dependencies.

Install from NuGet.org after indexing, or [use the release files as a local feed](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.2/CONTRIBUTING.md#use-the-release-files).

```sh
dotnet add package Kombajn.Scenarios --version 0.1.0-preview.2
```

[Reproduce a retry in PostgreSQL](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.2/samples/PostgresRetry/README.md) · [Usage guide](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.2/USAGE.md) · [Source](https://github.com/DamianTarnowski/kombajn-testing/tree/v0.1.0-preview.2)

The banner illustrates the five-step PostgreSQL example. The in-memory version below starts with three operations and keeps the same two steps.

## Reproduce a duplicate booking

This example deliberately records a retry twice. The runner removes an unrelated booking and confirms that the same rule still fails for the same reason. Paste the following into a console project's `Program.cs` after adding the package.

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Kombajn.Scenarios;

var scenario = new Scenario<Bookings>("reserve-twice-v1", seed: 17,
    [
        new("reserve", (state, _) => state.ReserveAsync(state.Reference)),
        new("other", (state, _) => state.ReserveAsync("other")),
        new("retry", (state, _) => state.ReserveAsync(state.Reference))
    ],
    [
        new("one-per-reference", (state, _) => ValueTask.FromResult(
            state.Entries.Distinct(StringComparer.Ordinal).Count() == state.Entries.Count
                ? InvariantCheck.Passed()
                : InvariantCheck.Violated("duplicate")))
    ]);

var runner = new ScenarioRunner<Bookings>((seed, _) => ValueTask.FromResult(new Bookings(seed)));
var original = await runner.RunAsync(scenario);
if (original.Status != ScenarioStatus.Violated)
    throw new InvalidOperationException("The example should reproduce a duplicate booking.");

var reduction = await runner.ReduceAsync(scenario, original);
reduction.ThrowIfNotComplete();

var replay = await runner.ReplayAsync(scenario, reduction.Best.Replay);
if (replay.Status != ScenarioStatus.Violated ||
    replay.Violation is not { InvariantId: "one-per-reference", FailureKey: "duplicate" } ||
    !replay.ExecutedStepIds.SequenceEqual(["reserve", "retry"]))
    throw new InvalidOperationException("The reduced replay did not reproduce the original failure.");

Console.WriteLine($"{replay.Violation.FailureKey} after {string.Join(", ", replay.ExecutedStepIds)}");

sealed class Bookings(long seed) : IAsyncDisposable
{
    public string Reference { get; } = $"reservation-{seed}";
    public List<string> Entries { get; } = [];

    public ValueTask ReserveAsync(string reference)
    {
        Entries.Add(reference); // Deliberately accepts duplicate requests.
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
```

Expected output is `duplicate after reserve, retry`. This is a demonstration of a **confirmed failure**. For a test of a working application, call `report.ThrowIfNotPassed()` on the result of `RunAsync`.

## Capture a replay

Persist `report.Replay` with `System.Text.Json`. It contains the scenario ID, seed and ordered step IDs. The consumer supplies the corresponding definition when calling `ReplayAsync`. Change the scenario ID when the meaning of its steps changes.

The seed goes to your factory. For reproducible results, control your other inputs, including time, randomness and external state. Give every step a unique ID, including repeated calls to the same operation. Keep IDs and failure keys stable and free of private data.

## Read the result

- `Passed` requires at least one operation, passing checks and successful disposal.
- `Violated` records the first failed invariant. The reduction preserves the pair of invariant ID and failure key.
- `Inconclusive` covers exceptions, cancellation, invalid checks, cleanup failure and an empty replay with a healthy initial state.

A reduction runs a fresh baseline and up to 100 candidate attempts by default. Call `ThrowIfNotComplete()` before relying on the reduced case. Completion means no **single deletion** preserves the failure. A different, shorter reproduction may exist.

Reduction tries subsequences of the **requested** replay. A candidate may omit a prerequisite or reach a step after the original failure. If a candidate throws, reduction stops as incomplete. Use disposable state and keep steps independent where possible.

To exclude an unexecuted suffix, first replay `original.Replay with { StepIds = original.ExecutedStepIds }`. Confirm that the invariant ID and failure key still match, then pass that confirmed report to `ReduceAsync`.

The factory owns partial setup until it returns the state. The runner then awaits disposal. Cancellation is cooperative. A delegate that never finishes can hold up the run. A delegate timing out on its own token produces an exception diagnostic. Caller cancellation is recorded separately.

`ScenarioEvidence.FormatRun` and `FormatReduction` produce bounded text for test output. Evidence includes identifiers supplied by the caller. Keep the complete replay or reduction report for further analysis.

## Feedback

[Report an issue](https://github.com/DamianTarnowski/kombajn-testing/issues/new) with a small reproduction, package version and .NET version. Omit credentials, connection strings and customer data.

[Release notes](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.2/CHANGELOG.md) · [Apache 2.0 license](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.2/LICENSE)
