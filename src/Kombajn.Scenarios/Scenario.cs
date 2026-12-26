namespace Kombajn.Scenarios;

/// <summary>Bounds for a scenario definition, a replay and a reduction.</summary>
public static class ScenarioLimits
{
    /// <summary>Maximum steps in a definition or replay.</summary>
    public const int MaxSteps = 256;
    /// <summary>Maximum independent checks per state.</summary>
    public const int MaxInvariants = 64;
    /// <summary>Maximum candidate runs in addition to the fresh baseline run.</summary>
    public const int MaxReductionAttempts = 1024;
    /// <summary>Maximum length of an identifier or a failure key.</summary>
    public const int MaxIdentifierLength = 128;
}

/// <summary>
/// An operation with a stable ID. Give separate IDs to repeated occurrences of the same operation.
/// </summary>
public sealed class ScenarioStep<TState> where TState : class, IAsyncDisposable
{
    /// <summary>
    /// Creates a step. The delegate must finish its own work and handle cancellation cooperatively.
    /// </summary>
    public ScenarioStep(string id, Func<TState, CancellationToken, ValueTask> execute)
    {
        Id = ScenarioIdentifiers.Validate(id, nameof(id));
        Execute = execute ?? throw new ArgumentNullException(nameof(execute));
    }

    /// <summary>Identifies this occurrence of the operation within the scenario.</summary>
    public string Id { get; }
    internal Func<TState, CancellationToken, ValueTask> Execute { get; }
}

/// <summary>A rule evaluated before the first step and after each completed step.</summary>
public sealed class ScenarioInvariant<TState> where TState : class, IAsyncDisposable
{
    /// <summary>
    /// Creates a rule. Check the resulting state independently of the return value of the operation.
    /// </summary>
    public ScenarioInvariant(string id, Func<TState, CancellationToken, ValueTask<InvariantCheck>> check)
    {
        Id = ScenarioIdentifiers.Validate(id, nameof(id));
        Check = check ?? throw new ArgumentNullException(nameof(check));
    }

    /// <summary>The stable ID of the rule.</summary>
    public string Id { get; }
    internal Func<TState, CancellationToken, ValueTask<InvariantCheck>> Check { get; }
}

/// <summary>An explicit check result. The default value is invalid and makes a run inconclusive.</summary>
public readonly struct InvariantCheck
{
    private readonly byte kind;

    private InvariantCheck(byte kind, string? failureKey)
    {
        this.kind = kind;
        FailureKey = failureKey;
    }

    /// <summary>True if the rule explicitly passed.</summary>
    public bool IsPassed => kind == 1;
    /// <summary>True if the rule reported a violation.</summary>
    public bool IsViolated => kind == 2;
    /// <summary>
    /// Identifies the kind of failure. Keep application data and exception messages out of this key.
    /// </summary>
    public string? FailureKey { get; }

    /// <summary>Returns a successful check.</summary>
    public static InvariantCheck Passed() => new(1, null);
    /// <summary>Returns a violation with a stable, machine-readable key.</summary>
    public static InvariantCheck Violated(string failureKey) => new(2, ScenarioIdentifiers.Validate(failureKey, nameof(failureKey)));
}

/// <summary>An ordered list of steps and a nonempty collection of rules.</summary>
public sealed class Scenario<TState> where TState : class, IAsyncDisposable
{
    /// <summary>
    /// Copies and validates the steps, rules and identifiers. IDs start with an ASCII letter or digit.
    /// </summary>
    public Scenario(string id, long seed, IEnumerable<ScenarioStep<TState>> steps,
        IEnumerable<ScenarioInvariant<TState>> invariants)
    {
        Id = ScenarioIdentifiers.Validate(id, nameof(id));
        Seed = seed;
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(invariants);
        var copiedSteps = steps.Take(ScenarioLimits.MaxSteps + 1).ToArray();
        var copiedInvariants = invariants.Take(ScenarioLimits.MaxInvariants + 1).ToArray();
        if (copiedSteps.Length is 0 or > ScenarioLimits.MaxSteps || copiedSteps.Any(step => step is null))
            throw new ArgumentException("Provide between 1 and 256 non-null steps.", nameof(steps));
        if (copiedInvariants.Length is 0 or > ScenarioLimits.MaxInvariants || copiedInvariants.Any(rule => rule is null))
            throw new ArgumentException("Provide between 1 and 64 non-null invariants.", nameof(invariants));
        if (copiedSteps.Select(step => step.Id).Distinct(StringComparer.Ordinal).Count() != copiedSteps.Length)
            throw new ArgumentException("Step IDs must be unique.", nameof(steps));
        if (copiedInvariants.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != copiedInvariants.Length)
            throw new ArgumentException("Invariant IDs must be unique.", nameof(invariants));
        Steps = Array.AsReadOnly(copiedSteps);
        Invariants = Array.AsReadOnly(copiedInvariants);
    }

    /// <summary>Identifies the definition. Version it when the semantics of steps or rules change.</summary>
    public string Id { get; }
    /// <summary>The seed supplied to the state factory for a full run.</summary>
    public long Seed { get; }
    /// <summary>The steps in declaration order.</summary>
    public IReadOnlyList<ScenarioStep<TState>> Steps { get; }
    /// <summary>The rules in evaluation order.</summary>
    public IReadOnlyList<ScenarioInvariant<TState>> Invariants { get; }
}

internal static class ScenarioIdentifiers
{
    internal static string Validate(string value, string parameter)
    {
        if (string.IsNullOrEmpty(value) || value.Length > ScenarioLimits.MaxIdentifierLength
            || !char.IsAsciiLetterOrDigit(value[0])
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.' and not ':'))
            throw new ArgumentException("Use 1 to 128 ASCII letters, digits, hyphens, underscores, dots or colons. Start with a letter or digit.", parameter);
        return value;
    }
}
