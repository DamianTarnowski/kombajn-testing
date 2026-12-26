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
