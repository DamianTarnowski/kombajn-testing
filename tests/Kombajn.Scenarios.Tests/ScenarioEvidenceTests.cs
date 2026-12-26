using System.Text;
using System.Text.Json;

namespace Kombajn.Scenarios.Tests;

public sealed class ScenarioEvidenceTests
{
    private const string Secret = "wiadomosc-i-stan-nie-moga-wejsc-do-dowodu";
    private sealed class State : IAsyncDisposable
    {
        public string PrivateState { get; } = Secret;
        public int Value { get; set; }
        public bool Armed { get; set; }
        public bool Disposed { get; private set; }
        public Func<ValueTask>? Cleanup { get; set; }
        public async ValueTask DisposeAsync()
        {
            if (Cleanup is not null) await Cleanup();
            Disposed = true;
        }
    }
    private sealed class GenericFailure<T>(string message) : Exception(message);

    private static ScenarioStep<State> Step(string id, Action<State>? action = null) => new(id, (state, _) =>
    {
        action?.Invoke(state);
        return ValueTask.CompletedTask;
    });
    private static Scenario<State> Definition(params ScenarioStep<State>[] steps) => new("evidence-v1", 17, steps,
        [new("balance", (state, _) => ValueTask.FromResult(state.Value < 0
            ? InvariantCheck.Violated("negative") : InvariantCheck.Passed()))]);
    private static ScenarioRunner<State> Runner() => new((_, _) => ValueTask.FromResult(new State()));

    private static JsonDocument Parse(string line)
    {
        Assert.StartsWith("##kombajn-scenario ", line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain(Secret, line);
        Assert.InRange(Encoding.UTF8.GetByteCount(line), 1, ScenarioEvidence.MaxLineBytes);
        return JsonDocument.Parse(line[ScenarioEvidence.Marker.Length..]);
    }
    private static void Keys(JsonElement value, params string[] keys) =>
        Assert.Equal(keys.Order(StringComparer.Ordinal), value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("run")]
    [InlineData("replay")]
    [InlineData("best-replay")]
    public async Task Real_pass_has_one_line_exact_envelope_and_existing_PascalCase_report(string phase)
    {
        var state = new State();
        var runner = new ScenarioRunner<State>((_, _) => ValueTask.FromResult(state));
        var report = await runner.RunAsync(Definition(Step("add", s => s.Value++)), TestContext.Current.CancellationToken);
        report.ThrowIfNotPassed();
        using var json = Parse(ScenarioEvidence.FormatRun(report, phase));
        var root = json.RootElement;
        Keys(root, "schema", "kind", "phase", "report");
        Assert.Equal("kombajn.scenario-evidence/1", root.GetProperty("schema").GetString());
        Assert.Equal("run", root.GetProperty("kind").GetString());
        Assert.Equal(phase, root.GetProperty("phase").GetString());
        var payload = root.GetProperty("report");
        Keys(payload, "Replay", "Status", "ExecutedStepIds", "InvariantChecks", "Violation", "Cleanup",
            "Diagnostics", "CancellationObserved", "Schema");
        Assert.Equal(JsonSerializer.Serialize(report), payload.GetRawText());
        Assert.Equal("Passed", payload.GetProperty("Status").GetString());
        Assert.True(state.Disposed);
    }

    [Fact]
    public async Task Real_violation_preserves_pair_and_does_not_serialize_state_or_delegates()
    {
        var report = await Runner().RunAsync(Definition(Step("break", s => s.Value = -1),
            Step("unreached", _ => throw new Exception(Secret))), TestContext.Current.CancellationToken);
        using var json = Parse(ScenarioEvidence.FormatRun(report));
        var payload = json.RootElement.GetProperty("report");
        Assert.Equal("run", json.RootElement.GetProperty("phase").GetString());
        Assert.Equal("Violated", payload.GetProperty("Status").GetString());
        Assert.Equal("negative", payload.GetProperty("Violation").GetProperty("FailureKey").GetString());
        Assert.Equal("break", payload.GetProperty("Violation").GetProperty("StepId").GetString());
        Assert.DoesNotContain("PrivateState", payload.GetRawText());
        Assert.DoesNotContain("CleanupHook", payload.GetRawText());
        Assert.Throws<InvalidOperationException>(report.ThrowIfNotPassed);
    }

    [Theory]
    [InlineData(ScenarioStage.Setup)]
    [InlineData(ScenarioStage.Operation)]
    [InlineData(ScenarioStage.Oracle)]
    [InlineData(ScenarioStage.Cleanup)]
    public async Task Real_faults_including_zero_check_setup_remain_visible_without_exception_message(ScenarioStage stage)
    {
        var runner = new ScenarioRunner<State>((_, _) =>
        {
            if (stage == ScenarioStage.Setup) throw new InvalidOperationException(Secret);
            return ValueTask.FromResult(new State { Cleanup = stage == ScenarioStage.Cleanup
                ? () => throw new InvalidOperationException(Secret) : null });
        });
        var scenario = new Scenario<State>("faults", -17, [Step("work", _ =>
        {
            if (stage == ScenarioStage.Operation) throw new InvalidOperationException(Secret);
        })], [new("rule", (_, _) => stage == ScenarioStage.Oracle
            ? throw new InvalidOperationException(Secret) : ValueTask.FromResult(InvariantCheck.Passed()))]);
        var report = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        using var json = Parse(ScenarioEvidence.FormatRun(report));
        var payload = json.RootElement.GetProperty("report");
        Assert.Equal("Inconclusive", payload.GetProperty("Status").GetString());
        Assert.Equal(stage.ToString(), payload.GetProperty("Diagnostics")[0].GetProperty("Stage").GetString());
        Assert.Equal("System.InvalidOperationException", payload.GetProperty("Diagnostics")[0].GetProperty("ExceptionType").GetString());
        if (stage == ScenarioStage.Setup)
        {
            Assert.Equal(0, payload.GetProperty("InvariantChecks").GetInt32());
            Assert.Equal("NotRequired", payload.GetProperty("Cleanup").GetString());
        }
        if (stage == ScenarioStage.Cleanup) Assert.Equal("Failed", payload.GetProperty("Cleanup").GetString());
    }

    [Theory]
    [InlineData(ScenarioStage.Setup)]
    [InlineData(ScenarioStage.Operation)]
    [InlineData(ScenarioStage.Oracle)]
    [InlineData(ScenarioStage.Cleanup)]
    public async Task Real_cooperative_cancellation_is_never_formatted_as_pass(ScenarioStage stage)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = new ScenarioRunner<State>((_, _) =>
        {
            if (stage == ScenarioStage.Setup) stop.Cancel();
            return ValueTask.FromResult(new State { Cleanup = () =>
            {
                if (stage == ScenarioStage.Cleanup) stop.Cancel();
                return ValueTask.CompletedTask;
            } });
        });
        var scenario = new Scenario<State>("cancel", 1, [Step("work", _ =>
        {
            if (stage == ScenarioStage.Operation) stop.Cancel();
        })], [new("rule", (_, _) =>
        {
            if (stage == ScenarioStage.Oracle) stop.Cancel();
            return ValueTask.FromResult(InvariantCheck.Passed());
        })]);
        var report = await runner.RunAsync(scenario, stop.Token);
        using var json = Parse(ScenarioEvidence.FormatRun(report));
        var payload = json.RootElement.GetProperty("report");
        Assert.Equal("Inconclusive", payload.GetProperty("Status").GetString());
        Assert.True(payload.GetProperty("CancellationObserved").GetBoolean());
        Assert.Equal("Succeeded", payload.GetProperty("Cleanup").GetString());
    }

    [Fact]
    public async Task Real_null_state_and_healthy_empty_replay_have_readable_distinct_diagnostics()
    {
        var definition = Definition(Step("unused"));
        var missing = await new ScenarioRunner<State>((_, _) => ValueTask.FromResult<State>(null!))
            .RunAsync(definition, TestContext.Current.CancellationToken);
        var empty = await Runner().ReplayAsync(definition, new(definition.Id, definition.Seed, []), TestContext.Current.CancellationToken);
        using var a = Parse(ScenarioEvidence.FormatRun(missing));
        using var b = Parse(ScenarioEvidence.FormatRun(empty, "replay"));
        Assert.Equal("NullState", a.RootElement.GetProperty("report").GetProperty("Diagnostics")[0].GetProperty("Code").GetString());
        Assert.Equal("NoOperations", b.RootElement.GetProperty("report").GetProperty("Diagnostics")[0].GetProperty("Code").GetString());
    }

    [Fact]
    public async Task Real_generic_exception_type_is_preserved_without_message_or_state()
    {
        var report = await Runner().RunAsync(Definition(Step("explode", _ => throw new GenericFailure<int>(Secret))),
            TestContext.Current.CancellationToken);
        using var json = Parse(ScenarioEvidence.FormatRun(report));
        Assert.Equal(typeof(GenericFailure<int>).FullName, json.RootElement.GetProperty("report")
            .GetProperty("Diagnostics")[0].GetProperty("ExceptionType").GetString());
    }

    private static Scenario<State> Reducible() => new("reduction", 3,
        [Step("noise"), Step("arm", s => s.Armed = true), Step("break", s => s.Value = s.Armed ? -1 : 0)],
        [new("balance", (s, _) => ValueTask.FromResult(s.Value < 0
            ? InvariantCheck.Violated("negative") : InvariantCheck.Passed()))]);

    [Fact]
    public async Task Real_complete_reduction_emits_exact_bounded_summary_without_attempt_bodies()
    {
        var runner = Runner();
        var scenario = Reducible();
        var original = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var reduction = await runner.ReduceAsync(scenario, original, cancellationToken: TestContext.Current.CancellationToken);
        reduction.ThrowIfNotComplete();
        using var json = Parse(ScenarioEvidence.FormatReduction(reduction));
        var root = json.RootElement;
        Keys(root, "schema", "kind", "summary");
        Assert.Equal("kombajn.scenario-evidence/1", root.GetProperty("schema").GetString());
        Assert.Equal("reduction", root.GetProperty("kind").GetString());
        var summary = root.GetProperty("summary");
        Keys(summary, "Original", "Baseline", "Best", "AttemptCount", "Complete", "StopReason");
        Assert.Equal(reduction.Attempts.Count, summary.GetProperty("AttemptCount").GetInt32());
        Assert.True(summary.GetProperty("Complete").GetBoolean());
        Assert.Equal("Minimal", summary.GetProperty("StopReason").GetString());
        Assert.Equal(JsonSerializer.Serialize(reduction.Original), summary.GetProperty("Original").GetRawText());
        Assert.Equal(JsonSerializer.Serialize(reduction.Best), summary.GetProperty("Best").GetRawText());
        Assert.False(summary.TryGetProperty("Attempts", out _));
        Assert.False(root.TryGetProperty("phase", out _));
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("baseline-setup")]
    [InlineData("candidate-setup")]
    [InlineData("cancel")]
    [InlineData("no-violation")]
    public async Task Real_incomplete_reductions_keep_reason_and_zero_check_failures(string mode)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var calls = 0;
        var runner = new ScenarioRunner<State>((_, _) =>
        {
            calls++;
            if (mode == "baseline-setup" && calls == 2 || mode == "candidate-setup" && calls == 3)
                throw new InvalidOperationException(Secret);
            return ValueTask.FromResult(new State());
        });
        var scenario = mode == "no-violation" ? Definition(Step("fine")) : Reducible();
        ScenarioReductionReport reduction;
        if (mode == "no-violation")
            reduction = await runner.ReduceAsync(scenario, new ScenarioReplay(scenario.Id, scenario.Seed, ["fine"]), cancellationToken: stop.Token);
        else
        {
            var original = await runner.RunAsync(scenario, stop.Token);
            if (mode == "cancel") stop.Cancel();
            reduction = await runner.ReduceAsync(scenario, original, new(mode == "limit" ? 0 : 16), stop.Token);
        }
        using var json = Parse(ScenarioEvidence.FormatReduction(reduction));
        var summary = json.RootElement.GetProperty("summary");
        Assert.False(summary.GetProperty("Complete").GetBoolean());
        Assert.Equal(reduction.StopReason.ToString(), summary.GetProperty("StopReason").GetString());
        Assert.Equal(reduction.Attempts.Count, summary.GetProperty("AttemptCount").GetInt32());
        Assert.NotEqual(ScenarioReductionStopReason.Minimal, reduction.StopReason);
    }

    [Fact]
    public async Task Real_baseline_with_a_different_pair_is_an_incomplete_visible_summary()
    {
        var calls = 0;
        var runner = new ScenarioRunner<State>((_, _) => ValueTask.FromResult(new State { Value = ++calls }));
        var scenario = new Scenario<State>("mismatch", 2, [Step("unused")],
            [new("same-rule", (s, _) => ValueTask.FromResult(InvariantCheck.Violated(s.Value == 1 ? "first" : "second")))]);
        var original = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var reduction = await runner.ReduceAsync(scenario, original, cancellationToken: TestContext.Current.CancellationToken);
        using var json = Parse(ScenarioEvidence.FormatReduction(reduction));
        Assert.Equal("BaselineMismatch", json.RootElement.GetProperty("summary").GetProperty("StopReason").GetString());
        Assert.False(json.RootElement.GetProperty("summary").GetProperty("Complete").GetBoolean());
    }

    [Fact]
    public async Task Mutated_unsafe_or_contradictory_run_reports_are_rejected_without_echoing_payload()
    {
        var good = await Runner().RunAsync(Definition(Step("work")), TestContext.Current.CancellationToken);
        var invalid = new[]
        {
            good with { Status = (ScenarioStatus)99 },
            good with { Cleanup = ScenarioCleanupStatus.Failed },
            good with { CancellationObserved = true },
            good with { InvariantChecks = 0 },
            good with { ExecutedStepIds = ["other"] },
            good with { Replay = good.Replay with { ScenarioId = Secret + "\n" } },
            good with { Diagnostics = [new(ScenarioStage.Setup, ScenarioDiagnosticCode.Exception, null, null, Secret + ": message")] },
        };
        foreach (var item in invalid)
        {
            var error = Assert.Throws<ArgumentException>(() => ScenarioEvidence.FormatRun(item));
            Assert.DoesNotContain(Secret, error.ToString());
            Assert.Null(error.InnerException);
        }
        var phase = Assert.Throws<ArgumentException>(() => ScenarioEvidence.FormatRun(good, Secret + "\n"));
        Assert.DoesNotContain(Secret, phase.ToString());
        Assert.Throws<ArgumentException>(() => ScenarioEvidence.FormatRun(good, null!));
        Assert.Throws<ArgumentNullException>(() => ScenarioEvidence.FormatRun(null!));
        Assert.Throws<ArgumentNullException>(() => ScenarioEvidence.FormatReduction(null!));
    }

    [Fact]
    public async Task Contradictory_or_injected_reduction_inputs_are_rejected_even_when_attempts_are_not_emitted()
    {
        var scenario = Reducible();
        var runner = Runner();
        var original = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var reduction = await runner.ReduceAsync(scenario, original, cancellationToken: TestContext.Current.CancellationToken);
        var invalid = new[]
        {
            reduction with { Complete = false },
            reduction with { StopReason = ScenarioReductionStopReason.AttemptLimit },
            reduction with { StopReason = (ScenarioReductionStopReason)99 },
            reduction with { Best = reduction.Best with { Replay = reduction.Best.Replay with { Seed = 99 } } },
            reduction with { Original = null! },
            reduction with { Attempts = [reduction.Baseline with { Replay = reduction.Baseline.Replay with { ScenarioId = Secret + "\n" } }] },
            reduction with { Attempts = Enumerable.Repeat(reduction.Baseline, ScenarioLimits.MaxReductionAttempts + 1).ToArray() },
        };
        foreach (var item in invalid)
        {
            var error = Assert.Throws<ArgumentException>(() => ScenarioEvidence.FormatReduction(item));
            Assert.DoesNotContain(Secret, error.ToString());
            Assert.Null(error.InnerException);
        }
    }

    [Fact]
    public async Task Oversized_safe_fields_throw_before_returning_any_line()
    {
        var report = await Runner().RunAsync(Definition(Step("explode", _ => throw new InvalidOperationException(Secret))),
            TestContext.Current.CancellationToken);
        // Escaping a long Unicode identifier can exceed the encoded byte limit.
        var longType = "Example." + new string('\u0104', 1000);
        var large = report with { Diagnostics = Enumerable.Repeat(report.Diagnostics[0] with { ExceptionType = longType }, 64).ToArray() };
        Assert.True(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(large)) > ScenarioEvidence.MaxLineBytes);
        var error = Assert.Throws<InvalidOperationException>(() => ScenarioEvidence.FormatRun(large));
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Null(error.InnerException);
    }
}
