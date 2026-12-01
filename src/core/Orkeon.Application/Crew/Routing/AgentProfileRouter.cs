using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.Decision.DTOs;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.Crew;
using Orkeon.Domain.SharedKernel.ValueObjects;
using DomainAgent = Orkeon.Domain.Agent.Agent;

namespace Orkeon.Application.Crew.Routing;

/// <summary>
/// The profile of a task of an agent on <c>llm.profile: auto</c> (#434): at the task's start, the decision model
/// picks one rung of the ladder (<see cref="AgentRouteOptions.Ladder"/>, cheapest first), and the task keeps it.
/// Under a probability of <see cref="MinProbability"/>, without an answer, with the decision circuit off (one
/// warning per run, no call), in a crew on <c>decision.mode: none</c> (no call, no warning) or without a ladder, the
/// host's <c>default</c> profile stands, never the agent's own. Nothing here fails a task. Unlike the
/// <c>route</c> stage of a decision profile, which routes each call on its last message, this picks once per task.
/// It also picks the thinking level of a task on <c>thinking: { effort: auto }</c> (#439) among the host's levels
/// (<see cref="AgentEffortOptions"/>), in the same call when the profile is picked too: each answer has its own floor
/// and its own fallback, and its own warnings.
/// </summary>
internal sealed class AgentProfileRouter
{
    /// <summary>
    /// The probability of its pick under which the model is not followed, as in Orkeon Code
    /// (<c>ROUTE_MIN_CONFIDENCE</c>): between two rungs, a pick under 0.6 is barely ahead of the other, and the
    /// default profile is what the host chose.
    /// </summary>
    internal const double MinProbability = 0.6;

    /// <summary>The task, as the decision model reads it, in characters: cut in the middle, its start and end kept.</summary>
    internal const int RequestChars = 4_000;

    /// <summary>The name of the question.</summary>
    internal const string QuestionName = "profile";

    /// <summary>The name of the thinking-level question (#439).</summary>
    internal const string EffortQuestionName = "effort";

    private readonly IServiceProvider _services;
    private readonly ImmutableList<string> _ladder;
    private readonly ImmutableList<string> _effortLevels;
    private readonly ILogger _logger;
    private readonly RunWarnings _warnings = new();

    /// <param name="services">The container whose decision circuit and model the router uses.</param>
    /// <param name="options">The ladder.</param>
    /// <param name="logger">Where the warnings go.</param>
    public AgentProfileRouter(IServiceProvider services, AgentRouteOptions options, ILogger logger)
        : this(services, options, new AgentEffortOptions(), logger)
    {
    }

    /// <param name="services">The container whose decision circuit and model the router uses.</param>
    /// <param name="options">The ladder.</param>
    /// <param name="effort">The thinking levels the host allows (#439).</param>
    /// <param name="logger">Where the warnings go.</param>
    public AgentProfileRouter(IServiceProvider services, AgentRouteOptions options, AgentEffortOptions effort, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(effort);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _ladder = [.. options.Ladder.Select(rung => rung.Trim())];
        _effortLevels = [.. AgentEffortOptions.AllowedLevels(effort)];
        _logger = logger;
    }

    /// <summary>The ladder, cheapest first.</summary>
    public ImmutableList<string> Ladder => _ladder;

    /// <summary>The thinking levels the host allows, cheapest first (#439).</summary>
    public ImmutableList<string> EffortLevels => _effortLevels;

    /// <summary>The profile <paramref name="agent"/> runs task <paramref name="taskId"/> on, and why.</summary>
    /// <param name="agent">The agent, on <c>llm.profile: auto</c>.</param>
    /// <param name="taskId">The task, for the notice.</param>
    /// <param name="request">The task as the decision model reads it (cut at <see cref="RequestChars"/>).</param>
    /// <param name="scopeCircuit">
    /// The circuit of the run's scope when it is not the container's (<see cref="DecisionCircuitOverride"/>, #431);
    /// null follows the container's.
    /// </param>
    /// <param name="cancellationToken">Cancels the decision call.</param>
    public async System.Threading.Tasks.Task<AgentRouteNotice> RouteAsync(
        DomainAgent agent, string taskId, string request, DecisionCircuit? scopeCircuit, CancellationToken cancellationToken) =>
        (await RouteAsync(agent, taskId, request, routeProfile: true, effort: null, scopeCircuit, cancellationToken).ConfigureAwait(false)).Profile!;

    /// <summary>
    /// What System One picks for task <paramref name="taskId"/> of <paramref name="agent"/>: its profile when
    /// <paramref name="routeProfile"/>, its thinking level when <paramref name="effort"/> is given (#439), both in one
    /// decision call when both are asked.
    /// </summary>
    /// <param name="agent">The agent.</param>
    /// <param name="taskId">The task, for the notices.</param>
    /// <param name="request">The task as the decision model reads it (cut at <see cref="RequestChars"/>).</param>
    /// <param name="routeProfile">Whether the agent is on <c>llm.profile: auto</c>.</param>
    /// <param name="effort">The effort left to System One, null when it is not.</param>
    /// <param name="scopeCircuit">The circuit of the run's scope when it is not the container's; null follows the container's.</param>
    /// <param name="cancellationToken">Cancels the decision call.</param>
    /// <returns>The profile notice when the profile was asked, the effort pick when the effort was.</returns>
    public System.Threading.Tasks.Task<TaskRoute> RouteAsync(
        DomainAgent agent, string taskId, string request, bool routeProfile, LlmAutoEffort? effort,
        DecisionCircuit? scopeCircuit, CancellationToken cancellationToken) =>
        RouteAsync(agent, taskId, request, routeProfile, effort is null ? null : new LlmThinkingConfig { AutoEffort = effort },
            scopeCircuit, cancellationToken);

    /// <summary>
    /// What System One picks for task <paramref name="taskId"/> of <paramref name="agent"/>: its profile when
    /// <paramref name="routeProfile"/>, the answer of what <paramref name="thinking"/> leaves to it when it leaves
    /// something (#439) - a level on <c>effort: auto</c>, with <c>off</c> on <c>enabled: auto</c> -, both in one decision
    /// call when both are asked.
    /// </summary>
    /// <param name="agent">The agent.</param>
    /// <param name="taskId">The task, for the notices.</param>
    /// <param name="request">The task as the decision model reads it (cut at <see cref="RequestChars"/>).</param>
    /// <param name="routeProfile">Whether the agent is on <c>llm.profile: auto</c>.</param>
    /// <param name="thinking">The task's thinking, its override merged; null, or one that leaves nothing to System One, asks no effort.</param>
    /// <param name="scopeCircuit">The circuit of the run's scope when it is not the container's; null follows the container's.</param>
    /// <param name="cancellationToken">Cancels the decision call.</param>
    /// <returns>The profile notice when the profile was asked, the effort pick when the effort was.</returns>
    public async System.Threading.Tasks.Task<TaskRoute> RouteAsync(
        DomainAgent agent, string taskId, string request, bool routeProfile, LlmThinkingConfig? thinking,
        DecisionCircuit? scopeCircuit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var role = agent.Role.Value;
        var levels = thinking is { HasAuto: true } ? ImmutableList.CreateRange(thinking.AutoOptions(_effortLevels)) : null;
        var route = await PickAsync(role, request, routeProfile ? _ladder : null, LlmProfiles.Default, levels, scopeCircuit, cancellationToken)
            .ConfigureAwait(false);
        var profile = route.Profile is { } picked ? picked with { TaskId = taskId, AgentRole = role } : null;
        if (profile is not null)
            AgentRouteLog.Routed(_logger, role, taskId, profile.Profile, profile.Reason);
        if (route.Effort is { } level)
            AgentRouteLog.EffortPicked(_logger, role, taskId, level.Level ?? "(the one without auto)", level.Reason);
        return new TaskRoute(profile, route.Effort);
    }

    private (Ask Ask, AgentRouteNotice Unrouted) WithoutLadder(Ask ask, string role, string fallback)
    {
        if (RunWarnings.Of(_warnings).First("route.no-ladder"))
            AgentRouteLog.NoLadder(_logger, role, LlmProfiles.RouteLadderKey);
        return (ask with { RouteProfile = false }, Standing(AgentRouteReasons.NoLadder, ask.Ladder, fallback));
    }

    private void LogPickFailed(Ask ask, string role, Exception ex)
    {
        if (ask.RouteProfile)
            AgentRouteLog.PickFailed(_logger, role, ex.Message);
        if (ask.AskEffort)
            AgentRouteLog.EffortPickFailed(_logger, role, ex.Message);
    }

    /// <summary>
    /// What System One picks, per call: a rung of <paramref name="ladder"/> when given (empty: no ladder), a level of
    /// <paramref name="levels"/> when given, both in one decision call when both are asked. A task's route passes the
    /// host's ladder and the default profile; a script's pick (<c>ctx.llm.pick</c>, #460) its own.
    /// </summary>
    /// <param name="role">The agent's role, as the decision model reads it.</param>
    /// <param name="request">What the decision model reads (cut at <see cref="RequestChars"/>).</param>
    /// <param name="ladder">The rungs, cheapest first; null asks no profile.</param>
    /// <param name="fallback">The profile that stands without a pick.</param>
    /// <param name="levels">The thinking levels offered, cheapest first; null asks no effort.</param>
    /// <param name="scopeCircuit">The circuit of the run's scope when it is not the container's; null follows the container's.</param>
    /// <param name="cancellationToken">Cancels the decision call.</param>
    internal async System.Threading.Tasks.Task<TaskRoute> PickAsync(
        string role, string request, ImmutableList<string>? ladder, string fallback, ImmutableList<string>? levels,
        DecisionCircuit? scopeCircuit, CancellationToken cancellationToken)
    {
        var ask = Ask.Of(ladder, levels);
        if (!ask.RouteProfile && !ask.AskEffort)
            return new TaskRoute(null, ask.FixedEffort);

        // A crew on decision.mode: none asks System One nothing (#429), as its pruning does: no call, no warning.
        if (SystemOneRunScope.Current?.Mode == CrewDecisionMode.None)
            return StandingRoute(ask, AgentRouteReasons.DecisionNone, AgentEffortReasons.DecisionNone, null, fallback);

        AgentRouteNotice? unrouted = null;
        if (ask.RouteProfile && ask.Ladder.Count == 0)
            (ask, unrouted) = WithoutLadder(ask, role, fallback);

        if (!ask.RouteProfile && !ask.AskEffort)
            return new TaskRoute(unrouted, ask.FixedEffort);

        var circuit = DecisionCircuit.Of(_services, scopeCircuit);
        var model = circuit.Enabled ? _services.GetService<IDecisionModel>() : null;
        if (model is null)
        {
            WarnCircuitOff(ask, circuit.OffReason ?? DecisionCircuit.OffBy(DecisionCircuitCause.NoProvider).OffReason!);
            return StandingRoute(ask, AgentRouteReasons.CircuitOff, AgentEffortReasons.CircuitOff, unrouted, fallback);
        }

        DecisionResponse response;
        try
        {
            response = await model.DecideAsync(
                Question(ask.RouteProfile ? ask.Ladder : null, ask.AskEffort ? ask.Levels : null, role, request), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogPickFailed(ask, role, ex);
            return StandingRoute(ask, AgentRouteReasons.NoAnswer, AgentEffortReasons.NoAnswer, unrouted, fallback);
        }

        return new TaskRoute(
            ask.RouteProfile ? Decide(response, ask.Ladder, fallback) : unrouted,
            ask.AskEffort ? DecideEffort(response, ask.Levels!) : ask.FixedEffort);
    }

    /// <summary>What a pick asks: the profile (a ladder, possibly empty), the effort (two levels or more), or neither.</summary>
    /// <param name="RouteProfile">Whether a profile is asked.</param>
    /// <param name="AskEffort">Whether the decision model is asked for a level.</param>
    /// <param name="Ladder">The rungs; empty when none is given.</param>
    /// <param name="Levels">The levels offered, or null when no effort is concerned.</param>
    /// <param name="FixedEffort">The effort that needs no call: one answer offered is no choice (#439), none left, the effort without auto.</param>
    private sealed record Ask(bool RouteProfile, bool AskEffort, ImmutableList<string> Ladder, ImmutableList<string>? Levels, EffortPick? FixedEffort)
    {
        public static Ask Of(ImmutableList<string>? ladder, ImmutableList<string>? levels)
        {
            var askEffort = levels is { Count: > 1 };
            EffortPick? fixedEffort = null;
            if (levels is not null && !askEffort)
                fixedEffort = levels.Count == 1
                    ? new EffortPick(levels[0], AgentEffortReasons.SingleLevel, null, null, levels)
                    : new EffortPick(null, AgentEffortReasons.NoAnswer, null, null, levels);
            return new Ask(ladder is not null, askEffort, ladder ?? [], levels, fixedEffort);
        }
    }

    // The route that stands without a pick: the fallback profile when a profile was asked, the effort without auto when
    // an effort was, each for its reason.
    private static TaskRoute StandingRoute(Ask ask, string profileReason, string effortReason, AgentRouteNotice? unrouted, string fallback) =>
        new(
            ask.RouteProfile ? Standing(profileReason, ask.Ladder, fallback) : unrouted,
            ask.AskEffort ? EffortStanding(effortReason, ask.Levels!) : ask.FixedEffort);

    // One warning per run and per answer asked when the decision circuit is off.
    private void WarnCircuitOff(Ask ask, string reason)
    {
        if (ask.RouteProfile && RunWarnings.Of(_warnings).First("route.circuit-off"))
            AgentRouteLog.CircuitOff(_logger, reason);
        if (ask.AskEffort && RunWarnings.Of(_warnings).First("effort.circuit-off"))
            AgentRouteLog.EffortCircuitOff(_logger, reason);
    }

    private static AgentRouteNotice Standing(string reason, ImmutableList<string> ladder, string fallback) =>
        Notice(fallback, reason, null, null, ladder);

    private static EffortPick EffortStanding(string reason, ImmutableList<string> levels) => new(null, reason, null, null, levels);

    /// <summary>
    /// The level an answer gives (#439): its level when the probability the answer gives it (else the answer's own
    /// confidence) reaches <see cref="MinProbability"/>; no level otherwise, and the effort without <c>auto</c> stands.
    /// </summary>
    internal static EffortPick DecideEffort(DecisionResponse response, ImmutableList<string> levels)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!response.Answers.TryGetValue(EffortQuestionName, out var answer) || answer is not ChoiceAnswer choice
            || !levels.Contains(choice.Choice, StringComparer.OrdinalIgnoreCase))
            return EffortStanding(AgentEffortReasons.NoAnswer, levels);

        var level = levels.First(l => string.Equals(l, choice.Choice, StringComparison.OrdinalIgnoreCase));
        var probability = choice.Probabilities.TryGetValue(choice.Choice, out var given) ? given : choice.Confidence;
        return probability >= MinProbability
            ? new EffortPick(level, AgentEffortReasons.Model, level, probability, levels)
            : new EffortPick(null, AgentEffortReasons.LowConfidence, level, probability, levels);
    }

    private static AgentRouteNotice Notice(string profile, string reason, string? picked, double? probability, ImmutableList<string> ladder) =>
        new()
        {
            TaskId = string.Empty,
            AgentRole = string.Empty,
            Profile = profile,
            Reason = reason,
            Picked = picked,
            Probability = probability,
            Ladder = ladder,
        };

    /// <summary>
    /// The profile an answer gives: its rung when the probability the answer gives it (else the answer's own
    /// confidence) reaches <see cref="MinProbability"/>, <paramref name="fallback"/> otherwise (the default profile for a
    /// task; a script's own for <c>ctx.llm.pick</c>, #460).
    /// </summary>
    internal static AgentRouteNotice Decide(DecisionResponse response, ImmutableList<string> ladder, string fallback = LlmProfiles.Default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!response.Answers.TryGetValue(QuestionName, out var answer) || answer is not ChoiceAnswer choice
            || !ladder.Contains(choice.Choice, StringComparer.OrdinalIgnoreCase))
            return Notice(fallback, AgentRouteReasons.NoAnswer, null, null, ladder);

        var rung = ladder.First(r => string.Equals(r, choice.Choice, StringComparison.OrdinalIgnoreCase));
        var probability = choice.Probabilities.TryGetValue(choice.Choice, out var given) ? given : choice.Confidence;
        return probability >= MinProbability
            ? Notice(rung, AgentRouteReasons.Model, rung, probability, ladder)
            : Notice(fallback, AgentRouteReasons.LowConfidence, rung, probability, ladder);
    }

    /// <summary>One choice among the rungs, each described by its place on the ladder.</summary>
    internal static DecisionRequest Question(IReadOnlyList<string> ladder, string role, string request) =>
        Question(ladder, null, role, request);

    /// <summary>
    /// One request of up to two choices (#439): among the rungs of <paramref name="ladder"/> when given, among the
    /// thinking levels of <paramref name="levels"/> when given, each option described by its place, cheapest first.
    /// </summary>
    internal static DecisionRequest Question(IReadOnlyList<string>? ladder, IReadOnlyList<string>? levels, string role, string request)
    {
        var questions = ImmutableDictionary.CreateBuilder<string, DecisionQuestion>(StringComparer.Ordinal);
        if (ladder is not null)
            questions[QuestionName] = Choice(RoutePrompts.QuestionInstructions, ladder, RoutePrompts.Lowest, RoutePrompts.Middle, RoutePrompts.Highest);
        if (levels is not null)
            questions[EffortQuestionName] = EffortChoice(levels);
        return new DecisionRequest
        {
            State = JsonValue.Create(RoutePrompts.State(role, MiddleCut(request.Trim(), RequestChars)))!,
            Questions = questions.ToImmutable(),
        };
    }

    /// <summary>
    /// The thinking question (#439): <c>off</c> and <c>on</c> described for what they are, each level by its place among
    /// the levels offered, cheapest first.
    /// </summary>
    private static ChoiceQuestion EffortChoice(IReadOnlyList<string> options)
    {
        var levels = options.Where(o => o is not LlmThinkingConfig.Off and not LlmThinkingConfig.On).ToList();
        var criteria = ImmutableDictionary.CreateBuilder<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            var place = levels.IndexOf(option);
            criteria[option] = JsonValue.Create(option switch
            {
                LlmThinkingConfig.Off => EffortPrompts.Off,
                LlmThinkingConfig.On => EffortPrompts.On,
                _ when levels.Count == 1 => EffortPrompts.Only,
                _ => ByPlace(place, levels.Count, EffortPrompts.Lowest, EffortPrompts.Middle, EffortPrompts.Highest),
            });
        }

        return new ChoiceQuestion
        {
            Instructions = JsonValue.Create(EffortPrompts.QuestionInstructions),
            Criteria = criteria.ToImmutable(),
        };
    }

    // The description of an option by its place: the first is the lowest, the last the highest, the others the middle.
    private static string ByPlace(int place, int count, string lowest, string middle, string highest)
    {
        if (place == 0)
            return lowest;
        return place == count - 1 ? highest : middle;
    }

    private static ChoiceQuestion Choice(string instructions, IReadOnlyList<string> options, string lowest, string middle, string highest)
    {
        var criteria = ImmutableDictionary.CreateBuilder<string, JsonNode?>(StringComparer.Ordinal);
        for (var i = 0; i < options.Count; i++)
            criteria[options[i]] = JsonValue.Create(ByPlace(i, options.Count, lowest, middle, highest));
        return new ChoiceQuestion
        {
            Instructions = JsonValue.Create(instructions),
            Criteria = criteria.ToImmutable(),
        };
    }

    /// <summary><paramref name="text"/> within <paramref name="max"/> characters, its start and its end kept.</summary>
    internal static string MiddleCut(string text, int max) => TextCut.Middle(text, max, RoutePrompts.Elision);
}

/// <summary>What System One picked at a task's start for an agent (#434, #439): its profile, its thinking level.</summary>
/// <param name="Profile">The profile notice, when the profile was asked; null otherwise.</param>
/// <param name="Effort">The thinking-level pick, when the effort was asked; null otherwise.</param>
internal sealed record TaskRoute(AgentRouteNotice? Profile, EffortPick? Effort);

/// <summary>The thinking level picked for a task (#439).</summary>
/// <param name="Level">The level the task runs with; null when none was picked and the effort without <c>auto</c> stands.</param>
/// <param name="Reason">One of <see cref="AgentEffortReasons"/>.</param>
/// <param name="Picked">The level the decision model answered, when it answered one of the levels offered.</param>
/// <param name="Probability">The probability the answer gave <paramref name="Picked"/>.</param>
/// <param name="Levels">The levels offered, cheapest first.</param>
internal sealed record EffortPick(string? Level, string Reason, string? Picked, double? Probability, ImmutableList<string> Levels);
