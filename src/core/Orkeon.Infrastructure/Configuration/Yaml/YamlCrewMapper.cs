using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Orkeon.Domain.Agent;
using Orkeon.Domain.Common;
using Orkeon.Domain.Constants.Agent;
using Orkeon.Domain.Configuration;
using Orkeon.Domain.Crew;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.EventHub;
using Orkeon.Domain.Knowledge;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Task;
using Orkeon.Domain.Task.ValueObjects;

namespace Orkeon.Infrastructure.Configuration;

/// <summary>
/// Maps YAML crew DTOs onto domain <see cref="CrewConfiguration"/> children (agents, tasks)
/// and resolves the three-level LLM cascade (crew default → agent → task override).
/// Extracted from <see cref="YamlCrewDefinitionLoader"/> (R4.2 god-file decomposition).
/// </summary>
public sealed partial class YamlCrewMapper
{
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of <see cref="YamlCrewMapper"/>.</summary>
    /// <param name="logger">Logger used to surface malformed-but-recoverable YAML values.</param>
    public YamlCrewMapper(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>Builds a full crew configuration from the single-file or multi-file crew/agents/tasks DTOs.</summary>
    public CrewConfiguration BuildConfiguration(
        CrewMappingSettings settings,
        Dictionary<string, AgentYamlConfig>? agents,
        Dictionary<string, TaskYamlConfig>? tasks)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var process = ParseProcessType(settings.Process);
        RefuseAsyncExecutionTheModeIgnores(process, settings.Process, tasks);
        RefuseManagerTheModeHasNoneOf(process, settings.Process, settings.ManagerAgent);

        if (settings.CrewDefaultLlm?.MaxTokens is <= 0)
        {
            throw new InvalidOperationException(
                $"Crew '{settings.Name}' llm.max_tokens: {settings.CrewDefaultLlm.MaxTokens} - the tokens the model may answer with " +
                "must be 1 or more; omit the key to keep the inherited cap.");
        }

        var mappedAgents = agents != null
            ? MapAgents(agents, settings.CrewDefaultLlm, settings.AnnounceMounts ?? true, out var agentNameMap)
            : MapAgentsEmpty(out agentNameMap);
        var managerAgentId = ResolveManagerAgentId(settings.ManagerAgent, agentNameMap);
        var mappedTasks = tasks != null ? MapTasks(tasks, agentNameMap) : [];
        CheckDecisionRules(process, mappedTasks);
        var decisionMode = ParseDecisionMode(settings.Name, settings.Decision);
        var configuration = new CrewConfiguration
        {
            Name = settings.Name ?? string.Empty,
            Goal = settings.Goal ?? string.Empty,
            Process = process,
            Verbose = settings.Verbose ?? false,
            Memory = settings.Memory ?? false,
            MemoryProvider = settings.MemoryProvider,
            Planning = settings.Planning ?? false,
            MaxRpm = settings.MaxRpm,
            Budget = MapBudget(settings.Budget),
            Agents = mappedAgents,
            Tasks = mappedTasks,
            ManagerAgentId = managerAgentId,
            GraphConfig = MapGraph(settings.Name ?? string.Empty, process, settings.Process, settings.Graph, tasks),
            Rag = MapRag(settings.Rag),
            Links = MapLinks(settings.Name ?? string.Empty, settings.Links),
            Mounts = MapMounts(settings.Name ?? string.Empty, settings.Mounts),
            Files = CrewFilesBlock.Map(settings.Files),
            DecisionMode = decisionMode,
        };
        CheckDecisionMode(configuration, agents?.Keys.ToList() ?? []);
        return configuration;
    }

    /// <summary>
    /// The crew-level <c>decision.mode</c> (#429): absent block, <see cref="CrewDecisionMode.Unspecified"/>; a
    /// block without a mode, or an unknown value, fails the load.
    /// </summary>
    internal static CrewDecisionMode ParseDecisionMode(string? crewName, CrewDecisionYamlConfig? decision)
    {
        if (decision is null)
            return CrewDecisionMode.Unspecified;
        var mode = decision.Mode?.Trim();
        return mode?.ToUpperInvariant() switch
        {
            "NONE" => CrewDecisionMode.None,
            "OPTIONAL" => CrewDecisionMode.Optional,
            "REQUIRED" => CrewDecisionMode.Required,
            null or "" => throw new InvalidOperationException(
                $"Crew '{crewName}' decision: the block names a mode, decision.mode: none, optional or required."),
            _ => throw new InvalidOperationException(
                $"Crew '{crewName}' decision.mode: '{mode}' is not a mode; expected none, optional or required."),
        };
    }

    /// <summary>
    /// The rules of the crew's <c>decision.mode</c> a loader can check (#429): the decision profiles are the
    /// host's, so the crew factory checks those.
    /// </summary>
    private static void CheckDecisionMode(CrewConfiguration configuration, IReadOnlyCollection<string> agentKeys)
    {
        var findings = DecisionTaskRules.CheckMode(
            configuration.DecisionMode,
            configuration.Process,
            configuration.DecisionDeclarations(),
            configuration.SystemOneUses(),
            agentKeys);
        if (findings.Refusals.Count > 0)
            throw new InvalidOperationException(DecisionTaskRules.ModeRefusal(findings.Refusals));
    }

    /// <summary>The <c>budget:</c> block as the crew's budget (#218); the validator refuses a limit of zero or less.</summary>
    private static Orkeon.Domain.Crew.ValueObjects.CrewBudget? MapBudget(CrewBudgetYamlConfig? yaml)
    {
        if (yaml is null)
            return null;

        TimeSpan? wallTime = null;
        if (yaml.WallTimeSeconds is { } seconds)
            wallTime = TimeSpan.FromSeconds(seconds);

        return new Orkeon.Domain.Crew.ValueObjects.CrewBudget
        {
            Tokens = yaml.Tokens,
            WallTime = wallTime,
            ToolCalls = yaml.ToolCalls,
            DelegationDepth = yaml.DelegationDepth,
            SpawnedAgents = yaml.SpawnedAgents,
        };
    }

    /// <summary>
    /// Maps an agent's <c>filesystem:</c> list (#349): each item a virtual path, or a map with <c>path</c> and
    /// an optional <c>access</c>. Strict: a value that is not a list (a lone path, a lone map), an item of
    /// another shape, an unknown key or an unknown access is refused at load naming the agent, and so is an
    /// empty list, which would read as "no access" and grant every mount. A null value (<c>filesystem:</c>,
    /// <c>~</c>, <c>null</c>) is no declaration, as if the key were absent: the mounts alone decide.
    /// Whether each path lies under a mount is checked when the run starts, against the run's mounts.
    /// </summary>
    private static List<FileSystemScopeEntry> MapFileSystemScope(string agentKey, object? written)
    {
        if (written is null)
            return [];
        if (written is not IList<object> yaml)
            throw new InvalidOperationException(
                $"Agent '{agentKey}' filesystem: expected a list, each item a virtual path or a map with path and access; got '{DescribeYamlValue(written)}'. Write each path as an item: '- /workspace/docs'.");
        if (yaml.Count == 0)
            throw new InvalidOperationException(
                $"Agent '{agentKey}' filesystem: the list is empty; declare at least one path, or remove the key to leave the mounts alone to decide.");

        var entries = new List<FileSystemScopeEntry>(yaml.Count);
        foreach (var item in yaml)
        {
            entries.Add(item switch
            {
                string path when !string.IsNullOrWhiteSpace(path) => new FileSystemScopeEntry(path.Trim()),
                IDictionary<object, object> map => MapFileSystemScopeEntry(agentKey, map),
                _ => throw new InvalidOperationException(
                    $"Agent '{agentKey}' filesystem: each item is a virtual path or a map with path and access; got '{item}'."),
            });
        }
        return entries;
    }

    private static FileSystemScopeEntry MapFileSystemScopeEntry(string agentKey, IDictionary<object, object> map)
    {
        string? path = null;
        FileAccessRights? access = null;
        foreach (var (key, value) in map)
        {
            switch (key?.ToString())
            {
                case "path":
                    path = value?.ToString();
                    break;
                case "access":
                    try { access = FileSystemScopeEntry.ParseAccess(value?.ToString() ?? string.Empty); }
                    catch (FormatException ex)
                    {
                        throw new InvalidOperationException($"Agent '{agentKey}' filesystem: {ex.Message}", ex);
                    }
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Agent '{agentKey}' filesystem: unknown key '{key}' in an entry; an entry has path and access.");
            }
        }
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"Agent '{agentKey}' filesystem: an entry has no path.");
        return new FileSystemScopeEntry(path.Trim(), access);
    }

    /// <summary>A YAML value as a refusal quotes it: a scalar as written, a map as its keys.</summary>
    private static string DescribeYamlValue(object value) => value switch
    {
        IDictionary<object, object> map => "{ " + string.Join(", ", map.Keys) + " }",
        IList<object> list => "[" + string.Join(", ", list.Select(item => item is null ? "null" : DescribeYamlValue(item))) + "]",
        _ => value.ToString() ?? string.Empty,
    };

    // The permissionMode: of an agent, refused at load when it names no mode.
    private static Orkeon.Domain.Security.PermissionMode? ReadPermissionMode(string agentKey, string? written)
    {
        if (string.IsNullOrWhiteSpace(written))
            return null;
        if (Orkeon.Domain.Security.PermissionModes.TryParse(written, out var mode))
            return mode;
        throw new InvalidOperationException(
            $"Agent '{agentKey}' permissionMode: '{written.Trim()}' is not one of default, acceptEdits, bypassPermissions, plan, dontAsk.");
    }

    /// <summary>
    /// Maps the <c>mounts:</c> block (VFS-90). Strict, unlike <see cref="MapLinks"/>: an item
    /// that is neither <c>/root</c> nor <c>&lt;ulid&gt;|/root</c> is a selection that would
    /// otherwise be dropped in silence and resurface at startup as a refusal about a root the
    /// author never meant. Null when the crew wrote no block.
    /// </summary>
    [SuppressMessage("Major Code Smell", "S1168:Empty arrays and collections should be returned instead of null",
        Justification = "null means the crew never wrote a mounts: block; an empty list means it wrote an empty one. " +
                        "Both leave the settings' entries in force, but the summary and the exporter tell them apart.")]
    private static List<MountReference>? MapMounts(string crewName, Collection<string>? yaml)
    {
        if (yaml is null)
            return null;

        var references = new List<MountReference>(yaml.Count);
        foreach (var item in yaml)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;

            if (!MountReference.TryParse(item, out var reference))
            {
                throw new InvalidOperationException(
                    $"Crew '{crewName}' mounts: entry '{item.Trim()}' is neither '/root' nor '<ulid>|/root' "
                    + "(a virtual root starts with '/', a mount id is the 26-character ULID a settings entry carries before its '|').");
            }

            references.Add(reference);
        }

        return references;
    }

    private static List<AgentConfiguration> MapAgentsEmpty(out Dictionary<string, AgentId> nameToId)
    {
        nameToId = [];
        return [];
    }

    private List<AgentConfiguration> MapAgents(
        Dictionary<string, AgentYamlConfig> agents,
        LlmYamlConfig? crewDefaultLlm,
        bool crewAnnouncesMounts,
        out Dictionary<string, AgentId> nameToId)
    {
        nameToId = [];
        var result = new List<AgentConfiguration>();
        // The crew's own llm.thinking is read once on its own (#439): a malformed one is the crew's, not its first agent's.
        MapThinking("Crew llm.thinking", crewDefaultLlm?.Thinking);

        foreach (var kvp in agents)
        {
            var agentId = AgentId.Create();
            nameToId[kvp.Key] = agentId;

            var effectiveLlm = MergeLlmYamlConfig(crewDefaultLlm, kvp.Value.Llm);
            result.Add(new AgentConfiguration
            {
                Id = agentId,
                Key = kvp.Key,
                Role = kvp.Value.Role ?? kvp.Key,
                Goal = kvp.Value.Goal ?? string.Empty,
                Backstory = kvp.Value.Backstory ?? string.Empty,
                WorkingRoot = kvp.Value.WorkingRoot,
                FileSystem = MapFileSystemScope(kvp.Key, kvp.Value.Filesystem),
                AnnounceMounts = kvp.Value.AnnounceMounts ?? crewAnnouncesMounts,
                PermissionMode = ReadPermissionMode(kvp.Key, kvp.Value.PermissionMode),
                Tools = kvp.Value.Tools ?? [],
                AllowDelegation = kvp.Value.AllowDelegation ?? true,
                MaxIterations = kvp.Value.MaxIter ?? Orkeon.Domain.Constants.Agent.AgentDefaults.MaxIterations,
                MaxRpm = kvp.Value.MaxRpm,
                MaxExecutionTime = kvp.Value.MaxExecutionTime is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                Verbose = kvp.Value.Verbose ?? false,
                LlmConfig = MapAgentLlm(kvp.Key, effectiveLlm),
                Guardrails = MapGuardrails($"Agent '{kvp.Key}'", kvp.Value.Guardrails),
                Compaction = MapCompaction(kvp.Key, kvp.Value.Compaction),
                Skills = MapSkills(kvp.Key, kvp.Value.Skills),
                KnowledgeAttachments = MapKnowledge(kvp.Key, kvp.Value.Knowledge),
            });
        }

        return result;
    }

    /// <summary>
    /// The agent's <c>skills:</c> (#434), or null when it declares none: a list of virtual paths, or a map with
    /// <c>auto: true</c> and an optional <c>fallback</c> list. Strict: another shape, a blank path, an unknown key,
    /// an <c>auto</c> that is no boolean or an <c>auto: false</c> refuses the load, naming the agent; a fixed list is
    /// written as a list. Whether each file exists is the run's to tell: a missing one is left out with a warning.
    /// </summary>
    private static Orkeon.Domain.Agent.AgentSkills? MapSkills(string agentKey, object? written)
    {
        switch (written)
        {
            case null:
                return null;
            case IList<object> list:
                return new Orkeon.Domain.Agent.AgentSkills { Paths = SkillPaths(agentKey, "skills", list) };
            case IDictionary<object, object> map:
                return MapSkillsMap(agentKey, map);
            default:
                throw new InvalidOperationException(
                    $"Agent '{agentKey}' skills: expected a list of virtual paths or a map with auto and fallback; got '{DescribeYamlValue(written)}'. " +
                    "Write each path as an item: '- /workspace/skills/review.md'.");
        }
    }

    private static Orkeon.Domain.Agent.AgentSkills MapSkillsMap(string agentKey, IDictionary<object, object> map)
    {
        var auto = false;
        IReadOnlyList<string> fallback = [];
        foreach (var (key, value) in map)
        {
            switch (key?.ToString())
            {
                case "auto":
                    RequireAutoTrue(agentKey, value);
                    auto = true;
                    break;
                case "fallback":
                    fallback = SkillsFallback(agentKey, value);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Agent '{agentKey}' skills: unknown key '{key}'; the map form has auto and fallback.");
            }
        }

        if (!auto)
            throw new InvalidOperationException(
                $"Agent '{agentKey}' skills: the map form needs 'auto: true' for System One's pick among the library; for a fixed list, write the paths as a list: 'skills: [/workspace/skills/review.md]'.");

        return new Orkeon.Domain.Agent.AgentSkills { Auto = true, Fallback = fallback };
    }

    private static void RequireAutoTrue(string agentKey, object? value)
    {
        if (!bool.TryParse(value?.ToString(), out var on))
            throw new InvalidOperationException(
                $"Agent '{agentKey}' skills.auto: '{value}' is not true or false.");
        if (!on)
            throw new InvalidOperationException(
                $"Agent '{agentKey}' skills: 'auto: false' is not read; the map form is System One's pick ('auto: true'). For a fixed list, write the paths as a list: 'skills: [/workspace/skills/review.md]'.");
    }

    private static List<string> SkillsFallback(string agentKey, object? value)
    {
        if (value is IList<object> paths)
            return SkillPaths(agentKey, "skills.fallback", paths);
        if (value is null)
            return [];
        throw new InvalidOperationException(
            $"Agent '{agentKey}' skills.fallback: expected a list of virtual paths; got '{DescribeYamlValue(value)}'.");
    }

    private static List<string> SkillPaths(string agentKey, string key, IList<object> items)
    {
        var paths = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item is not string path || string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException(
                    $"Agent '{agentKey}' {key}: each item is the virtual path of a markdown file; got '{(item is null ? "null" : DescribeYamlValue(item))}'.");
            paths.Add(path.Trim());
        }
        return paths;
    }

    /// <summary>
    /// The agent's <c>compaction:</c> override (#432, its <c>prune</c> #434), or null when it declares none; a trigger share
    /// that is not above 0 and at most 1 refuses the load, naming the agent.
    /// </summary>
    private static Orkeon.Domain.Agent.AgentCompaction? MapCompaction(string agentKey, CompactionYamlConfig? compaction)
    {
        if (compaction is null)
            return null;

        if (Orkeon.Domain.Agent.AgentCompaction.TriggerShareProblem(compaction.TriggerShare, $"Agent '{agentKey}' compaction.triggerShare") is { } problem)
            throw new InvalidOperationException(problem);

        return new Orkeon.Domain.Agent.AgentCompaction { Enabled = compaction.Enabled, TriggerShare = compaction.TriggerShare, Prune = compaction.Prune };
    }

    /// <summary>
    /// The agent's effective <c>llm:</c> block, the crew's merged with its own; null when neither sets one.
    /// No model named: the profile's own (GAP-17) — never the framework's default model, which a
    /// block setting only a temperature used to pin on any vendor. No temperature or top_p named:
    /// none set — the profile's, else the model's own (GAP-36); the loader used to fill in the
    /// engine's 0.7 and 1.0.
    /// </summary>
    private LlmConfig? MapAgentLlm(string agentKey, LlmYamlConfig? effectiveLlm)
    {
        if (effectiveLlm is null)
            return null;

        var onModel = string.IsNullOrWhiteSpace(effectiveLlm.Model)
            ? LlmConfig.OnProfile()
            : LlmConfig.Create(effectiveLlm.Model);
        var profile = string.IsNullOrWhiteSpace(effectiveLlm.Profile) ? null : effectiveLlm.Profile.Trim();
        return onModel with
        {
            Profile = profile,
            Temperature = effectiveLlm.Temperature,
            MaxTokens = effectiveLlm.MaxTokens,   // null = the model's documented maximum (LLM-10)
            TopP = effectiveLlm.TopP,
            Thinking = MapThinking($"Agent '{agentKey}' llm.thinking", effectiveLlm.Thinking),
            ResponseFormat = MapResponseFormat(effectiveLlm.ResponseFormat, effectiveLlm.ResponseSchema),
            Cache = MapCache(effectiveLlm.Cache),
        };
    }

    /// <summary>
    /// Maps the tasks, resolving each <c>agent:</c> and dependency by its key. A reference that names
    /// nothing — a typo — fails the load, every one named at once with what the crew has (GAP-33,
    /// decision 6): erased, it let the task run on another agent, or without waiting for what it cited.
    /// </summary>
    private List<TaskConfiguration> MapTasks(
        Dictionary<string, TaskYamlConfig> tasks, Dictionary<string, AgentId> agentNameMap)
    {
        // First pass: create TaskIds for all tasks so we can resolve dependencies
        var taskNameToId = new Dictionary<string, TaskId>();
        foreach (var kvp in tasks)
        {
            taskNameToId[kvp.Key] = TaskId.Create();
        }

        var decisions = tasks
            .Where(t => t.Value.Decision is not null)
            .ToDictionary(t => t.Key, t => MapDecision(t.Key, t.Value.Decision!));

        // Second pass: build TaskConfigurations with resolved references
        var result = new List<TaskConfiguration>();
        var unknownAgents = new List<string>();
        var unknownDependencies = new List<string>();
        foreach (var kvp in tasks)
        {
            if (kvp.Value.When is { Count: 0 })
                throw new InvalidOperationException($"Task '{kvp.Key}' when: is empty; name a decision task and its answers, or remove the key.");
            var when = kvp.Value.When;
            var condition = when is null ? null : MapCondition(kvp.Key, when, decisions);
            var dependencyKeys = (kvp.Value.Dependencies ?? [])
                .Concat(kvp.Value.Decision?.State ?? [])
                .Concat(condition is null ? [] : [condition.DecisionTask])
                .Distinct();
            var dependencies = ResolveDependencies(kvp.Key, dependencyKeys, taskNameToId, unknownDependencies);
            var assignedAgentId = ResolveAgent(kvp.Key, kvp.Value.Agent, agentNameMap, unknownAgents);

            result.Add(new TaskConfiguration
            {
                Id = taskNameToId[kvp.Key],
                Key = kvp.Key,
                Description = kvp.Value.Description ?? string.Empty,
                ExpectedOutput = kvp.Value.ExpectedOutput ?? string.Empty,
                AssignedAgentId = assignedAgentId,
                Dependencies = dependencies,
                Tools = kvp.Value.Tools ?? (IReadOnlyList<string>)Array.Empty<string>(),
                AsyncExecution = kvp.Value.AsyncExecution ?? false,
                Retry = MapRetry(kvp.Key, kvp.Value.Retry, decisions.ContainsKey(kvp.Key)),
                HumanInput = kvp.Value.HumanInput ?? false,
                Context = kvp.Value.Context ?? [],
                Deliverable = MapDeliverable(kvp.Value.Deliverable),
                LlmOverride = MapTaskLlmOverride(kvp.Key, kvp.Value.LlmOverride),
                Guardrails = MapGuardrails($"Task '{kvp.Key}'", kvp.Value.Guardrails),
                Decision = decisions.GetValueOrDefault(kvp.Key),
                Condition = condition,
            });
        }

        if (unknownAgents.Count > 0 || unknownDependencies.Count > 0)
            ThrowUnknownReferences(unknownAgents, unknownDependencies, agentNameMap.Keys, taskNameToId.Keys);

        return result;
    }

    /// <summary>
    /// A task's <c>retry:</c> block as its policy (FWK-15). <c>attempts</c> is required, a wait is never
    /// negative, <c>backoff</c> is <c>fixed</c> or <c>exponential</c>, and a decision task, which runs no
    /// agent, has nothing to retry: each is refused at load, naming the task and the key.
    /// </summary>
    private static TaskRetryPolicy? MapRetry(string taskKey, RetryYamlConfig? yaml, bool isDecision)
    {
        if (yaml is null)
            return null;

        if (isDecision)
            throw new InvalidOperationException($"Task '{taskKey}' is a decision task and cannot declare retry:, a decision runs no agent. Remove retry.");

        if (yaml.Attempts is not { } attempts)
            throw new InvalidOperationException($"Task '{taskKey}' retry: attempts is required, the number of times the task may run (1 or more).");

        var backoff = (yaml.Backoff?.Trim().ToUpperInvariant()) switch
        {
            null or "" or "FIXED" => TaskRetryBackoff.Fixed,
            "EXPONENTIAL" => TaskRetryBackoff.Exponential,
            _ => throw new InvalidOperationException($"Task '{taskKey}' retry: backoff '{yaml.Backoff}' is unknown, use fixed or exponential."),
        };

        if (attempts < 1)
            throw new InvalidOperationException($"Task '{taskKey}' retry: attempts is {attempts}, a task runs at least once: use 1 or more, or remove retry.");
        if (yaml.BackoffMs is < 0)
            throw new InvalidOperationException($"Task '{taskKey}' retry: backoffMs is {yaml.BackoffMs}, a wait is never negative.");

        return new TaskRetryPolicy(attempts, yaml.BackoffMs ?? 0, backoff);
    }

    /// <summary>Hands the declarations to the domain's crew-level rules; the boundary adds no rule of its own.</summary>
    private static void CheckDecisionRules(ProcessType process, List<TaskConfiguration> tasks)
    {
        var messages = DecisionTaskRules.Check(
            process,
            new CrewConfiguration { Tasks = tasks }.DecisionDeclarations());
        if (messages.Count > 0)
            throw new InvalidOperationException("Invalid decision or when declaration: " + string.Join(" ", messages));
    }

    private static TaskCondition MapCondition(
        string taskKey, Dictionary<string, object> when, Dictionary<string, TaskDecision> decisions)
    {
        try
        {
            var decisionTask = WhenClauseParser.DecisionTaskOf(when);
            if (!decisions.TryGetValue(decisionTask, out var decision))
                throw new ArgumentException($"'{decisionTask}' is not a decision task of the crew.");
            return WhenClauseParser.Parse(when, decision);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidOperationException(
                $"Task '{taskKey}' when ({string.Join(", ", when.Select(c => $"{c.Key}: {Render(c.Value)}"))}): {ex.Message}", ex);
        }
    }

    private static string Render(object? value) =>
        value is IEnumerable<object> list ? "[" + string.Join(", ", list) + "]" : value?.ToString() ?? string.Empty;

    /// <summary>Maps a <c>decision:</c> block through the domain's Create, which owns every rule.</summary>
    private static TaskDecision MapDecision(string taskKey, DecisionYamlConfig decision)
    {
        var questions = (decision.Questions ?? []).Select(q => MapQuestion(taskKey, q.Key, q.Value)).ToList();
        try
        {
            var created = TaskDecision.Create(
                questions, decision.MinConfidence, decision.State?.ToList(), decision.LongContext ?? false, decision.Fallback);
            return decision.Without is { } relay
                ? created.WithRelay(new DecisionRelay(relay.Agent ?? string.Empty, relay.Instructions))
                : created;
        }
        catch (ArgumentException ex)
        {
            var part = ex.ParamName switch
            {
                "fallback" => "decision.fallback",
                "agent" => "decision.without",
                _ => "decision",
            };
            throw new InvalidOperationException($"Task '{taskKey}' {part}: {ex.Message}", ex);
        }
    }

    private static DecisionQuestionSpec MapQuestion(string taskKey, string name, QuestionYamlConfig question)
    {
        try
        {
            return MapQuestion(name, question);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Task '{taskKey}' decision.questions.{name}: {ex.Message}", ex);
        }
    }

    private static DecisionQuestionSpec MapQuestion(string name, QuestionYamlConfig question)
    {
        if (new object?[] { question.Choice, question.Score, question.Noul }.Count(k => k is not null) > 1)
            throw new ArgumentException("declares more than one of choice, score and noul; keep one.");
        if (question.Choice is not null)
            return ChoiceQuestionSpec.Create(name, question.Instructions ?? string.Empty, question.Choice);
        if (question.Score is not null)
            return ScoreQuestionSpec.Create(name, question.Instructions ?? string.Empty, question.Score.ToList());
        return YesNoQuestionSpec.Create(name, question.Noul ?? string.Empty);
    }

    /// <summary>The ids of the tasks <paramref name="taskKey"/> depends on; a key naming no task is collected.</summary>
    private static List<TaskId> ResolveDependencies(
        string taskKey, IEnumerable<string>? dependencies, Dictionary<string, TaskId> taskNameToId, List<string> unknownDependencies)
    {
        var resolved = new List<TaskId>();
        foreach (var dep in dependencies ?? [])
        {
            if (taskNameToId.TryGetValue(dep, out var depId))
                resolved.Add(depId);
            else
                unknownDependencies.Add($"task '{taskKey}' depends on '{dep}', which is no task of the crew");
        }

        return resolved;
    }

    /// <summary>The id of the agent <paramref name="taskKey"/> names; none when it names none, collected when it names no agent of the crew.</summary>
    private static AgentId? ResolveAgent(
        string taskKey, string? agentKey, Dictionary<string, AgentId> agentNameMap, List<string> unknownAgents)
    {
        if (string.IsNullOrWhiteSpace(agentKey))
            return null;
        if (agentNameMap.TryGetValue(agentKey, out var agentId))
            return agentId;

        unknownAgents.Add($"task '{taskKey}' names agent: {agentKey}, which is no agent of the crew");
        return null;
    }

    private static void ThrowUnknownReferences(
        List<string> unknownAgents, List<string> unknownDependencies,
        IEnumerable<string> agentKeys, IEnumerable<string> taskKeys)
    {
        var faults = string.Join("; ", unknownAgents.Concat(unknownDependencies));
        var known = (unknownAgents.Count > 0 ? $" Its agents: {Known(agentKeys)}." : string.Empty)
            + (unknownDependencies.Count > 0 ? $" Its tasks: {Known(taskKeys)}." : string.Empty);
        throw new InvalidOperationException(
            $"A task reference names nothing: {faults}.{known} Name an agent or a task by its key.");
    }

    /// <summary>The keys a crew declares, in its order, for a message: <c>none</c> when it has none.</summary>
    private static string Known(IEnumerable<string> keys)
    {
        var list = string.Join(", ", keys);
        return list.Length == 0 ? "none" : list;
    }

    /// <summary>
    /// Maps the YAML deliverable block to a <see cref="Orkeon.Domain.Task.ValueObjects.TaskDeliverable"/>.
    /// Returns <c>null</c> when the block is absent so the task falls back to legacy tool_call behavior.
    /// </summary>
    private static Orkeon.Domain.Task.ValueObjects.TaskDeliverable? MapDeliverable(DeliverableYamlConfig? yaml)
    {
        if (yaml == null) return null;
        if (string.IsNullOrWhiteSpace(yaml.Path)) return null;

        var source = ParseDeliverableSource(yaml.Source);
        var deliverable = new Orkeon.Domain.Task.ValueObjects.TaskDeliverable
        {
            Path = yaml.Path,
            Source = source,
            Format = string.IsNullOrWhiteSpace(yaml.Format) ? "markdown" : yaml.Format,
            Sanitize = yaml.Sanitize ?? true,
            SchemaPath = yaml.SchemaPath,
            SchemaInline = yaml.SchemaInline,
        };
        deliverable.Validate();
        return deliverable;
    }

    private static Orkeon.Domain.Task.ValueObjects.DeliverableSource ParseDeliverableSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Orkeon.Domain.Task.ValueObjects.DeliverableSource.ToolCall;

#pragma warning disable CA1308 // lowercase is the normalized switch subject the YAML keys are matched against
        return raw.Trim().ToLowerInvariant() switch
#pragma warning restore CA1308
        {
            "none" => Orkeon.Domain.Task.ValueObjects.DeliverableSource.None,
            "tool_call" or "toolcall" => Orkeon.Domain.Task.ValueObjects.DeliverableSource.ToolCall,
            "final_message" or "finalmessage" => Orkeon.Domain.Task.ValueObjects.DeliverableSource.FinalMessage,
            "structured_output" or "structuredoutput" => Orkeon.Domain.Task.ValueObjects.DeliverableSource.StructuredOutput,
            _ => throw new InvalidOperationException(
                $"Unknown deliverable source '{raw}'. Expected: final_message, structured_output, tool_call, none."),
        };
    }

    /// <summary>
    /// Field-by-field merge of an agent's <c>llm:</c> block onto the crew-level default.
    /// Each agent field that is set wins over the crew default; unset agent fields fall
    /// back to the crew default. Returns null when neither side declares any LLM block.
    /// Experiment 07 friction #7: prior behavior was whole-block replacement, which
    /// silently dropped crew-default MaxTokens / Temperature when an agent only wanted
    /// to override the model name.
    /// </summary>
    private static LlmYamlConfig? MergeLlmYamlConfig(LlmYamlConfig? crewLevel, LlmYamlConfig? agentLevel)
    {
        if (crewLevel is null && agentLevel is null) return null;
        if (agentLevel is null) return crewLevel;
        if (crewLevel is null) return agentLevel;

        return new LlmYamlConfig
        {
            Profile = string.IsNullOrWhiteSpace(agentLevel.Profile) ? crewLevel.Profile : agentLevel.Profile,
            Model = agentLevel.Model ?? crewLevel.Model,
            Temperature = agentLevel.Temperature ?? crewLevel.Temperature,
            MaxTokens = agentLevel.MaxTokens ?? crewLevel.MaxTokens,
            TopP = agentLevel.TopP ?? crewLevel.TopP,
            Thinking = MergeThinkingYamlConfig(crewLevel.Thinking, agentLevel.Thinking),
            ResponseFormat = string.IsNullOrWhiteSpace(agentLevel.ResponseFormat) ? crewLevel.ResponseFormat : agentLevel.ResponseFormat,
            ResponseSchema = agentLevel.ResponseSchema ?? crewLevel.ResponseSchema,
            Cache = agentLevel.Cache ?? crewLevel.Cache,
        };
    }

    /// <summary>Field-by-field merge of an agent's <c>thinking:</c> sub-block onto the crew default.</summary>
    private static ThinkingYamlConfig? MergeThinkingYamlConfig(ThinkingYamlConfig? crewLevel, ThinkingYamlConfig? agentLevel)
    {
        if (crewLevel is null && agentLevel is null) return null;
        if (agentLevel is null) return crewLevel;
        if (crewLevel is null) return agentLevel;

        return new ThinkingYamlConfig
        {
            Enabled = agentLevel.Enabled ?? crewLevel.Enabled,
            Effort = IsUnset(agentLevel.Effort) ? crewLevel.Effort : agentLevel.Effort,
            BudgetTokens = agentLevel.BudgetTokens ?? crewLevel.BudgetTokens,
        };
    }

    private static bool IsUnset(object? written) => written is null || (written is string text && string.IsNullOrWhiteSpace(text));

    /// <summary>
    /// Maps a YAML thinking block to its domain value object. Returns null when no
    /// fields were provided so the provider default stays in effect. <c>enabled</c> is <c>true</c>, <c>false</c> or
    /// <c>auto</c>; <c>effort</c> a level, <c>auto</c>, or <c>{ auto: true, min, max }</c> (#439). Strict: another
    /// value refuses the load, naming <paramref name="where"/>.
    /// </summary>
    private static LlmThinkingConfig? MapThinking(string where, ThinkingYamlConfig? yaml)
    {
        if (yaml is null) return null;
        if (IsUnset(yaml.Enabled) && IsUnset(yaml.Effort) && yaml.BudgetTokens is null) return null;

        var (enabled, autoEnabled) = MapThinkingEnabled(where, yaml.Enabled);
        var (effort, autoEffort) = MapThinkingEffort(where, yaml.Effort);
        return new LlmThinkingConfig
        {
            Enabled = enabled,
            AutoEnabled = autoEnabled,
            Effort = effort,
            // effort: auto leaves the level to System One (#439): a marker in place of a level, never sent to a provider.
            AutoEffort = autoEffort,
            BudgetTokens = yaml.BudgetTokens,
        };
    }

    /// <summary><c>thinking.enabled</c>: <c>true</c>, <c>false</c>, or <c>auto</c> (#439), System One's switch.</summary>
    private static (bool? Enabled, bool Auto) MapThinkingEnabled(string where, object? written)
    {
        if (IsUnset(written))
            return (null, false);
        var text = written is IDictionary<object, object> or IList<object> ? null : written!.ToString()?.Trim();
        if (LlmAutoEffort.IsAuto(text))
            return (null, true);
        if (YamlBoolean(text) is { } on)
            return (on, false);
        throw new InvalidOperationException(
            $"{where}.enabled: '{DescribeYamlValue(written!)}' is not true, false or auto (System One switches thinking off for a trivial task).");
    }

    /// <summary>
    /// The spellings of a boolean the YAML reader took for <c>thinking.enabled</c> before it could also be <c>auto</c>
    /// (#439): <c>true</c>, <c>yes</c>, <c>y</c>, <c>on</c> and <c>false</c>, <c>no</c>, <c>n</c>, <c>off</c>, in any case.
    /// </summary>
    private static bool? YamlBoolean(string? text) => text?.ToUpperInvariant() switch
    {
        "TRUE" or "YES" or "Y" or "ON" => true,
        "FALSE" or "NO" or "N" or "OFF" => false,
        _ => null,
    };

    /// <summary>
    /// <c>thinking.effort</c>: a level, <c>auto</c>, or the map <c>{ auto: true, min, max }</c> of a bounded pick (#439).
    /// </summary>
    private static (string? Effort, LlmAutoEffort? Auto) MapThinkingEffort(string where, object? written)
    {
        switch (written)
        {
            case var _ when IsUnset(written):
                return (null, null);
            case IDictionary<object, object> map:
                return (null, MapBoundedEffort(where, map));
            case IList<object>:
                throw new InvalidOperationException(
                    $"{where}.effort: expected a level, auto or {{ auto: true, min, max }}; got a list.");
        }

        var text = written!.ToString()!.Trim();
        if (LlmAutoEffort.IsAuto(text))
            return (null, LlmAutoEffort.Any);
        // A level in any case, as auto is (#439): 'effort: High' is 'high'.
        return LlmThinkingConfig.ParseEffort(text) is { } level
            ? (level, null)
            : throw new InvalidOperationException(
                $"{where}.effort: '{text}' is not a thinking level: write one of {string.Join(", ", LlmThinkingConfig.Levels)}, " +
                $"'{LlmAutoEffort.Name}' (System One picks the level), or {{ auto: true, min, max }} (a pick between two levels).");
    }

    private static LlmAutoEffort MapBoundedEffort(string where, IDictionary<object, object> map)
    {
        bool? auto = null;
        string? min = null;
        string? max = null;
        foreach (var (key, value) in map)
        {
            // Keys and booleans as enabled: reads them (#439): any case, yes/no/on/off.
            switch (key?.ToString()?.Trim().ToUpperInvariant())
            {
                case "AUTO":
                    auto = YamlBoolean(value?.ToString()?.Trim())
                        ?? throw new InvalidOperationException($"{where}.effort.auto: '{value}' is not true or false.");
                    break;
                case "MIN":
                    min = BoundLevel(where, "min", value);
                    break;
                case "MAX":
                    max = BoundLevel(where, "max", value);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"{where}.effort: unknown key '{key}'; the map form has auto, min and max.");
            }
        }

        if (auto != true)
            throw new InvalidOperationException(
                $"{where}.effort: the map form is System One's pick and needs 'auto: true'; for a written level, write it as a scalar: 'effort: high'.");
        try
        {
            return LlmAutoEffort.Bounded(min, max);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"{where}.effort: {ex.Message}", ex);
        }
    }

    private static string BoundLevel(string where, string bound, object? value)
    {
        return LlmThinkingConfig.ParseEffort(value?.ToString()) is { } level
            ? level
            : throw new InvalidOperationException(
                $"{where}.effort.{bound}: '{value}' is not a thinking level: write one of {string.Join(", ", LlmThinkingConfig.Levels)}.");
    }

    /// <summary>
    /// Maps the YAML <c>response_format:</c> string, and its optional
    /// <c>response_schema:</c> companion, to the domain value object.
    /// </summary>
    /// <remarks>
    /// <c>"text"</c> means "provider default" and maps to <see langword="null"/> — writing
    /// nothing and writing <c>text</c> are equivalent on the wire. Any other value is
    /// forwarded as-is: the mapper used to allow-list two values and downgrade everything
    /// else to <see langword="null"/>, which silently discarded <c>json_schema</c> before it
    /// could reach a provider. An unrecognised value now travels with a warning, so a new
    /// vendor value works without a framework release and a typo surfaces as a provider error
    /// rather than as nothing at all.
    /// </remarks>
    private LlmResponseFormat? MapResponseFormat(string? yaml, ResponseSchemaYamlConfig? schema)
    {
        var trimmed = yaml?.Trim();
        var hasSchema = !string.IsNullOrWhiteSpace(schema?.Schema);

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            // A schema on its own is unambiguous: it can only mean json_schema.
            return hasSchema ? BuildJsonSchemaFormat(schema!) : null;
        }

        if (string.Equals(trimmed, "text", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(trimmed, "json_schema", StringComparison.OrdinalIgnoreCase))
        {
            if (hasSchema)
                return BuildJsonSchemaFormat(schema!);

            LogJsonSchemaWithoutSchema();
            return LlmResponseFormat.JsonObject();
        }

        // Known values are normalised to their canonical lowercase wire form; anything else
        // travels verbatim, since only the provider can judge it.
        if (string.Equals(trimmed, "json_object", StringComparison.OrdinalIgnoreCase))
            return LlmResponseFormat.JsonObject();

        LogUnknownResponseFormat(trimmed);
        return new LlmResponseFormat { Type = trimmed };
    }

    /// <summary>
    /// Maps the YAML <c>cache:</c> block to its domain value object. Returns null when the
    /// block asks for no breakpoint, so caching stays off unless it was actually requested. The
    /// mapping is <see cref="LlmCacheConfig.Request(bool, bool, bool?, string?)"/>, the one script agents use too: a <c>ttl</c>
    /// other than <c>5m</c> or <c>1h</c> fails the load.
    /// </summary>
    private static LlmCacheConfig? MapCache(CacheYamlConfig? yaml)
    {
        if (yaml is null) return null;

        try
        {
            // A present block with no breakpoint is the explicit "off": it replaces an inherited cache.
            return LlmCacheConfig.Request(yaml.System ?? false, yaml.Tools ?? false, yaml.Conversation, yaml.Ttl) ?? LlmCacheConfig.Off;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    private static LlmResponseFormat BuildJsonSchemaFormat(ResponseSchemaYamlConfig schema) =>
        LlmResponseFormat.JsonSchema(
            string.IsNullOrWhiteSpace(schema.Name) ? "response" : schema.Name.Trim(),
            schema.Schema!,
            schema.Strict ?? true);

    /// <summary>
    /// Maps the YAML <c>llm_override:</c> block to a <see cref="LlmConfigOverride"/>.
    /// Returns <c>null</c> when no field is set (empty block = no patch).
    /// </summary>
    private LlmConfigOverride? MapTaskLlmOverride(string taskKey, LlmOverrideYamlConfig? yaml)
    {
        if (yaml is null) return null;
        if (string.IsNullOrWhiteSpace(yaml.Profile)
            && string.IsNullOrWhiteSpace(yaml.ResponseFormat)
            && yaml.ResponseSchema is null
            && yaml.Temperature is null
            && yaml.MaxTokens is null
            && yaml.TopP is null
            && yaml.Thinking is null
            && yaml.Cache is null)
        {
            return null;
        }

        return new LlmConfigOverride
        {
            Profile = string.IsNullOrWhiteSpace(yaml.Profile) ? null : yaml.Profile.Trim(),
            ResponseFormat = MapResponseFormat(yaml.ResponseFormat, yaml.ResponseSchema),
            Temperature = yaml.Temperature,
            MaxTokens = yaml.MaxTokens,
            TopP = yaml.TopP,
            Thinking = MapThinking($"Task '{taskKey}' llm_override.thinking", yaml.Thinking),
            // A present block with no breakpoint is Off: it replaces the agent's cache and turns it off.
            Cache = MapCache(yaml.Cache),
        };
    }

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
        Message = "response_format value '{RawValue}' in crew YAML is not one of the values Orkeon knows ('text' | 'json_object' | 'json_schema'). It is forwarded to the provider as-is; check your provider's documentation if the call fails.")]
    private partial void LogUnknownResponseFormat(string rawValue);

    [LoggerMessage(EventId = 102, Level = LogLevel.Warning,
        Message = "response_format is 'json_schema' but no response_schema block was provided — falling back to 'json_object' (well-formed JSON, no validation).")]
    private partial void LogJsonSchemaWithoutSchema();

    /// <summary>
    /// Normalizes the agent-level <c>knowledge:</c> block into validated
    /// <see cref="KnowledgeAttachment"/> values. Two item forms are accepted:
    /// a plain string (short form: the collection name with default options) and a mapping
    /// (long form: <c>collection</c> required, plus <c>top_k</c> / <c>min_score</c> /
    /// <c>profile</c> / <c>max_context_tokens</c>, snake_case or camelCase). Malformed
    /// entries are skipped with a structured warning — a slightly broken crew.yaml must
    /// not crash the loader (same tolerance policy as <c>response_format</c>).
    /// </summary>
    private IReadOnlyList<KnowledgeAttachment> MapKnowledge(string agentKey, IEnumerable<object>? knowledge)
    {
        if (knowledge is null)
            return Array.Empty<KnowledgeAttachment>();

        var result = new List<KnowledgeAttachment>();
        foreach (var entry in knowledge)
        {
            var attachment = MapKnowledgeEntry(agentKey, entry);
            if (attachment is not null)
                result.Add(attachment);
        }

        return result;
    }

    private KnowledgeAttachment? MapKnowledgeEntry(string agentKey, object? entry)
    {
        try
        {
            switch (entry)
            {
                // Short form: `knowledge: [produits, procedures]`
                case string shortForm:
                    return KnowledgeAttachment.Create(shortForm);

                // Long form: `knowledge: [{ collection: procedures, top_k: 8, … }]`.
                // YamlDotNet materializes untyped mappings as Dictionary<object, object>.
                case System.Collections.IDictionary longForm:
                {
                    var fields = NormalizeKnowledgeKeys(longForm);
                    if (!fields.TryGetValue("collection", out var collection) || string.IsNullOrWhiteSpace(collection))
                    {
                        LogKnowledgeEntryMissingCollection(agentKey);
                        return null;
                    }

                    return KnowledgeAttachment.Create(
                        collection,
                        topK: ParseIntField(agentKey, fields, "topk") ?? KnowledgeAttachment.DefaultTopK,
                        minScore: ParseDoubleField(agentKey, fields, "minscore"),
                        profile: fields.GetValueOrDefault("profile"),
                        maxContextTokens: ParseIntField(agentKey, fields, "maxcontexttokens"));
                }

                default:
                    LogKnowledgeEntryUnsupportedShape(agentKey, entry?.GetType().Name ?? "null");
                    return null;
            }
        }
        catch (ArgumentException ex)
        {
            LogKnowledgeEntryInvalid(agentKey, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Flattens an untyped YAML mapping into string fields keyed by their normalized name
    /// (lowercase, underscores stripped) so <c>top_k</c>, <c>topK</c> and <c>TopK</c> all
    /// resolve to <c>topk</c> — the same camelCase/snake_case tolerance the typed models get
    /// from the serializer's type inspector.
    /// </summary>
    private static Dictionary<string, string> NormalizeKnowledgeKeys(System.Collections.IDictionary mapping)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry kv in mapping)
        {
            var key = kv.Key?.ToString();
            if (string.IsNullOrWhiteSpace(key))
                continue;
#pragma warning disable CA1308 // lowercase is the normalized lookup key the YAML fields are matched against
            var normalized = key.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
#pragma warning restore CA1308
            fields[normalized] = kv.Value?.ToString() ?? string.Empty;
        }
        return fields;
    }

    private int? ParseIntField(string agentKey, Dictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return value;
        LogKnowledgeFieldNotNumeric(agentKey, key, raw);
        return null;
    }

    private double? ParseDoubleField(string agentKey, Dictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return null;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return value;
        LogKnowledgeFieldNotNumeric(agentKey, key, raw);
        return null;
    }

    /// <summary>
    /// Maps the crew-level <c>rag:</c> YAML block to its typed model. Returns null when the
    /// block is absent. Pure parsing — no ingestion is triggered here (kickoff is a later lot).
    /// </summary>
    /// <summary>
    /// Maps the <c>links:</c> block (HUB-03). An absent block maps to <see langword="null"/> —
    /// "never declared", which the ACL arbitrates by policy. A present block always yields a
    /// list, even when every entry had to be dropped: a malformed authorization must close the
    /// door, never open it. An entry without a <c>to:</c>, or with a <c>direction:</c> nobody
    /// can read, is dropped **with a warning** rather than guessed at — a guessed direction is
    /// an authorization the author never wrote.
    /// </summary>
    [SuppressMessage("Major Code Smell", "S1168:Empty arrays and collections should be returned instead of null",
        Justification = "null is a third state here, not the absence of a value: the ACL reads null as \"the crew never " +
                        "declared a links: block\" and arbitrates it through ICrewLinkPolicy, while an empty list means " +
                        "\"declared, and every entry was dropped\" and closes the door on everything. Returning an empty " +
                        "list would silently lock out every crew that never wrote a links: block.")]
    private List<CrewLink>? MapLinks(string crewName, Collection<LinkYamlConfig>? yaml)
    {
        if (yaml is null)
            return null;

        var links = new List<CrewLink>(yaml.Count);
        foreach (var entry in yaml)
        {
            if (string.IsNullOrWhiteSpace(entry?.To))
            {
                LogLinkDroppedNoTarget(crewName);
                continue;
            }

            if (!TryParseLinkDirection(entry.Direction, out var direction))
            {
                LogLinkDroppedBadDirection(crewName, entry.To.Trim(), entry.Direction!);
                continue;
            }

            links.Add(new CrewLink
            {
                To = entry.To.Trim(),
                Direction = direction,
                AllowedTopics = entry.AllowedTopics is { Count: > 0 } topics ? [.. topics] : [],
            });
        }

        return links;
    }

    private static bool TryParseLinkDirection(string? value, out CrewLinkDirection direction)
    {
        // An absent direction is the common case and means "I want to talk to them": outbound.
        // A present-but-unreadable one is a typo in an authorization, and the entry is dropped
        // by the caller rather than silently granted a direction.
        switch (value?.Trim().ToUpperInvariant())
        {
            case null or "":
            case "OUTBOUND":
                direction = CrewLinkDirection.Outbound;
                return true;
            case "INBOUND":
                direction = CrewLinkDirection.Inbound;
                return true;
            case "BIDIRECTIONAL" or "BOTH":
                direction = CrewLinkDirection.Bidirectional;
                return true;
            default:
                direction = default;
                return false;
        }
    }

    [LoggerMessage(EventId = 111, Level = LogLevel.Warning,
        Message = "Crew '{CrewName}': a links: entry has no to: and was dropped — the door stays closed, but the authorization the author meant is not enforced.")]
    private partial void LogLinkDroppedNoTarget(string crewName);

    [LoggerMessage(EventId = 112, Level = LogLevel.Warning,
        Message = "Crew '{CrewName}': the links: entry for '{To}' carries an unreadable direction '{Direction}' and was dropped — the door stays closed, but the authorization the author meant is not enforced.")]
    private partial void LogLinkDroppedBadDirection(string crewName, string to, string direction);

    private static RagCrewConfig? MapRag(RagYamlConfig? yaml)
    {
        if (yaml is null)
            return null;

        var collections = new Dictionary<string, RagCollectionConfig>(StringComparer.Ordinal);
        if (yaml.Collections is not null)
        {
            foreach (var kvp in yaml.Collections)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                    continue;

                collections[kvp.Key] = new RagCollectionConfig
                {
                    Sources = kvp.Value?.Sources?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(),
                    Chunking = MapRagChunking(kvp.Value?.Chunking),
                };
            }
        }

        return new RagCrewConfig
        {
            Collections = collections,
            DefaultProfile = string.IsNullOrWhiteSpace(yaml.Defaults?.Profile) ? null : yaml.Defaults.Profile.Trim(),
        };
    }

    private static RagChunkingConfig? MapRagChunking(RagChunkingYamlConfig? yaml)
    {
        if (yaml is null)
            return null;
        if (string.IsNullOrWhiteSpace(yaml.Strategy) && yaml.MaxTokens is null && yaml.Overlap is null)
            return null;

        var defaults = new RagChunkingConfig();
        return new RagChunkingConfig
        {
            Strategy = string.IsNullOrWhiteSpace(yaml.Strategy) ? defaults.Strategy : yaml.Strategy.Trim(),
            MaxTokens = yaml.MaxTokens ?? defaults.MaxTokens,
            Overlap = yaml.Overlap ?? defaults.Overlap,
        };
    }

    [LoggerMessage(EventId = 106, Level = LogLevel.Warning,
        Message = "Agent '{AgentKey}': knowledge entry (long form) has no 'collection' key — entry skipped.")]
    private partial void LogKnowledgeEntryMissingCollection(string agentKey);

    [LoggerMessage(EventId = 103, Level = LogLevel.Warning,
        Message = "Agent '{AgentKey}': knowledge entry of unsupported shape '{Shape}' — expected a collection name (string) or a mapping with 'collection'. Entry skipped.")]
    private partial void LogKnowledgeEntryUnsupportedShape(string agentKey, string shape);

    [LoggerMessage(EventId = 104, Level = LogLevel.Warning,
        Message = "Agent '{AgentKey}': invalid knowledge entry — {Reason} Entry skipped.")]
    private partial void LogKnowledgeEntryInvalid(string agentKey, string reason);

    [LoggerMessage(EventId = 105, Level = LogLevel.Warning,
        Message = "Agent '{AgentKey}': knowledge field '{Field}' value '{RawValue}' is not numeric — field ignored.")]
    private partial void LogKnowledgeFieldNotNumeric(string agentKey, string field, string rawValue);

    /// <summary>The presets a guardrails block may name, as a refusal lists them.</summary>
    private const string KnownGuardrailPresets =
        $"{GuardrailDefaults.PresetAnalysis}, {GuardrailDefaults.PresetStrict}, {GuardrailDefaults.PresetCreative}";

    /// <summary>
    /// Maps a YAML guardrails section to a <see cref="GuardrailsConfig"/> domain model.
    /// Supports preset resolution, custom rules, and tool-specific clauses — or any combination.
    /// A preset the domain does not know fails the load, naming the agent or the task by its key and
    /// the known presets (GAP-42): a typo used to drop the preset's rules without a word, safety rules
    /// included. A blank preset is no preset.
    /// </summary>
    /// <param name="owner">Who declares the block, as a message names it: <c>Agent 'researcher'</c>.</param>
    /// <param name="yaml">The block, or null when absent.</param>
    private static GuardrailsConfig? MapGuardrails(string owner, GuardrailsYamlConfig? yaml)
    {
        if (yaml == null)
            return null;

        // Start from preset if specified
        var baseConfig = GuardrailPresets.FromName(yaml.Preset);
        if (baseConfig == null && !string.IsNullOrWhiteSpace(yaml.Preset))
        {
            throw new InvalidOperationException(
                $"{owner}: unknown guardrails preset '{yaml.Preset.Trim()}'. Expected one of: {KnownGuardrailPresets}.");
        }

        // Build custom rules from YAML
        var hasCustomRules = (yaml.Rules?.Count ?? 0) > 0 || (yaml.ToolRules?.Count ?? 0) > 0 || yaml.Header != null;

        if (!hasCustomRules && baseConfig != null)
            return baseConfig;

        if (!hasCustomRules && baseConfig == null)
            return null; // Empty guardrails section — nothing to do

        var customConfig = new GuardrailsConfig
        {
            Header = yaml.Header,
            Rules = yaml.Rules?.ToList() ?? [],
            ToolRules = MapToolRules(owner, yaml.ToolRules),
        };

        return baseConfig != null
            ? baseConfig.MergeWith(customConfig)
            : customConfig;
    }

    /// <summary>
    /// The block's <c>toolRules</c>, keyed like the tools they gate: a tool name ignores case. A tool
    /// written twice — <c>file_write</c> and <c>File_Write</c> — fails the load naming its spellings
    /// (GAP-42), where it threw a raw <see cref="ArgumentException"/>; a tool written with no rules
    /// adds none.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> MapToolRules(
        string owner, Dictionary<string, List<string>>? yaml)
    {
        if (yaml == null)
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        var doubled = yaml.Keys
            .GroupBy(tool => tool, StringComparer.OrdinalIgnoreCase)
            .Where(spellings => spellings.Count() > 1)
            .Select(spellings => string.Join(", ", spellings.Select(tool => $"'{tool}'")))
            .ToList();
        if (doubled.Count > 0)
        {
            throw new InvalidOperationException(
                $"{owner}: guardrails toolRules names a tool under several keys — {string.Join("; ", doubled)}. " +
                "A tool name ignores case: write each tool's rules under one key.");
        }

        return yaml.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)(kvp.Value?.ToList() ?? []),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The agent <c>managerAgent:</c> names, by its key. A name the crew does not have — a typo —
    /// fails the load, listing its agents (GAP-33, decision 4): erased, it told a hierarchical crew it
    /// "requires a manager agent", and took a consensual crew's arbiter away without a word.
    /// </summary>
    private static AgentId? ResolveManagerAgentId(string? name, Dictionary<string, AgentId> agentNameMap)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (agentNameMap.TryGetValue(name, out var id))
            return id;

        throw new InvalidOperationException(
            $"managerAgent: {name} names no agent of the crew. Its agents: {Known(agentNameMap.Keys)}. " +
            "Name the manager by its key under agents:.");
    }

    /// <summary>
    /// <c>managerAgent:</c> means something in two modes only (GAP-33): Hierarchical — the manager
    /// assigns each task and reviews its output — and Consensual — it arbitrates the vote under the
    /// <c>ManagerDecision</c> fallback. In the four others the agent was read, then ran tasks like any
    /// other: the load fails, naming the key and the process as the crew file writes them.
    /// </summary>
    /// <param name="process">The crew's process.</param>
    /// <param name="writtenProcess">The process as the crew file spells it, for the message.</param>
    /// <param name="managerAgent">The crew's <c>managerAgent:</c>.</param>
    private static void RefuseManagerTheModeHasNoneOf(ProcessType process, string? writtenProcess, string? managerAgent)
    {
        if (process.AcceptsManagerAgent || string.IsNullOrWhiteSpace(managerAgent))
            return;

        var mode = string.IsNullOrWhiteSpace(writtenProcess)
            ? "the crew's process — sequential, the default when process: is absent —"
            : $"process: {writtenProcess.Trim()}";
        throw new InvalidOperationException(
            $"managerAgent: {managerAgent} is set, but {mode} has no manager: the agent would only be one more worker. " +
            "Remove managerAgent:, or use process: hierarchical (the manager assigns each task and reviews its output) or " +
            "process: consensual (it arbitrates the vote when it fails, under the host's Orkeon:Consensus:FallbackStrategy: " +
            "ManagerDecision)." +
            (process == ProcessType.Autonomous
                ? " An autonomous crew's manager is an LLM: the host's default profile (in C#, the provider " +
                  "CrewBuilder.WithManagerLlm sets)."
                : string.Empty));
    }

    /// <summary>
    /// A task's <c>asyncExecution: true</c> is a promise only Sequential keeps — the task runs
    /// alongside the tasks after it — and Parallel accepts, a wave running at once anyway (GAP-22).
    /// The four other modes order their tasks themselves, so the load fails, naming every task that
    /// asks for it by its key: kept, the flag would be ignored in silence (the rule of GAP-07).
    /// </summary>
    /// <param name="process">The crew's process.</param>
    /// <param name="writtenProcess">The process as the crew file spells it, for the message.</param>
    /// <param name="tasks">The crew's tasks, by key.</param>
    private static void RefuseAsyncExecutionTheModeIgnores(
        ProcessType process, string? writtenProcess, Dictionary<string, TaskYamlConfig>? tasks)
    {
        if (process.AcceptsAsyncExecution || tasks is null)
            return;

        var asking = tasks.Where(t => t.Value?.AsyncExecution == true).Select(t => $"'{t.Key}'").ToList();
        if (asking.Count == 0)
            return;

        throw new InvalidOperationException(
            (asking.Count == 1 ? $"Task {asking[0]} sets" : $"Tasks {string.Join(", ", asking)} set") +
            $" asyncExecution: true, which process: {writtenProcess?.Trim() ?? process.Value} does not honour: that mode " +
            "orders its tasks itself. Remove asyncExecution, or use process: sequential (an async task runs alongside " +
            "the tasks after it) or process: parallel (the tasks whose dependencies are met already run at once).");
    }

    /// <summary>
    /// Parses a process-type string (case-insensitive) into the domain value object. Absent
    /// means <see cref="ProcessType.Sequential"/>; anything the domain does not know is an
    /// error naming what it does.
    /// <para>
    /// A hand-rolled switch used to fall through to Sequential, so <c>process: graf</c> — or
    /// <c>process: paralell</c>, or a mode added to the domain and not to this list — ran a
    /// pipeline the author did not ask for and never said so. The neighbouring
    /// <c>deliverable:</c> parser refuses an unknown value; the scripting authoring path
    /// refuses one; only the YAML entry point guessed.
    /// </para>
    /// </summary>
    public static ProcessType ParseProcessType(string? processStr)
    {
        if (string.IsNullOrWhiteSpace(processStr))
            return ProcessType.Sequential;

        if (ProcessType.TryFrom(processStr.Trim(), out var process))
            return process!;

        throw new InvalidOperationException(
            $"Unknown crew process '{processStr}'. Expected one of: "
            + string.Join(", ", ProcessType.All.Select(p => p.Value)) + ".");
    }
}

/// <summary>
/// The crew's own settings block (everything sourced from the <c>crew:</c> section), as opposed
/// to the agent and task children. Bundles the crew-level scalars (name, goal, process, flags,
/// manager) together with the structured crew-level config blocks (graph, default LLM, RAG, links, mounts).
/// Consumed by <see cref="YamlCrewMapper.BuildConfiguration"/>.
/// </summary>
public sealed record CrewMappingSettings
{
    /// <summary>Crew display name (<c>crew.name</c>).</summary>
    public string? Name { get; init; }

    /// <summary>Crew goal / mission statement (<c>crew.goal</c>).</summary>
    public string? Goal { get; init; }

    /// <summary>Raw process-type string (<c>crew.process</c>); parsed via <see cref="YamlCrewMapper.ParseProcessType"/>.</summary>
    public string? Process { get; init; }

    /// <summary>Verbose logging flag (<c>crew.verbose</c>).</summary>
    public bool? Verbose { get; init; }

    /// <summary>Whether crew memory is enabled (<c>crew.memory</c>).</summary>
    public bool? Memory { get; init; }

    /// <summary>Memory provider identifier (<c>crew.memory_provider</c>).</summary>
    public string? MemoryProvider { get; init; }

    /// <summary>Whether planning is enabled (<c>crew.planning</c>).</summary>
    public bool? Planning { get; init; }

    /// <summary>The crew's model requests per minute (<c>crew.maxRpm</c>, GAP-38); null for no limit of its own.</summary>
    public int? MaxRpm { get; init; }

    /// <summary>What one autonomous run may spend (<c>crew.budget</c>, #218); null for the defaults.</summary>
    public CrewBudgetYamlConfig? Budget { get; init; }

    /// <summary>Whether the crew needs System One (<c>crew.decision</c>, #429); null when the crew declares none.</summary>
    public CrewDecisionYamlConfig? Decision { get; init; }

    /// <summary>
    /// Key of the crew's manager agent (<c>crew.managerAgent</c>): Hierarchical and Consensual only,
    /// and one of the crew's agents (GAP-33).
    /// </summary>
    public string? ManagerAgent { get; init; }

    /// <summary>Crew-level graph block (<c>graph:</c>).</summary>
    public GraphYamlConfig? Graph { get; init; }

    /// <summary>Crew-level default LLM block, merged onto each agent (<c>crew.llm</c>).</summary>
    public LlmYamlConfig? CrewDefaultLlm { get; init; }

    /// <summary>Crew-level RAG block — provider, declared collections, retrieval defaults (<c>crew.rag</c>).</summary>
    public RagYamlConfig? Rag { get; init; }

    /// <summary>Crew-level EventHub authorizations (<c>crew.links</c>).</summary>
    public Collection<LinkYamlConfig>? Links { get; init; }

    /// <summary>Crew-level mount references (<c>crew.mounts</c>, VFS-90): roots, optionally pinned to a settings entry by id.</summary>
    public Collection<string>? Mounts { get; init; }

    /// <summary>The folders the crew opens to the people who talk to it (<c>crew.files</c>).</summary>
    public Collection<CrewFileYamlConfig>? Files { get; init; }

    /// <summary>Whether the agents' prompts name their virtual paths (<c>crew.announceMounts</c>, #348); null leaves it on.</summary>
    public bool? AnnounceMounts { get; init; }
}
