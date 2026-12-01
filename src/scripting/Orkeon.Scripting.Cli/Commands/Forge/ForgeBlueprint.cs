using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>Crew-level settings of a blueprint (SPEC-ORKEON-FORGE §7.3).</summary>
internal sealed record ForgeBlueprintCrew
{
    /// <summary>Crew display name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Crew goal.</summary>
    [JsonPropertyName("goal")]
    public string? Goal { get; init; }

    /// <summary>Orchestration mode; <c>sequential</c> is the default and the only one with fine test progress.</summary>
    [JsonPropertyName("process")]
    public string? Process { get; init; }

    /// <summary>Verbose crew logging.</summary>
    [JsonPropertyName("verbose")]
    public bool? Verbose { get; init; }

    /// <summary>Crew memory.</summary>
    [JsonPropertyName("memory")]
    public bool? Memory { get; init; }
}

/// <summary>One agent of the plan.</summary>
internal sealed record ForgeBlueprintAgent
{
    /// <summary>Stable key — the per-entity file stem and the value tasks refer to.</summary>
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    /// <summary>Role, phrased as a job title.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    /// <summary>What this agent is for.</summary>
    [JsonPropertyName("goal")]
    public string? Goal { get; init; }

    /// <summary>Grounding persona.</summary>
    [JsonPropertyName("backstory")]
    public string? Backstory { get; init; }

    /// <summary>Tool names, from the injected catalogue only — validation refuses anything else.</summary>
    [JsonPropertyName("tools")]
    public IReadOnlyList<string>? Tools { get; init; }

    /// <summary>Whether the agent may delegate.</summary>
    [JsonPropertyName("allowDelegation")]
    public bool? AllowDelegation { get; init; }

    /// <summary>
    /// The least iteration cap a forged agent runs with: a tool call, a retry after a refusal,
    /// the record of what was done and the final answer still fit. A plan capping its agent at
    /// 3 iterations used them all on a mail send, its retry and a log write (2026-10-12).
    /// </summary>
    public const int MinIterations = 6;

    /// <summary>Iteration cap of the agent's own loop.</summary>
    [JsonPropertyName("maxIterations")]
    public int? MaxIterations { get; init; }

    /// <summary>
    /// The cap the team runs with: the plan's, raised to <see cref="MinIterations"/>; null when
    /// the plan sets none, which keeps the engine's default.
    /// </summary>
    [JsonIgnore]
    public int? EffectiveMaxIterations => MaxIterations is { } iterations ? Math.Max(iterations, MinIterations) : null;
}

/// <summary>One task of the plan.</summary>
internal sealed record ForgeBlueprintTask
{
    /// <summary>Stable key — the per-entity file stem and the value dependencies refer to.</summary>
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    /// <summary>What must be done.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>What done looks like.</summary>
    [JsonPropertyName("expectedOutput")]
    public string? ExpectedOutput { get; init; }

    /// <summary>Key of the agent in charge.</summary>
    [JsonPropertyName("agent")]
    public string? Agent { get; init; }

    /// <summary>Keys of the tasks this one waits for.</summary>
    [JsonPropertyName("dependencies")]
    public IReadOnlyList<string>? Dependencies { get; init; }

    /// <summary>Virtual path of a framework-managed output file (<c>/output/…</c>), when the task produces one.</summary>
    [JsonPropertyName("deliverable")]
    public string? Deliverable { get; init; }

    /// <summary>
    /// Tools the task itself grants its agent (a crew file's task-level <c>tools:</c>), on top of the agent's
    /// own: a hand-written crew reads back with them (#392).
    /// </summary>
    [JsonPropertyName("tools")]
    public IReadOnlyList<string>? Tools { get; init; }

    /// <summary>
    /// Makes the task a decision task (#431): the questions System One answers, which later tasks branch on with
    /// <see cref="When"/>. A decision task runs no agent: it has no agent, no expected output, no deliverable, no tools.
    /// </summary>
    [JsonPropertyName("decision")]
    public ForgeBlueprintDecision? Decision { get; init; }

    /// <summary>
    /// Runs the task only when a decision task answered as asked: <c>{"triage.category": ["bug"]}</c>,
    /// <c>{"triage.urgency": "&gt;= 0.7"}</c>, or <c>{"triage": "otherwise"}</c> (the crew file's <c>when:</c>).
    /// </summary>
    [JsonPropertyName("when")]
    public IReadOnlyDictionary<string, JsonElement>? When { get; init; }
}

/// <summary>The decision block of a plan's task, the crew file's <c>decision:</c> (#431).</summary>
internal sealed record ForgeBlueprintDecision
{
    /// <summary>Question name to its spec: one of <c>choice</c>, <c>score</c>, <c>noul</c>.</summary>
    [JsonPropertyName("questions")]
    public IReadOnlyDictionary<string, ForgeBlueprintQuestion>? Questions { get; init; }

    /// <summary>The confidence an option clause needs to hold (default 0.5).</summary>
    [JsonPropertyName("minConfidence")]
    public double? MinConfidence { get; init; }

    /// <summary>The tasks whose output is the decision's state (default: each dependency that ran).</summary>
    [JsonPropertyName("state")]
    public IReadOnlyList<string>? State { get; init; }

    /// <summary>Question name to the answer given when the circuit is off, outside an optional crew.</summary>
    [JsonPropertyName("fallback")]
    public IReadOnlyDictionary<string, string>? Fallback { get; init; }

    /// <summary>The relay of an optional crew: the agent that answers when the circuit is off.</summary>
    [JsonPropertyName("without")]
    public ForgeBlueprintRelay? Without { get; init; }
}

/// <summary>One question of a decision: a choice among described options, a score per label, or a yes/no test.</summary>
internal sealed record ForgeBlueprintQuestion
{
    /// <summary>Option to its description.</summary>
    [JsonPropertyName("choice")]
    public IReadOnlyDictionary<string, string>? Choice { get; init; }

    /// <summary>The labels scored.</summary>
    [JsonPropertyName("score")]
    public IReadOnlyList<string>? Score { get; init; }

    /// <summary>The yes/no statement tested.</summary>
    [JsonPropertyName("noul")]
    public string? Noul { get; init; }

    /// <summary>What the model is told to weigh.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }
}

/// <summary>The <c>without:</c> relay of a decision task: an agent of the crew, with optional instructions.</summary>
internal sealed record ForgeBlueprintRelay
{
    /// <summary>The key of the agent that answers the questions when the circuit is off.</summary>
    [JsonPropertyName("agent")]
    public string? Agent { get; init; }

    /// <summary>What the relay is told on top of the questions.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }
}

/// <summary>
/// The team plan the assistant submits through <c>blueprint_submit</c> (SPEC-ORKEON-FORGE
/// §7.3). Structural rules live here, and so do the by-key references — the manager, each
/// task's agent and dependencies — checked before compilation: the YAML mapper refuses a
/// reference that names nothing, and a manager in a mode that has none (GAP-33), by an
/// exception that would end the session. What survives the mapping (cycles, empties, the
/// hierarchical manager requirement) belongs to the shared <c>CrewDefinitionValidator</c>.
/// </summary>
internal sealed record ForgeBlueprint
{
    /// <summary>Crew-level settings.</summary>
    [JsonPropertyName("crew")]
    public ForgeBlueprintCrew? Crew { get; init; }

    /// <summary>The agents, in presentation order.</summary>
    [JsonPropertyName("agents")]
    public IReadOnlyList<ForgeBlueprintAgent>? Agents { get; init; }

    /// <summary>The tasks, in execution order.</summary>
    [JsonPropertyName("tasks")]
    public IReadOnlyList<ForgeBlueprintTask>? Tasks { get; init; }

    /// <summary>
    /// Key of the manager agent, hierarchical or consensual crews only: it assigns each task and
    /// reviews its output, or arbitrates the vote.
    /// </summary>
    [JsonPropertyName("manager")]
    public string? Manager { get; init; }

    /// <summary>Why this shape of team, in plain words — what the UI shows under the proposal.</summary>
    [JsonPropertyName("rationale")]
    public string? Rationale { get; init; }

    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Parses a submitted blueprint; errors, never exceptions.</summary>
    public static bool TryParse(
        string json, out ForgeBlueprint? blueprint, out IReadOnlyList<string> errors, IReadOnlyCollection<string> existingPaths,
        string? crewDecision = null)
    {
        blueprint = null;

        try
        {
            blueprint = JsonSerializer.Deserialize<ForgeBlueprint>(json, ParseOptions);
        }
        catch (JsonException ex)
        {
            errors = [$"The blueprint is not valid JSON: {ex.Message}"];
            return false;
        }

        if (blueprint is null)
        {
            errors = ["The blueprint is empty."];
            return false;
        }

        errors = blueprint.Validate(existingPaths, crewDecision: crewDecision);
        return errors.Count == 0;
    }

    /// <summary>
    /// The first path segment of a deliverable — the folder that becomes a mount root — or
    /// <see langword="null"/> when the value is not a rooted path.
    /// </summary>
    private static string? DeliverableRoot(string? deliverable)
    {
        if (deliverable is not { Length: > 1 } value || value[0] != '/')
            return null;

        var slash = value.IndexOf('/', 1);
        var root = slash > 1 ? value[..slash] : value;
        return root.Length > 1 ? root[1..] : null;
    }

    /// <summary>The structural rules a blueprint must satisfy before compilation.</summary>
    public IReadOnlyList<string> Validate(IReadOnlyCollection<string> existingPaths, bool enforceHandOffs = true, string? crewDecision = null)
    {
        var errors = new List<string>();

        ValidateCrew(errors);
        ValidateEntities(errors, Agents, "agents", static a => a.Key, ValidateAgent);
        ValidateEntities(errors, Tasks, "tasks", static t => t.Key, ValidateTask);
        ValidateReferences(errors);
        if (enforceHandOffs)
            ValidateHandOffs(errors, existingPaths);

        // Never skipped, a reopen included: a binary deliverable its agent cannot write runs into a file written as text,
        // or none, while a hand-off only concerns what a prompt names (#392).
        ValidateBinaryDeliverables(errors);

        // The crew's decision mode (#431), last: the engine's own load rules only run over a plan that compiles.
        ForgeBlueprintDecisions.Validate(this, ForgeCrewDecision.Normalize(crewDecision), errors);

        return errors;
    }

    /// <summary>
    /// A binary deliverable (.docx, .xlsx, .pdf, an image) is written by the tool that writes its format, never
    /// saved from the final answer's text (#392, D22): every agent that may run the task
    /// (<see cref="ForgeBlueprintCompiler.CandidatesOf"/>) must hold that tool, else the plan is refused here,
    /// where <c>blueprint_submit</c> answers the designer, rather than switched to <c>final_message</c>.
    /// </summary>
    private void ValidateBinaryDeliverables(List<string> errors)
    {
        for (var i = 0; i < (Tasks?.Count ?? 0); i++)
        {
            var task = Tasks![i];
            if (task.Deliverable is not { } path || !Orkeon.Application.Crew.DeliverableToolCheck.IsBinary(path))
                continue;

            var lacking = ForgeBlueprintCompiler.CandidatesOf(this, task)
                .Where(agent => !ForgeBlueprintCompiler.CanWrite(agent, task, path))
                .Select(static agent => $"'{agent.Key}'")
                .ToList();
            if (lacking.Count == 0)
                continue;

            var who = lacking.Count == 1 ? $"agent {lacking[0]}" : $"agents {string.Join(", ", lacking)}";
            var prefix = $"tasks[{i}] ('{task.Key}'): its deliverable '{path}' is a binary file, which the final answer's text cannot be, "
                + $"and {who}, which may run the task, cannot write it — ";
            var writers = Orkeon.Application.Crew.DeliverableToolCheck.WritersOf(path);
            var them = lacking.Count == 1 ? "it" : "each of them";
            errors.Add(writers.Count > 0
                ? prefix + $"give {them} {writers[0]}, or deliver a text format (.md, .html, .csv) instead."
                : prefix + $"no built-in tool writes that format: deliver a text format (.md, .html, .csv) instead.");
        }
    }

    /// <summary>
    /// The by-key references of the plan, before compilation (GAP-33): the manager names an agent
    /// of a hierarchical or consensual crew; each task's agent and dependencies name an agent and a
    /// task of the plan. The YAML mapper refuses each of these by an exception, and
    /// <see cref="ForgeBlueprintCompiler.Compile"/> is called un-guarded by the render stage, the
    /// validate stage and an edited plan's check — so they are errors here, where
    /// <c>blueprint_submit</c> answers the model and the repair loop can act on them (the unknown
    /// <c>process</c> precedent, <see cref="ValidateCrew"/>).
    /// </summary>
    private void ValidateReferences(List<string> errors)
    {
        var agentKeys = KeysOf(Agents, static a => a.Key);
        var taskKeys = KeysOf(Tasks, static t => t.Key);

        if (!string.IsNullOrWhiteSpace(Manager))
            ValidateManager(errors, agentKeys);

        for (var i = 0; i < (Tasks?.Count ?? 0); i++)
        {
            ValidateTaskReferences(errors, i, Tasks![i], agentKeys, taskKeys);
            ValidateMailRecipients(errors, i, Tasks[i]);
        }
    }

    /// <summary>
    /// A task given to an agent with mail tools never names a <c>client://</c> address: that is
    /// internal messaging, and an agent told to mail "via client://someone@example.org" passed it
    /// as the e-mail account (2026-10-12). The recipient is named by e-mail address; the account
    /// is left to the one the operator configured.
    /// </summary>
    private void ValidateMailRecipients(List<string> errors, int index, ForgeBlueprintTask task)
    {
        const string ClientScheme = "client://";
        var agent = Agents?.FirstOrDefault(a => string.Equals(a.Key, task.Agent, StringComparison.Ordinal));
        if (agent?.Tools is not { } tools || !tools.Any(ForgeTrialMailAuthor.MailTools.Contains))
            return;

        if ((task.Description?.Contains(ClientScheme, StringComparison.OrdinalIgnoreCase) ?? false)
            || (task.ExpectedOutput?.Contains(ClientScheme, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            errors.Add(
                $"tasks[{index}] ('{task.Key}'): names a '{ClientScheme}' address, which is internal messaging and never "
                + "a mailbox. Name each recipient by e-mail address only (someone@example.org), and name no account: "
                + "email_send uses the one the operator configured.");
        }
    }

    /// <summary>The manager names an agent of the plan, in a process that has a manager.</summary>
    private void ValidateManager(List<string> errors, List<string> agentKeys)
    {
        var process = string.IsNullOrWhiteSpace(Crew?.Process) ? "sequential" : Crew.Process.Trim();
        if (IsKnownProcess(process) && !Orkeon.Domain.SharedKernel.ValueObjects.ProcessType.From(process).AcceptsManagerAgent)
        {
            errors.Add(
                $"'manager' is '{Manager}', but 'crew.process' is '{process}', which has no manager: the agent would only be "
                + "one more worker. Remove 'manager', or use 'hierarchical' (the manager assigns each task and reviews its "
                + "output) or 'consensual' (it arbitrates the vote when it fails).");
        }

        if (!agentKeys.Contains(Manager!))
            errors.Add($"'manager' names agent '{Manager}', which does not exist. Agents: {Listed(agentKeys)}.");
    }

    /// <summary>
    /// A task names, in its description or expected output, only a deliverable-root file that is its
    /// own deliverable, one a task it depends on (transitively, whatever the process) declares, or one
    /// already present in an output folder; a folder is declared when such a file lies under it. An
    /// agent's goal and backstory follow the same rule over the tasks it is given; an agent with no task
    /// (a manager, an arbiter) coordinates them all and may name any task's deliverable, and so may every
    /// agent of a hierarchical, consensual or autonomous crew, where the runtime does not bind a task to
    /// its declared agent.
    /// </summary>
    private void ValidateHandOffs(List<string> errors, IReadOnlyCollection<string> existingPaths)
    {
        var tasks = Tasks ?? [];
        var roots = tasks.Select(static t => DeliverableRoot(t.Deliverable)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (roots.Count == 0)
            return;

        ValidateTaskHandOffs(errors, tasks, roots, existingPaths);
        ValidateAgentHandOffs(errors, tasks, roots, existingPaths);
    }

    // A task names only the deliverable-root files its dependencies declare (or that an output folder holds).
    private void ValidateTaskHandOffs(List<string> errors, IReadOnlyList<ForgeBlueprintTask> tasks, HashSet<string> roots, IReadOnlyCollection<string> existingPaths)
    {
        var sequential = string.IsNullOrWhiteSpace(Crew?.Process)
            || string.Equals(Crew.Process.Trim(), "sequential", StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            var allowed = AllowedPaths(tasks, task);

            foreach (var path in NamedPaths(roots, task.Description, task.ExpectedOutput).Distinct(StringComparer.Ordinal))
            {
                if (IsDeclared(path, allowed, existingPaths))
                    continue;

                var earlierWriter = sequential && tasks.Take(i).Any(t => string.Equals(t.Deliverable, path, StringComparison.Ordinal));
                errors.Add(
                    $"tasks[{i}] ('{task.Key}'): names '{path}', which no task it depends on declares as its deliverable — "
                    + (earlierWriter
                        ? "being listed earlier is not enough: a reader must list its writer, directly or transitively, among its dependencies, whatever the process. "
                        : string.Empty)
                    + "make it the deliverable of the task that writes it and list that task in dependencies.");
            }
        }
    }

    // An agent's goal and backstory follow the same rule over the tasks it is given.
    private void ValidateAgentHandOffs(List<string> errors, IReadOnlyList<ForgeBlueprintTask> tasks, HashSet<string> roots, IReadOnlyCollection<string> existingPaths)
    {
        var coordinated = Crew?.Process is { } mode
            && (string.Equals(mode.Trim(), "hierarchical", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode.Trim(), "consensual", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode.Trim(), "autonomous", StringComparison.OrdinalIgnoreCase));

        var agents = Agents ?? [];
        for (var i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            var own = tasks.Where(t => string.Equals(t.Agent, agent.Key, StringComparison.Ordinal)).ToList();
            var allowed = new HashSet<string>(StringComparer.Ordinal);
            if (own.Count == 0 || coordinated)
                allowed.UnionWith(tasks.Select(static t => t.Deliverable).OfType<string>());
            foreach (var task in own)
                allowed.UnionWith(AllowedPaths(tasks, task));

            foreach (var (field, text) in new[] { ("goal", agent.Goal), ("backstory", agent.Backstory) })
            {
                foreach (var path in NamedPaths(roots, text).Distinct(StringComparer.Ordinal))
                {
                    if (!IsDeclared(path, allowed, existingPaths))
                        errors.Add(UndeclaredAgentPath(i, agent, field, path, own.Count == 0));
                }
            }
        }
    }

    private static string UndeclaredAgentPath(int index, ForgeBlueprintAgent agent, string field, string path, bool hasNoTask)
        => hasNoTask
            ? $"agents[{index}] ('{agent.Key}'): its {field} names '{path}', which no task of the plan delivers and no output folder holds — "
                + "name no file in the goal or the backstory, or make it the deliverable of a task."
            : $"agents[{index}] ('{agent.Key}'): its {field} names '{path}', which none of its tasks, nor a task they depend on, "
                + "declares as its deliverable — name no file in the goal or the backstory, or make it the deliverable of "
                + "a task of this agent (or of one it depends on).";

    /// <summary>A named path is declared when it is allowed or existing, or when a folder it names holds one.</summary>
    private static bool IsDeclared(string path, HashSet<string> allowed, IReadOnlyCollection<string> existingPaths)
    {
        var folder = path + "/";
        return allowed.Contains(path) || existingPaths.Contains(path)
            || allowed.Any(a => a.StartsWith(folder, StringComparison.Ordinal))
            || existingPaths.Any(e => e.StartsWith(folder, StringComparison.Ordinal));
    }

    /// <summary>A task's own deliverable and those of the tasks it depends on, transitively.</summary>
    private static HashSet<string> AllowedPaths(IReadOnlyList<ForgeBlueprintTask> tasks, ForgeBlueprintTask task)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (task.Deliverable is { } own)
            allowed.Add(own);

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(task.Dependencies ?? []);
        while (pending.Count > 0)
        {
            var key = pending.Pop();
            if (!visited.Add(key))
                continue;
            foreach (var dependency in tasks.Where(t => string.Equals(t.Key, key, StringComparison.Ordinal)))
            {
                if (dependency.Deliverable is { } path)
                    allowed.Add(path);
                foreach (var next in dependency.Dependencies ?? [])
                    pending.Push(next);
            }
        }

        return allowed;
    }

    private static readonly char[] PathEnd = ['\'', '"', '`', '(', ')', '[', ']', '{', '}', '<', '>', ',', ';', '|', '«', '»', '“', '”', '‘', '’'];

    private static readonly char[] PathStart = ['=', ':'];

    /// <summary>The concrete paths under a deliverable root that the texts name.</summary>
    private static IEnumerable<string> NamedPaths(HashSet<string> roots, params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (text is null)
                continue;

            for (var at = text.IndexOf('/', StringComparison.Ordinal); at >= 0; at = text.IndexOf('/', at + 1))
            {
                if (PathCandidateAt(text, at, roots) is { } candidate)
                    yield return candidate;
            }
        }
    }

    // The path starting at the slash at <at>, when something that may precede a path precedes it and it lies under a root.
    private static string? PathCandidateAt(string text, int at, HashSet<string> roots)
    {
        var before = at > 0 ? text[at - 1] : ' ';
        if (before == ':' && at >= 2 && char.IsLetter(text[at - 2]) && (at == 2 || !char.IsLetterOrDigit(text[at - 3])))
            return null; // a drive letter (C:/...), not a label
        if (!char.IsWhiteSpace(before) && Array.IndexOf(PathEnd, before) < 0 && Array.IndexOf(PathStart, before) < 0)
            return null;

        var end = IndexOfPathEnd(text, at);
        var candidate = text[at..(end < 0 ? text.Length : end)].TrimEnd('.', ':', '!', '?');
        var slash = candidate.IndexOf('/', 1);
        var underRoot = slash > 1
            && roots.Contains(candidate[1..slash])
            && candidate.Length > slash + 1
            && candidate[^1] != '/'
            && candidate.IndexOfAny(['*', '?']) < 0;
        return underRoot ? candidate : null;
    }

    private static int IndexOfPathEnd(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]) || Array.IndexOf(PathEnd, text[i]) >= 0)
                return i;
        }

        return -1;
    }

    /// <summary>A task's agent and dependencies name an agent and tasks of the plan.</summary>
    private static void ValidateTaskReferences(
        List<string> errors, int index, ForgeBlueprintTask task, List<string> agentKeys, List<string> taskKeys)
    {
        if (!string.IsNullOrWhiteSpace(task.Agent) && !agentKeys.Contains(task.Agent))
            errors.Add($"tasks[{index}] ('{task.Key}'): 'agent' names '{task.Agent}', which does not exist. Agents: {Listed(agentKeys)}.");

        foreach (var dependency in task.Dependencies ?? [])
        {
            if (!taskKeys.Contains(dependency))
                errors.Add($"tasks[{index}] ('{task.Key}'): depends on '{dependency}', which does not exist. Tasks: {Listed(taskKeys)}.");
        }
    }

    /// <summary>The keys an entity list declares, in its order, blanks left out.</summary>
    private static List<string> KeysOf<T>(IReadOnlyList<T>? entities, Func<T, string?> keyOf) =>
        [.. (entities ?? []).Select(keyOf).Where(static key => !string.IsNullOrWhiteSpace(key)).Select(static key => key!).Distinct(StringComparer.Ordinal)];

    private static string Listed(List<string> keys) => keys.Count == 0 ? "none" : string.Join(", ", keys);

    /// <summary>Crew-level rules: a short display name, a goal, and a known orchestration mode.</summary>
    private void ValidateCrew(List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(Crew?.Name))
            errors.Add("'crew.name' is required.");
        else if (Crew.Name.Trim().Length > 60)
            errors.Add("'crew.name' must be a short display name (60 characters max), never the goal sentence.");
        if (string.IsNullOrWhiteSpace(Crew?.Goal))
            errors.Add("'crew.goal' is required.");

        // An unknown `process` is a recoverable LLM slip and has to be reported HERE, where
        // blueprint_submit answers the model and the stage's repair loop can act on it.
        // Unknown values are refused at compilation rather than silently becoming Sequential —
        // correct, but ForgeBlueprintCompiler.Compile is called un-guarded from the validate
        // stage, the render stage and ValidateEditedBlueprint, none of which turn a throw into
        // a validation error. So a blueprint carrying `process: pipeline` was accepted, the
        // interview and blueprint turns were paid for, and the session died at the CLI
        // boundary — and `forge resume` reloaded the same artifact and died at the same point.
        if (string.IsNullOrWhiteSpace(Crew?.Process) || IsKnownProcess(Crew.Process))
            return;

        errors.Add(
            $"'crew.process' is '{Crew.Process}', which is not an orchestration mode. Use one of: "
            + string.Join(", ", Orkeon.Domain.SharedKernel.ValueObjects.ProcessType.All.Select(p => p.Value).Order(StringComparer.Ordinal))
            + ".");
    }

    private static bool IsKnownProcess(string process) =>
        Orkeon.Domain.SharedKernel.ValueObjects.ProcessType.All.Any(
            p => string.Equals(p.Value, process.Trim(), StringComparison.OrdinalIgnoreCase));

    private static void ValidateAgent(List<string> errors, int index, ForgeBlueprintAgent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Role))
            errors.Add($"agents[{index}] ('{agent.Key}'): 'role' is required.");
        if (string.IsNullOrWhiteSpace(agent.Goal))
            errors.Add($"agents[{index}] ('{agent.Key}'): 'goal' is required.");
    }

    private static void ValidateTask(List<string> errors, int index, ForgeBlueprintTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Description))
            errors.Add($"tasks[{index}] ('{task.Key}'): 'description' is required.");

        // A decision task runs no agent: its own rules are the mode's (ForgeBlueprintDecisions).
        if (task.Decision is not null)
            return;

        if (string.IsNullOrWhiteSpace(task.ExpectedOutput))
            errors.Add($"tasks[{index}] ('{task.Key}'): 'expectedOutput' is required.");
        if (string.IsNullOrWhiteSpace(task.Agent))
            errors.Add($"tasks[{index}] ('{task.Key}'): 'agent' is required.");

        // A deliverable's first segment becomes a virtual mount root that the promoted
        // team's launcher spells on its command line, and the mount grammar splits on ':'
        // outside quotes while the override list splits on ';'. A root carrying either
        // produced a run.sh that died at EVERY launch with a FormatException — after
        // ForgePromoter had already created the folder, so the team looked complete. The
        // blueprint is LLM-authored, and renaming a folder is exactly what a repair turn
        // is for.
        if (DeliverableRoot(task.Deliverable) is { } root
            && root.AsSpan().ContainsAny(':', ';'))
        {
            errors.Add(
                $"tasks[{index}] ('{task.Key}'): 'deliverable' starts with '{root}', and a "
                + "deliverable's first folder cannot contain ':' or ';' — those separate "
                + "the parts of a mount. Rename the folder.");
        }
    }

    private static void ValidateEntities<T>(
        List<string> errors,
        IReadOnlyList<T>? entities,
        string section,
        Func<T, string?> keyOf,
        Action<List<string>, int, T> validateOne)
    {
        if (entities is not { Count: > 0 })
        {
            errors.Add($"'{section}' must hold at least one entry.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entities.Count; i++)
        {
            var key = keyOf(entities[i]);
            if (string.IsNullOrWhiteSpace(key))
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"{section}[{i}]: 'key' is required."));
                continue;
            }

            if (!seen.Add(key))
                errors.Add($"{section}[{i}]: key '{key}' is used twice.");

            validateOne(errors, i, entities[i]);
        }
    }
}
