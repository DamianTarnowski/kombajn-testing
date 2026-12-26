using System.Text.Json.Serialization;

namespace Kombajn.Scenarios;

/// <summary>The outcome of one run. Only Passed counts as success.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScenarioStatus>))]
public enum ScenarioStatus
{
    /// <summary>An exception, cancellation or invalid result prevented a reliable decision.</summary>
    Inconclusive,
    /// <summary>All selected steps and checks completed successfully and the state was disposed.</summary>
    Passed,
    /// <summary>A rule failed and the run completed cleanup successfully.</summary>
    Violated,
}

/// <summary>The stage at which a diagnostic was recorded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScenarioStage>))]
public enum ScenarioStage
{
    /// <summary>Create the state for a run.</summary>
    Setup,
    /// <summary>Execute one step.</summary>
    Operation,
    /// <summary>Evaluate an invariant.</summary>
    Oracle,
    /// <summary>Wait for asynchronous disposal.</summary>
    Cleanup,
}

/// <summary>Describes what went wrong without copying an exception message or a stack trace.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScenarioDiagnosticCode>))]
public enum ScenarioDiagnosticCode
{
    /// <summary>A delegate threw an exception.</summary>
    Exception,
    /// <summary>The caller requested cancellation of the run.</summary>
    Cancellation,
    /// <summary>A check returned an invalid result.</summary>
    InvalidCheck,
    /// <summary>The factory returned null.</summary>
    NullState,
    /// <summary>No operation ran and the initial state satisfied the checks.</summary>
    NoOperations,
}

/// <summary>How the run ended with respect to cleanup.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScenarioCleanupStatus>))]
public enum ScenarioCleanupStatus
{
    /// <summary>No state was returned to the runner.</summary>
    NotRequired,
    /// <summary>The state was disposed successfully.</summary>
    Succeeded,
    /// <summary>Disposal failed or was cancelled.</summary>
    Failed,
}

/// <summary>The reason a reduction stopped.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScenarioReductionStopReason>))]
public enum ScenarioReductionStopReason
{
    /// <summary>No single step can be deleted while reproducing the same failure.</summary>
    Minimal,
    /// <summary>The baseline did not confirm a violation.</summary>
    NoConfirmedViolation,
    /// <summary>The baseline disagreed with the original violation.</summary>
    BaselineMismatch,
    /// <summary>The baseline could not be evaluated reliably.</summary>
    BaselineInconclusive,
    /// <summary>The reduction used the entire candidate budget.</summary>
    AttemptLimit,
    /// <summary>A candidate could not be evaluated reliably.</summary>
    CandidateInconclusive,
    /// <summary>A cancellation request was observed.</summary>
    Cancelled,
}

/// <summary>A portable recipe for replaying a sequence against a matching definition.</summary>
/// <param name="ScenarioId">The scenario definition ID.</param>
/// <param name="Seed">The seed passed to the state factory.</param>
/// <param name="StepIds">Ordered, unique step IDs. An empty list checks the initial state only.</param>
public sealed record ScenarioReplay(string ScenarioId, long Seed, IReadOnlyList<string> StepIds);

/// <summary>A reduction preserves the invariant ID and failure key. The step may change.</summary>
/// <param name="InvariantId">The rule that failed.</param>
/// <param name="FailureKey">A stable failure category.</param>
/// <param name="StepId">The step preceding the failure, or null for the initial state.</param>
public sealed record ScenarioViolation(string InvariantId, string FailureKey, string? StepId);

/// <summary>Describes a problem independently of an exception object.</summary>
/// <param name="Stage">The affected stage.</param>
/// <param name="Code">The problem category.</param>
/// <param name="StepId">The current step, if any.</param>
/// <param name="InvariantId">The current invariant, if any.</param>
/// <param name="ExceptionType">The exception type name, if any.</param>
public sealed record ScenarioDiagnostic(ScenarioStage Stage, ScenarioDiagnosticCode Code, string? StepId,
    string? InvariantId, string? ExceptionType);

/// <summary>The outcome and execution history of a single run.</summary>
/// <param name="Replay">The requested replay.</param>
/// <param name="Status">The outcome of the run.</param>
/// <param name="ExecutedStepIds">IDs of steps that finished.</param>
/// <param name="InvariantChecks">Number of completed invariant checks.</param>
/// <param name="Violation">The observed failure, which is unconfirmed for inconclusive runs.</param>
/// <param name="Cleanup">The result of disposing the state.</param>
/// <param name="Diagnostics">Problems encountered during the run.</param>
/// <param name="CancellationObserved">Whether the caller's token was cancelled.</param>
public sealed record ScenarioRunReport(ScenarioReplay Replay, ScenarioStatus Status, IReadOnlyList<string> ExecutedStepIds,
    int InvariantChecks, ScenarioViolation? Violation, ScenarioCleanupStatus Cleanup,
    IReadOnlyList<ScenarioDiagnostic> Diagnostics, bool CancellationObserved)
{
    /// <summary>The version of the run report format.</summary>
    public string Schema => "kombajn.scenario-run/1";

    /// <summary>Throws if the report is inconsistent or the run did not pass.</summary>
    public void ThrowIfNotPassed()
    {
        if (!ScenarioReportValidation.Passed(this))
            throw new InvalidOperationException($"The scenario did not pass ({Status}).");
    }
}

/// <summary>Bounds the work performed by a reduction.</summary>
/// <param name="MaxReductionAttempts">Maximum candidate runs, excluding the baseline.</param>
public sealed record ScenarioReductionOptions(int MaxReductionAttempts = 100);

/// <summary>The original failure, baseline, best replay and decisions made during reduction.</summary>
/// <param name="Original">The original report.</param>
/// <param name="Baseline">The fresh run of the original sequence.</param>
/// <param name="Best">The last reproduction of the same failure, or the original report.</param>
/// <param name="Attempts">All candidate runs, including rejected and inconclusive ones.</param>
/// <param name="Complete">Whether the reduction reached a single-deletion minimum.</param>
/// <param name="StopReason">The reason the search ended.</param>
public sealed record ScenarioReductionReport(ScenarioRunReport Original, ScenarioRunReport Baseline, ScenarioRunReport Best,
    IReadOnlyList<ScenarioRunReport> Attempts, bool Complete, ScenarioReductionStopReason StopReason)
{
    /// <summary>The version of the reduction report format.</summary>
    public string Schema => "kombajn.scenario-reduction/1";

    /// <summary>Throws if the reduction is incomplete or internally inconsistent.</summary>
    public void ThrowIfNotComplete()
    {
        if (!ScenarioReportValidation.Complete(this))
            throw new InvalidOperationException($"The reduction did not complete ({StopReason}).");
    }
}

// Validate consistency after deserialization. Callers remain responsible for the provenance of a report.
internal static class ScenarioReportValidation
{
    private static bool Identifier(string? value)
    {
        try
        {
            ScenarioIdentifiers.Validate(value!, nameof(value));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool Shape(ScenarioRunReport? report)
    {
        if (report is null || report.Replay is null)
            return false;
        var replay = report.Replay;
        if (!Identifier(replay.ScenarioId) || replay.StepIds is null
            || report.ExecutedStepIds is null || report.Diagnostics is null || replay.StepIds.Count > ScenarioLimits.MaxSteps
            || report.ExecutedStepIds.Count > replay.StepIds.Count
            || report.InvariantChecks < report.ExecutedStepIds.Count + 1
            || report.InvariantChecks > (report.ExecutedStepIds.Count + 1) * ScenarioLimits.MaxInvariants)
            return false;
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in replay.StepIds)
            if (!Identifier(id) || !unique.Add(id))
                return false;
        return report.ExecutedStepIds.SequenceEqual(replay.StepIds.Take(report.ExecutedStepIds.Count), StringComparer.Ordinal);
    }

    internal static bool Passed(ScenarioRunReport? report) => report is not null && Shape(report) && report.Status == ScenarioStatus.Passed
        && report.Replay.StepIds.Count > 0 && report.Cleanup == ScenarioCleanupStatus.Succeeded
        && report.Diagnostics.Count == 0 && !report.CancellationObserved && report.Violation is null
        && report.ExecutedStepIds.Count == report.Replay.StepIds.Count;

    internal static bool Violated(ScenarioRunReport? report) => report is not null && Shape(report) && report.Status == ScenarioStatus.Violated
        && report.Cleanup == ScenarioCleanupStatus.Succeeded && report.Diagnostics.Count == 0 && !report.CancellationObserved
        && report.Violation is { } violation && Identifier(violation.InvariantId) && Identifier(violation.FailureKey)
        && (violation.StepId is null ? report.ExecutedStepIds.Count == 0
            : report.ExecutedStepIds.Count > 0 && violation.StepId == report.ExecutedStepIds[^1]);

    internal static bool HealthyEmptyCandidate(ScenarioRunReport? report) => report is not null && Shape(report)
        && report.Status == ScenarioStatus.Inconclusive && report.Replay.StepIds.Count == 0
        && report.Cleanup == ScenarioCleanupStatus.Succeeded && !report.CancellationObserved && report.Violation is null
        && report.Diagnostics.Count == 1 && report.Diagnostics[0] is { Stage: ScenarioStage.Operation,
            Code: ScenarioDiagnosticCode.NoOperations, StepId: null, InvariantId: null, ExceptionType: null };

    private static bool SamePair(ScenarioRunReport first, ScenarioRunReport second) =>
        first.Violation!.InvariantId == second.Violation!.InvariantId && first.Violation.FailureKey == second.Violation.FailureKey;

    private static bool SameContext(ScenarioRunReport first, ScenarioRunReport second) =>
        first.Replay.ScenarioId == second.Replay.ScenarioId && first.Replay.Seed == second.Replay.Seed;

    private static bool SameRecipe(ScenarioRunReport first, ScenarioRunReport second) => SameContext(first, second)
        && first.Replay.StepIds.SequenceEqual(second.Replay.StepIds, StringComparer.Ordinal);

    private static bool Subsequence(IReadOnlyList<string> candidate, IReadOnlyList<string> original)
    {
        var next = 0;
        foreach (var id in original)
            if (next < candidate.Count && id == candidate[next])
                next++;
        return next == candidate.Count;
    }

    internal static bool Complete(ScenarioReductionReport report)
    {
        if (!report.Complete || report.StopReason != ScenarioReductionStopReason.Minimal
            || !Violated(report.Original) || !Violated(report.Baseline) || !Violated(report.Best)
            || report.Attempts is null || report.Attempts.Count > ScenarioLimits.MaxReductionAttempts
            || !SamePair(report.Original, report.Baseline) || !SamePair(report.Original, report.Best)
            || !SameRecipe(report.Original, report.Baseline))
            return false;
        var current = report.Baseline;
        foreach (var attempt in report.Attempts)
        {
            if ((!Passed(attempt) && !Violated(attempt) && !HealthyEmptyCandidate(attempt))
                || !SameContext(report.Original, attempt) || attempt.Replay.StepIds.Count >= current.Replay.StepIds.Count
                || !Subsequence(attempt.Replay.StepIds, current.Replay.StepIds))
                return false;
            if (attempt.Status == ScenarioStatus.Violated && SamePair(attempt, report.Original))
                current = attempt;
        }
        if (!SameRecipe(current, report.Best) || current.Violation != report.Best.Violation
            || current.InvariantChecks != report.Best.InvariantChecks
            || !current.ExecutedStepIds.SequenceEqual(report.Best.ExecutedStepIds, StringComparer.Ordinal))
            return false;
        // A complete search must include a real attempt to delete each remaining step.
        for (var index = 0; index < report.Best.Replay.StepIds.Count; index++)
        {
            var candidate = report.Best.Replay.StepIds.Where((_, i) => i != index);
            if (!report.Attempts.Any(attempt => attempt.Replay.StepIds.SequenceEqual(candidate, StringComparer.Ordinal)
                && (attempt.Status != ScenarioStatus.Violated || !SamePair(attempt, report.Original))))
                return false;
        }
        return true;
    }
}
