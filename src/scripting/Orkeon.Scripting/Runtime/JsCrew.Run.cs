using Jint;
using Jint.Native;
using Jint.Runtime;
using Microsoft.Extensions.Logging;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.ErrorPolicy;
using Orkeon.Scripting.Exceptions;
using Orkeon.Scripting.Internal;

namespace Orkeon.Scripting.Runtime;

// The crew's run loop, in JavaScript (SCR-25 T4): run, runAgent and runStream are JS functions built
// once per crew from RunModuleSource; the CLR supplies the helpers of CrewRunHelpers and drives the
// loop only from RunAsync, a root pump on an engine at rest. The type's documentation is on the other
// partial declaration, in JsCrew.cs.
#pragma warning disable IDE1006 // Member names match the JS surface
public sealed partial class JsCrew
{
    /// <summary>
    /// The factory the run module comes from. Called once per crew with the helper record; the object
    /// it returns holds the script-facing functions, the host entry and the hook observer. Every line
    /// of it runs as a promise reaction on the thread draining the engine, whichever it is; nothing
    /// calls back into the CLR from any other thread, and nothing drains.
    /// </summary>
    internal const string RunModuleSource = """
        (h) => {
            "use strict";
            // `h` is the crew's CrewRunHelpers: synchronous CLR helpers, each a JavaScript throw on
            // failure (JsHostError.Guard), plus three that return Tasks this loop awaits — cancelled,
            // acquire, delay. Every line here runs as a promise reaction on the thread draining the
            // engine, whichever it is; nothing calls back into the CLR from any other thread.
            const {
                open, start, endRun, snapshotAgents,
                cancelled, outerStop, keepStop, throwIfCancelled,
                bodyOf, onErrorOf, stateSeed,
                acquire, release, beginAgent, openAttempt, closeAttempt, endAgent,
                describeError, decideAction, delay,
                recordResult, finishRun,
                crewHookOf, hookContext, displayMessage, logHookFailure,
                resolveAgent, openPermit, gateAcquire, gateRelease,
                beginSend, finishInstance,
            } = h;

            // One run's JS-side handle: the CLR scope plus `wait`, which races a script promise
            // against the run's cancellation so a cancelled run does not sit behind a body, a state
            // factory or an onError handler that ignores ctx.signal. `cancelled(scope)` is a Task that
            // FAULTS when the run token fires (never completes otherwise): its rejection reaches JS as
            // the faulted task's AggregateException — a wrapped CLR object, not a bridged Error, since
            // nothing on the cancelling thread can build one — so it is re-raised through
            // `throwIfCancelled` on the engine thread, and the run rejects with the same bridged
            // OperationCanceledException as a step check would.
            // A run opened from a body races the opener's `stop` too (`outerStop`): its token is linked
            // to the opener's on the CLR side, but that link reaches this loop through a pool thread
            // and a later job, while the opener's own rejection is already running here — racing it
            // settles the nested run's awaits in the same drain pass, so its semaphores come back
            // inside the opener's unwind and never wait for a later drain.
            const enter = (scope) => {
                const own = cancelled(scope).catch(() => { throwIfCancelled(scope); });
                const outer = outerStop(scope);
                const stop = outer === undefined ? own : Promise.race([own, outer]);
                keepStop(scope, stop);
                return { scope, wait: (value) => Promise.race([value, stop]) };
            };

            // A cancelled Task the loop awaits directly — the semaphore acquisition, a retry delay
            // that lost its race — reaches JS as Jint's own ExecutionCanceledException, a wrapped
            // object with no `clrType`; re-raised through `throwIfCancelled`, a script caller sees the
            // one shape a raced await gives it, the bridged OperationCanceledException. The raw
            // rejection stands when the run is not cancelled (an acquisition landing on a run that
            // merely ended).
            const settle = async (task, scope) => {
                try { return await task; }
                catch (err) { throwIfCancelled(scope); throw err; }
            };

            // One agent, every attempt: the instance semaphore, a fresh AgentContext per attempt, the
            // body, the agent's onError policy. The acquisition is NOT raced: only the Task observes
            // the token, so `release` is never reached while the acquisition is still undecided.
            // The state factory and the onError handler are awaited here, in JS (they may be async).
            // With a handler, a failure goes through it while the semaphore is still held and the
            // context alive (the handler may read ctx; a retry delay waits inside the section): skip
            // and fallback settle here, retry loops after its delay (the finally below releases; the
            // next iteration re-acquires and re-creates the context), anything else rethrows the
            // ORIGINAL error. A cancelled run never consults onError (describeError returns null).
            const runAttempts = async (t, agent, input, bare) => {
                const { scope, wait } = t;
                const body = bodyOf(agent);
                const onError = onErrorOf(agent);
                for (let attempt = 1; ; attempt++) {
                    throwIfCancelled(scope);
                    await settle(acquire(scope, agent), scope);
                    let a = null;
                    try {
                        const seed = stateSeed(agent);
                        const initial = typeof seed === "function" ? await wait(seed()) : seed;
                        a = openAttempt(scope, agent, initial);
                        try {
                            return await wait(bare ? a.ctx.llm.act(input).then(r => r.output) : body(input, a.ctx));
                        } catch (err) {
                            const errCtx = onError === undefined ? null : describeError(scope, agent, err, attempt);
                            if (errCtx === null) throw err;
                            const decision = decideAction(await wait(onError(errCtx, a.ctx)), attempt);
                            if (decision.kind === "return") return decision.value;
                            if (decision.kind !== "retry") throw err;
                            if (decision.delayMs > 0) await settle(wait(delay(scope, decision.delayMs)), scope);
                        }
                    } finally {
                        if (a !== null) closeAttempt(scope, a);
                        release(scope, agent);
                    }
                }
            };

            // onCrewStart(ctx) / onCrewComplete(ctx, result) / onCrewError(ctx, message), awaited here
            // with today's arguments. start and complete race the cancellation; error does not — it
            // runs BECAUSE the run failed, cancellation included, and must be allowed to finish (a
            // CLR root pump bounds it with its grace, JsCrew.RunAsync).
            const crewHook = async (t, which, arg) => {
                const hook = crewHookOf(t.scope, which);
                if (hook === undefined) return;
                const ctx = hookContext(t.scope);
                const p = arg === undefined ? hook(ctx) : hook(ctx, arg);
                await (which === "error" ? p : t.wait(p));
            };

            // The failure path shared by run and runStream: onCrewError sees the displayed message,
            // its own failure is logged, and the ORIGINAL error is what the caller receives.
            const reportFailure = async (t, err) => {
                try { await crewHook(t, "error", displayMessage(err)); }
                catch (hookErr) { logHookFailure(t.scope, "onCrewError", hookErr); }
            };

            // The run itself, as the stream of its agent steps: run drains it, runStream hands it to
            // the script. The generator's return value is the CrewResult. Abandoning the stream
            // (`break` in a `for await`, or `it.return()`) runs the finally — endRun — and nothing
            // else: a run nobody finished consuming is neither completed nor failed, no crew hook fires.
            // `at` is Date.now() (epoch ms): crew.d.ts declares `at: number`.
            async function* steps(scope) {
                const t = enter(scope);
                try {
                    start(scope);
                    throwIfCancelled(scope);
                    await crewHook(t, "start");
                    for (const agent of snapshotAgents(scope)) {
                        throwIfCancelled(scope);
                        yield { type: "agent.start", payload: { name: agent.name }, at: Date.now() };
                        const step = beginAgent(scope, agent);
                        let output = null;
                        try {
                            if (bodyOf(agent) !== undefined) output = await runAttempts(t, agent, undefined);
                        } finally {
                            endAgent(scope, step);
                        }
                        recordResult(scope, step, output);
                        yield { type: "agent.stop", payload: { name: agent.name, output }, at: Date.now() };
                    }
                    const result = finishRun(scope);
                    await crewHook(t, "complete", result);
                    return result;
                } catch (err) {
                    await reportFailure(t, err);
                    throw err;
                } finally {
                    endRun(scope);
                }
            }

            // The run drained to its result. `scope` is a CrewRunScope: constructed by `open` for a
            // script caller, by JsCrew.RunAsync for a CLR caller (runFromHost) — the host keeps the
            // handle so it can abandon the run if the engine itself erupts.
            const runWith = async (scope) => {
                const it = steps(scope);
                for (;;) {
                    const { done, value } = await it.next();
                    if (done) return value;
                }
            };

            const api = {
                run: async (options) => runWith(open("run", options)),
                runFromHost: (scope) => runWith(scope),
                async *runStream(options) { return yield* steps(open("stream", options)); },

                // crew.d.ts: runAgent(agent: string | Agent, input, opts?). The agent runs under its
                // instance semaphore with an AgentContext and its own onError policy (chapter 05); no
                // crew hooks, no result recording, no span, and a budget only from its `budget` and
                // `charge` options (#189, read by `open`). Calling it on the agent whose
                // body is executing throws RecursiveAgentInvocationException (resolveAgent) instead
                // of deadlocking on the semaphore that body already holds.
                async runAgent(agentOrName, input, options) {
                    const scope = open("agent", options);
                    const t = enter(scope);
                    try {
                        start(scope);
                        const agent = resolveAgent(scope, agentOrName);
                        return bodyOf(agent) === undefined ? null : await runAttempts(t, agent, input, options?.bare === true);
                    } finally {
                        endRun(scope);
                    }
                },

                // A child spawned by spawn_agent or ctx.spawnBackground: one permit of the crew-wide
                // concurrency gate, taken before (and as a separate acquisition from) the agent's own
                // instance semaphore, handed back on success, failure and cancellation.
                async runChild(agentOrName, input, options) {
                    const inherited = options.permit != null;
                    const permit = inherited ? options.permit : openPermit();
                    if (!inherited) await gateAcquire(permit, options);
                    try { return await api.runAgent(agentOrName, input, { ...options, permit }); }
                    finally { if (!inherited) gateRelease(permit); }
                },

                // crew.send(id, message) (RT-03): one bare act on the instance's agent, seeded with its kept
                // transcript, as a child under the crew gate with a fresh child budget. The instance is
                // running from `beginSend` (which refuses an unknown id, a running instance and a spawn past
                // the budget) until the act settles.
                async send(id, message) {
                    const begun = beginSend(id);
                    try {
                        const reply = await api.runChild(begun.agent, message, begun);
                        finishInstance(id, true, begun.generation);
                        return reply;
                    } catch (err) {
                        finishInstance(id, false, begun.generation);
                        throw err;
                    }
                },

                // Lifecycle hooks (onAgentStart / onAgentStop): the CLR hands a returned promise here
                // so its rejection is reported once (a CLR log call) and never left as an unobserved
                // rejection. Never awaited, never drained.
                observe: (promise, onRejected) => { Promise.resolve(promise).then(undefined, onRejected); },
            };
            return api;
        }
        """;

    private JsValue? _runModule;

    /// <summary>JS <c>async (options?) =&gt; CrewResult</c>; see the class remarks.</summary>
    public JsValue run => RunModuleInstance.Get("run");

    /// <summary>JS <c>async (agentOrName, input, options?) =&gt; TOut</c>; see the class remarks.</summary>
    public JsValue runAgent => RunModuleInstance.Get("runAgent");

    /// <summary>JS <c>async (agentOrName, input, options?) =&gt; TOut</c>: <see cref="runAgent"/> under the crew-wide concurrency gate.</summary>
    internal JsValue runChild => RunModuleInstance.Get("runChild");

    /// <summary>JS <c>async (id, message) =&gt; string</c>: a follow-up act on the agent instance <c>id</c> (RT-03).</summary>
    public JsValue send => RunModuleInstance.Get("send");

    /// <summary>JS <c>async function* (options?) =&gt; CrewStreamEvent</c>; see the class remarks.</summary>
    public JsValue runStream => RunModuleInstance.Get("runStream");

    private JsValue RunFromHost => RunModuleInstance.Get("runFromHost");

    private JsValue Observe => RunModuleInstance.Get("observe");

    /// <summary>
    /// The module, instantiated once per crew by an <c>Invoke</c> of the factory — legal anywhere on
    /// the engine thread, in a script's prefix and inside a job alike. The factory itself was evaluated
    /// by <see cref="JsTrampolineFactories"/> with the engine at rest: <c>Evaluate</c> drains queued jobs
    /// on its way out, which a mid-statement nested evaluation must not do.
    /// </summary>
    private JsValue RunModuleInstance => _runModule ??= _engine.Invoke(JsTrampolineFactories.CrewRunModule.For(_engine), [BuildRunHelpers()]);

    /// <summary>
    /// The helper record the module destructures. Every synchronous body is bridged — uniformly,
    /// including the ones with no failure path of their own — so a CLR exception is a JavaScript throw
    /// the loop's <c>catch</c> and <c>finally</c> see; the three task-returning helpers reject natively
    /// (a faulted or cancelled task), and nothing could build a bridged Error on a pool thread anyway.
    /// </summary>
    private CrewRunHelpers BuildRunHelpers() => new()
    {
        // A script-opened run is a child of the attempt it was opened from — the innermost attempt open
        // on the engine, whichever crew's (JsEngineAttempts), none at a script's top level: cancelling
        // the outer run cancels it, and it unwinds inside the outer run's own unwind (`outerStop`)
        // instead of keeping its semaphores until some later drain settles it. Best-effort under runs
        // interleaved on one event loop; `{ signal: ctx.signal }` is the explicit form.
        open = (kind, options) => JsHostError.Guard(_engine, () => OpenRunScope(kind, options)),
        start = scope => JsHostError.Guard(_engine, scope.Start),
        endRun = scope => JsHostError.Guard(_engine, scope.End),
        snapshotAgents = scope => JsHostError.Guard(_engine, () =>
        {
            scope.ThrowIfNotRunning();
            return scope.Agents;
        }),
        cancelled = scope => scope.Cancelled,
        outerStop = scope => JsHostError.Guard(_engine, () => scope.Parent?.StopPromise ?? JsValue.Undefined),
        keepStop = (scope, stop) => JsHostError.Guard(_engine, () => { scope.StopPromise = stop; }),
        throwIfCancelled = scope => JsHostError.Guard(_engine, scope.ThrowIfCancelled),
        bodyOf = agent => JsHostError.Guard(_engine, () => Normalize(agent.Builder.BodyFunction)),
        onErrorOf = agent => JsHostError.Guard(_engine, () => Normalize(agent.Builder.OnErrorHandler)),
        stateSeed = agent => JsHostError.Guard(_engine, () => Normalize(agent.Builder.StateFactory)),
        acquire = (scope, agent) => scope.AcquireAsync(agent),
        release = (scope, agent) => JsHostError.Guard(_engine, () => scope.Release(agent)),
        beginAgent = (scope, agent) => JsHostError.Guard(_engine, () => scope.BeginAgent(agent)),
        openAttempt = (scope, agent, initial) => JsHostError.Guard(_engine, () => scope.OpenAttempt(agent, initial)),
        closeAttempt = (scope, attempt) => JsHostError.Guard(_engine, () => scope.CloseAttempt(attempt)),
        endAgent = (scope, step) => JsHostError.Guard(_engine, () => scope.EndAgent(step)),
        describeError = (scope, agent, err, attempt) => JsHostError.Guard(_engine, () => DescribeError(scope, agent, err, attempt)),
        decideAction = (raw, attempt) => JsHostError.Guard(_engine, () => DecideAction(raw, attempt)),
        delay = async (scope, ms) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(ms), scope.Token).ConfigureAwait(false);
            return JsValue.Undefined;
        },
        recordResult = (scope, step, output) => JsHostError.Guard(_engine, () => scope.Record(step, output)),
        finishRun = scope => JsHostError.Guard(_engine, scope.Finish),
        crewHookOf = (scope, which) => JsHostError.Guard(_engine, () => CrewHookOf(scope, which)),
        hookContext = scope => JsHostError.Guard(_engine, () => CrewHookContext(scope)),
        displayMessage = err => JsHostError.Guard(_engine, () => DisplayMessage(err)),
        logHookFailure = (scope, hookName, err) => JsHostError.Guard(_engine,
            () => LogCrewHookFailed(_logger, name, hookName, DisplayMessage(err))),
        resolveAgent = (scope, value) => JsHostError.Guard(_engine, () => ResolveAgent(value, reentranceChecked: scope.ReentranceChecked)),
        openPermit = () => new GatePermit(ConcurrencyGate),
        gateAcquire = (permit, options) => AcquireGateAsync(permit, CrewRunOptions.From(options).Signal),
        gateRelease = permit => JsHostError.Guard(_engine, permit.Close),
        beginSend = id => JsHostError.Guard(_engine, () => BeginSendOptions(id)),
        finishInstance = (id, succeeded, generation) => JsHostError.Guard(_engine, () => Instances.Finish(id, succeeded, generation)),
    };

    /// <summary>
    /// The context of a crew hook: anchored on the first agent, whose tools its <c>ctx.llm.act</c> offers,
    /// so held to that agent's working root and file-system scope (#349) as the agent's own run would be.
    /// </summary>
    private JsExecutionContext CrewHookContext(CrewRunScope scope)
    {
        var anchor = _agents[0];
        var root = ResolveWorkingRoot(anchor, scope.InheritedRoot);
        var fileSystem = ResolveFileSystem(anchor, scope.InheritedFileSystem, root);
        // #500: a crew hook is the crew's code, not the anchor's: a read-only anchor does not hold it.
        return new JsExecutionContext(CreateEnvironment(anchor, scope.Budget, scope.Token, workingRoot: root, fileSystem: fileSystem) with { ReadOnly = false });
    }

    /// <summary>The scope of a script-opened run: <paramref name="options"/> may carry what a spawned or sent child inherits.</summary>
    private CrewRunScope OpenRunScope(string kind, JsValue options)
    {
        var (signal, timeout) = CrewRunOptions.From(options);
        var bag = options is not null && options.IsObject() ? options : null;
        // What a spawned, sent or delegated child inherits comes with its options. A run the script starts
        // itself (crew.run, crew.runAgent, a sub-crew's, from an agent's body) stays inside the
        // file-system scope of the open attempts (#349), read before the scope is built.
        var inherited = bag?.Get("root").ToObject() as InheritedWorkingRoot;
        var inheritedFileSystem = inherited is not null
            ? inherited.FileSystem
            : JsEngineAttempts.FileSystemForCode(_engine, kind switch { "agent" => "crew.runAgent", "stream" => "crew.runStream", _ => "crew.run" },
                "Call ctx.delegate(agent, input) from the agent's body, which hands its own scope down.");
        // A send's run (#508) is never parented to the stopped run of the same instance it replaces.
        var sentInstance = bag?.Get("instance").ToObject() as AgentInstanceRun;
        var parent = sentInstance is not null && bag!.Get("generation").IsNumber()
            ? JsEngineAttempts.InnermostOutside(_engine, sentInstance.Id)
            : JsEngineAttempts.Innermost(_engine);
        var scope = new CrewRunScope(this, ParseKind(kind), signal, timeout, ownedByHost: false,
            CancellationToken.None, parent?.Scope) { IsSend = sentInstance is not null && bag!.Get("generation").IsNumber() };
        // A child spawned by the spawn_agent tool runs under the budget its parent derived for it.
        var budget = bag?.Get("budget") ?? JsValue.Undefined;
        if (budget.ToObject() is Orkeon.Domain.Autonomous.AgentExecutionBudget childBudget)
            scope.Budget = childBudget;
        else if (scope.Kind == CrewRunKind.Agent)
            scope.Budget = ScriptRunBudget(_engine, bag, budget, Clock);
        scope.Permit = bag?.Get("permit").ToObject() as GatePermit;
        scope.Instance = bag?.Get("instance").ToObject() as AgentInstanceRun;
        scope.InheritedRoot = inherited?.Root;
        scope.InheritedFileSystem = inheritedFileSystem;
        var floor = bag?.Get("permissionFloor") ?? JsValue.Undefined;
        scope.PermissionFloor = floor.IsString() ? floor.AsString() : null;
        scope.Lineage = (bag?.Get("lineage").ToObject() as CallerLineage)?.Ids;
        return scope;
    }

    /// <summary>
    /// The budget a script gives <c>crew.runAgent</c> or <c>ctx.delegate</c> (#189): <c>budget</c>, the spec
    /// of <c>crewBuilder().budget({...})</c>, and <c>charge: "crew"</c>, which charges what the run spends to
    /// the budget of the run it is called from as well — the caller's context's for <c>ctx.delegate</c>
    /// (<see cref="CallerBudget"/>); for <c>crew.runAgent</c>, the one budget every open attempt runs under,
    /// refused when they run under several (<see cref="JsEngineAttempts.BudgetToCharge"/>). With the charge
    /// and no <c>budget</c>, the run spends straight from the caller's. Neither: no budget, as before. A
    /// <c>budget</c> with no charge reads <paramref name="clock"/>, the crew's (<see cref="Clock"/>).
    /// </summary>
    private static Orkeon.Domain.Autonomous.AgentExecutionBudget? ScriptRunBudget(Jint.Engine engine, JsValue? bag, JsValue budget, TimeProvider clock)
    {
        Orkeon.Domain.Autonomous.AgentExecutionBudget? charged = null;
        var charge = bag?.Get("charge") ?? JsValue.Undefined;
        if (!charge.IsUndefined() && !charge.IsNull())
        {
            if (!charge.IsString() || !string.Equals(charge.AsString(), "crew", StringComparison.Ordinal))
                throw new InvalidScriptException($"crew.runAgent / ctx.delegate options: charge must be \"crew\"; got {charge}.");
            charged = (bag!.Get("caller").ToObject() is CallerBudget caller ? caller.Budget : JsEngineAttempts.BudgetToCharge(engine))
                ?? throw new InvalidScriptException(
                    "crew.runAgent / ctx.delegate options: charge: \"crew\" charges the budget of the run it is called from, "
                    + "and this call runs under none: give the crew a budget, crewBuilder().budget({...}).");
        }
        if (budget.IsUndefined() || budget.IsNull()) return charged;
        return JsBudgetBridge.FromRunOption(budget, charged, clock) ?? charged;
    }

    /// <summary>Begins the follow-up run of instance <paramref name="id"/>: the options its run is opened with.</summary>
    private Jint.Native.JsObject BeginSendOptions(string id)
    {
        // #508: a recursive send is refused before the instance is marked running, so the refusal changes
        // neither its state nor its sends left.
        if (Instances.AgentOf(id) is { } target)
            ResolveAgent(JsValue.FromObject(_engine, target));
        var begun = Instances.BeginSend(id);
        var options = new Jint.Native.JsObject(_engine);
        options.Set("agent", JsValue.FromObject(_engine, begun.Agent));
        options.Set("signal", JsValue.FromObject(_engine, begun.Signal));
        options.Set("budget", JsValue.FromObject(_engine, begun.Budget));
        options.Set("instance", JsValue.FromObject(_engine, begun.Run));
        options.Set("bare", true);
        options.Set("generation", begun.Generation);
        // Always handed, even empty: what the instance inherited is all it runs under (#349).
        options.Set("root", JsValue.FromObject(_engine, new InheritedWorkingRoot(begun.InheritedRoot, begun.InheritedFileSystem)));
        if (begun.PermissionFloor is { } floor)
            options.Set("permissionFloor", floor);
        return options;
    }

    private static CrewRunKind ParseKind(string kind) => kind switch
    {
        "run" => CrewRunKind.Run,
        "stream" => CrewRunKind.Stream,
        "agent" => CrewRunKind.Agent,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown crew run kind."),
    };

    /// <summary><c>null</c>, JS <c>null</c> and <c>undefined</c> all become <c>undefined</c>, the one absence the loop tests for.</summary>
    private static JsValue Normalize(JsValue? value)
        => value is null || value.IsUndefined() || value.IsNull() ? JsValue.Undefined : value;

    internal static bool HasBody(JsAgent agent) => !Normalize(agent.Builder.BodyFunction).IsUndefined();

    /// <summary>
    /// The <c>err</c> an <c>onError</c> handler receives, or <c>null</c> once the run is cancelled — the
    /// loop then rethrows without consulting the policy. The code maps from the innermost CLR exception,
    /// so a faulted task's <c>AggregateException(ReceiveTimeoutException)</c> reads <c>receive_timeout</c>.
    /// </summary>
    private static JsErrorContext? DescribeError(CrewRunScope scope, JsAgent agent, JsValue err, int attempt)
    {
        if (scope.IsCancelled) return null;
        var inner = ToClrException(err);
        return new JsErrorContext(ErrorCodeMapper.MapToCode(inner), inner.Message, inner, attempt,
            new JsAgentRef(agent.id, agent.name));
    }

    /// <summary>
    /// A bridged Error or a wrapped CLR exception (a faulted task) unwraps to its innermost exception; a
    /// script's own throw becomes an <see cref="InvalidOperationException"/> carrying the JavaScript
    /// error's message, the shape a synchronous body's throw always had.
    /// </summary>
    private static Exception ToClrException(JsValue err)
    {
        if (JsHostError.Unwrap(err) is { } clr)
            return JsExceptionUnwrap.UnwrapToInnermost(clr);
        var thrown = new JavaScriptException(err);
        return new InvalidOperationException(thrown.Message, thrown);
    }

    /// <summary>
    /// The <c>onError</c> decision table: skip returns <c>null</c>, fallback returns its value, retry
    /// re-runs after its delay until <c>max</c> attempts were made, fail — and anything that is not an
    /// <c>ErrorAction</c> — rethrows the original error.
    /// </summary>
    private static ErrorDecision DecideAction(JsValue raw, int attempt)
    {
        var action = raw.ToObject() as JsErrorAction ?? new JsErrorAction(JsErrorActionKind.Fail);
        return action.kind switch
        {
            JsErrorActionKind.Skip => new ErrorDecision("return", JsValue.Null, 0),
            JsErrorActionKind.Fallback => new ErrorDecision("return", action.fallbackValue ?? JsValue.Undefined, 0),
            JsErrorActionKind.Retry when action.max is int max && attempt >= max => new ErrorDecision("rethrow", JsValue.Undefined, 0),
            JsErrorActionKind.Retry => new ErrorDecision("retry", JsValue.Undefined, action.delay?.TotalMilliseconds ?? 0),
            _ => new ErrorDecision("rethrow", JsValue.Undefined, 0),
        };
    }

    /// <summary>
    /// The crew hook the loop awaits, or <c>undefined</c>: none declared, a crew without agents (the
    /// hook context needs an anchor agent), a <c>runAgent</c> scope (no crew hooks there), or a run
    /// that already ended or was abandoned — the chain a host abandoned unwinds under a later drain of
    /// the engine, and its <c>onCrewError</c> must not fire then, in the middle of another run, for a
    /// failure the host already reported.
    /// </summary>
    private JsValue CrewHookOf(CrewRunScope scope, string which)
    {
        if (scope.Kind == CrewRunKind.Agent || _agents.Count == 0 || !scope.IsRunning) return JsValue.Undefined;
        var hook = which switch
        {
            "start" => _onCrewStart,
            "complete" => _onCrewComplete,
            "error" => _onCrewError,
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, "Unknown crew hook."),
        };
        return Normalize(hook);
    }

    /// <summary>
    /// The message <c>onCrewError</c> receives and the hook-failure log carries: the innermost CLR
    /// message of a bridged or wrapped exception, a JavaScript error's <c>message</c>, or the value's
    /// text. A cancelled task rejects with Jint's own <see cref="ExecutionCanceledException"/>; it is
    /// displayed as the cancellation it is, the sentence a bridged <see cref="OperationCanceledException"/> shows.
    /// </summary>
    private static string DisplayMessage(JsValue err)
    {
        if (JsHostError.Unwrap(err) is { } clr)
        {
            return clr is ExecutionCanceledException
                ? new OperationCanceledException().Message
                : JsExceptionUnwrap.UnwrapToInnermost(clr).Message;
        }
        if (err.IsObject())
        {
            var message = err.AsObject().Get("message");
            if (message.IsString()) return message.AsString();
        }
        return err.ToString();
    }

    /// <summary>
    /// <c>runAgent</c>'s target: an <see cref="JsAgent"/> or an agent name, a member of this crew, and not
    /// the agent whose body is executing — chapter 05 forbids re-entrance, and failing loudly beats
    /// waiting on the semaphore that body already holds. The attribution is one crew-wide value, so under
    /// two interleaved runs of one crew this check is best-effort: a false positive is loud, the
    /// alternative is silent. A cancelled attempt is not counted (#508): a stopped instance's body only
    /// unwinds, so a send to it right after <c>crew.stop</c> is not a re-entrance. A send is judged once, before
    /// the instance is marked running: an attempt opened while it waits for the gate does not refuse it later. A spawn
    /// or a delegation is judged by its caller against its own chain (#512, <see cref="CallerLineage"/>): a sibling of
    /// the same agent, started by the same response, is not a recursion.
    /// </summary>
    private JsAgent ResolveAgent(JsValue value, bool reentranceChecked = false)
    {
        var agent = value.ToObject() as JsAgent;
        if (agent is null && value.IsString())
            agent = findByName(value.AsString()) ?? throw new AgentNotInThisCrewException(value.AsString(), name);
        if (agent is null)
            throw new InvalidScriptException("crew.runAgent(agent, input) expects an Agent or an agent name.");
        if (!has(agent))
            throw new AgentNotInThisCrewException(agent.name, name);
        if (!reentranceChecked && string.Equals(LiveAttributedAgentId(), agent.id, StringComparison.Ordinal))
            throw new RecursiveAgentInvocationException(agent.name);
        return agent;
    }

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Crew '{Crew}' hook {Hook} failed: {Reason}")]
    private static partial void LogCrewHookFailed(ILogger logger, string crew, string hook, string reason);
}
#pragma warning restore IDE1006
