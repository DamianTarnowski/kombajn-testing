using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Kombajn.Scenarios;

/// <summary>
/// Formats bounded one-line evidence for test output. The payload omits delegates, application state and
/// exception messages. It cannot certify the origin of a report.
/// </summary>
public static class ScenarioEvidence
{
    /// <summary>The prefix of an evidence line.</summary>
    public const string Marker = "##kombajn-scenario ";
    /// <summary>Maximum UTF-8 bytes including the prefix and excluding the line ending.</summary>
    public const int MaxLineBytes = 256 * 1024;
    private const string Schema = "kombajn.scenario-evidence/1";
    private const int MaxDiagnostics = 64;

    /// <summary>
    /// Formats a run, replay or best-replay phase. Invalid, inconsistent or oversized inputs are rejected
    /// before returning a line.
    /// </summary>
    public static string FormatRun(ScenarioRunReport report, string phase = "run")
    {
        ArgumentNullException.ThrowIfNull(report);
        if (phase is not ("run" or "replay" or "best-replay"))
            throw new ArgumentException("Unknown scenario evidence phase.", nameof(phase));
        return Guard(() => Encode(new { schema = Schema, kind = "run", phase, report = CopyRun(report) }));
    }

    /// <summary>
    /// Formats a bounded reduction summary. AttemptCount records the number of candidates. The full candidate
    /// reports stay in the reduction result.
    /// </summary>
    public static string FormatReduction(ScenarioReductionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Guard(() =>
        {
            var copy = CopyReduction(report);
            return Encode(new
            {
                schema = Schema, kind = "reduction",
                summary = new
                {
                    copy.Original, copy.Baseline, copy.Best, AttemptCount = copy.Attempts.Count,
                    copy.Complete, StopReason = copy.StopReason.ToString(),
                },
            });
        });
    }

    private static string Guard(Func<string> format)
    {
        try { return format(); }
        catch (LineLimitException)
        { throw new InvalidOperationException("The scenario evidence exceeds the line length limit."); }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        { throw new ArgumentException("The scenario report contains invalid or inconsistent data."); }
    }

    private static string Encode<T>(T envelope)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
        if (bytes.Length > MaxLineBytes - Encoding.UTF8.GetByteCount(Marker)) throw new LineLimitException();
        return Marker + Encoding.UTF8.GetString(bytes);
    }

    private static T[] Copy<T>(IReadOnlyList<T>? source, int limit)
    {
        Require(source is not null && source.Count <= limit);
        var copy = source!.Take(limit + 1).ToArray();
        Require(copy.Length <= limit && copy.Length == source.Count);
        return copy;
    }

    private static bool Id(string? value)
    {
        try { ScenarioIdentifiers.Validate(value!, "report"); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool OptionalId(string? value) => value is null || Id(value);

    // Generic or nested exception names may include assembly-qualified arguments.
    private static bool ExceptionType(string? value)
    {
        if (value is null) return true;
        if (value.Length is 0 or > 1024 || !(char.IsLetter(value[0]) || value[0] == '_')) return false;
        var generic = value.Contains('[');
        if (generic && (!value.Contains('`') || value[^1] != ']')) return false;
        var depth = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsLetterOrDigit(c) || c is '_' or '.' or '+' or '`') continue;
            if (!generic) return false;
            if (c == '[') { if (++depth > 32) return false; }
            else if (c == ']') { if (--depth < 0) return false; }
            else if (c is ',' or '=' or '-') { if (depth == 0) return false; }
            else if (c == ' ') { if (i == 0 || value[i - 1] != ',' || depth == 0) return false; }
            else return false;
        }
        return depth == 0;
    }

    private static ScenarioRunReport CopyRun(ScenarioRunReport source)
    {
        Require(source is not null && source.Replay is not null && Id(source.Replay.ScenarioId)
            && Enum.IsDefined(source.Status) && Enum.IsDefined(source.Cleanup));
        var recipe = Copy(source.Replay.StepIds, ScenarioLimits.MaxSteps);
        var executed = Copy(source.ExecutedStepIds, ScenarioLimits.MaxSteps);
        Require(recipe.All(Id) && recipe.Distinct(StringComparer.Ordinal).Count() == recipe.Length
            && executed.Length <= recipe.Length && executed.SequenceEqual(recipe.Take(executed.Length), StringComparer.Ordinal)
            && source.InvariantChecks >= 0 && source.InvariantChecks <= (executed.Length + 1) * ScenarioLimits.MaxInvariants);
        var diagnostics = Copy(source.Diagnostics, MaxDiagnostics);
        foreach (var diagnostic in diagnostics)
        {
            Require(diagnostic is not null && Enum.IsDefined(diagnostic.Stage) && Enum.IsDefined(diagnostic.Code)
                && OptionalId(diagnostic.StepId) && OptionalId(diagnostic.InvariantId) && ExceptionType(diagnostic.ExceptionType)
                && (diagnostic.StepId is null || recipe.Take(executed.Length + 1).Contains(diagnostic.StepId, StringComparer.Ordinal)));
            Require(diagnostic.Stage == ScenarioStage.Oracle ? diagnostic.InvariantId is not null : diagnostic.InvariantId is null);
            switch (diagnostic.Code)
            {
                case ScenarioDiagnosticCode.NullState:
                    Require(diagnostic.Stage == ScenarioStage.Setup && diagnostic.StepId is null && diagnostic.ExceptionType is null);
                    break;
                case ScenarioDiagnosticCode.NoOperations:
                    Require(diagnostic.Stage == ScenarioStage.Operation && recipe.Length == 0 && executed.Length == 0
                        && source.InvariantChecks > 0 && diagnostic.ExceptionType is null);
                    break;
                case ScenarioDiagnosticCode.InvalidCheck:
                    Require(diagnostic.Stage == ScenarioStage.Oracle && source.InvariantChecks > 0 && diagnostic.ExceptionType is null);
                    break;
            }
        }
        var violation = source.Violation;
        if (violation is not null)
            Require(Id(violation.InvariantId) && Id(violation.FailureKey) && OptionalId(violation.StepId)
                && (violation.StepId is null ? executed.Length == 0 : executed.Length > 0 && violation.StepId == executed[^1]));
        var frozen = new ScenarioRunReport(new(source.Replay.ScenarioId, source.Replay.Seed, Array.AsReadOnly(recipe)),
            source.Status, Array.AsReadOnly(executed), source.InvariantChecks, violation, source.Cleanup,
            Array.AsReadOnly(diagnostics), source.CancellationObserved);
        if (frozen.Status == ScenarioStatus.Passed) Require(ScenarioReportValidation.Passed(frozen));
        else if (frozen.Status == ScenarioStatus.Violated) Require(ScenarioReportValidation.Violated(frozen));
        else
        {
            Require(diagnostics.Length > 0 && source.InvariantChecks >= executed.Length
                && source.CancellationObserved == diagnostics.Any(d => d.Code == ScenarioDiagnosticCode.Cancellation));
            if (source.Cleanup == ScenarioCleanupStatus.NotRequired)
                Require(executed.Length == 0 && source.InvariantChecks == 0 && violation is null
                    && diagnostics.All(d => d.Stage == ScenarioStage.Setup));
            if (source.Cleanup == ScenarioCleanupStatus.Failed)
                Require(diagnostics.Any(d => d.Stage == ScenarioStage.Cleanup
                    && d.Code is ScenarioDiagnosticCode.Exception or ScenarioDiagnosticCode.Cancellation));
            if (diagnostics.Any(d => d.Code == ScenarioDiagnosticCode.NullState))
                Require(source.Cleanup == ScenarioCleanupStatus.NotRequired);
        }
        return frozen;
    }

    private static ScenarioReductionReport CopyReduction(ScenarioReductionReport source)
    {
        Require(source is not null && Enum.IsDefined(source.StopReason));
        var original = CopyRun(source.Original);
        var baseline = CopyRun(source.Baseline);
        var best = CopyRun(source.Best);
        var attempts = Copy(source.Attempts, ScenarioLimits.MaxReductionAttempts).Select(CopyRun).ToArray();
        var copy = new ScenarioReductionReport(original, baseline, best, Array.AsReadOnly(attempts), source.Complete, source.StopReason);
        Require(SameRecipe(original, baseline) && SameContext(original, best));
        if (copy.Complete)
        {
            Require(copy.StopReason == ScenarioReductionStopReason.Minimal && ScenarioReportValidation.Complete(copy));
            return copy;
        }
        Require(copy.StopReason != ScenarioReductionStopReason.Minimal);
        if (baseline.Status != ScenarioStatus.Violated || !SamePair(original, baseline))
        {
            Require(attempts.Length == 0 && SameRun(best, original));
            Require(copy.StopReason switch
            {
                ScenarioReductionStopReason.NoConfirmedViolation => SameRun(original, baseline)
                    && baseline.Status != ScenarioStatus.Violated && !baseline.CancellationObserved,
                ScenarioReductionStopReason.BaselineMismatch => original.Status == ScenarioStatus.Violated
                    && baseline.Status is ScenarioStatus.Passed or ScenarioStatus.Violated,
                ScenarioReductionStopReason.BaselineInconclusive => original.Status == ScenarioStatus.Violated
                    && baseline.Status == ScenarioStatus.Inconclusive && !baseline.CancellationObserved,
                ScenarioReductionStopReason.Cancelled => baseline.Status == ScenarioStatus.Inconclusive && baseline.CancellationObserved,
                _ => false,
            });
            return copy;
        }
        Require(original.Status == ScenarioStatus.Violated);
        var current = baseline;
        var unhealthy = false;
        for (var i = 0; i < attempts.Length; i++)
        {
            var attempt = attempts[i];
            Require(SameContext(original, attempt) && attempt.Replay.StepIds.Count < current.Replay.StepIds.Count
                && Subsequence(attempt.Replay.StepIds, current.Replay.StepIds));
            unhealthy = attempt.Status == ScenarioStatus.Inconclusive && !ScenarioReportValidation.HealthyEmptyCandidate(attempt);
            if (unhealthy) Require(i == attempts.Length - 1);
            if (SamePair(original, attempt)) current = attempt;
        }
        Require(SameRun(best, current));
        Require(copy.StopReason switch
        {
            ScenarioReductionStopReason.AttemptLimit => !unhealthy,
            ScenarioReductionStopReason.CandidateInconclusive => unhealthy && !attempts[^1].CancellationObserved,
            // Cancellation may arrive between completed attempts without an additional failed candidate.
            ScenarioReductionStopReason.Cancelled => !unhealthy || attempts[^1].CancellationObserved,
            _ => false,
        });
        return copy;
    }

    private static bool SameContext(ScenarioRunReport a, ScenarioRunReport b) =>
        a.Replay.ScenarioId == b.Replay.ScenarioId && a.Replay.Seed == b.Replay.Seed;
    private static bool SameRecipe(ScenarioRunReport a, ScenarioRunReport b) => SameContext(a, b)
        && a.Replay.StepIds.SequenceEqual(b.Replay.StepIds, StringComparer.Ordinal);
    private static bool SameRun(ScenarioRunReport a, ScenarioRunReport b) => SameRecipe(a, b) && a.Status == b.Status
        && a.ExecutedStepIds.SequenceEqual(b.ExecutedStepIds, StringComparer.Ordinal) && a.InvariantChecks == b.InvariantChecks
        && a.Violation == b.Violation && a.Cleanup == b.Cleanup && a.Diagnostics.SequenceEqual(b.Diagnostics)
        && a.CancellationObserved == b.CancellationObserved;
    private static bool SamePair(ScenarioRunReport a, ScenarioRunReport b) => a.Status == ScenarioStatus.Violated
        && b.Status == ScenarioStatus.Violated && a.Violation is not null && b.Violation is not null
        && a.Violation.InvariantId == b.Violation.InvariantId && a.Violation.FailureKey == b.Violation.FailureKey;
    private static bool Subsequence(IReadOnlyList<string> candidate, IReadOnlyList<string> original)
    {
        var next = 0;
        foreach (var step in original)
            if (next < candidate.Count && candidate[next] == step) next++;
        return next == candidate.Count;
    }
    private static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition) throw new ArgumentException("The scenario report is invalid.");
    }
    private sealed class LineLimitException : Exception;
}
