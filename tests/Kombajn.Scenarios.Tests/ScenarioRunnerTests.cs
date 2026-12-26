using System.Text.Json;

namespace Kombajn.Scenarios.Tests;

public sealed class ScenarioRunnerTests
{
    private const string Secret = "sekret-z-wyjatku-nie-moze-trafic-do-dowodow";

    private sealed class Tracker
    {
        public List<State> Created { get; } = [];
        public List<State> DisposalStarted { get; } = [];
        public List<State> Disposed { get; } = [];

        public State New(long seed)
        {
            var state = new State(this, seed);
            Created.Add(state);
            return state;
        }
    }

    private sealed class State(Tracker tracker, long seed) : IAsyncDisposable
    {
        public long Seed { get; } = seed;
        public int Value { get; set; }
        public bool Armed { get; set; }
        public Func<ValueTask>? DisposeHook { get; set; }

        public async ValueTask DisposeAsync()
        {
            Assert.DoesNotContain(this, tracker.DisposalStarted);
            tracker.DisposalStarted.Add(this);
            if (DisposeHook is not null)
                await DisposeHook();
            tracker.Disposed.Add(this);
        }
    }

    private static ScenarioStep<State> Step(string id, Action<State>? action = null) => new(id, (state, _) =>
    {
        action?.Invoke(state);
        return ValueTask.CompletedTask;
    });

    private static ScenarioInvariant<State> Rule(string id, Func<State, InvariantCheck> check) =>
        new(id, (state, _) => ValueTask.FromResult(check(state)));

    private static Scenario<State> Scenario(params ScenarioStep<State>[] steps) =>
        new("counter-v1", 17, steps, [Rule("balance", state => state.Value < 0
            ? InvariantCheck.Violated("negative") : InvariantCheck.Passed())]);

    private static ScenarioRunner<State> Runner(Tracker tracker) => new((seed, _) => ValueTask.FromResult(tracker.New(seed)));

    [Fact]
    public async Task Private_operation_timeout_is_inconclusive_without_cancelling_the_caller()
    {
        using var operation = new CancellationTokenSource();
        operation.Cancel();
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var definition = Scenario(Step("timeout", _ => operation.Token.ThrowIfCancellationRequested()));

        var run = await runner.RunAsync(definition, TestContext.Current.CancellationToken);
        Assert.False(run.CancellationObserved);
        Assert.Equal(ScenarioStatus.Inconclusive, run.Status);
        Assert.Equal(ScenarioDiagnosticCode.Exception, Assert.Single(run.Diagnostics).Code);
        Assert.Equal(ScenarioCleanupStatus.Succeeded, run.Cleanup);
        Assert.Throws<InvalidOperationException>(run.ThrowIfNotPassed);
        var result = await runner.ReduceAsync(definition, run.Replay, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioReductionStopReason.NoConfirmedViolation, result.StopReason);
        Assert.False(result.Complete);
        Assert.NotEmpty(ScenarioEvidence.FormatReduction(result));
        Assert.Equal(2, tracker.Disposed.Count);
    }

    [Fact]
    public async Task Replaying_the_executed_prefix_excludes_steps_after_the_first_violation()
    {
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var laterCalls = 0;
        var definition = Scenario(Step("reserve"), Step("trigger", s => s.Value = -1), Step("later", _ => laterCalls++));
        var token = TestContext.Current.CancellationToken;
        var original = await runner.RunAsync(definition, token);
        Assert.Equal(["reserve", "trigger"], original.ExecutedStepIds);
        var prefix = original.Replay with { StepIds = original.ExecutedStepIds };
        var confirmed = await runner.ReplayAsync(definition, prefix, token);
        Assert.Equal(original.Violation, confirmed.Violation);
        var result = await runner.ReduceAsync(definition, confirmed, cancellationToken: token);
        result.ThrowIfNotComplete();
        Assert.Equal(["trigger"], result.Best.Replay.StepIds);
        Assert.Equal(0, laterCalls);
        Assert.Equal(tracker.Created.Count, tracker.Disposed.Count);
    }

    [Fact]
    public async Task Passed_requires_real_operations_initial_and_post_operation_checks_and_disposal()
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("add", state => state.Value += 3), Step("twice", state => state.Value *= 2));
        var report = await Runner(tracker).RunAsync(scenario, TestContext.Current.CancellationToken);

        report.ThrowIfNotPassed();
        Assert.Equal(ScenarioStatus.Passed, report.Status);
        Assert.Equal(3, report.InvariantChecks);
        Assert.Equal(["add", "twice"], report.ExecutedStepIds);
        Assert.Equal(6, Assert.Single(tracker.Disposed).Value);
        Assert.Equal(ScenarioCleanupStatus.Succeeded, report.Cleanup);
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public async Task Replay_uses_explicit_order_seed_and_a_new_state()
    {
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var scenario = Scenario(Step("add", state => state.Value += 3), Step("twice", state => state.Value *= 2));
        var full = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var replay = await runner.ReplayAsync(scenario, new ScenarioReplay(scenario.Id, 99, ["twice", "add"]),
            TestContext.Current.CancellationToken);

        full.ThrowIfNotPassed();
        replay.ThrowIfNotPassed();
        Assert.Equal(2, tracker.Created.Count);
        Assert.NotSame(tracker.Created[0], tracker.Created[1]);
        Assert.Equal(99L, tracker.Created[1].Seed);
        Assert.Equal(3, tracker.Created[1].Value);
        Assert.Equal(2, tracker.Disposed.Count);
        Assert.Equal(["twice", "add"], replay.Replay.StepIds);
    }

    [Fact]
    public async Task Violated_rule_keeps_exact_pair_and_stops_further_operations()
    {
        var tracker = new Tracker();
        var report = await Runner(tracker).RunAsync(Scenario(Step("break", state => state.Value = -1),
            Step("must-not-run", _ => throw new InvalidOperationException(Secret))), TestContext.Current.CancellationToken);

        Assert.Equal(ScenarioStatus.Violated, report.Status);
        Assert.Equal(new ScenarioViolation("balance", "negative", "break"), report.Violation);
        Assert.Equal(["break"], report.ExecutedStepIds);
        Assert.Single(tracker.Disposed);
        Assert.Throws<InvalidOperationException>(report.ThrowIfNotPassed);
    }

    [Fact]
    public async Task Initial_state_violation_can_reduce_to_an_empty_sequence_with_a_real_oracle_check()
    {
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            var state = tracker.New(seed);
            state.Value = -1;
            return ValueTask.FromResult(state);
        });
        var scenario = Scenario(Step("unused"));
        var reduction = await runner.ReduceAsync(scenario, new ScenarioReplay(scenario.Id, scenario.Seed, ["unused"]),
            cancellationToken: TestContext.Current.CancellationToken);

        reduction.ThrowIfNotComplete();
        Assert.Empty(reduction.Best.Replay.StepIds);
        Assert.Null(reduction.Best.Violation!.StepId);
        Assert.Equal(1, reduction.Best.InvariantChecks);
        Assert.Equal(2, tracker.Created.Count);
        Assert.Equal(2, tracker.Disposed.Count);
    }

    [Fact]
    public async Task Empty_replay_of_a_healthy_state_is_not_a_passed_scenario()
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("not-selected"));
        var report = await Runner(tracker).ReplayAsync(scenario, new ScenarioReplay(scenario.Id, scenario.Seed, []),
            TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioStatus.Inconclusive, report.Status);
        Assert.Equal(ScenarioDiagnosticCode.NoOperations, Assert.Single(report.Diagnostics).Code);
        Assert.Equal(1, report.InvariantChecks);
        Assert.Empty(report.ExecutedStepIds);
        Assert.Single(tracker.Disposed);
        Assert.Throws<InvalidOperationException>(report.ThrowIfNotPassed);
    }

    [Fact]
    public async Task Empty_replay_can_still_confirm_a_real_initial_state_violation()
    {
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            var state = tracker.New(seed);
            state.Value = -1;
            return ValueTask.FromResult(state);
        });
        var scenario = Scenario(Step("not-selected"));
        var report = await runner.ReplayAsync(scenario, new ScenarioReplay(scenario.Id, scenario.Seed, []),
            TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioStatus.Violated, report.Status);
        Assert.Equal(new ScenarioViolation("balance", "negative", null), report.Violation);
        Assert.Equal(1, report.InvariantChecks);
        Assert.Empty(report.Diagnostics);
        Assert.Empty(report.ExecutedStepIds);
        Assert.Single(tracker.Disposed);
    }

    [Theory]
    [InlineData(ScenarioStage.Setup)]
    [InlineData(ScenarioStage.Operation)]
    [InlineData(ScenarioStage.Oracle)]
    [InlineData(ScenarioStage.Cleanup)]
    public async Task Exceptions_at_every_stage_are_inconclusive_and_never_export_the_message(ScenarioStage failure)
    {
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            if (failure == ScenarioStage.Setup)
                throw new InvalidOperationException(Secret);
            var state = tracker.New(seed);
            if (failure == ScenarioStage.Cleanup)
                state.DisposeHook = () => throw new InvalidOperationException(Secret);
            return ValueTask.FromResult(state);
        });
        var scenario = new Scenario<State>("faults", 1, [Step("operation", _ =>
        {
            if (failure == ScenarioStage.Operation)
                throw new InvalidOperationException(Secret);
        })], [Rule("oracle", _ => failure == ScenarioStage.Oracle
            ? throw new InvalidOperationException(Secret) : InvariantCheck.Passed())]);
        var report = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);

        Assert.Equal(ScenarioStatus.Inconclusive, report.Status);
        Assert.Equal(failure, Assert.Single(report.Diagnostics).Stage);
        Assert.Throws<InvalidOperationException>(report.ThrowIfNotPassed);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(report));
        Assert.Equal(tracker.Created.Count, tracker.DisposalStarted.Count);
        Assert.Equal(failure == ScenarioStage.Cleanup ? ScenarioCleanupStatus.Failed
            : failure == ScenarioStage.Setup ? ScenarioCleanupStatus.NotRequired : ScenarioCleanupStatus.Succeeded, report.Cleanup);
    }

    [Theory]
    [InlineData(ScenarioStage.Setup)]
    [InlineData(ScenarioStage.Operation)]
    [InlineData(ScenarioStage.Oracle)]
    [InlineData(ScenarioStage.Cleanup)]
    public async Task Token_is_checked_after_delegates_that_ignore_cancellation(ScenarioStage cancellationStage)
    {
        using var cancellation = new CancellationTokenSource();
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            var state = tracker.New(seed);
            if (cancellationStage == ScenarioStage.Setup)
                cancellation.Cancel();
            state.DisposeHook = () =>
            {
                if (cancellationStage == ScenarioStage.Cleanup)
                    cancellation.Cancel();
                return ValueTask.CompletedTask;
            };
            return ValueTask.FromResult(state);
        });
        var scenario = new Scenario<State>("cancellation", 1, [Step("operation", _ =>
        {
            if (cancellationStage == ScenarioStage.Operation)
                cancellation.Cancel();
        })], [Rule("oracle", _ =>
        {
            if (cancellationStage == ScenarioStage.Oracle)
                cancellation.Cancel();
            return InvariantCheck.Passed();
        })]);
        var report = await runner.RunAsync(scenario, cancellation.Token);

        Assert.Equal(ScenarioStatus.Inconclusive, report.Status);
        Assert.True(report.CancellationObserved);
        Assert.Contains(report.Diagnostics, diagnostic => diagnostic.Code == ScenarioDiagnosticCode.Cancellation);
        Assert.Single(tracker.Disposed);
        Assert.Throws<InvalidOperationException>(report.ThrowIfNotPassed);
    }

    [Fact]
    public async Task Cancellation_does_not_detach_an_operation_that_has_not_finished()
    {
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tracker = new Tracker();
        var entered = false;
        var scenario = Scenario(new ScenarioStep<State>("wait", async (_, _) =>
        {
            entered = true;
            await completion.Task;
        }));
        var pending = Runner(tracker).RunAsync(scenario, cancellation.Token);
        ScenarioRunReport report;
        try
        {
            Assert.True(entered);
            cancellation.Cancel();
            Assert.False(pending.IsCompleted);
            Assert.Empty(tracker.DisposalStarted);
        }
        finally
        {
            completion.TrySetResult();
            report = await pending;
        }
        Assert.Equal(ScenarioStatus.Inconclusive, report.Status);
        Assert.Single(tracker.Disposed);
    }

    [Fact]
    public async Task Report_is_not_returned_before_dispose_has_really_finished()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            var state = tracker.New(seed);
            state.DisposeHook = () => new ValueTask(completion.Task);
            return ValueTask.FromResult(state);
        });
        var pending = runner.RunAsync(Scenario(Step("noop")), TestContext.Current.CancellationToken);
        ScenarioRunReport report;
        try
        {
            Assert.Single(tracker.DisposalStarted);
            Assert.Empty(tracker.Disposed);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            completion.TrySetResult();
            report = await pending;
        }
        report.ThrowIfNotPassed();
        Assert.Single(tracker.Disposed);
    }

    [Fact]
    public async Task Invalid_default_oracle_and_null_state_cannot_pass()
    {
        var tracker = new Tracker();
        var scenario = new Scenario<State>("invalid", 1, [Step("noop")], [Rule("rule", _ => default)]);
        var oracle = await Runner(tracker).RunAsync(scenario, TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioStatus.Inconclusive, oracle.Status);
        Assert.Equal(ScenarioDiagnosticCode.InvalidCheck, Assert.Single(oracle.Diagnostics).Code);
        Assert.Single(tracker.Disposed);

        var missing = await new ScenarioRunner<State>((_, _) => ValueTask.FromResult<State>(null!)).RunAsync(scenario,
            TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioStatus.Inconclusive, missing.Status);
        Assert.Equal(ScenarioDiagnosticCode.NullState, Assert.Single(missing.Diagnostics).Code);
    }

    [Fact]
    public async Task Partially_created_setup_is_cleaned_by_the_factory_before_it_throws()
    {
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>(async (seed, _) =>
        {
            var partial = tracker.New(seed);
            await partial.DisposeAsync();
            throw new InvalidOperationException(Secret);
        });
        var report = await runner.RunAsync(Scenario(Step("unused")), TestContext.Current.CancellationToken);
        Assert.Equal(ScenarioStatus.Inconclusive, report.Status);
        Assert.Equal(ScenarioCleanupStatus.NotRequired, report.Cleanup);
        Assert.Single(tracker.Disposed);
    }

    [Fact]
    public async Task Reduction_is_bounded_uses_fresh_states_and_preserves_the_failure_pair()
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("noise-a"), Step("noise-b"), Step("trigger", state => state.Value = -1), Step("noise-c"));
        var runner = Runner(tracker);
        var original = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var reduction = await runner.ReduceAsync(scenario, original, new ScenarioReductionOptions(100),
            TestContext.Current.CancellationToken);

        reduction.ThrowIfNotComplete();
        Assert.Same(original, reduction.Original);
        Assert.Equal(["trigger"], reduction.Best.Replay.StepIds);
        Assert.Equal(original.Violation!.InvariantId, reduction.Best.Violation!.InvariantId);
        Assert.Equal(original.Violation.FailureKey, reduction.Best.Violation.FailureKey);
        Assert.Equal(2 + reduction.Attempts.Count, tracker.Created.Count); // One original, one baseline and the attempted reductions.
        Assert.Equal(tracker.Created.Count, tracker.Created.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(tracker.Created.Count, tracker.Disposed.Count);
        Assert.All(tracker.Created, state => Assert.Equal(scenario.Seed, state.Seed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Different_key_or_invariant_from_a_candidate_cannot_replace_the_original(bool otherInvariant)
    {
        var tracker = new Tracker();
        var steps = new[] { Step("arm", state => state.Armed = true),
            Step("trigger", state => state.Value = state.Armed ? -1 : -2) };
        var rules = otherInvariant
            ? new[] { Rule("original", state => state.Value == -1 ? InvariantCheck.Violated("key") : InvariantCheck.Passed()),
                      Rule("other", state => state.Value == -2 ? InvariantCheck.Violated("key") : InvariantCheck.Passed()) }
            : new[] { Rule("original", state => state.Value == -1 ? InvariantCheck.Violated("key")
                : state.Value == -2 ? InvariantCheck.Violated("other-key") : InvariantCheck.Passed()) };
        var scenario = new Scenario<State>("different-fault", 1, steps, rules);
        var reduced = await Runner(tracker).ReduceAsync(scenario, new ScenarioReplay(scenario.Id, 1, ["arm", "trigger"]),
            cancellationToken: TestContext.Current.CancellationToken);

        reduced.ThrowIfNotComplete();
        Assert.Equal(["arm", "trigger"], reduced.Best.Replay.StepIds);
        Assert.Contains(reduced.Attempts, attempt => attempt.Status == ScenarioStatus.Violated
            && (attempt.Violation!.InvariantId != "original" || attempt.Violation.FailureKey != "key"));
        Assert.Equal("original", reduced.Best.Violation!.InvariantId);
        Assert.Equal("key", reduced.Best.Violation.FailureKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_baseline_with_another_pair_cannot_redefine_a_previously_found_target(bool otherInvariant)
    {
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var first = new Scenario<State>("versioned-by-app", 1, [Step("trigger", state => state.Value = -1)],
            [Rule("rule-a", state => state.Value < 0 ? InvariantCheck.Violated("key-a") : InvariantCheck.Passed())]);
        var original = await runner.RunAsync(first, TestContext.Current.CancellationToken);
        var changed = new Scenario<State>(first.Id, 1, first.Steps,
            [Rule(otherInvariant ? "rule-b" : "rule-a", state => state.Value < 0
                ? InvariantCheck.Violated(otherInvariant ? "key-a" : "key-b") : InvariantCheck.Passed())]);
        var reduction = await runner.ReduceAsync(changed, original, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(reduction.Complete);
        Assert.Equal(ScenarioReductionStopReason.BaselineMismatch, reduction.StopReason);
        Assert.Same(original, reduction.Original);
        Assert.Same(original, reduction.Best);
        Assert.NotEqual(original.Violation, reduction.Baseline.Violation);
        Assert.Empty(reduction.Attempts);
        Assert.Throws<InvalidOperationException>(reduction.ThrowIfNotComplete);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Attempt_limit_is_hard_and_keeps_the_last_confirmed_sequence(int budget)
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("noise-a"), Step("noise-b"), Step("trigger", state => state.Value = -1), Step("noise-c"));
        var reduced = await Runner(tracker).ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, scenario.Seed, scenario.Steps.Select(step => step.Id).ToArray()),
            new ScenarioReductionOptions(budget), TestContext.Current.CancellationToken);

        Assert.False(reduced.Complete);
        Assert.Equal(ScenarioReductionStopReason.AttemptLimit, reduced.StopReason);
        Assert.Equal(budget, reduced.Attempts.Count);
        Assert.Equal(1 + budget, tracker.Created.Count);
        Assert.Equal(tracker.Created.Count, tracker.Disposed.Count);
        Assert.Equal(ScenarioStatus.Violated, reduced.Original.Status);
        Assert.Equal(ScenarioStatus.Violated, reduced.Best.Status);
        Assert.Equal(budget == 0 ? 4 : 2, reduced.Best.Replay.StepIds.Count);
    }

    [Fact]
    public async Task Inconclusive_candidate_keeps_original_and_previous_confirmed_reduction()
    {
        var tracker = new Tracker();
        var calls = 0;
        var runner = new ScenarioRunner<State>((seed, _) => ++calls == 3
            ? throw new InvalidOperationException(Secret) : ValueTask.FromResult(tracker.New(seed)));
        var scenario = Scenario(Step("noise-a"), Step("noise-b"), Step("trigger", state => state.Value = -1), Step("noise-c"));
        var reduced = await runner.ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, scenario.Seed, scenario.Steps.Select(step => step.Id).ToArray()),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(reduced.Complete);
        Assert.Equal(ScenarioReductionStopReason.CandidateInconclusive, reduced.StopReason);
        Assert.Equal(4, reduced.Original.Replay.StepIds.Count);
        Assert.Equal(2, reduced.Best.Replay.StepIds.Count);
        Assert.Equal(ScenarioStatus.Violated, reduced.Best.Status);
        Assert.Equal(ScenarioStatus.Inconclusive, reduced.Attempts[^1].Status);
        Assert.Equal(3, calls);
        Assert.Equal(2, tracker.Disposed.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Candidate_cleanup_failure_or_cancellation_never_erases_the_original(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var tracker = new Tracker();
        var runner = new ScenarioRunner<State>((seed, _) =>
        {
            var state = tracker.New(seed);
            if (tracker.Created.Count == 2)
            {
                if (cancel)
                    cancellation.Cancel();
                else
                    state.DisposeHook = () => throw new InvalidOperationException(Secret);
            }
            return ValueTask.FromResult(state);
        });
        var scenario = Scenario(Step("noise-a"), Step("noise-b"), Step("trigger", state => state.Value = -1), Step("noise-c"));
        var reduced = await runner.ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, scenario.Seed, scenario.Steps.Select(step => step.Id).ToArray()),
            cancellationToken: cancellation.Token);

        Assert.False(reduced.Complete);
        Assert.Equal(cancel ? ScenarioReductionStopReason.Cancelled : ScenarioReductionStopReason.CandidateInconclusive,
            reduced.StopReason);
        Assert.Same(reduced.Original, reduced.Best);
        Assert.Equal(ScenarioStatus.Violated, reduced.Original.Status);
        Assert.Single(reduced.Attempts);
        Assert.Equal(ScenarioStatus.Inconclusive, reduced.Attempts[0].Status);
        Assert.Equal(2, tracker.DisposalStarted.Count);
    }

    [Fact]
    public async Task Reports_round_trip_without_state_delegates_or_exception_payloads()
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("trigger", state => state.Value = -1));
        var reduction = await Runner(tracker).ReduceAsync(scenario, new ScenarioReplay(scenario.Id, 17, ["trigger"]),
            cancellationToken: TestContext.Current.CancellationToken);
        var json = JsonSerializer.Serialize(reduction);
        var restored = JsonSerializer.Deserialize<ScenarioReductionReport>(json)!;
        restored.ThrowIfNotComplete();
        Assert.Contains("kombajn.scenario-reduction/1", json);
        Assert.Contains("\"Violated\"", json);
        Assert.DoesNotContain("\"Execute\":", json);
        Assert.DoesNotContain("\"Check\":", json);
        Assert.DoesNotContain("StackTrace", json);
        Assert.DoesNotContain("Message", json);
        Assert.DoesNotContain(nameof(Tracker), json);
        Assert.Equal(reduction.Best.Replay.StepIds, restored.Best.Replay.StepIds);
        Assert.Equal(reduction.Best.Violation, restored.Best.Violation);
    }

    [Fact]
    public void Empty_duplicate_and_oversized_definitions_are_rejected_before_running()
    {
        var rule = Rule("rule", _ => InvariantCheck.Passed());
        Assert.Throws<ArgumentException>(() => new Scenario<State>("empty", 1, [], [rule]));
        Assert.Throws<ArgumentException>(() => new Scenario<State>("empty-rules", 1, [Step("one")], []));
        Assert.Throws<ArgumentException>(() => new Scenario<State>("duplicates", 1, [Step("one"), Step("one")], [rule]));
        Assert.Throws<ArgumentException>(() => new Scenario<State>("duplicates", 1, [Step("one")], [rule, rule]));
        Assert.Throws<ArgumentException>(() => new Scenario<State>("too-many", 1,
            Enumerable.Range(0, ScenarioLimits.MaxSteps + 1).Select(i => Step("step-" + i)), [rule]));
        Assert.Throws<ArgumentException>(() => new Scenario<State>("too-many", 1, [Step("one")],
            Enumerable.Range(0, ScenarioLimits.MaxInvariants + 1).Select(i => Rule("rule-" + i, _ => InvariantCheck.Passed()))));
        Assert.Throws<ArgumentException>(() => Step(""));
        Assert.Throws<ArgumentException>(() => InvariantCheck.Violated("dane klienta lub sekret\n"));
    }

    [Fact]
    public async Task Invalid_replay_and_budget_are_rejected_without_allocating_state()
    {
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var scenario = Scenario(Step("one"));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.ReplayAsync(scenario, new ScenarioReplay("other", 1, ["one"]),
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.ReplayAsync(scenario, new ScenarioReplay(scenario.Id, 1, ["missing"]),
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.ReplayAsync(scenario, new ScenarioReplay(scenario.Id, 1, ["one", "one"]),
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, 1, ["one"]), new ScenarioReductionOptions(-1), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, 1, ["one"]), new ScenarioReductionOptions(ScenarioLimits.MaxReductionAttempts + 1),
            TestContext.Current.CancellationToken));
        Assert.Empty(tracker.Created);
    }

    [Theory]
    [InlineData("original-cleanup")]
    [InlineData("baseline-cleanup")]
    [InlineData("baseline-cancellation")]
    [InlineData("original-diagnostics")]
    [InlineData("baseline-no-checks")]
    [InlineData("original-no-checks")]
    [InlineData("baseline-pair")]
    [InlineData("baseline-seed")]
    [InlineData("baseline-scenario")]
    [InlineData("baseline-steps")]
    [InlineData("best-seed")]
    [InlineData("best-executed")]
    [InlineData("attempt-inconclusive")]
    [InlineData("attempt-empty-not-exact")]
    [InlineData("attempts-missing")]
    [InlineData("not-complete")]
    [InlineData("stop-reason")]
    [InlineData("null-original")]
    [InlineData("null-baseline")]
    [InlineData("null-best")]
    [InlineData("null-attempts")]
    [InlineData("null-attempt")]
    [InlineData("null-step-ids")]
    [InlineData("null-diagnostics")]
    public async Task Complete_guard_rejects_contradictory_reports_before_and_after_json_round_trip(string mutation)
    {
        var tracker = new Tracker();
        var scenario = Scenario(Step("noise-a"), Step("noise-b"), Step("trigger", state => state.Value = -1), Step("noise-c"));
        var original = await Runner(tracker).ReduceAsync(scenario,
            new ScenarioReplay(scenario.Id, scenario.Seed, scenario.Steps.Select(step => step.Id).ToArray()),
            cancellationToken: TestContext.Current.CancellationToken);
        original.ThrowIfNotComplete();
        var emptyAttempt = original.Attempts.Single(attempt => attempt.Replay.StepIds.Count == 0);
        var bad = mutation switch
        {
            "original-cleanup" => original with { Original = original.Original with { Cleanup = ScenarioCleanupStatus.Failed } },
            "baseline-cleanup" => original with { Baseline = original.Baseline with { Cleanup = ScenarioCleanupStatus.Failed } },
            "baseline-cancellation" => original with { Baseline = original.Baseline with { CancellationObserved = true } },
            "original-diagnostics" => original with { Original = original.Original with { Diagnostics =
                [new ScenarioDiagnostic(ScenarioStage.Cleanup, ScenarioDiagnosticCode.Exception, null, null, "type")] } },
            "baseline-no-checks" => original with { Baseline = original.Baseline with { InvariantChecks = 0 } },
            "original-no-checks" => original with { Original = original.Original with { InvariantChecks = 0 } },
            "baseline-pair" => original with { Baseline = original.Baseline with { Violation =
                original.Baseline.Violation! with { FailureKey = "another-key" } } },
            "baseline-seed" => original with { Baseline = original.Baseline with { Replay = original.Baseline.Replay with { Seed = 99 } } },
            "baseline-scenario" => original with { Baseline = original.Baseline with { Replay = original.Baseline.Replay with { ScenarioId = "other" } } },
            "baseline-steps" => original with { Baseline = original.Baseline with { Replay = original.Baseline.Replay with {
                StepIds = original.Baseline.Replay.StepIds.Take(3).ToArray() } } },
            "best-seed" => original with { Best = original.Best with { Replay = original.Best.Replay with { Seed = 99 } } },
            "best-executed" => original with { Best = original.Best with { ExecutedStepIds = ["noise-a"] } },
            "attempt-inconclusive" => original with { Attempts = [original.Attempts[0] with { Status = ScenarioStatus.Inconclusive }] },
            "attempt-empty-not-exact" => original with { Attempts = original.Attempts.Select(attempt =>
                ReferenceEquals(attempt, emptyAttempt) ? attempt with { Diagnostics =
                    [new ScenarioDiagnostic(ScenarioStage.Cleanup, ScenarioDiagnosticCode.NoOperations, null, null, null)] } : attempt).ToArray() },
            "attempts-missing" => original with { Attempts = [] },
            "not-complete" => original with { Complete = false },
            "stop-reason" => original with { StopReason = ScenarioReductionStopReason.AttemptLimit },
            "null-original" => original with { Original = null! },
            "null-baseline" => original with { Baseline = null! },
            "null-best" => original with { Best = null! },
            "null-attempts" => original with { Attempts = null! },
            "null-attempt" => original with { Attempts = [null!] },
            "null-step-ids" => original with { Baseline = original.Baseline with { Replay = original.Baseline.Replay with { StepIds = null! } } },
            "null-diagnostics" => original with { Baseline = original.Baseline with { Diagnostics = null! } },
            _ => throw new InvalidOperationException("nieznany wariant testu"),
        };
        Assert.Throws<InvalidOperationException>(bad.ThrowIfNotComplete);
        var restored = JsonSerializer.Deserialize<ScenarioReductionReport>(JsonSerializer.Serialize(bad))!;
        Assert.Throws<InvalidOperationException>(restored.ThrowIfNotComplete);
        Assert.Equal(tracker.Created.Count, tracker.Disposed.Count);
    }

    [Theory]
    [InlineData("cleanup")]
    [InlineData("checks")]
    [InlineData("null-replay")]
    [InlineData("null-diagnostics")]
    [InlineData("null-executed")]
    [InlineData("empty-replay")]
    [InlineData("unknown-status")]
    public async Task Passed_guard_rejects_missing_or_contradictory_data_after_json_round_trip(string mutation)
    {
        var tracker = new Tracker();
        var original = await Runner(tracker).RunAsync(Scenario(Step("one")), TestContext.Current.CancellationToken);
        original.ThrowIfNotPassed();
        var bad = mutation switch
        {
            "cleanup" => original with { Cleanup = ScenarioCleanupStatus.Failed },
            "checks" => original with { InvariantChecks = 0 },
            "null-replay" => original with { Replay = null! },
            "null-diagnostics" => original with { Diagnostics = null! },
            "null-executed" => original with { ExecutedStepIds = null! },
            "empty-replay" => original with { Replay = original.Replay with { StepIds = [] } },
            "unknown-status" => original with { Status = (ScenarioStatus)99 },
            _ => throw new InvalidOperationException("nieznany wariant testu"),
        };
        Assert.Throws<InvalidOperationException>(bad.ThrowIfNotPassed);
        var restored = JsonSerializer.Deserialize<ScenarioRunReport>(JsonSerializer.Serialize(bad))!;
        Assert.Throws<InvalidOperationException>(restored.ThrowIfNotPassed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reduction_refuses_an_unconfirmed_original_before_creating_another_state(bool nullCollection)
    {
        var tracker = new Tracker();
        var runner = Runner(tracker);
        var scenario = Scenario(Step("trigger", state => state.Value = -1));
        var original = await runner.RunAsync(scenario, TestContext.Current.CancellationToken);
        var invalid = nullCollection ? original with { Diagnostics = null! } : original with { InvariantChecks = 0 };
        var before = tracker.Created.Count;

        await Assert.ThrowsAsync<ArgumentException>(() => runner.ReduceAsync(scenario, invalid,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(before, tracker.Created.Count);
        Assert.Equal(before, tracker.Disposed.Count);
    }
}
