# Kombajn.Scenarios

```sh
dotnet add package Kombajn.Scenarios --version 0.1.0-preview.1
```

[Examples and usage guide](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.1/USAGE.md) · [Apache 2.0 license](https://github.com/DamianTarnowski/kombajn-testing/blob/v0.1.0-preview.1/LICENSE)

Run a sequence of operations on fresh state, check the initial state and each completed step, then replay or reduce a failure. The library uses only the .NET base class library. It targets .NET 10 and .NET 11.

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
