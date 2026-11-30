using Jint;
using Microsoft.Extensions.Logging;
using Orkeon.Domain.SharedKernel;
using Orkeon.Scripting.Builders;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// Bundles the ambient runtime dependencies shared by every <see cref="JsExecutionContext"/>
/// (and its <see cref="JsAgentContext"/> subclass). Introduced to keep the context
/// constructors below the parameter-count threshold while grouping cohesive collaborators
/// (engine, current agent, crew, channel, memory, logger, cancellation, optional LLM).
/// </summary>
internal sealed record JsExecutionEnvironment
{
    public required Engine Engine { get; init; }
    public required JsAgent Self { get; init; }
    public required JsCrew Crew { get; init; }
    public required JsAgentChannel Channel { get; init; }
    public required JsMemoryScope CrewMemory { get; init; }
    public required ILogger Logger { get; init; }
    public required CancellationToken Ct { get; init; }
    public ILlmProvider? LlmProvider { get; init; }

    /// <summary>Built-in tool instances available to <c>ctx.llm.act</c> (filtered per-agent in the context).</summary>
    public IReadOnlyList<Orkeon.Domain.Tools.IBaseTool>? BuiltInTools { get; init; }

    /// <summary>
    /// Typed execution budget for the current crew run (bridged from
    /// <c>crewBuilder().budget({...})</c>), shared by every agent of the run. Null when the
    /// crew declared no budget — <c>ctx.llm.act</c> then enforces nothing (pre-F1 behaviour).
    /// </summary>
    public Orkeon.Domain.Autonomous.AgentExecutionBudget? Budget { get; init; }

    /// <summary>The permit of the crew's concurrency gate the agent runs under as a child, null for a run holding none.</summary>
    internal GatePermit? Permit { get; init; }

    /// <summary>The agent instance (RT-03) this agent runs as, null for a run that is not one.</summary>
    internal AgentInstanceRun? Instance { get; init; }

    /// <summary>
    /// SEC-7: the permission mode of the act that spawned this run (<c>spawn_agent</c>, <c>ctx.spawnBackground</c>),
    /// null for a run nothing spawned. Every act of the run is held to the stricter of its own mode and this one.
    /// </summary>
    internal string? PermissionFloor { get; init; }

    /// <summary>
    /// #500: the agent declared <c>.readOnly()</c>. Every act of the run is held to <c>plan</c> and its
    /// body's direct tool calls to reads.
    /// </summary>
    internal bool ReadOnly { get; init; }

    /// <summary>
    /// #512: the agents of this run's own chain, from the outermost spawner or delegator down to <see cref="Self"/>.
    /// Each holds its instance semaphore while the run below it works, so a spawn or a delegation of one of them
    /// is a recursion; a sibling or a neighbouring run of the crew never is. Empty for a hook's context, which hands
    /// no chain down: what a hook starts is judged against the crew-wide attribution, as a <c>crew.runAgent</c> is.
    /// </summary>
    internal System.Collections.Immutable.ImmutableArray<string> Lineage { get; init; } = [];

    /// <summary>
    /// Optional per-tool-call permission gate consulted by <c>ctx.llm.act</c> before each
    /// tool execution. Null = ungated (pre-F2 behaviour).
    /// </summary>
    public Orkeon.Application.Interfaces.Security.IPermissionGate? PermissionGate { get; init; }

    /// <summary>
    /// Optional host-native renderer for streamed <c>ctx.llm.act</c> deltas (F5 L3).
    /// Null = buffered behaviour unless the script passes <c>onDelta</c>.
    /// </summary>
    public Orkeon.Application.Interfaces.Ports.ILlmDeltaSink? DeltaSink { get; init; }

    /// <summary>The host's DLP for streamed tool calls; null streams the fragments as they arrive.</summary>
    public Orkeon.Application.Crew.ToolCallDeltaDlp? ToolCallDlp { get; init; }

    /// <summary>
    /// Optional single tool-invocation point (GAP-09) a <c>ctx.llm.act</c> tool call goes
    /// through after <c>onToolCall</c>; it consults the permission gate itself. Null = the tool is called directly.
    /// </summary>
    public Orkeon.Application.Interfaces.Security.IToolInvocationPipeline? ToolInvocation { get; init; }

    /// <summary>Optional durable store behind <c>ctx.memory.agent</c> (RT-16).</summary>
    public Orkeon.Application.Interfaces.Ports.IScriptAgentMemoryStore? AgentMemoryStore { get; init; }

    /// <summary>Optional run event stream: told each time this agent spawns a child (<c>agent.spawned</c>).</summary>
    public Orkeon.Application.Runs.IRunEventSink? RunEvents { get; init; }

    /// <summary>System One's pick behind <c>ctx.llm.pick</c> (#460); null when the host wires none.</summary>
    public Orkeon.Application.Crew.Routing.ISystemOnePicker? Picker { get; init; }

    /// <summary>
    /// The configured tool-result cuts and fan-out bound of <c>ctx.llm.act</c>; a host sets it from
    /// <c>IOptions&lt;ToolResultLimitsOptions&gt;</c>, the defaults apply otherwise.
    /// </summary>
    public Orkeon.Domain.Tools.ToolResultLimitsOptions ToolLimits { get; init; } = new();

    /// <summary>The pruning an act's <c>prune</c> option asks for (#461); null leaves it without effect.</summary>
    public Orkeon.Application.Crew.Compaction.IConversationPruner? ConversationPruner { get; init; }

    /// <summary>The agent run's working root (RT-06), already checked against the mounts; null for an unrooted run or a context that is no run.</summary>
    internal string? WorkingRoot { get; init; }

    /// <summary>The clock of the budgets the runtime builds itself (the spawn tool's when the run names none, #426).</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The agent run's file-system scope (#349), already resolved against the mounts; null for a run without one.</summary>
    internal Orkeon.Domain.FileSystem.AgentFileSystemScope? FileSystem { get; init; }
}
