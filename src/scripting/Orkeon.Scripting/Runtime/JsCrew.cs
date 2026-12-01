using Jint;
using Jint.Native;
using JsValueExt = Jint.JsValueExtensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Domain.Autonomous;
using Orkeon.Domain.SharedKernel;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Exceptions;
using Orkeon.Scripting.Internal;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// Runtime crew instance produced by <see cref="JsCrewBuilder.build"/>. Exposes the
/// runtime methods documented in <c>crew.d.ts</c> (<c>run</c>, <c>runAgent</c>,
/// <c>runStream</c>, <c>add</c>, <c>remove</c>, <c>has</c>, <c>findByName</c>,
/// <c>findById</c>) and enforces mono-crew membership.
/// </summary>
/// <remarks>
/// <para>The run loop lives in JavaScript (SCR-25 T4). <see cref="run"/>, <see cref="runAgent"/> and
/// <see cref="runStream"/> are JS functions built once per crew from the run module in
/// <c>JsCrew.Run.cs</c>: they walk the agents in declaration order, take each agent's instance
/// semaphore, build its <see cref="JsAgentContext"/>, invoke its <c>body</c>, apply its
/// <c>onError</c> policy and await the crew hooks — all as promise reactions on whichever thread is
/// draining the engine. The CLR supplies synchronous helpers (bridged through
/// <see cref="JsHostError"/>, so a failure is a JavaScript throw) and three awaited tasks — the
/// cancellation, the semaphore acquisition, a retry delay — and never calls back into the engine
/// after an await. A CLR caller drives the loop only through <see cref="RunAsync"/>, a root pump on
/// an engine at rest.</para>
/// <para>Real orchestration (LLM calls, hierarchical manager, autonomous budget) is wired in via
/// <c>ICrewOrchestrationService</c> on the declarative shape (<c>globalThis.crew</c> handoff).</para>
/// </remarks>
#pragma warning disable IDE1006 // Method names match the JS surface
#pragma warning disable CS1591 // JS-interop mirror of Crew in Typings/crew.d.ts; that declaration is the contract scripts read (the CLR-facing RunAsync carries its own doc).
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1708", Justification = "The camelCase JS-surface methods (add/remove/findById…) intentionally mirror their C# PascalCase peers and collide case-only by design — this type is bound into the Jint engine where JS callers require the camelCase names.")]
public sealed partial class JsCrew
{
    private readonly Engine _engine;
    private readonly List<JsAgent> _agents;
    private readonly List<JsTask> _tasks;
    private readonly JsAgentChannel _channel = new();
    private readonly JsMemoryScope _crewMemory = new();
    private readonly ILogger _logger;
    private readonly ILlmProvider? _llmProvider;
    private readonly IReadOnlyList<Orkeon.Domain.Tools.IBaseTool>? _builtInTools;
    private readonly Orkeon.Application.Interfaces.Security.IPermissionGate? _permissionGate;
    private readonly Orkeon.Application.Interfaces.Ports.ILlmDeltaSink? _deltaSink;
    private readonly Orkeon.Application.Crew.ToolCallDeltaDlp? _toolCallDlp;
    private readonly Orkeon.Application.Interfaces.Security.IToolInvocationPipeline? _toolInvocation;
    private readonly Orkeon.Application.Interfaces.Ports.IScriptAgentMemoryStore? _agentMemoryStore;
    private readonly Orkeon.Application.Runs.IRunEventSink? _runEvents;
    private readonly Orkeon.Application.Crew.Routing.ISystemOnePicker? _picker;
    private readonly Func<IReadOnlyList<Orkeon.Domain.FileSystem.MountInfo>>? _mounts;
    private readonly Func<string?>? _workingDirectory;
    private readonly Orkeon.Domain.Tools.ToolResultLimitsOptions? _toolLimits;
    private readonly Orkeon.Application.Crew.Compaction.IConversationPruner? _conversationPruner;

    /// <summary>Crew display name (defaults to <c>"crew"</c> when none was supplied).</summary>
    public string name { get; }

    /// <summary>True when the script set the name with <c>.name(...)</c>.</summary>
    internal bool HasName { get; }

    internal string? Goal { get; }
    internal string Process { get; }
    internal JsAgent? Manager { get; }
    internal IReadOnlyDictionary<string, object?> Budget { get; }
    internal bool Verbose { get; }
    internal bool Memory { get; }
    internal bool Planning { get; }
    internal int? MaxRpm { get; }

    /// <summary>Whether the crew needs System One (<c>crewBuilder().decision({ mode })</c>, #429).</summary>
    internal Orkeon.Domain.Crew.CrewDecisionMode DecisionMode { get; }
    /// <summary>Tasks captured by <c>crewBuilder().withTask(...)</c>. Exposed for the
    /// JS→orchestrator adapter.</summary>
    internal IReadOnlyList<JsTask> Tasks => _tasks;

    internal JsCrew(Engine engine, JsCrewDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _engine = engine;
        name = definition.Name;
        HasName = definition.NameSet;
        Goal = definition.Goal;
        Process = definition.Process;
        Manager = definition.Manager;
        Budget = definition.Budget;
        Verbose = definition.Verbose;
        Memory = definition.Memory;
        Planning = definition.Planning;
        MaxRpm = definition.MaxRpm;
        DecisionMode = definition.DecisionMode;
        ConcurrencyGate = new SemaphoreSlim(definition.Concurrency, definition.Concurrency);
        Instances = new AgentInstanceRegistry(definition.MaxInstances, definition.AgentInstances);
        _logger = definition.Logger ?? NullLogger.Instance;
        _llmProvider = definition.LlmProvider;
        _builtInTools = definition.BuiltInTools;
        _permissionGate = definition.PermissionGate;
        _deltaSink = definition.DeltaSink;
        _toolCallDlp = definition.ToolCallDlp;
        _toolInvocation = definition.ToolInvocation;
        _agentMemoryStore = definition.AgentMemoryStore;
        _runEvents = definition.RunEvents;
        _picker = definition.Picker;
        _toolLimits = definition.ToolLimits;
        _conversationPruner = definition.ConversationPruner;
        _mounts = definition.Mounts;
        _workingDirectory = definition.WorkingDirectory;
        _agents = new List<JsAgent>();
        _tasks = new List<JsTask>(definition.Tasks);

        foreach (var a in definition.Agents) Add(a);
        if (definition.Manager is not null && definition.Manager.CurrentCrew is null) Add(definition.Manager);
    }

    internal JsAgentChannel Channel => _channel;

    /// <summary>The clock handed to every environment this crew builds (<see cref="JsExecutionEnvironment.Clock"/>); a test sets a manual one.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    internal JsMemoryScope CrewMemory => _crewMemory;

    /// <summary>
    /// Builds the shared runtime environment record handed to execution contexts. The budget is the
    /// run's own (<see cref="CrewRunScope.Budget"/>): lifecycle hooks fired by add/remove and
    /// <c>runAgent</c> contexts without a <c>budget</c> or <c>charge</c> option (#189) are unbudgeted and pass <c>null</c>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Internal factory whose optional arguments are each set by a distinct caller (named arguments); a parameter object would only move the list.")]
    internal JsExecutionEnvironment CreateEnvironment(JsAgent agent, AgentExecutionBudget? budget, CancellationToken ct, GatePermit? permit = null, AgentInstanceRun? instance = null, string? workingRoot = null, string? permissionFloor = null, Orkeon.Domain.FileSystem.AgentFileSystemScope? fileSystem = null, System.Collections.Immutable.ImmutableArray<string> lineage = default) => new()
    {
        Engine = _engine,
        Self = agent,
        Crew = this,
        Channel = _channel,
        CrewMemory = _crewMemory,
        Logger = _logger,
        Ct = ct,
        // An agent configured with llm.profile(...) asks its profile's provider through
        // ctx.llm, as its declarative turns do (GAP-17); every other agent asks the host's.
        LlmProvider = agent.Builder.LlmConfig?.ProfileProvider ?? _llmProvider,
        BuiltInTools = _builtInTools,
        Budget = budget,
        Clock = Clock,
        Permit = permit,
        Instance = instance,
        PermissionGate = _permissionGate,
        DeltaSink = _deltaSink,
        ToolCallDlp = _toolCallDlp,
        ToolInvocation = _toolInvocation,
        AgentMemoryStore = _agentMemoryStore,
        RunEvents = _runEvents,
        Picker = _picker,
        ToolLimits = _toolLimits ?? new(),
        ConversationPruner = _conversationPruner,
        WorkingRoot = workingRoot,
        FileSystem = fileSystem,
        PermissionFloor = permissionFloor,
        ReadOnly = agent.Builder.IsReadOnly,
        Lineage = lineage.IsDefault ? [] : lineage,
    };

    /// <summary>
    /// RT-06: the working root an agent's run is held to — its own <c>.workingRoot(...)</c>, else the one
    /// its parent run handed down — checked against the mounts and normalised. Throws the runtime's own
    /// refusal (<see cref="Orkeon.Application.Agent.AgentWorkingRoot"/>) for a root under no mount, relative
    /// or holding <c>..</c>; <c>null</c> when neither declares one.
    /// </summary>
    internal string? ResolveWorkingRoot(JsAgent agent, string? inherited)
        => Orkeon.Application.Agent.AgentWorkingRoot.NormalizeMounted(agent.Builder.WorkingRootValue ?? inherited,
            _mounts is null ? [] : _mounts());

    /// <summary>
    /// #349: the file-system scope an agent's run is held to — its own <c>.filesystem([...])</c>, narrowing
    /// the one its parent run handed down, else that one — resolved against the mounts. Throws the
    /// runtime's refusal for an entry under no mount, above the mount's rights or outside the parent's
    /// scope, or a working root outside the scope; <c>null</c> when neither declares one.
    /// </summary>
    internal Orkeon.Domain.FileSystem.AgentFileSystemScope? ResolveFileSystem(
        JsAgent agent, Orkeon.Domain.FileSystem.AgentFileSystemScope? inherited, string? root)
        => Orkeon.Application.Agent.AgentWorkingRoot.ResolveScope(agent.name, agent.Builder.FileSystemValue,
            _mounts is null ? [] : _mounts(), inherited, root);

    /// <summary>
    /// #378: the <c>## File system</c> section a declarative turn of this agent would hold
    /// (<see cref="Orkeon.Application.Agent.AgentFileSystemPrompt"/>): its scope, else the mounts, and the
    /// working root, else the host's working directory. Empty when the agent sets <c>announceMounts(false)</c>
    /// or none of <paramref name="tools"/> uses the file system.
    /// </summary>
    internal string FileSystemPrompt(
        JsAgent agent, IReadOnlyList<Orkeon.Domain.Tools.IBaseTool> tools, string? root,
        Orkeon.Domain.FileSystem.AgentFileSystemScope? fileSystem)
    {
        if (!agent.Builder.AnnounceMountsValue || !tools.Any(t => t.UsesFileSystem))
            return string.Empty;
        return Orkeon.Application.Agent.AgentFileSystemPrompt.Render(
            _mounts is null ? [] : _mounts(), fileSystem, root ?? _workingDirectory?.Invoke(), root is not null);
    }

    private JsEventBroker? _eventBroker;
    internal JsEventBroker EventBroker
    {
        get
        {
            if (_eventBroker is null)
            {
                _eventBroker = new JsEventBroker(_engine);
                // Plant on the engine so StateGraphBinding.Build can find the ambient CT
                // without holding a strong ref to this JsCrew.
                _engine.SetValue("__orkeon_broker", _eventBroker);
            }
            return _eventBroker;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _crewLocks =
        new(StringComparer.Ordinal);

    /// <summary>Returns the named lock for this crew, creating it lazily.</summary>
    internal SemaphoreSlim GetCrewLock(string name)
        => _crewLocks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));

    public IReadOnlyList<JsAgent> agents => _agents;

    /// <summary>The agents a run walks: taken once at its start, so a spawned agent runs in the next run and a removed one still runs in this one.</summary>
    internal JsAgent[] SnapshotAgents() => _agents.ToArray();

    // The script-facing members are bridged (JsHostError): a body past its first await calls them
    // from an event-loop job, where a raw CLR throw — an agent already in a crew, a duplicate name,
    // an agent of another crew — would skip the script's catch and finally, leave the run's promise
    // pending and erupt from the pump. The PascalCase members stay raw for C# callers (the
    // constructor's initial composition, ctx.spawn's own bridge). A lifecycle hook's synchronous
    // JavaScript throw passes through unchanged.
    public void add(JsAgent agent) => JsHostError.Guard(_engine, () => Add(agent));

    internal void Add(JsAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.CurrentCrew is not null && !ReferenceEquals(agent.CurrentCrew, this))
            throw new AgentAlreadyInCrewException(agent.name, agent.CurrentCrew.name);
        if (_agents.Any(a => string.Equals(a.name, agent.name, StringComparison.Ordinal) && !ReferenceEquals(a, agent)))
            throw new DuplicateAgentNameException(agent.name, name);
        if (!_agents.Contains(agent))
        {
            _agents.Add(agent);
            _agentSnapshot = [.. _agents];
            agent.CurrentCrew = this;
            InvokeAgentLifecycleHook(agent, agent.Builder.OnAgentStartHandler, "onAgentStart");
        }
    }

    public void remove(JsAgent agent) => JsHostError.Guard(_engine, () => Remove(agent));

    /// <summary>By name, as crew.d.ts declares: an unknown name throws <see cref="AgentNotInThisCrewException"/>.</summary>
    public void remove(string agentName) => JsHostError.Guard(_engine, () => Remove(Resolve(agentName)));

    internal void Remove(JsAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!_agents.Remove(agent))
            throw new AgentNotInThisCrewException(agent.name, name);
        _agentSnapshot = [.. _agents];
        // Auto-cleanup: drop every topic subscription registered while this agent was
        // executing. Queues are crew-scoped and intentionally kept.
        _eventBroker?.DetachAgent(agent.id);
        InvokeAgentLifecycleHook(agent, agent.Builder.OnAgentStopHandler, "onAgentStop");
        if (ReferenceEquals(agent.CurrentCrew, this))
            agent.CurrentCrew = null;
    }

    /// <summary>
    /// Chapter 05: the hook is "invoked synchronously". What it returns is left to settle under
    /// whichever pump is active — never drained: from <c>ctx.spawn</c> inside a body this runs inside
    /// an event-loop job, where a drain cannot pump (SCR-25 §2.3). A rejection is observed and logged;
    /// a synchronous call site has nowhere else to put it. Called by <see cref="Add"/> (the
    /// constructor's initial composition included) and <see cref="Remove"/>, on the engine thread —
    /// inside <c>build()</c>'s prefix, inside a body's job, or from a C# caller with the engine at
    /// rest — so the <c>Invoke</c> calls are legal under the rule.
    /// </summary>
    /// <remarks>
    /// A hook that awaits real host work in a script that never pumps again (a purely synchronous
    /// script with no run, or <see cref="Remove"/> called from C# with the engine at rest and no
    /// later pump) has its tail run at the next pump on that engine, or never; its rejection is still
    /// logged when it settles.
    /// </remarks>
    private void InvokeAgentLifecycleHook(JsAgent agent, JsValue? hook, string hookName)
    {
        if (hook is null || hook.IsUndefined() || hook.IsNull()) return;
        // #349: the hook's tools are held to the agent's working root and file-system scope. One the mounts
        // refuse refuses the agent's run when it starts; the hook, which could not be held to it, is not run.
        string? root;
        Orkeon.Domain.FileSystem.AgentFileSystemScope? fileSystem;
        try
        {
            root = ResolveWorkingRoot(agent, inherited: null);
            fileSystem = ResolveFileSystem(agent, inherited: null, root);
        }
        catch (InvalidOperationException ex)
        {
            LogLifecycleHookSkipped(_logger, hookName, agent.name, name, ex.Message);
            return;
        }
        var ctx = new JsExecutionContext(CreateEnvironment(agent, budget: null, CancellationToken.None, workingRoot: root, fileSystem: fileSystem));
        var raw = _engine.Invoke(hook, [ctx]);
        if (!raw.IsPromise()) return;
        Action<JsValue> onRejected = reason => JsHostError.Guard(_engine,
            () => LogLifecycleHookRejected(_logger, hookName, agent.name, name, DisplayMessage(reason)));
        _engine.Invoke(Observe, [raw, onRejected]);
    }

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Lifecycle hook {Hook} of agent '{Agent}' in crew '{Crew}' rejected: {Reason}")]
    private static partial void LogLifecycleHookRejected(ILogger logger, string hook, string agent, string crew, string reason);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Lifecycle hook {Hook} of agent '{Agent}' in crew '{Crew}' not run: {Reason}")]
    private static partial void LogLifecycleHookSkipped(ILogger logger, string hook, string agent, string crew, string reason);

    internal JsValue? _onCrewStart;
    internal JsValue? _onCrewComplete;
    internal JsValue? _onCrewError;

    public bool has(JsAgent agent) => JsHostError.Guard(_engine, () => _agents.Contains(agent));

    /// <summary>By name, as crew.d.ts declares: whether an agent of that name is a member.</summary>
    public bool has(string agentName) => JsHostError.Guard(_engine, () => FindByName(agentName) is not null);

    /// <summary>
    /// The member named <paramref name="agentName"/>, or <see cref="AgentNotInThisCrewException"/>:
    /// the one name resolution behind <c>crew.remove(name)</c>, <c>ctx.send(name, …)</c> and
    /// <c>ctx.delegate(name, …)</c> (<c>crew.runAgent</c> resolves the same way).
    /// </summary>
    internal JsAgent Resolve(string agentName)
        => FindByName(agentName) ?? throw new AgentNotInThisCrewException(agentName, name);

    // #500: the members as of the last add or remove, published whole: the act loop reads it off the engine
    // thread (SpawnAgentScriptTool.AccessFor) while the engine thread may add or remove an agent.
    private volatile JsAgent[] _agentSnapshot = [];

    /// <summary>
    /// #500: whether the member named <paramref name="agentName"/> declared <c>.readOnly()</c>; false for an
    /// unknown name. Safe from any thread: it reads the published snapshot of the members, never the list.
    /// </summary>
    internal bool IsReadOnlyAgent(string agentName)
        => Array.Find(_agentSnapshot, a => string.Equals(a.name, agentName, StringComparison.Ordinal)) is { Builder.IsReadOnly: true };

    // The lookups a script calls go through Guard like every other member (SCR-25, #364).
    public JsAgent? findByName(string name) => JsHostError.Guard(_engine, () => FindByName(name));

    private JsAgent? FindByName(string agentName)
        => _agents.FirstOrDefault(a => string.Equals(a.name, agentName, StringComparison.Ordinal));

    public JsAgent? findById(string id) => JsHostError.Guard(_engine,
        () => _agents.FirstOrDefault(a => string.Equals(a.id, id, StringComparison.Ordinal)));

    public IReadOnlyList<JsAgent> findByRole(string role) => JsHostError.Guard(_engine,
        () => (IReadOnlyList<JsAgent>)_agents.Where(a => string.Equals(a.Domain.Role.Value, role, StringComparison.Ordinal)).ToList());

    /// <summary>
    /// The CLR entry point (ScriptHost's <c>globalThis.crew</c> handoff, hosts, tests): a root pump. The
    /// engine must be at rest — the whole run, the synchronous prefix of the JS run function and every
    /// event-loop job, is driven from one pool thread, and the per-engine gate serializes it against any
    /// other root pump on this engine (another <see cref="RunAsync"/>, a <see cref="JsTool.CallAsync"/>,
    /// a <see cref="ScriptHost"/> evaluation). From a script, call <c>crew.run()</c>; from a CLR delegate
    /// the script invoked, this throws (same thread) or deadlocks on the gate (another thread) — never
    /// call it from inside a body.
    /// </summary>
    /// <remarks>
    /// <para>What a caller receives, in precedence order: an <see cref="OperationCanceledException"/> (exact
    /// type) whenever the run's linked token — <paramref name="externalCt"/>, <c>options.signal</c>,
    /// <c>options.timeout</c> — is cancelled, whatever the JavaScript rejected with; the typed host
    /// exception a bridged or wrapped rejection carries (<see cref="StateMutationOutsideWithException"/>,
    /// <see cref="RecursiveAgentInvocationException"/>, <see cref="BudgetExhaustedException"/>);
    /// otherwise Jint's <c>PromiseRejectedException</c> carrying the rejected value. A bad
    /// <c>timeout</c> option is a <see cref="FormatException"/>, raised before the loop starts.</para>
    /// <para>A cancelled run rejects promptly even when a body sits in a host await that ignores
    /// <c>ctx.signal</c>: the loop races every body await against the cancellation, closes the attempt
    /// and hands the instance semaphore back while that body is still executing. Its context is
    /// disposed, so its later failures are its own unobserved rejection, but the body's remaining
    /// continuations still run under whichever drain is active — during the next run of the same
    /// agent, if one starts at once. It is the one cancellation case where per-instance serialization
    /// does not hold; a body that observes <c>ctx.signal</c> never gets there.</para>
    /// </remarks>
    public async Task<JsCrewResult> RunAsync(JsValue? options, CancellationToken externalCt)
    {
        if (JsEngineGate.IsDrainingOnThisThread(_engine))
        {
            throw new InvalidOperationException(
                $"JsCrew.RunAsync is a root pump and needs the engine at rest, but crew '{name}' was asked to run from " +
                "inside this engine's own event loop (a CLR callback the script invoked). Call crew.run() from the script instead.");
        }
        externalCt.ThrowIfCancellationRequested();
        var gate = JsEngineGate.For(_engine);
        try
        {
            await gate.WaitAsync(externalCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The exact type, not the TaskCanceledException the wait raises: callers assert on it.
            throw new OperationCanceledException(externalCt);
        }
        try
        {
            // No token on the start: a cancelled one would surface as TaskCanceledException, and every
            // cancellation path of this run is normalised inside Pump.
            return await RootPump.Start(() => Pump(options, externalCt), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Synchronous by design: one dedicated thread parses the options, invokes the JS run function and drains
    /// the engine until its promise settles or the run is abandoned. Draining on the run token itself
    /// would abandon the drain at the first idle wait after cancellation, before any JS <c>finally</c>
    /// or <c>onCrewError</c> ran; draining unbounded would hang on an unwind nobody settles. So the
    /// drain token is the run token plus <see cref="CrewRunScope.CancellationGrace"/>.
    /// </summary>
    private JsCrewResult Pump(JsValue? options, CancellationToken externalCt)
    {
        using var draining = JsEngineGate.MarkDraining(_engine);
        var (signal, timeout) = CrewRunOptions.From(options);
        using var scope = new CrewRunScope(this, CrewRunKind.Run, signal, timeout, ownedByHost: true, externalCt);
        try
        {
            var promise = _engine.Invoke(RunFromHost, [scope]);
            var settled = JsValueExt.UnwrapIfPromise(promise, scope.AbandonToken);
            return (JsCrewResult)settled.ToObject()!;
        }
        catch (Exception ex) when (scope.Token.IsCancellationRequested)
        {
            // Whatever the JS rejected with — a bridged OperationCanceledException, Jint's
            // ExecutionCanceledException for a cancelled task, the drain's own cancellation at the
            // grace — the caller sees the cancellation.
            throw new OperationCanceledException("The crew run was cancelled.", ex, scope.Token);
        }
        catch (Exception ex) when (TryUnwrapTypedHostException(ex, out var typed))
        {
            throw typed;
        }
        finally
        {
            // A normal run already ended its scope in JS; this releases leftovers only when the pump
            // gave up first (grace expired, sandbox TimeoutException / MemoryLimitExceededException, a
            // raw throw from a non-bridged binding).
            scope.Abandon();
        }
    }

    private bool _warnedAboutDeclarativeOnly;

    /// <summary>
    /// Says out loud what this engine does not read, once per crew instance.
    /// </summary>
    /// <remarks>
    /// The mirror of <c>JsCrewConfigurationAdapter.CollectIgnoredFeatures</c>: the two shapes
    /// each drop the other's half, and this is the half dropped here. A crew that declares
    /// tasks and ends with <c>await crew.run()</c> runs its agents in declaration order and
    /// never looks at the tasks — the most common way to get a plausible run that did none
    /// of the work the script describes. Once per instance, not once per run: the condition
    /// is fixed at build time, so a crew run in a loop would repeat an unchanging fact.
    /// </remarks>
    internal void WarnOnceAboutDeclarativeOnlyDeclarations()
    {
        if (_warnedAboutDeclarativeOnly) return;
        _warnedAboutDeclarativeOnly = true;

        if (_tasks.Count > 0)
        {
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}' declares {_tasks.Count} task(s) that this run will not read. "
                + "The procedural engine runs agent .body() in declaration order; tasks, their "
                + "withContext DAG and their deliverables belong to the declarative shape. "
                + "End the script with `globalThis.crew = crew` instead of `await crew.run()` "
                + "to execute the tasks.");
        }

        if (Manager is not null)
        {
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}' declares a manager agent, which this run will not use: "
                + "delegation is orchestrated on the declarative shape.");
        }

        if (Planning)
        {
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}' declares planning(), which this run will not use: the planner plans "
                + "the tasks of the declarative shape, and the procedural engine runs agents.");
        }

        // GAP-38: maxRpm bounds agent turns, and ctx.llm calls are no agent turns — they count for the
        // host's RateLimiting only.
        var pacedAgents = _agents.Where(agent => agent.Builder.MaxRpmValue is not null).Select(agent => $"'{agent.name}'").ToList();
        if (MaxRpm is not null || pacedAgents.Count > 0)
        {
            var agentsDeclare = $"agent(s) {string.Join(", ", pacedAgents)} declare maxRpm";
            string declared;
            if (MaxRpm is not { } crewLimit)
                declared = agentsDeclare;
            else if (pacedAgents.Count > 0)
                declared = $"maxRpm({crewLimit}) and {agentsDeclare}";
            else
                declared = $"maxRpm({crewLimit})";
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}' declares {declared}, which this run will not apply: maxRpm bounds the turns of "
                + "the declarative shape's agents, and ctx.llm calls are no agent turns — the host's RateLimiting "
                + "still caps them.");
        }

        // CH-02: maxExecutionTime bounds a task of the declarative shape; the procedural engine runs no task.
        var timedAgents = _agents.Where(agent => agent.Builder.MaxExecutionTimeValue is not null).Select(agent => $"'{agent.name}'").ToList();
        if (timedAgents.Count > 0)
        {
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}': agent(s) {string.Join(", ", timedAgents)} declare maxExecutionTime, which this run will not apply: "
                + "it bounds the tasks of the declarative shape, and the procedural engine runs no task.");
        }

        if (!string.Equals(Process, "sequential", StringComparison.Ordinal))
        {
            LogProceduralShapeIgnores(_logger,
                $"crew '{name}' declares process(\"{Process}\"), which reaches only a telemetry "
                + "tag here: the procedural engine always runs agents in declaration order.");
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Procedural crew script: {Detail}")]
    private static partial void LogProceduralShapeIgnores(ILogger logger, string detail);

    internal void LogRunAbandoned(int openAttempts, int openSteps, int heldSemaphores)
        => LogRunAbandoned(_logger, name, openAttempts, openSteps, heldSemaphores);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Crew '{Crew}' run abandoned by its host before its JavaScript loop ended; released from the host: {OpenAttempts} open attempt(s), {OpenSteps} open agent step(s), {HeldSemaphores} held semaphore(s).")]
    private static partial void LogRunAbandoned(ILogger logger, string crew, int openAttempts, int openSteps, int heldSemaphores);

    /// <summary>
    /// Walks <paramref name="ex"/> looking for a typed CLR exception thrown by a host
    /// delegate inside JS (e.g. the state-mutation set-trap, bridged by
    /// <see cref="JsHostError"/>). Jint surfaces these as a <c>JavaScriptException</c> or a
    /// <c>PromiseRejectedException</c> whose Error carries the CLR exception; this helper
    /// lets the original CLR type surface to <c>Assert.ThrowsAsync&lt;T&gt;</c>.
    /// </summary>
    private static bool TryUnwrapTypedHostException(Exception ex, out Exception typed)
    {
        var visited = new HashSet<Exception>();
        for (Exception? cur = ex; cur is not null && visited.Add(cur); cur = NextInner(cur))
        {
            if (cur is Exceptions.StateMutationOutsideWithException sm) { typed = sm; return true; }
            if (cur is Exceptions.RecursiveAgentInvocationException ra) { typed = ra; return true; }
            if (cur is Orkeon.Domain.Autonomous.BudgetExhaustedException be) { typed = be; return true; }
            if (cur is Exceptions.UnknownToolException ut) { typed = ut; return true; }
            if (cur is Orkeon.Application.Decision.DecisionBlockedException db) { typed = db; return true; }
        }
        typed = null!;
        return false;
    }

    /// <summary>
    /// Next step of the unwrap walk. A <see cref="Jint.Runtime.PromiseRejectedException"/>
    /// carries the host exception as its *rejected value* (not <c>InnerException</c>);
    /// an <see cref="AggregateException"/> hides it in its first inner exception.
    /// </summary>
    private static Exception? NextInner(Exception cur)
    {
        // A promise rejected with a bridged Error (JsHostError.Wrap) or with a wrapped CLR
        // exception (a faulted Task) carries the host exception on the rejected value; a
        // JavaScriptException thrown through a synchronous Invoke carries it on its Error.
        if (cur is Jint.Runtime.PromiseRejectedException pre &&
            JsHostError.Unwrap(pre.RejectedValue) is { } rejected)
            return rejected;
        if (cur is Jint.Runtime.JavaScriptException jse &&
            JsHostError.Unwrap(jse.Error) is { } thrown)
            return thrown;
        if (cur is AggregateException agg && agg.InnerExceptions.Count >= 1)
            return agg.InnerExceptions[0];
        return cur.InnerException;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _instanceSemaphores =
        new(StringComparer.Ordinal);

    internal SemaphoreSlim GetInstanceSemaphore(JsAgent agent)
        => _instanceSemaphores.GetOrAdd(agent.id, _ => new SemaphoreSlim(1, 1));

    /// <summary>The crew-wide cap on children running at once (<c>crewBuilder().concurrency(n)</c>, default 4).</summary>
    internal SemaphoreSlim ConcurrencyGate { get; }

    /// <summary>The addressable children of this crew: background tickets and <c>spawn_agent</c> calls (RT-03).</summary>
    internal AgentInstanceRegistry Instances { get; }

    /// <summary>The kept instances, oldest first: <c>{ id, agent, state }</c> with the state <c>running</c>, <c>completed</c>, <c>failed</c> or <c>stopped</c>.</summary>
    public JsValue instances() => JsHostError.Guard(_engine, () => (JsValue)new Jint.Native.JsArray(_engine, [.. Instances.List().Select(i =>
    {
        var row = new Jint.Native.JsObject(_engine);
        row.Set("id", i.Id);
        row.Set("agent", i.Agent);
        row.Set("state", i.State);
        return (JsValue)row;
    })]));

    /// <summary>Cancels the running instance <paramref name="id"/> at once; <c>false</c> when none runs under it.</summary>
    public bool stop(string id) => JsHostError.Guard(_engine, () => Instances.Stop(id));

    private static async Task<JsValue> AcquireGateAsync(GatePermit permit, CancellationToken? signal)
    {
        await permit.AcquireAsync(signal ?? CancellationToken.None).ConfigureAwait(false);
        return JsValue.Undefined;
    }

    // The open attempts of this crew in opening order; the last one is what the broker attributes to.
    // Guarded by its own lock: attempts open on the draining thread and close there or, when a host
    // abandons its run, on the host thread.
    private readonly List<BrokerAttribution> _attributions = new();
    private readonly Lock _attributionSync = new();

    /// <summary>
    /// #508: the agent of the most recently opened attempt whose run is not cancelled, the re-entrance check's
    /// reading. A stopped instance's attempt stays open until its body unwinds; it no longer runs the agent's
    /// body forward, so a send to it right after <c>crew.stop</c> is not a recursive call.
    /// </summary>
    internal string? LiveAttributedAgentId()
    {
        lock (_attributionSync)
        {
            for (var i = _attributions.Count - 1; i >= 0; i--)
            {
                if (!_attributions[i].Ct.IsCancellationRequested)
                    return _attributions[i].AgentId;
            }
            return null;
        }
    }

    /// <summary>
    /// Attributes what happens next to <paramref name="agent"/> — <see cref="JsEventTopic.subscribe"/>
    /// records the subscriber, <c>stateGraph.run()</c> and a topic handler's <c>ev.lock</c> pick up
    /// the ambient token — for as long as the attempt is open, and registers the attempt on the engine
    /// (<see cref="JsEngineAttempts"/>), where a run opened from the body finds its parent whichever
    /// crew it belongs to. The entries form the set of open attempts, not a stack of previous values:
    /// two runs of one crew interleaved on one event loop close their attempts in any order, and
    /// restoring "what was current when this one opened" would hand a closed attempt's attribution
    /// back to an idle crew. When an attempt closes, the attribution is the most recently opened
    /// attempt still open, or none — so a nested <c>runAgent</c> hands it back to the body that called
    /// it, and an idle crew attributes nothing. The context constructor has already created the broker.
    /// </summary>
    internal BrokerAttribution BeginBrokerScope(JsAgent agent, CrewRunScope scope)
    {
        var broker = EventBroker;
        var entry = new BrokerAttribution(agent.id, scope);
        lock (_attributionSync)
        {
            _attributions.Add(entry);
            broker.CurrentAgentId = entry.AgentId;
            broker.CurrentCt = entry.Ct;
        }
        JsEngineAttempts.Open(_engine, entry);
        return entry;
    }

    internal void EndBrokerScope(BrokerAttribution entry)
    {
        JsEngineAttempts.Close(_engine, entry);
        var broker = _eventBroker;
        if (broker is null) return;
        lock (_attributionSync)
        {
            _attributions.Remove(entry);
            var current = _attributions.Count == 0 ? null : _attributions[^1];
            broker.CurrentAgentId = current?.AgentId;
            broker.CurrentCt = current?.Ct ?? CancellationToken.None;
        }
    }
}
#pragma warning restore CS1591
#pragma warning restore IDE1006
