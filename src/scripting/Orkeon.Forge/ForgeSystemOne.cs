using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.Decision;
using Orkeon.Application.Decision.DTOs;
using Orkeon.Constants.Protocol;
using Orkeon.Infrastructure.Decision.SystemOne;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.Task.ValueObjects;

namespace Orkeon.Forge;

/// <summary>
/// The forge's own decision circuit (#435): whether the forge asks System One for advice while it designs a crew.
/// Resolved once per process, never stored with the session, and never a <see cref="DecisionCircuit"/>: the trial
/// of the crew follows the engine host's circuit and the crew's <c>--crew-decision</c> (#431), whatever this one
/// says. Every answer is advice: it never moves the cycle, the blueprint, the judge's verdict or the arbitration.
/// </summary>
internal sealed class ForgeSystemOne
{
    /// <summary>The warning a failed call emits; the stage carries on as if the circuit were off for that call.</summary>
    public const string FailedWarning = ForgeErrorCodes.SystemOneFailed;

    /// <summary>The warning of an advice call not made because the session's budget (tokens, wall time) is spent.</summary>
    public const string SkippedWarning = ForgeErrorCodes.SystemOneSkipped;

    /// <summary>The event kind of one answered call.</summary>
    public const string AnsweredKind = "systemone.answered";

    /// <summary>The use of the process suggestion, asked by the blueprint stage.</summary>
    public const string UseProcess = "process";

    /// <summary>The use of the brief's coverage, asked by the brief stage.</summary>
    public const string UseCoverage = "coverage";

    /// <summary>The use of the trial's estimate, asked by the test stage.</summary>
    public const string UseEstimate = "estimate";

    /// <summary>The use of the per-criterion reading of the output, asked by the diagnosis.</summary>
    public const string UseCriteria = "criteria";

    /// <summary>The probability a process suggestion needs to reach the assistant.</summary>
    public const double ProcessHintThreshold = 0.6;

    /// <summary>The levels of the coverage question, lowest first.</summary>
    public static readonly IReadOnlyList<string> CoverageLevels = ["misses", "partial", "covers"];

    private static readonly JsonSerializerOptions StateOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IDecisionModel? _model;

    private ForgeSystemOne(IDecisionModel? model, string? cause, string? detail = null)
    {
        _model = model;
        Cause = cause;
        Detail = detail;
    }

    /// <summary>The circuit of a forge that asks nothing, for the stages built without one.</summary>
    public static ForgeSystemOne None { get; } = new(null, null);

    /// <summary>Whether the forge asks System One.</summary>
    public bool Enabled => _model is not null;

    /// <summary>Why the forge asks nothing (<c>switch</c>, <c>settings</c>, <c>no-provider</c>); null when on.</summary>
    public string? Cause { get; }

    /// <summary>
    /// The host circuit's sentence when off (#467), such as where a missing key is read from — the variable's and
    /// the setting's names, never the key; null when on or when the cause has none.
    /// </summary>
    public string? Detail { get; }

    /// <summary>The spelling of the circuit in <c>session.started</c>: <c>on</c> or <c>off</c>.</summary>
    public string CircuitName => Enabled ? Orkeon.Constants.Protocol.DecisionCircuitStates.On : Orkeon.Constants.Protocol.DecisionCircuitStates.Off;

    /// <summary>An on circuit over <paramref name="model"/>.</summary>
    public static ForgeSystemOne On(IDecisionModel model) =>
        new(model ?? throw new ArgumentNullException(nameof(model)), null);

    /// <summary>An off circuit, by <paramref name="cause"/>, with the host circuit's <paramref name="detail"/> when it has one.</summary>
    public static ForgeSystemOne Off(string cause, string? detail = null) => new(null, cause, detail);

    /// <summary>
    /// The forge's circuit in <paramref name="services"/>: off by <c>switch</c> under <c>--no-decision</c>, which
    /// resolves nothing; else off by the engine host's own cause (<c>Orkeon:Decision:Enabled=false</c>, no decision
    /// model); else on. The host's circuit is only read, never changed: the trial still follows it.
    /// </summary>
    public static ForgeSystemOne Resolve(bool noDecision, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (noDecision)
            return Off(ForgeCrewDecision.CauseName(DecisionCircuit.Off)!);

        // DecisionCircuit.Of is on only when a decision model is registered, so the model resolves here.
        var host = DecisionCircuit.Of(services);
        return host.Enabled
            ? On(services.GetRequiredService<IDecisionModel>())
            : Off(ForgeCrewDecision.CauseName(host) ?? ForgeCrewDecision.CauseName(DecisionCircuit.OffBy(DecisionCircuitCause.Settings))!, host.Detail);
    }

    /// <summary>
    /// The processes the suggestion chooses among: those the crew's decision mode lets the plan hold. A crew that
    /// decides (<c>optional</c>, <c>required</c>) needs a process that runs decision tasks.
    /// </summary>
    public static IReadOnlyList<string> ProcessesFor(string? crewDecision) =>
        ForgeCrewDecision.Normalize(crewDecision) == ForgeCrewDecision.None
            ? ["sequential", "parallel", "graph", "hierarchical", "consensual", "autonomous"]
            : ["sequential", "parallel", "graph"];

    private static string ProcessMeaning(string process) => process switch
    {
        "sequential" => "the tasks run one after the other, each reading what the earlier ones wrote",
        "parallel" => "independent tasks run at the same time",
        "graph" => "the tasks form a graph whose edges, some conditional, say what runs next",
        "hierarchical" => "a manager agent plans the work and delegates it to the other agents",
        "consensual" => "several agents work on the same question and agree on one answer",
        _ => "the agents organise the work among themselves, with no fixed plan",
    };

    /// <summary>
    /// The blueprint stage's question: which process fits <paramref name="brief"/>, among those
    /// <paramref name="crewDecision"/> allows. The suggestion comes back only when its probability reaches
    /// <see cref="ProcessHintThreshold"/>; null otherwise, or when the circuit is off or the call failed.
    /// </summary>
    public async Task<(ForgeProcessHint? Hint, ForgeUsageSnapshot Usage)> SuggestProcessAsync(
        ForgeEventWriter events, ForgeBrief brief, string? crewDecision, ForgeBudget? budget, ForgeUsageSnapshot pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(brief);
        if (!Enabled || OverBudget(events, ForgeState.Blueprint, UseProcess, budget, pending))
            return (null, default);

        var processes = ProcessesFor(crewDecision);
        var question = new ChoiceQuestion
        {
            Instructions = JsonValue.Create("Which orchestration process fits the team this brief describes?"),
            Criteria = processes.ToImmutableDictionary(static p => p, static p => (JsonNode?)JsonValue.Create(ProcessMeaning(p))),
        };
        var response = await AskAsync(events, ForgeEventWriter.Spell(ForgeState.Blueprint), UseProcess,
            StateOf(new { brief }), [KeyValuePair.Create<string, DecisionQuestion>(UseProcess, question)], cancellationToken)
            .ConfigureAwait(false);
        if (response.Answer is null)
            return (null, response.Usage);

        if (!response.Answer.Answers.TryGetValue(UseProcess, out var answer) || answer is not ChoiceAnswer choice
            || !processes.Contains(choice.Choice, StringComparer.Ordinal))
        {
            return (null, response.Usage);
        }

        var p = choice.Probabilities.TryGetValue(choice.Choice, out var probability) ? probability : choice.Confidence;
        return (p >= ProcessHintThreshold ? new ForgeProcessHint(choice.Choice, p) : null, response.Usage);
    }

    /// <summary>The brief stage's question: does the brief cover the need as the user stated it. Advice for the user only.</summary>
    public async Task<ForgeUsageSnapshot> RateCoverageAsync(
        ForgeEventWriter events, ForgeBrief brief, IReadOnlyList<string> request, ForgeBudget? budget, ForgeUsageSnapshot pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(brief);
        if (!Enabled || OverBudget(events, ForgeState.Brief, UseCoverage, budget, pending))
            return default;

        var question = new ScoreQuestion
        {
            Instructions = JsonValue.Create("Does the brief cover the need as the user stated it in the request?"),
            Criteria = [.. CoverageLevels.Select(static level => (JsonNode)JsonValue.Create(level)!)],
        };
        var response = await AskAsync(events, ForgeEventWriter.Spell(ForgeState.Brief), UseCoverage,
            StateOf(new { request, brief }), [KeyValuePair.Create<string, DecisionQuestion>(UseCoverage, question)], cancellationToken)
            .ConfigureAwait(false);
        return response.Usage;
    }

    /// <summary>The test stage's question, before the trial: will the crew complete it and meet the criteria. Advice for the user only.</summary>
    public async Task<ForgeUsageSnapshot> EstimateTrialAsync(
        ForgeEventWriter events, ForgeBrief? brief, ForgeBlueprint? blueprint, ForgeBudget? budget, ForgeUsageSnapshot pending, CancellationToken cancellationToken)
    {
        if (!Enabled || OverBudget(events, ForgeState.Test, UseEstimate, budget, pending))
            return default;

        var question = new NoulQuestion
        {
            Instructions = JsonValue.Create("The crew completes its trial and meets the acceptance criteria of the brief."),
        };
        var response = await AskAsync(events, ForgeEventWriter.Spell(ForgeState.Test), UseEstimate,
            StateOf(new { brief, blueprint }), [KeyValuePair.Create<string, DecisionQuestion>(UseEstimate, question)], cancellationToken)
            .ConfigureAwait(false);
        return response.Usage;
    }

    /// <summary>
    /// The diagnosis's questions, after the judge: one call per acceptance criterion, does the output of one pass
    /// meet it. <paramref name="circuit"/> names that pass (<c>on</c>, <c>off</c>) on each <c>systemone.answered</c>
    /// line; null names none. Advice for the user only: never written into <c>verdict.json</c>.
    /// </summary>
    public async Task<ForgeUsageSnapshot> ReadCriteriaAsync(
        ForgeEventWriter events, ForgeBrief brief, string output, string? circuit, ForgeBudget? budget, ForgeUsageSnapshot pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(brief);
        if (!Enabled)
            return default;

        var usage = default(ForgeUsageSnapshot);
        var criteria = brief.Acceptance ?? [];
        for (var index = 0; index < criteria.Count; index++)
        {
            // The budget is checked before each call, the calls of this reading included: once spent, the rest is not asked.
            if (OverBudget(events, ForgeState.Diagnose, UseCriteria, budget, pending.Plus(usage)))
                break;

            var criterion = criteria[index];
            var name = criterion.Id is { Length: > 0 } id ? id : $"A{index + 1}";
            var question = new NoulQuestion
            {
                Instructions = JsonValue.Create($"The output meets this acceptance criterion: {criterion.Statement}"),
            };
            var response = await AskAsync(events, ForgeEventWriter.Spell(ForgeState.Diagnose), UseCriteria,
                StateOf(new { criterion = new { id = name, statement = criterion.Statement }, output }),
                [KeyValuePair.Create<string, DecisionQuestion>(name, question)], cancellationToken, circuit)
                .ConfigureAwait(false);
            usage = usage.Plus(response.Usage);
        }

        return usage;
    }

    /// <summary>
    /// Whether <paramref name="budget"/> is spent once <paramref name="pending"/>, the stage's tokens not charged yet, is
    /// counted (<c>--max-tokens</c>, <c>--max-seconds</c>): then the call is not made, and one <see cref="SkippedWarning"/>
    /// says so. The budget is a hard bound, and advice is what gives way to it. A null budget is never spent.
    /// </summary>
    private static bool OverBudget(ForgeEventWriter events, ForgeState stage, string use, ForgeBudget? budget, ForgeUsageSnapshot pending)
    {
        if (budget?.ExhaustedDimensionAfter(pending, 0) is not { } dimension)
            return false;

        events.Warning(SkippedWarning,
            $"System One was not asked the {use} question of the {ForgeEventWriter.Spell(stage)} stage: the session's {ForgeEngine.Spell(dimension)} budget is spent.");
        return true;
    }

    /// <summary>
    /// One call: the answer and its <c>systemone.answered</c> line, or, on any failure but a cancellation of
    /// <paramref name="cancellationToken"/> (a rate limit the retry policy refused included), one
    /// <see cref="FailedWarning"/> and no answer. The tokens are the stage's to charge: input as prompt, output
    /// as completion, all of them System One's. <paramref name="circuit"/>, when given, names the trial pass the
    /// call reads on its line.
    /// </summary>
    private async Task<(DecisionResponse? Answer, ForgeUsageSnapshot Usage)> AskAsync(
        ForgeEventWriter events,
        string stage,
        string use,
        JsonNode state,
        IEnumerable<KeyValuePair<string, DecisionQuestion>> questions,
        CancellationToken cancellationToken,
        string? circuit = null)
    {
        var ask = questions.ToList();
        var asked = ask.Select(static q => q.Key).ToList();
        var request = new DecisionRequest { State = state, Questions = ask.ToImmutableDictionary(StringComparer.Ordinal) };
        var started = Stopwatch.GetTimestamp();
        DecisionResponse response;
        try
        {
            response = await _model!.DecideAsync(request, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // advice barrier: any failure of the call, a rate limit the retry policy refused included, is one warning
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            events.Warning(FailedWarning, $"System One could not answer the {use} question of the {stage} stage ({ex.Message}): the stage carries on without its advice.");
            return (null, default);
        }
#pragma warning restore CA1031

        var input = response.Usage.InputTokens ?? 0;
        var output = response.Usage.OutputTokens ?? 0;
        events.Emit(AnsweredKind, new
        {
            stage,
            use,
            circuit,
            questions = DecisionJsonOrder.Questions(request.Questions, asked),
            answers = CompactAnswers(response, asked),
            model = response.Model,
            // A count the model did not report is written as zero, so the line always carries both.
            inputTokens = input,
            outputTokens = output,
            durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        });
        return (response, new ForgeUsageSnapshot(input, output, 0) { SystemOneTokens = input + output });
    }

    /// <summary>
    /// The answers in the compact decision shape of a decision task's output (<see cref="DecisionOutcome.ToCompactJson"/>):
    /// in the order <paramref name="asked"/> names the questions, then any other answer by ordinal name, each one's
    /// probabilities by ordinal key. The response's maps enumerate in a hash order that changes from one process to
    /// the next (#430), and the line must read the same in every one.
    /// </summary>
    internal static JsonNode? CompactAnswers(DecisionResponse response, IReadOnlyList<string> asked)
    {
        var names = asked.Where(response.Answers.ContainsKey)
            .Concat(response.Answers.Keys.Where(k => !asked.Contains(k)).Order(StringComparer.Ordinal));
        var values = new OrderedDictionary<string, DecisionAnswerValue>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            values[name] = response.Answers[name] switch
            {
                ChoiceAnswer c => new DecisionAnswerValue { Chosen = c.Choice, Confidence = c.Confidence, Probabilities = Ordinal(c.Probabilities) },
                ScoreAnswer s => new DecisionAnswerValue { Score = s.Score, Confidence = s.Confidence, Probabilities = Ordinal(s.Probabilities) },
                NoulAnswer n => new DecisionAnswerValue
                {
                    Chosen = n.Noul >= 0.5 ? "yes" : "no",
                    Probability = n.Noul,
                    Confidence = Math.Max(n.Noul, 1 - n.Noul),
                },
                BoxAnswer b => new DecisionAnswerValue { Confidence = b.Confidence ?? 0 },
                _ => new DecisionAnswerValue(),
            };
        }

        return JsonNode.Parse(new DecisionOutcome { Answers = values }.ToCompactJson());
    }

    private static OrderedDictionary<string, double> Ordinal(ImmutableDictionary<string, double> probabilities) =>
        new(probabilities.OrderBy(static p => p.Key, StringComparer.Ordinal), StringComparer.Ordinal);

    private static JsonNode StateOf(object state) => JsonSerializer.SerializeToNode(state, StateOptions)!;
}

/// <summary>System One's suggestion of a process for the blueprint (#435), as the assistant's inputs carry it.</summary>
/// <param name="Process">The suggested process, lowercase.</param>
/// <param name="P">The probability System One gave it.</param>
internal sealed record ForgeProcessHint(string Process, double P);
