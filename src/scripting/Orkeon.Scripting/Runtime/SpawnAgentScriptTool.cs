using System.Text.Json;
using Jint;
using Jint.Native;
using Orkeon.Application.Runs;
using Orkeon.Domain.Attributes;
using Orkeon.Domain.Autonomous;
using Orkeon.Domain.Tools;
using Orkeon.Scripting.Builders;
using Orkeon.Tools.Abstractions.Base;

namespace Orkeon.Scripting.Runtime;

/// <summary>Request of the script host's <c>spawn_agent</c> tool.</summary>
internal sealed record SpawnAgentScriptRequest
{
    /// <summary>Gets the name of the crew agent to run as a child.</summary>
    [FieldSchema(Description = "Name of the crew agent to run as a child", Example = "researcher")]
    public string Agent { get; init; } = "";

    /// <summary>Gets the input handed to the child.</summary>
    [FieldSchema(Description = "Input handed to the child agent", Example = "Summarise the findings")]
    public string Input { get; init; } = "";
}

/// <summary>Response of the script host's <c>spawn_agent</c> tool.</summary>
internal sealed record SpawnAgentScriptResponse
{
    /// <summary>Gets the child's output.</summary>
    [ReturnSchema(Description = "Output of the child agent")]
    public string Output { get; init; } = "";
}

/// <summary>
/// The model-callable <c>spawn_agent</c> of the script host: runs a named crew agent as a child on the
/// engine, under a child budget (depth + 1). The run is engine work: the act loop reaches it through its
/// JS tool pump (<see cref="Start(string, string?, bool)"/>), never from the loop's own thread.
/// </summary>
[ToolContract("spawn_agent", StaysWithCaller = true, Name = "Spawn sub-agent",
    Description = "Run a named agent of the crew as a child and return its output",
    Category = "Autonomous")]
internal sealed class SpawnAgentScriptTool : ToolBase<SpawnAgentScriptRequest, SpawnAgentScriptResponse>
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly JsExecutionEnvironment _environment;
    private readonly AgentExecutionBudget _budget;

    internal SpawnAgentScriptTool(JsExecutionEnvironment environment)
    {
        _environment = environment;
        _budget = environment.Budget ?? Unbudgeted(environment.Clock);
    }

    /// <summary>
    /// The allowance of a run that names no budget (#426): no wall clock, tool-call or token cap, as its
    /// act has none, so neither a late spawn nor the child it starts stops on a limit the crew never set.
    /// The delegation-depth and spawn-count defaults of <see cref="AgentExecutionBudget"/> stay. A
    /// <c>budget({...})</c> fills the dimensions it leaves out from it too (#436).
    /// </summary>
    /// <param name="clock">The clock the budget reads; <see cref="TimeProvider.System"/> when null.</param>
    internal static AgentExecutionBudget Unbudgeted(TimeProvider? clock = null) => new()
    {
        MaxWallTime = TimeSpan.MaxValue,
        MaxToolCalls = int.MaxValue,
        MaxTokensConsumed = int.MaxValue,
        TimeProvider = clock ?? TimeProvider.System,
    };

    /// <inheritdoc />
    public override ToolAccess Access => ToolAccess.Edit;

    /// <summary>The permit of the crew gate the spawning run holds; null when it runs outside the gate.</summary>
    internal GatePermit? Permit => _environment.Permit;

    /// <summary>
    /// #500: a read when the named agent declared <c>.readOnly()</c> — the runtime then holds every act of
    /// the child to <c>plan</c> and its body's tool calls to reads, so the spawn changes nothing. Any other
    /// spawn, an unknown or missing name included, stays an edit; so do arguments holding more than one key
    /// equal to <c>agent</c> ignoring case, since the start reads them case-insensitively and the last wins.
    /// </summary>
    public override ToolAccess AccessFor(IReadOnlyDictionary<string, object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var named = arguments.Where(a => string.Equals(a.Key, "agent", StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (named.Count != 1)
            return ToolAccess.Edit;
        var name = named[0].Value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
        return !string.IsNullOrEmpty(name) && _environment.Crew.IsReadOnlyAgent(name) ? ToolAccess.Read : ToolAccess.Edit;
    }

    private static bool IsPlan(string? mode)
        => Orkeon.Domain.Security.PermissionModes.TryParse(mode, out var parsed) && parsed == Orkeon.Domain.Security.PermissionMode.Plan;

    /// <summary>
    /// #500: the refusal of a read-only agent's run that would start or add <paramref name="target"/>, an
    /// agent not declared read-only.
    /// </summary>
    /// <param name="spawner">The read-only agent whose run asks.</param>
    /// <param name="target">The agent it would start or add.</param>
    internal static InvalidOperationException ReadOnlyStartRefusal(string spawner, string target)
        => new($"agent '{spawner}' is read-only: it cannot start '{target}', which is not declared read-only.");

    /// <summary>
    /// Starts the child on the engine thread and returns its promise. Refuses an unknown agent, and a
    /// spawn past <see cref="AgentExecutionBudget.MaxDelegationDepth"/> or
    /// <see cref="AgentExecutionBudget.MaxSpawnedAgents"/>, by throwing: the act's tool pump hands the
    /// refusal to the model as a failed call and the turn goes on (#422). Past the spawn count the
    /// message tells the model the limit is reached and to carry on with what it holds.
    /// </summary>
    /// <param name="argumentsJson">The <c>spawn_agent</c> arguments.</param>
    /// <param name="spawnerMode">The permission mode of the act that spawns the child (SEC-7).</param>
    /// <param name="inheritPermit">
    /// #504: false for a call of a parallel group, whose child takes a permit of its own while the act's
    /// loop hands the caller's back for the group.
    /// </param>
    internal JsValue Start(string argumentsJson, string? spawnerMode = null, bool inheritPermit = true)
    {
        var request = JsonSerializer.Deserialize<SpawnAgentScriptRequest>(argumentsJson, Json) ?? new SpawnAgentScriptRequest();
        try
        {
            return Start(request.Agent, request.Input, inheritPermit, _environment.Ct, spawnerMode);
        }
        catch (BudgetExhaustedException spent) when (spent.Dimension == BudgetDimension.SpawnedAgents)
        {
            // The refusal may come from the budget this one is charged to (a crew's): its message names the
            // limit that refused. No inner exception: BackgroundAgents.FailureMessage reads the innermost one.
            throw new BudgetExhaustedException(BudgetDimension.SpawnedAgents,
                $"{spent.Message.TrimEnd('.')}; '{request.Agent}' was not spawned. Carry on with the results you hold.");
        }
    }

    /// <summary>
    /// Starts the child under <paramref name="signal"/>, through the crew's concurrency gate, and
    /// returns its promise; refuses as <see cref="Start(string, string?, bool)"/> does. With
    /// <paramref name="inheritPermit"/> the child runs under the permit its caller holds (the blocking
    /// spawn); without it the child takes a permit of its own (a background spawn). SEC-7: the child's
    /// acts are held to the stricter of their own mode and <paramref name="spawnerMode"/> (the spawner
    /// run's own floor when null), as a crew delegation is.
    /// </summary>
    internal JsValue Start(string agentName, string input, bool inheritPermit, CancellationToken signal, string? spawnerMode = null)
        => Start(agentName, input, inheritPermit, signal, out _, spawnerMode);

    /// <summary>
    /// As <see cref="Start(string, string, bool, CancellationToken, string?)"/>, handing back the agent instance the child
    /// was registered as: its crew's registry and its id (#507: a background spawn reads whether <c>crew.stop</c> ended it).
    /// </summary>
    internal JsValue Start(string agentName, string input, bool inheritPermit, CancellationToken signal,
        out (AgentInstanceRegistry Registry, string Id, CancellationToken Stop) instance, string? spawnerMode = null)
    {
        var crew = _environment.Crew;
        var agent = crew.Resolve(agentName);
        // #500: a read-only agent's run never starts an agent that is not itself read-only, and an act in plan
        // never starts one either: checked on the agent resolved here, whatever the gate read before.
        if (!agent.Builder.IsReadOnly)
        {
            if (_environment.ReadOnly)
                throw ReadOnlyStartRefusal(_environment.Self.name, agent.name);
            if (IsPlan(spawnerMode))
                throw new InvalidOperationException(
                    $"'{agent.name}' is not declared read-only: an act in plan mode cannot start it.");
        }
        CallerLineage.ThrowIfOnChain(_environment.Lineage, agent);
        if (_budget.MaxDelegationDepth <= 0)
            throw new BudgetExhaustedException(BudgetDimension.DelegationDepth,
                $"Delegation depth budget exhausted: cannot spawn '{agentName}' (max {_budget.MaxDelegationDepth}).");
        var childBudget = _budget.CreateChildBudget();
        _budget.RecordSpawn();

        var engine = _environment.Engine;
        var instances = crew.Instances;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(signal);
        var inheritedRoot = _environment.WorkingRoot;
        var floor = spawnerMode ?? _environment.PermissionFloor;
        var inheritedFileSystem = _environment.FileSystem;
        var instanceId = instances.Register(agent, childBudget, stop, inheritedRoot, floor, inheritedFileSystem);
        instance = (instances, instanceId, stop.Token);
        ReportSpawn(agent);
        var options = new Jint.Native.JsObject(engine);
        options.Set("signal", JsValue.FromObject(engine, stop.Token));
        options.Set("budget", JsValue.FromObject(engine, childBudget));
        options.Set("instance", JsValue.FromObject(engine, new AgentInstanceRun(instances, instanceId, [])));
        if (inheritPermit && _environment.Permit is { } permit)
            options.Set("permit", JsValue.FromObject(engine, permit));
        // RT-06: a child without a working root of its own runs under its parent's; #349: its
        // file-system scope can only narrow its parent's. Always handed, even empty: the child runs
        // under what its parent had, never under a neighbour's read off the open attempts.
        options.Set("root", JsValue.FromObject(engine, new InheritedWorkingRoot(inheritedRoot, inheritedFileSystem)));
        if (floor is not null)
            options.Set("permissionFloor", floor);
        if (!_environment.Lineage.IsEmpty)
            options.Set("lineage", JsValue.FromObject(engine, new CallerLineage(_environment.Lineage)));
        JsValue promise;
        try { promise = engine.Invoke(crew.runChild, [JsValue.FromObject(engine, agent), input, options]); }
        catch
        {
            instances.Finish(instanceId, succeeded: false);
            throw;
        }

        var onCompleted = new Action<JsValue>(_ => instances.Finish(instanceId, succeeded: true));
        var onFailed = new Action<JsValue>(_ => instances.Finish(instanceId, succeeded: false));
        engine.Invoke(promise.Get("then"), promise, [JsValue.FromObject(engine, onCompleted), JsValue.FromObject(engine, onFailed)]);
        return promise;
    }

    /// <summary>
    /// Tells the run's event stream the team grew (<c>agent.spawned</c>), with the keys the hosting
    /// decorator gives an observed <c>spawn_agent</c> call (<c>role</c>, <c>reason</c>, here absent) plus the
    /// crew agent's <c>name</c>. Never the input: the stream is read by a UI, and the input can carry anything.
    /// This tool is built per context with <c>new</c>, so no decorator wraps it and this is its only report.
    /// </summary>
    private void ReportSpawn(JsAgent agent)
    {
        if (_environment.RunEvents is not { } events)
            return;
        events.Emit(
            Orkeon.Constants.Protocol.RunEventKinds.AgentSpawned,
            new RunEventScope { CorrelationId = Guid.NewGuid().ToString("N") },
            new { role = agent.role, name = agent.name });
    }

    /// <inheritdoc />
    protected override Task<SpawnAgentScriptResponse> ExecuteTypedAsync(SpawnAgentScriptRequest request, CancellationToken cancellationToken)
        => throw new InvalidOperationException("spawn_agent runs on the engine, through the act call's tool pump.");
}
