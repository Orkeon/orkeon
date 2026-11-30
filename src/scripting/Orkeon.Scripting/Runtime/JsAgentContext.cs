using System.Collections.Concurrent;
using Jint;
using Jint.Native;
using Orkeon.Domain.Execution;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Exceptions;
using Orkeon.Scripting.Internal;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// Surface exposed to JS as <c>ctx</c> in agent <c>body</c> callbacks. Extends
/// <see cref="JsExecutionContext"/> with state, agent-scoped memory, agent-scoped
/// locks and dynamic spawn. Hooks (<c>onAgentStart</c>, <c>onAgentStop</c>) receive
/// the parent <see cref="JsExecutionContext"/> instead.
/// </summary>
#pragma warning disable IDE1006
#pragma warning disable CS1591 // JS-interop mirror of AgentContext in Typings/context.d.ts; that declaration is the contract scripts read.
public sealed class JsAgentContext : JsExecutionContext, IDisposable
{
    // The loop that calls back into JS lives in JS (SCR-25): the CLR only hands it
    // synchronous helpers and one Task (the mutex acquisition, settled on the engine's own
    // loop). The transform therefore runs as a promise reaction on whichever thread drains
    // the engine, never on the pool thread that won a contended mutex, and `commit` rebuilds
    // the proxy from that same thread. The former CLR closure awaited the mutex, then invoked
    // the transform and rebuilt the proxy from its continuation — a second thread inside the
    // engine as soon as two `with` calls overlapped (NullReferenceException or a
    // PromiseTimeout under `Promise.all`).
    internal const string StateWithFactorySource = """
        (acquire, release, current, commit, state) => async function stateWith(transform) {
            await acquire();
            try {
                const next = await transform(current());
                commit(next);
                return state();
            } finally { release(); }
        }
        """;

    // `with` is the trampoline above; any other set is refused through the host error
    // bridge, so the script's catch/finally run and the CLR side still recovers the typed
    // StateMutationOutsideWithException (JsCrew.TryUnwrapTypedHostException).
    internal const string StateProxyFactorySource = """
        (current, withFn, reject) => new Proxy(current, {
            get(target, prop) {
                if (prop === 'with') return withFn;
                return target[prop];
            },
            set(target, prop, value) {
                reject(String(prop));
                return true;
            }
        })
        """;

    private readonly Engine _engineRef;
    private readonly JsAgent _self;
    private readonly JsCrew _crewRef;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly SemaphoreSlim _stateMutex = new(1, 1);
    private JsValue _stateRaw;
    private JsValue? _stateWithJs;
    private Action<string>? _rejectStateMutation;

    // One run scope per attempt of the agent body: every act() of the body enters it, and Dispose
    // (CloseAttempt, or the run's release of an attempt left open) ends it.
    private readonly AgentRunScope _runScope;

    /// <summary>The run scope of this attempt: its working root (RT-06) holds every tool the body runs.</summary>
    internal AgentRunScope RunScope => _runScope;

    private readonly IReadOnlyList<Orkeon.Domain.Tools.IBaseTool> _builtInTools;
    private readonly bool _readOnly;
    private IDictionary<string, object?>? _tools;

    /// <summary>
    /// The host's tools, as the global <c>tools</c> namespace names them, called as this agent: in its run
    /// scope, held to its working root (RT-06) however many agents run beside it.
    /// </summary>
    public IDictionary<string, object?> tools
        => _tools ??= Orkeon.Scripting.Bindings.ToolsNamespaceBinding.BuildNamespace(_builtInTools, _ => _runScope, _engineRef,
            Orkeon.Scripting.Bindings.ToolsNamespaceBinding.ReadOnlyHold.ForBody(_readOnly ? _self.name : null));

    public JsValue state { get; private set; }

    /// <summary>
    /// #378: <c>ctx.fileSystem</c>, the <c>## File system</c> section a declarative turn of this agent would
    /// hold, for the body to place in the prompt it writes.
    /// </summary>
    public JsAgentFileSystem fileSystem { get; }

    /// <summary>The id (<c>a1</c>…) of the agent instance this body runs as; <c>undefined</c> for a run that is not one (RT-03).</summary>
    public JsValue instanceId { get; }

    internal JsAgentContext(JsExecutionEnvironment environment, JsValue initialState)
        : base(environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _engineRef = environment.Engine;
        _self = environment.Self;
        _crewRef = environment.Crew;
        instanceId = environment.Instance is { } instance ? instance.Id : JsValue.Undefined;
        _stateRaw = initialState ?? JsValue.Undefined;
        // RT-16: durable per (project, crew, agent name) when the host wired a store; the host's working directory is the project.
        if (environment.AgentMemoryStore is { } durable)
        {
            var crewName = _crewRef.HasName ? _crewRef.name : null;
            memory.agent = new JsMemoryScope(durable, new Orkeon.Application.Interfaces.Ports.ScriptAgentMemoryKey
            {
                Project = Environment.CurrentDirectory,
                Crew = crewName,
                Agent = _self.name,
            }.ToString(), environment.Ct);
        }
        else
        {
            memory.agent = new JsMemoryScope();
        }
        _runScope = AgentRunScope.Create(_self.id, _self.name, environment.WorkingRoot, environment.FileSystem);
        _builtInTools = environment.BuiltInTools ?? [];
        _readOnly = environment.ReadOnly;
        if (_readOnly)
            JsEngineAttempts.MarkReadOnly(_runScope, _self.name);
        llm.AttachRunScope(_runScope);
        var crew = _crewRef;
        var self = _self;
        var root = environment.WorkingRoot;
        var scope = environment.FileSystem;
        fileSystem = new JsAgentFileSystem(() => crew.FileSystemPrompt(self, AgentTools, root, scope));
        state = BuildStateProxy(_stateRaw);
    }

    /// <summary>
    /// The one mutator of <see cref="state"/>: a JS async function (built once per context)
    /// that serialises transforms on the agent's state mutex and resolves to the new state
    /// proxy. Reached as <c>ctx.state.with(...)</c> and as <c>ctx.stateWith(...)</c>.
    /// </summary>
    public JsValue stateWith => _stateWithJs ??= BuildStateWithFunction();

    private JsValue BuildStateWithFunction()
    {
        Func<Task<JsValue>> acquire = async () =>
        {
            await _stateMutex.WaitAsync(signal).ConfigureAwait(false);
            return JsValue.Undefined;
        };
        // Every synchronous helper that can throw is bridged (JsHostError): a CLR exception
        // that unwinds through the script skips its catch and finally and leaves the promise
        // pending, so the mutex would stay held. A state the proxy cannot wrap (a primitive)
        // is already a JS throw — the TypeError of the proxy factory — and passes through.
        Action release = () => JsHostError.Guard(_engineRef, () => _stateMutex.Release());
        Func<JsValue> current = () => _stateRaw;
        Action<JsValue> commit = next => JsHostError.Guard(_engineRef, () =>
        {
            var proxy = BuildStateProxy(next);
            _stateRaw = next;
            state = proxy;
        });
        Func<JsValue> stateAccessor = () => state;
        var factory = JsTrampolineFactories.StateWith.For(_engineRef);
        return _engineRef.Invoke(factory, [acquire, release, current, commit, stateAccessor]);
    }

    private JsValue? _lockJs;
    /// <summary>JS <c>async (name, fn) =&gt; result</c>: the shared named-lock trampoline (<see cref="JsTrampolineFactories.Lock"/>) over this context's semaphore table, acquired with the run's signal.</summary>
    public JsValue @lock => _lockJs ??= BuildLockFunction();

    private JsValue BuildLockFunction()
    {
        Func<string, Task<JsValue>> acquire = async name =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var sem = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(signal).ConfigureAwait(false);
            return JsValue.Undefined;
        };
        // Bridged like every synchronous helper; a release after Dispose finds the table cleared.
        Action<string> release = name => JsHostError.Guard(_engineRef, () =>
        {
            if (_locks.TryGetValue(name, out var sem)) sem.Release();
        });
        return _engineRef.Invoke(JsTrampolineFactories.Lock.For(_engineRef), [acquire, release]);
    }

    // Synchronous for the script (context.d.ts: `spawn(): Agent`) and bridged: a body past its
    // first await calls this from an event-loop job, where a raw CLR throw — the recursion
    // guard, a duplicate name, an agent already in a crew — would skip the script's catch and
    // finally. A lifecycle hook's own synchronous JavaScript throw passes through unchanged.
    public Func<JsAgentBuilder, JsAgent> spawn => builder => JsHostError.Guard(_engineRef, () =>
    {
        ArgumentNullException.ThrowIfNull(builder);
        // #500: a read-only agent's run never adds an agent that is not read-only, refused before it is built.
        if (_readOnly && !builder.IsReadOnly)
            throw SpawnAgentScriptTool.ReadOnlyStartRefusal(_self.name, builder.AgentName ?? "(unnamed)");
        var spawned = builder.build();
        if (string.Equals(spawned.name, _self.name, StringComparison.Ordinal))
            throw new RecursiveAgentInvocationException(spawned.name);
        _crewRef.Add(spawned);
        return spawned;
    });

    // Synchronous and bridged like spawn: the child starts on the engine thread, and a refusal
    // (unknown agent, spent budget) is a JavaScript throw at the call site.
    public Func<string, string, JsValue> spawnBackground => (agent, input) =>
        JsHostError.Guard(_engineRef, () => Background.Spawn(agent, input));

    private JsValue? _waitForChildrenJs;
    /// <summary>
    /// JS <c>async () =&gt; void</c> (#504): resolves once no background child of this context is running,
    /// handing the crew permit back while it waits; the completions stay in the inbox for the next act.
    /// Rejects when the run is cancelled.
    /// </summary>
    public JsValue waitForChildren => _waitForChildrenJs ??= JsHostError.BridgeAsync(_engineRef, new Func<Task<JsValue>>(async () =>
    {
        await Background.WaitForChildrenAsync(signal).ConfigureAwait(false);
        return JsValue.Undefined;
    }));

    /// <summary>
    /// The read-only view of <paramref name="raw"/> the body sees: a Proxy whose <c>with</c>
    /// is <see cref="stateWith"/> and whose every other set is refused. <c>undefined</c> and
    /// <c>null</c> have nothing to wrap and come back as they are.
    /// </summary>
    private JsValue BuildStateProxy(JsValue raw)
    {
        if (raw.IsUndefined() || raw.IsNull()) return raw;

        _rejectStateMutation ??= prop => throw JsHostError.Wrap(_engineRef, new StateMutationOutsideWithException(prop));
        return _engineRef.Invoke(JsTrampolineFactories.StateProxy.For(_engineRef), [raw, stateWith, _rejectStateMutation]);
    }

    /// <summary>Releases the agent-scoped lock semaphores, the state mutex and the llm interrupt source.</summary>
    public void Dispose()
    {
        foreach (var sem in _locks.Values)
            sem.Dispose();
        _locks.Clear();
        _stateMutex.Dispose();
        llm.DisposeInterruptSource();
        // Not awaited: Dispose runs on the engine's draining thread, which a resource's release
        // must never wait on. The end marks the scope ended at once (nothing more is created in
        // it) and never throws, so the task needs no observer.
        _ = _runScope.DisposeAsync().AsTask();
    }
}
#pragma warning restore CS1591
#pragma warning restore IDE1006
