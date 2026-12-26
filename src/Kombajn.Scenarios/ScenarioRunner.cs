namespace Kombajn.Scenarios;

/// <summary>
/// Runs a scenario on a fresh state. The factory must clean up partial initialization if it throws. Steps,
/// checks and asynchronous disposal are awaited even when a caller requests cancellation.
/// </summary>
public sealed class ScenarioRunner<TState> where TState : class, IAsyncDisposable
{
    private readonly Func<long, CancellationToken, ValueTask<TState>> factory;

    /// <summary>
    /// Uses the supplied factory to create a separate state for each run, replay and reduction attempt.
    /// </summary>
    public ScenarioRunner(Func<long, CancellationToken, ValueTask<TState>> factory) =>
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>Runs the full sequence with its declared seed.</summary>
    public Task<ScenarioRunReport> RunAsync(Scenario<TState> scenario, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        return ReplayAsync(scenario, new ScenarioReplay(scenario.Id, scenario.Seed,
            scenario.Steps.Select(step => step.Id).ToArray()), cancellationToken);
    }

    /// <summary>
    /// Replays the requested IDs and seed. An empty replay can expose an initial violation. A healthy initial
    /// state alone yields an inconclusive result.
    /// </summary>
    public Task<ScenarioRunReport> ReplayAsync(Scenario<TState> scenario, ScenarioReplay replay,
        CancellationToken cancellationToken = default)
    {
        var frozen = ValidateReplay(scenario, replay);
        return ExecuteAsync(scenario, frozen, cancellationToken);
    }

    /// <summary>
    /// Finds the first violation on a fresh baseline, then tries to remove steps while preserving the invariant
    /// ID and failure key. The attempt budget excludes the baseline.
    /// </summary>
    public Task<ScenarioReductionReport> ReduceAsync(Scenario<TState> scenario, ScenarioReplay replay,
        ScenarioReductionOptions? options = null, CancellationToken cancellationToken = default) =>
        ReduceCoreAsync(scenario, ValidateReplay(scenario, replay), null, ValidateBudget(options), cancellationToken);

    /// <summary>
    /// Reduces a confirmed violation. A fresh baseline that produces a different failure stops reduction
    /// without replacing the original report.
    /// </summary>
    public Task<ScenarioReductionReport> ReduceAsync(Scenario<TState> scenario, ScenarioRunReport original,
        ScenarioReductionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (!ScenarioReportValidation.Violated(original))
            throw new ArgumentException("Reduction requires a confirmed violation and successful cleanup.", nameof(original));
        return ReduceCoreAsync(scenario, ValidateReplay(scenario, original.Replay), original, ValidateBudget(options), cancellationToken);
    }

    private static int ValidateBudget(ScenarioReductionOptions? options)
    {
        var limit = (options ?? new ScenarioReductionOptions()).MaxReductionAttempts;
        if (limit is < 0 or > ScenarioLimits.MaxReductionAttempts)
            throw new ArgumentOutOfRangeException(nameof(options), "The reduction budget must be between 0 and 1024 attempts.");
        return limit;
    }

    private static ScenarioReplay ValidateReplay(Scenario<TState> scenario, ScenarioReplay replay)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(replay);
        if (replay.ScenarioId != scenario.Id)
            throw new ArgumentException("The replay belongs to a different scenario definition.", nameof(replay));
        ArgumentNullException.ThrowIfNull(replay.StepIds);
        var ids = replay.StepIds.Take(ScenarioLimits.MaxSteps + 1).ToArray();
        if (ids.Length > ScenarioLimits.MaxSteps)
            throw new ArgumentException("A replay can contain at most 256 steps.", nameof(replay));
        var available = scenario.Steps.Select(step => step.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            ScenarioIdentifiers.Validate(id, nameof(replay));
            if (!available.Contains(id) || !seen.Add(id))
                throw new ArgumentException("The replay contains an unknown or duplicate step ID.", nameof(replay));
        }
        return new ScenarioReplay(scenario.Id, replay.Seed, Array.AsReadOnly(ids));
    }

    private async Task<ScenarioRunReport> ExecuteAsync(Scenario<TState> scenario, ScenarioReplay replay,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<ScenarioDiagnostic>();
        var completed = new List<string>();
        var status = ScenarioStatus.Inconclusive;
        var cleanup = ScenarioCleanupStatus.NotRequired;
        var stage = ScenarioStage.Setup;
        string? stepId = null;
        string? invariantId = null;
        ScenarioViolation? violation = null;
        var checks = 0;
        var cancellationObserved = false;
        var hasState = false;
        TState state = default!;

        void Fault(Exception error)
        {
            // A timeout inside a delegate can cancel its own work while the caller still wants a result.
            var cancelled = error is OperationCanceledException && cancellationToken.IsCancellationRequested;
            cancellationObserved |= cancelled;
            diagnostics.Add(new ScenarioDiagnostic(stage,
                cancelled ? ScenarioDiagnosticCode.Cancellation : ScenarioDiagnosticCode.Exception,
                stepId, invariantId, error.GetType().FullName));
            status = ScenarioStatus.Inconclusive;
        }

        async ValueTask CheckAsync()
        {
            foreach (var invariant in scenario.Invariants)
            {
                stage = ScenarioStage.Oracle;
                invariantId = invariant.Id;
                cancellationToken.ThrowIfCancellationRequested();
                var check = await invariant.Check(state!, cancellationToken).ConfigureAwait(false);
                checks++;
                cancellationToken.ThrowIfCancellationRequested();
                if (check.IsPassed)
                    continue;
                if (check.IsViolated && check.FailureKey is not null)
                    violation = new ScenarioViolation(invariant.Id, check.FailureKey, stepId);
                else
                    diagnostics.Add(new ScenarioDiagnostic(stage, ScenarioDiagnosticCode.InvalidCheck,
                        stepId, invariant.Id, null));
                return;
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            state = await factory(replay.Seed, cancellationToken).ConfigureAwait(false);
            hasState = state is not null;
            cancellationToken.ThrowIfCancellationRequested();
            if (!hasState)
                diagnostics.Add(new ScenarioDiagnostic(stage, ScenarioDiagnosticCode.NullState, null, null, null));
            else
            {
                await CheckAsync().ConfigureAwait(false);
                var steps = scenario.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
                foreach (var id in replay.StepIds)
                {
                    if (violation is not null || diagnostics.Count != 0)
                        break;
                    stage = ScenarioStage.Operation;
                    stepId = id;
                    invariantId = null;
                    cancellationToken.ThrowIfCancellationRequested();
                    await steps[id].Execute(state!, cancellationToken).ConfigureAwait(false);
                    completed.Add(id);
                    cancellationToken.ThrowIfCancellationRequested();
                    await CheckAsync().ConfigureAwait(false);
                }
                status = diagnostics.Count != 0 ? ScenarioStatus.Inconclusive
                    : violation is not null ? ScenarioStatus.Violated : ScenarioStatus.Passed;
                if (status == ScenarioStatus.Passed && replay.StepIds.Count == 0)
                {
                    status = ScenarioStatus.Inconclusive;
                    diagnostics.Add(new ScenarioDiagnostic(ScenarioStage.Operation, ScenarioDiagnosticCode.NoOperations,
                        null, null, null));
                }
            }
        }
        catch (Exception error)
        {
            Fault(error);
        }
        finally
        {
            if (hasState)
            {
                stage = ScenarioStage.Cleanup;
                invariantId = null;
                try
                {
                    // Wait for disposal even when the caller has already requested cancellation.
                    await state.DisposeAsync().ConfigureAwait(false);
                    cleanup = ScenarioCleanupStatus.Succeeded;
                }
                catch (Exception error)
                {
                    cleanup = ScenarioCleanupStatus.Failed;
                    Fault(error);
                }
            }
        }
        if (cancellationToken.IsCancellationRequested)
        {
            cancellationObserved = true;
            status = ScenarioStatus.Inconclusive;
            if (!diagnostics.Any(diagnostic => diagnostic.Code == ScenarioDiagnosticCode.Cancellation))
                diagnostics.Add(new ScenarioDiagnostic(stage, ScenarioDiagnosticCode.Cancellation, stepId, invariantId, null));
        }
        return new ScenarioRunReport(replay, status, Array.AsReadOnly(completed.ToArray()), checks, violation,
            cleanup, Array.AsReadOnly(diagnostics.ToArray()), cancellationObserved);
    }

    private async Task<ScenarioReductionReport> ReduceCoreAsync(Scenario<TState> scenario, ScenarioReplay replay,
        ScenarioRunReport? original, int budget, CancellationToken cancellationToken)
    {
        var baseline = await ExecuteAsync(scenario, replay, cancellationToken).ConfigureAwait(false);
        var source = original ?? baseline;
        var attempts = new List<ScenarioRunReport>();
        var best = source;

        ScenarioReductionReport Finish(bool complete, ScenarioReductionStopReason reason) =>
            new(source, baseline, best, Array.AsReadOnly(attempts.ToArray()), complete, reason);

        if (baseline.Status == ScenarioStatus.Inconclusive)
            return Finish(false, baseline.CancellationObserved ? ScenarioReductionStopReason.Cancelled
                : original is null ? ScenarioReductionStopReason.NoConfirmedViolation : ScenarioReductionStopReason.BaselineInconclusive);
        if (baseline.Status != ScenarioStatus.Violated || baseline.Violation is null)
            return Finish(false, original is null ? ScenarioReductionStopReason.NoConfirmedViolation : ScenarioReductionStopReason.BaselineMismatch);
        var target = source.Violation!;
        if (!SameViolation(baseline.Violation, target))
            return Finish(false, ScenarioReductionStopReason.BaselineMismatch);
        best = baseline;

        // Try chunks before individual steps. A complete result is minimal under single deletions. A shorter
        // sequence may still exist.
        var partitions = 2;
        while (best.Replay.StepIds.Count != 0)
        {
            var ids = best.Replay.StepIds;
            var chunk = (ids.Count + partitions - 1) / partitions;
            var accepted = false;
            for (var start = 0; start < ids.Count; start += chunk)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Finish(false, ScenarioReductionStopReason.Cancelled);
                if (attempts.Count >= budget)
                    return Finish(false, ScenarioReductionStopReason.AttemptLimit);
                var candidateIds = ids.Where((_, index) => index < start || index >= start + chunk).ToArray();
                var candidateReplay = new ScenarioReplay(replay.ScenarioId, replay.Seed, Array.AsReadOnly(candidateIds));
                var candidate = await ExecuteAsync(scenario, candidateReplay, cancellationToken).ConfigureAwait(false);
                attempts.Add(candidate);
                if (candidate.Status == ScenarioStatus.Inconclusive && !ScenarioReportValidation.HealthyEmptyCandidate(candidate))
                    return Finish(false, candidate.CancellationObserved ? ScenarioReductionStopReason.Cancelled
                        : ScenarioReductionStopReason.CandidateInconclusive);
                if (candidate.Status == ScenarioStatus.Violated && SameViolation(candidate.Violation, target))
                {
                    best = candidate;
                    partitions = Math.Max(2, partitions - 1);
                    accepted = true;
                    break;
                }
            }
            if (accepted)
                continue;
            if (partitions >= ids.Count)
                break;
            partitions = Math.Min(ids.Count, partitions * 2);
        }
        return cancellationToken.IsCancellationRequested ? Finish(false, ScenarioReductionStopReason.Cancelled)
            : Finish(true, ScenarioReductionStopReason.Minimal);
    }

    private static bool SameViolation(ScenarioViolation? actual, ScenarioViolation expected) =>
        actual is not null && string.Equals(actual.InvariantId, expected.InvariantId, StringComparison.Ordinal)
        && string.Equals(actual.FailureKey, expected.FailureKey, StringComparison.Ordinal);

}
