using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Common;
using Orkeon.Domain.Agent.ValueObjects;
using Orkeon.Domain.Constants.Agent;
using Orkeon.Domain.Knowledge;
using Orkeon.Domain.Tools;

namespace Orkeon.Domain.Agent;

/// <summary>
/// Fluent builder for creating <see cref="Agent"/> instances.
/// Wraps <see cref="Agent.Create(AgentCreateOptions)"/> with a discoverable, chainable API.
/// </summary>
public sealed class AgentBuilder
{
    private AgentRole? _role;
    private AgentGoal? _goal;
    private AgentBackstory? _backstory;
    private bool _allowDelegation;
    private int _maxIterations = AgentDefaults.MaxIterations;
    private int? _maxRpm;
    private bool _verbose;
    private string? _workingRoot;
    private IReadOnlyList<FileSystem.FileSystemScopeEntry> _fileSystemScope = [];
    private bool _announceMounts = true;
    private AgentCompaction? _compaction;
    private AgentSkills? _skills;
    private Security.PermissionMode? _permissionMode;
    private TimeSpan? _maxExecutionTime;
    private string? _systemTemplate;
    private string? _promptTemplate;
    private string? _responseTemplate;
    private ILlmProvider? _llm;
    private readonly List<IBaseTool> _tools = [];
    private ToolAccessPolicy? _toolAccessPolicy;
    private GuardrailsConfig? _guardrails;
    private LlmConfig? _llmConfig;
    private readonly List<KnowledgeAttachment> _knowledgeAttachments = [];

    /// <summary>Sets the agent role from a string value.</summary>
    public AgentBuilder Role(string role)
    {
        _role = AgentRole.From(role);
        return this;
    }

    /// <summary>Sets the agent role from an <see cref="AgentRole"/> value object.</summary>
    public AgentBuilder Role(AgentRole role)
    {
        _role = role;
        return this;
    }

    /// <summary>Sets the agent goal from a string value.</summary>
    public AgentBuilder Goal(string goal)
    {
        _goal = AgentGoal.From(goal);
        return this;
    }

    /// <summary>Sets the agent goal from an <see cref="AgentGoal"/> value object.</summary>
    public AgentBuilder Goal(AgentGoal goal)
    {
        _goal = goal;
        return this;
    }

    /// <summary>Sets the agent backstory from a string value.</summary>
    public AgentBuilder Backstory(string backstory)
    {
        _backstory = AgentBackstory.From(backstory);
        return this;
    }

    /// <summary>Sets the agent backstory from an <see cref="AgentBackstory"/> value object.</summary>
    public AgentBuilder Backstory(AgentBackstory backstory)
    {
        _backstory = backstory;
        return this;
    }

    /// <summary>Adds a single tool to the agent.</summary>
    public AgentBuilder WithTool(IBaseTool tool)
    {
        _tools.Add(tool);
        return this;
    }

    /// <summary>Adds multiple tools to the agent.</summary>
    public AgentBuilder WithTools(params IBaseTool[] tools)
    {
        _tools.AddRange(tools);
        return this;
    }

    /// <summary>Adds multiple tools to the agent from an enumerable.</summary>
    public AgentBuilder WithTools(IEnumerable<IBaseTool> tools)
    {
        _tools.AddRange(tools);
        return this;
    }

    /// <summary>Sets whether the agent is allowed to delegate tasks.</summary>
    public AgentBuilder AllowDelegation(bool allow = true)
    {
        _allowDelegation = allow;
        return this;
    }

    /// <summary>Sets the maximum number of iterations for the agent execution loop.</summary>
    public AgentBuilder MaxIterations(int maxIterations)
    {
        _maxIterations = maxIterations;
        return this;
    }

    /// <summary>
    /// Sets the model requests the agent may make per minute — CrewAI's <c>max_rpm</c>: the request of
    /// too many waits its turn (GAP-38). Not called, the agent has no limit of its own.
    /// </summary>
    public AgentBuilder MaxRpm(int maxRpm)
    {
        _maxRpm = maxRpm;
        return this;
    }

    /// <summary>Enables or disables verbose logging.</summary>
    public AgentBuilder Verbose(bool verbose = true)
    {
        _verbose = verbose;
        return this;
    }

    /// <summary>Sets the maximum execution time for tasks.</summary>
    public AgentBuilder MaxExecutionTime(TimeSpan maxExecutionTime)
    {
        _maxExecutionTime = maxExecutionTime;
        return this;
    }

    /// <summary>Sets the system prompt template.</summary>
    public AgentBuilder SystemTemplate(string systemTemplate)
    {
        _systemTemplate = systemTemplate;
        return this;
    }

    /// <summary>Sets the prompt template.</summary>
    public AgentBuilder PromptTemplate(string promptTemplate)
    {
        _promptTemplate = promptTemplate;
        return this;
    }

    /// <summary>Sets the response template.</summary>
    public AgentBuilder ResponseTemplate(string responseTemplate)
    {
        _responseTemplate = responseTemplate;
        return this;
    }

    /// <summary>
    /// Sets the provider the agent's turns run on (<see cref="Agent.Llm"/>, CrewAI's <c>llm</c> given as
    /// an object, GAP-34): its tasks and their correction round, its ballot, its work as a hierarchical
    /// manager. The run builds a client over it once per provider instance and meters it as the agent's
    /// work — a provider already metered is read once per call. A task's <c>llm_override</c> profile
    /// still moves that task. It cannot be combined with a host profile
    /// (<c>WithLlmConfig(LlmConfig.OnProfile(name))</c>): <see cref="Build"/> refuses both. A provider
    /// that runs its own tools (<see cref="LlmProviderCapabilities.RunsOwnTools"/> — a Microsoft Agent
    /// Framework agent) leaves the agent no Orkeon tool and no delegation.
    /// </summary>
    public AgentBuilder WithLlm(ILlmProvider llmProvider)
    {
        _llm = llmProvider;
        return this;
    }

    /// <summary>
    /// Sets the per-agent LLM configuration. Honored by the executor as an override on the
    /// crew-level chat client defaults (model, sampling, thinking mode — Experiment 07 friction #7).
    /// </summary>
    public AgentBuilder WithLlmConfig(LlmConfig llmConfig)
    {
        _llmConfig = llmConfig;
        return this;
    }

    /// <summary>
    /// Enables (or disables) the provider's thinking/reasoning mode for this agent and optionally
    /// sets the reasoning-effort hint (<c>"low"</c>/<c>"medium"</c>/<c>"high"</c>/<c>"max"</c>).
    /// Sugar over <see cref="WithLlmConfig"/>: merges into the agent's LLM config without clobbering
    /// other settings, so it composes with <see cref="MaxOutputTokens"/> and an existing config. On
    /// an agent without one it names no model (<see cref="LlmConfig.OnProfile"/>): the agent runs on
    /// the host's model, whatever vendor serves it (GAP-18).
    /// </summary>
    public AgentBuilder Thinking(bool enabled = true, string? effort = null)
    {
        _llmConfig = (_llmConfig ?? LlmConfig.OnProfile()) with
        {
            Thinking = new LlmThinkingConfig { Enabled = enabled, Effort = effort },
        };
        return this;
    }

    /// <summary>
    /// Leaves the thinking effort of this agent to System One (<c>thinking: { effort: auto }</c>, #439): at the start
    /// of each task, the decision model picks one of the levels the host allows (<c>Orkeon:Decision:Effort:Levels</c>),
    /// inside <paramref name="min"/> and <paramref name="max"/> when given (<c>effort: { auto: true, min, max }</c>),
    /// and the task keeps it; without a pick, the effort the agent would have had stands (its profile's, else the
    /// provider's own). Keeps the thinking switch already set; on an agent whose thinking is switched off
    /// (<c>Thinking(false)</c>), there is no level to pick and the call is refused: switch it on, or call
    /// <see cref="ThinkingEnabledAuto"/> first. A crew on <c>decision.mode: none</c> refuses it, and bounds that leave
    /// none of the host's levels fail the task at its start (a YAML crew at its load).
    /// Sugar over <see cref="WithLlmConfig"/>; on an agent without a config it names no model, like <see cref="Thinking"/>.
    /// </summary>
    /// <param name="min">The lowest level the pick may give, one of <see cref="LlmThinkingConfig.Levels"/>; null for none.</param>
    /// <param name="max">The highest level the pick may give, one of <see cref="LlmThinkingConfig.Levels"/>; null for none.</param>
    /// <exception cref="ArgumentException">A bound is not a level, or <paramref name="min"/> is above <paramref name="max"/>.</exception>
    /// <exception cref="InvalidOperationException">The agent's thinking is switched off (<c>Thinking(false)</c>).</exception>
    public AgentBuilder ThinkingEffortAuto(string? min = null, string? max = null)
    {
        var auto = LlmAutoEffort.Bounded(min, max);
        var config = _llmConfig ?? LlmConfig.OnProfile();
        if (config.Thinking is { Enabled: false })
            throw new InvalidOperationException(
                "ThinkingEffortAuto: this agent's thinking is switched off (Thinking(false)), so System One has no level to pick. " +
                "Switch it on (Thinking(true)), or let System One switch it too (ThinkingEnabledAuto()) before ThinkingEffortAuto().");
        _llmConfig = config with
        {
            Thinking = (config.Thinking ?? new LlmThinkingConfig()) with { Effort = null, AutoEffort = auto },
        };
        return this;
    }

    /// <summary>
    /// Lets System One switch thinking off for a task of this agent (<c>thinking: { enabled: auto }</c>, #439): the
    /// decision model's answers hold <c>off</c> beside the effort - the levels of <see cref="ThinkingEffortAuto"/>, the
    /// effort written, else <c>on</c> (thinking on at the effort the agent would have had). Without a pick, the switch
    /// the agent would have had stands. Keeps the effort already set. A crew on <c>decision.mode: none</c> refuses it.
    /// </summary>
    public AgentBuilder ThinkingEnabledAuto()
    {
        var config = _llmConfig ?? LlmConfig.OnProfile();
        _llmConfig = config with
        {
            Thinking = (config.Thinking ?? new LlmThinkingConfig()) with { Enabled = null, AutoEnabled = true },
        };
        return this;
    }

    /// <summary>
    /// Bounds the maximum number of output tokens the model may generate. Output is the dominant
    /// cost driver on thinking-mode providers (DeepSeek guideline §6.2), so cap it explicitly on
    /// agents that do not need long generations. Sugar over <see cref="WithLlmConfig"/>; on an
    /// agent without a config it names no model, like <see cref="Thinking"/>.
    /// </summary>
    public AgentBuilder MaxOutputTokens(int maxOutputTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputTokens);
        _llmConfig = (_llmConfig ?? LlmConfig.OnProfile()) with { MaxTokens = maxOutputTokens };
        return this;
    }

    /// <summary>Declares the permission mode the agent's tool calls run under.</summary>
    /// <param name="mode">The mode; unset, the gate's default mode applies.</param>
    public AgentBuilder PermissionMode(Security.PermissionMode mode)
    {
        _permissionMode = mode;
        return this;
    }

    /// <summary>Declares the virtual working root the agent runs under (RT-06).</summary>
    public AgentBuilder WorkingRoot(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        _workingRoot = virtualPath;
        return this;
    }

    /// <summary>
    /// Declares the agent's file-system scope (#349): the only virtual paths its tools may touch. Each entry
    /// selects a path and may narrow the mount's rights there, never extend them; the entries are checked
    /// against the mounts when the run starts. Replaces any scope declared before.
    /// </summary>
    /// <param name="entries">The entries; at least one.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3236:Caller information arguments should not be provided explicitly",
        Justification = "The parameter name is deliberately the collection, not the element: the caller passed a bad entries array.")]
    public AgentBuilder FileSystem(params FileSystem.FileSystemScopeEntry[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Length == 0)
            throw new ArgumentException("A file-system scope declares at least one entry.", nameof(entries));
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(entries));
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Path, nameof(entries));
        }
        _fileSystemScope = [.. entries];
        return this;
    }

    /// <summary>
    /// Whether the agent's system prompt names the virtual paths it may touch (#348); on by default. Turn it
    /// off for a prompt that must stay byte-stable or already describes the layout.
    /// </summary>
    /// <param name="announce"><see langword="false"/> leaves the file-system section out of the prompt.</param>
    public AgentBuilder AnnounceMounts(bool announce)
    {
        _announceMounts = announce;
        return this;
    }

    /// <summary>
    /// What the agent overrides of the host's conversation compaction (#432): whether its loops
    /// compact, and at which share of the window. Null, or a field left null, follows <c>Orkeon:Compaction</c>.
    /// </summary>
    /// <param name="compaction">The override; null overrides nothing.</param>
    /// <exception cref="ArgumentOutOfRangeException">The trigger share is not above 0 and at most 1.</exception>
    public AgentBuilder Compaction(AgentCompaction? compaction)
    {
        if (AgentCompaction.TriggerShareProblem(compaction?.TriggerShare, "compaction.triggerShare") is { } problem)
            throw new ArgumentOutOfRangeException(nameof(compaction), problem);
        _compaction = compaction;
        return this;
    }

    /// <summary>
    /// The skills the agent's prompt carries (#434): a fixed list of virtual paths, or a pick of the decision
    /// model with its fallback list. Null declares none.
    /// </summary>
    /// <param name="skills">The skills; null declares none.</param>
    /// <exception cref="ArgumentException">A path is blank.</exception>
    public AgentBuilder Skills(AgentSkills? skills)
    {
        if (skills is not null && skills.Paths.Concat(skills.Fallback).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A skill path is blank: write the virtual path of a markdown file.", nameof(skills));
        _skills = skills;
        return this;
    }

    /// <summary>
    /// Attaches a knowledge (RAG) collection to the agent with default retrieval options.
    /// Cumulative: call once per collection to attach several collections.
    /// </summary>
    /// <param name="collection">Name of the knowledge collection (required, never blank).</param>
    /// <exception cref="ArgumentException">When <paramref name="collection"/> is blank.</exception>
    public AgentBuilder WithKnowledge(string collection)
    {
        _knowledgeAttachments.Add(KnowledgeAttachment.Create(collection));
        return this;
    }

    /// <summary>
    /// Attaches a knowledge (RAG) collection to the agent with custom retrieval options.
    /// Cumulative: call once per collection to attach several collections.
    /// </summary>
    /// <param name="collection">Name of the knowledge collection (required, never blank).</param>
    /// <param name="configure">Configures TopK / MinScore / Profile / MaxContextTokens.</param>
    /// <example>
    /// <code>
    /// builder.WithKnowledge("produits", opts =>
    /// {
    ///     opts.TopK = 8;
    ///     opts.MinScore = 0.35;
    ///     opts.Profile = "quality";
    /// });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">When <paramref name="collection"/> is blank or an option violates an invariant.</exception>
    public AgentBuilder WithKnowledge(string collection, Action<KnowledgeAttachmentOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new KnowledgeAttachmentOptions();
        configure(options);
        _knowledgeAttachments.Add(KnowledgeAttachment.Create(
            collection, options.TopK, options.MinScore, options.Profile, options.MaxContextTokens));
        return this;
    }

    /// <summary>
    /// Attaches a pre-built (already validated) <see cref="KnowledgeAttachment"/>. Cumulative.
    /// </summary>
    public AgentBuilder WithKnowledge(KnowledgeAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        attachment.Validate();
        _knowledgeAttachments.Add(attachment);
        return this;
    }

    /// <summary>
    /// Sets a whitelist policy that only allows the specified tools.
    /// </summary>
    /// <param name="allowedTools">Tools that are allowed. Can include wildcard patterns like "File*".</param>
    public AgentBuilder WithToolWhitelist(params string[] allowedTools)
    {
        _toolAccessPolicy = ToolAccessPolicy.CreateWhitelist(allowedTools);
        return this;
    }

    /// <summary>
    /// Sets a whitelist policy that only allows the specified tools.
    /// </summary>
    /// <param name="allowedTools">Tools that are allowed. Can include wildcard patterns like "File*".</param>
    public AgentBuilder WithToolWhitelist(IEnumerable<string> allowedTools)
    {
        _toolAccessPolicy = ToolAccessPolicy.CreateWhitelist(allowedTools);
        return this;
    }

    /// <summary>
    /// Sets a blacklist policy that blocks the specified tools.
    /// </summary>
    /// <param name="blockedTools">Tools that are blocked. Can include wildcard patterns like "File*".</param>
    public AgentBuilder WithToolBlacklist(params string[] blockedTools)
    {
        _toolAccessPolicy = ToolAccessPolicy.CreateBlacklist(blockedTools);
        return this;
    }

    /// <summary>
    /// Sets a blacklist policy that blocks the specified tools.
    /// </summary>
    /// <param name="blockedTools">Tools that are blocked. Can include wildcard patterns like "File*".</param>
    public AgentBuilder WithToolBlacklist(IEnumerable<string> blockedTools)
    {
        _toolAccessPolicy = ToolAccessPolicy.CreateBlacklist(blockedTools);
        return this;
    }

    /// <summary>
    /// Sets an unrestricted policy that allows all tools.
    /// </summary>
    public AgentBuilder WithUnrestrictedToolAccess()
    {
        _toolAccessPolicy = ToolAccessPolicy.CreateUnrestricted();
        return this;
    }

    /// <summary>
    /// Sets a custom tool access policy.
    /// </summary>
    public AgentBuilder WithToolAccessPolicy(ToolAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _toolAccessPolicy = policy;
        return this;
    }

    /// <summary>
    /// Sets a pre-built guardrails configuration.
    /// </summary>
    public AgentBuilder WithGuardrails(GuardrailsConfig guardrails)
    {
        ArgumentNullException.ThrowIfNull(guardrails);
        _guardrails = guardrails;
        return this;
    }

    /// <summary>
    /// Configures guardrails using a fluent builder action.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.WithGuardrails(g => g
    ///     .UsePreset(GuardrailPresets.Analysis)
    ///     .AddRule("Custom rule")
    ///     .WhenUsing("file_write", "Only write reports"));
    /// </code>
    /// </example>
    public AgentBuilder WithGuardrails(Action<GuardrailsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var gb = new GuardrailsBuilder();
        configure(gb);
        _guardrails = gb.Build();
        return this;
    }

    /// <summary>
    /// Builds and returns a new <see cref="Agent"/> instance.
    /// </summary>
    /// <exception cref="BuilderValidationException">
    /// Thrown when <see cref="Role(string)"/> or <see cref="Goal(string)"/> have not been set, when
    /// <see cref="WithLlm"/> comes with a host profile, or when a provider that runs its own tools comes
    /// with <see cref="WithTool"/>, <see cref="WithTools(IBaseTool[])"/> or <see cref="AllowDelegation"/>.
    /// </exception>
    public Agent Build()
    {
        if (_role is null)
            throw new BuilderValidationException("Agent", "Role is required.");

        if (_goal is null)
            throw new BuilderValidationException("Agent", "Goal is required.");

        if (_llm is not null)
            ValidateOwnProvider(_llm);

        if (_llmConfig is { } llmConfig && AutoProfileModel(llmConfig) is { } model)
            throw new BuilderValidationException("Agent", AutoProfileModelRefusal($"The agent '{_role.Value}' (.WithLlmConfig)", model));

        var agent = Agent.Create(new AgentCreateOptions
        {
            Role = _role,
            Goal = _goal,
            Backstory = _backstory,
            AllowDelegation = _allowDelegation,
            MaxIterations = _maxIterations,
            MaxRpm = _maxRpm,
            Verbose = _verbose,
            MaxExecutionTime = _maxExecutionTime,
            SystemTemplate = _systemTemplate,
            PromptTemplate = _promptTemplate,
            ResponseTemplate = _responseTemplate,
            Llm = _llm,
            Tools = _tools,
            ToolAccessPolicy = _toolAccessPolicy,
            Guardrails = _guardrails,
            LlmConfig = _llmConfig,
            KnowledgeAttachments = _knowledgeAttachments
        });
        agent.WorkingRoot = _workingRoot;
        agent.FileSystemScope = _fileSystemScope;
        agent.AnnounceMounts = _announceMounts;
        agent.Compaction = _compaction;
        agent.Skills = _skills;
        agent.PermissionMode = _permissionMode;
        return agent;
    }

    /// <summary>
    /// The model a configuration names beside the profile <c>auto</c> (#434), or null: System One picks a rung of
    /// the ladder, whose own model must run, and a model named beside it would run on every rung.
    /// </summary>
    internal static string? AutoProfileModel(LlmConfig config) =>
        string.Equals(config.Profile?.Trim(), Orkeon.Constants.Llm.LlmProfileNames.Auto, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(config.Model)
            ? config.Model.Trim()
            : null;

    /// <summary>The refusal of a model named beside the profile <c>auto</c> (#434): one spelling for the builder and the crew factory.</summary>
    /// <param name="who">The agent and where it names them.</param>
    /// <param name="model">The model it names.</param>
    internal static string AutoProfileModelRefusal(string who, string model) =>
        $"{who} names the model '{model}' beside the LLM profile '{Orkeon.Constants.Llm.LlmProfileNames.Auto}': System One picks " +
        "a profile of the route ladder (Orkeon:Decision:Route:Ladder) and that profile's own model runs, so a model named beside " +
        "it would run on every rung. Drop the model, or name one profile instead of auto.";

    /// <summary>
    /// The agent's own provider against the rest of the builder (GAP-34), in the builder's words: a
    /// host profile besides it, or tools and delegation on a provider that runs its own tools.
    /// </summary>
    private void ValidateOwnProvider(ILlmProvider llm)
    {
        if (!AgentLlmRules.NamesNoProfile(_llmConfig?.Profile))
        {
            throw new BuilderValidationException(
                "Agent",
                $".WithLlm(provider) — or .WithAgentFrameworkAgent(agent) — sets the provider '{llm.Name}' the agent runs on, " +
                $"and .WithLlmConfig names the host profile '{_llmConfig!.Profile!.Trim()}': an agent runs on one or the other. " +
                "Keep the provider and leave the profile out (LlmConfig.OnProfile()), or keep the profile and drop .WithLlm.");
        }

        if (!llm.Capabilities.RunsOwnTools)
            return;

        var tools = _tools.Select(tool => tool.Name).ToList();
        if (_allowDelegation)
            tools.AddRange(AgentLlmRules.DelegationTools);
        if (tools.Count > 0)
        {
            throw new BuilderValidationException(
                "Agent",
                AgentLlmRules.OwnToolsRefusal(
                    $"The agent '{_role!.Value}' (.WithTool, .WithTools or .AllowDelegation)", llm.Name, tools));
        }
    }
}
