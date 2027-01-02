#:project ../src/Kombajn.Scenarios/Kombajn.Scenarios.csproj
#:property PublishAot=false

using Kombajn.Scenarios;

var booking = new Scenario<Bookings>("booking-retry-v1", seed: 17,
    [
        Seat("reserve-window", "window"),
        Seat("reserve", "aisle"),
        Seat("reserve-front", "front"),
        Seat("reserve-back", "back"),
        Seat("retry", "aisle")
    ],
    [new("one-booking-per-request", (state, _) => ValueTask.FromResult(state.Check()))]);

var broken = Runner(deduplicate: false);
var original = await broken.RunAsync(booking);
RequireDuplicate(original);

var reduction = await broken.ReduceAsync(booking, original);
reduction.ThrowIfNotComplete();
var replay = reduction.Best.Replay;
RequireDuplicate(await broken.ReplayAsync(booking, replay));
if (original.ExecutedStepIds.Count != 5 || replay.Seed != booking.Seed ||
    !replay.StepIds.SequenceEqual(["reserve", "retry"]))
    throw new InvalidOperationException("The failing sequence changed.");

Console.WriteLine($"Reduced {original.ExecutedStepIds.Count} steps to {replay.StepIds.Count} ({string.Join(", ", replay.StepIds)}).");
Console.WriteLine($"Reproduced {original.Violation!.FailureKey} with seed {replay.Seed}.");

var fixedRunner = Runner(deduplicate: true);
(await fixedRunner.ReplayAsync(booking, replay)).ThrowIfNotPassed();
(await fixedRunner.RunAsync(booking)).ThrowIfNotPassed();
Console.WriteLine("The fix passed the replay and the full scenario.");

static ScenarioStep<Bookings> Seat(string step, string seat) =>
    new(step, (state, _) => state.ReserveAsync(seat));

static ScenarioRunner<Bookings> Runner(bool deduplicate) =>
    new((seed, _) => ValueTask.FromResult(new Bookings(seed, deduplicate)));

static void RequireDuplicate(ScenarioRunReport run)
{
    if (run.Status != ScenarioStatus.Violated ||
        run.Violation is not { InvariantId: "one-booking-per-request", FailureKey: "duplicate-booking" })
        throw new InvalidOperationException(ScenarioEvidence.FormatRun(run));
}

sealed class Bookings(long seed, bool deduplicate) : IAsyncDisposable
{
    private readonly HashSet<string> requested = [];
    private readonly List<string> stored = [];

    public ValueTask ReserveAsync(string seat)
    {
        var requestId = $"{seed}-{seat}";
        requested.Add(requestId);
        if (!deduplicate || !stored.Contains(requestId))
            stored.Add(requestId);
        return ValueTask.CompletedTask;
    }

    public InvariantCheck Check() => !requested.SetEquals(stored)
        ? InvariantCheck.Violated("lost-booking")
        : stored.Count != requested.Count
            ? InvariantCheck.Violated("duplicate-booking")
            : InvariantCheck.Passed();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
