using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kombajn.Postgres;
using Kombajn.Scenarios;

const string databaseVariable = KombajnSchemaPool.DefaultConnectionEnvVar;
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(databaseVariable)))
{
    Console.Error.WriteLine($"Set {databaseVariable} to a connection string for a disposable PostgreSQL database.");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = timeout.Token;
var scenario = new Scenario<Bookings>("booking-retry-v1", seed: 17,
    [
        Reserve("reserve-window", "window"),
        Reserve("reserve", "aisle"),
        Reserve("reserve-front", "front"),
        Reserve("reserve-back", "back"),
        Reserve("retry", "aisle")
    ],
    [new("one-booking-per-request", (state, token) => state.CheckAsync(token))]);

await using (var pool = KombajnSchemaPool.FromEnvironment())
{
    var broken = Runner(pool, idempotent: false);
    var original = await broken.RunAsync(scenario, ct);
    RequireDuplicate(original);
    if (original.ExecutedStepIds.Count != 5)
        throw new InvalidOperationException("Expected the original scenario to fail on its fifth step.");

    var reduction = await broken.ReduceAsync(scenario, original, cancellationToken: ct);
    reduction.ThrowIfNotComplete();
    var replay = reduction.Best.Replay;
    if (replay.Seed != scenario.Seed || !replay.StepIds.SequenceEqual(["reserve", "retry"]))
        throw new InvalidOperationException("Expected the two attempts for the same booking.");

    RequireDuplicate(await broken.ReplayAsync(scenario, replay, ct));
    var fixedRunner = Runner(pool, idempotent: true);
    (await fixedRunner.ReplayAsync(scenario, replay, ct)).ThrowIfNotPassed();
    (await fixedRunner.RunAsync(scenario, ct)).ThrowIfNotPassed();

    if (pool.ActiveLeaseCount != 0 || pool.FailedCleanupSchemas.Count != 0)
        throw new InvalidOperationException("The trials did not release all schemas.");

    Console.WriteLine($"Reduced {original.ExecutedStepIds.Count} steps to {replay.StepIds.Count} ({string.Join(", ", replay.StepIds)}).");
    Console.WriteLine($"Reproduced duplicate-booking with seed {replay.Seed}.");
}
Console.WriteLine("The fix passed the replay and the full scenario. All schemas released.");
return 0;

static ScenarioStep<Bookings> Reserve(string step, string seat) =>
    new(step, (state, token) => state.ReserveAsync(seat, token));

static void RequireDuplicate(ScenarioRunReport report)
{
    if (report.Status == ScenarioStatus.Violated && report.Cleanup == ScenarioCleanupStatus.Succeeded &&
        report.Violation is { InvariantId: "one-booking-per-request", FailureKey: "duplicate-booking", StepId: "retry" })
        return;

    var detail = report.Diagnostics.FirstOrDefault()?.ToString() ?? report.Violation?.ToString() ?? "No rule failed.";
    throw new InvalidOperationException(
        $"Expected a duplicate on retry. Got {report.Status} (cleanup {report.Cleanup}). {detail}");
}

static ScenarioRunner<Bookings> Runner(KombajnSchemaPool pool, bool idempotent) =>
    new(async (seed, token) =>
    {
        // A new schema for the original run, each reduction candidate and each replay.
        var lease = await pool.LeaseAsync(async (connection, _, setupToken) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = idempotent
                ? "CREATE TABLE bookings (request_id text PRIMARY KEY)"
                : "CREATE TABLE bookings (request_id text NOT NULL)";
            await command.ExecuteNonQueryAsync(setupToken);
        }, token);
        return new Bookings(lease, seed, idempotent);
    });

sealed class Bookings(KombajnSchemaLease lease, long seed, bool idempotent) : IAsyncDisposable
{
    private readonly HashSet<string> requested = new(StringComparer.Ordinal);

    public async ValueTask ReserveAsync(string seat, CancellationToken ct)
    {
        var requestId = $"{seed}-{seat}";
        requested.Add(requestId);
        await using var connection = await lease.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = idempotent
            ? "INSERT INTO bookings (request_id) VALUES ($1) ON CONFLICT (request_id) DO NOTHING"
            : "INSERT INTO bookings (request_id) VALUES ($1)";
        command.Parameters.AddWithValue(requestId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<InvariantCheck> CheckAsync(CancellationToken ct)
    {
        await using var connection = await lease.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT request_id FROM bookings";
        await using var rows = await command.ExecuteReaderAsync(ct);
        var stored = new HashSet<string>(StringComparer.Ordinal);
        while (await rows.ReadAsync(ct))
            if (!stored.Add(rows.GetString(0)))
                return InvariantCheck.Violated("duplicate-booking");

        // Ignoring every write would also prevent duplicates, but would lose bookings.
        return stored.SetEquals(requested)
            ? InvariantCheck.Passed()
            : InvariantCheck.Violated("wrong-bookings");
    }

    public ValueTask DisposeAsync() => lease.DisposeAsync();
}
