// Orkeon Scripting DSL — Crew builder
// Declares Crew, CrewBuilder, the six process modes, and the result and stream shapes a run produces.

declare global {
    type Process =
        | "sequential"
        | "hierarchical"
        | "parallel"
        | "consensual"
        | "graph"
        | "autonomous";

    interface CrewRunOptions {
        /**
         * A signal obtained from `ctx.signal`. Anything else is ignored: the runner only
         * honours a value that arrives as a .NET CancellationToken.
         */
        signal?: CancellationSignal;
        timeout?: number | string;
        // No `inputs` (GAP-12): it was declared and never read. A procedural script reads the
        // `inputs` global the runner plants from --inputs.
    }

    /**
     * The budget of one delegated run: what `ctx.delegate(agent, input, opts)` takes, and
     * `crew.runAgent` beside its `CrewRunOptions`. Neither key: the run has no budget, as before.
     */
    interface DelegateOptions {
        /**
         * Bounds this run as `crewBuilder().budget(...)` bounds a crew run, with the same keys and
         * values (`wallTime` in seconds, or a duration such as `"5m"`); a spent dimension ends the
         * run with `BudgetExhaustedError`, and a child it spawns (`spawn_agent`, `ctx.spawnBackground`)
         * derives its budget from this one. `spawnedAgents` aside: past it the next spawn alone is
         * refused, not the run. An unknown key, or a count that is not a whole number of
         * 1 or more, is refused when the run opens. A key left out takes the value it has when no
         * budget is named: no wall clock, tool-call, token or `contextTokens` cap, depth 2 and 3 spawns.
         */
        budget?: ExecutionBudget;
        /**
         * `"crew"`: what this run spends (tool calls, tokens, spawns; its wall clock runs with the
         * caller's) counts against the budget of the run it is called from as well, so runs started
         * at once never spend more than the crew's budget; the first budget spent ends the run. A call
         * this run's own budget refuses is not charged; a child it spawns is charged too, allowed no more
         * than what both budgets have left. Without `budget`, the run spends straight from the caller's.
         * Refused when the caller runs under no budget. `ctx.delegate` charges its own context's budget;
         * `crew.runAgent`, the one budget every open agent body runs under, and is refused when bodies
         * under different budgets are open (call `ctx.delegate` from the body instead).
         */
        charge?: "crew";
    }

    /** `crew.runAgent`'s options: `crew.run` and `crew.runStream` ignore `budget` and `charge`, a crew run spends the crew's `budget(...)`. */
    interface RunAgentOptions extends CrewRunOptions, DelegateOptions { }

    /**
     * What `crew.run()` resolves to: exactly what the runtime serves (GAP-27). No `artifacts`:
     * it was declared and always empty, so `result.artifacts.get("x")` compiled and threw.
     */
    interface CrewResult {
        /**
         * The last agent output that was not `null` (a body returning `undefined` gives `null`),
         * as the body returned it — the same value as its `tasks[i].output`, an object staying an
         * object, `false`, `0` and `""` counting; `""` when every output was `null`.
         */
        readonly output: unknown;
        /** One entry per agent run, in the order they ran. */
        readonly tasks: readonly TaskResult[];
    }

    interface TaskResult {
        /** The agent's name. */
        readonly name: string;
        /** What the agent's body returned (`null` for `undefined` or a skipped body). */
        readonly output: unknown;
        /** Wall time of the agent's run, every attempt included. */
        readonly durationMs: number;
    }

    interface Crew {
        readonly name: string;
        /** The members, in the order they joined. */
        readonly agents: readonly Agent<unknown, unknown>[];
        run(opts?: CrewRunOptions): Promise<CrewResult>;
        runAgent<TIn, TOut>(agent: string | Agent<TIn, TOut>, input: TIn, opts?: RunAgentOptions): Promise<TOut>;
        runStream(opts?: CrewRunOptions): AsyncIterable<CrewStreamEvent>;
        add(agent: Agent<unknown, unknown>): void;
        remove(agent: Agent<unknown, unknown> | string): void;
        has(agent: Agent<unknown, unknown> | string): boolean;
        findByName(name: string): Agent<unknown, unknown> | undefined;
        findById(id: string): Agent<unknown, unknown> | undefined;
        findByRole(role: string): readonly Agent<unknown, unknown>[];
        /** The kept agent instances (background tickets and `spawn_agent` calls), oldest first. */
        instances(): { readonly id: string; readonly agent: string; readonly state: "running" | "completed" | "failed" | "stopped" }[];
        /**
         * One more bare act on the instance's agent, seeded with its kept transcript; resolves to the reply
         * text. Refused for an unknown or evicted id, a running instance, a spawn past the budget
         * (`BudgetExhaustedError`, `dimension: "spawnedAgents"`), and a send from a running body of the
         * same agent (`RecursiveAgentInvocationError`, refused before the instance changes state or spends
         * a send).
         */
        send(id: string, message: string): Promise<string>;
        /**
         * Cancels a running instance at once; `false` when none runs under `id`. A background child
         * (`ctx.spawnBackground`) it stops posts nothing to the next act. A `send` to the stopped instance
         * may follow at once: it runs once the stopped run has let go of the agent, and the stopped run's
         * end never changes the new run's state.
         */
        stop(id: string): boolean;
    }

    /**
     * One step of `crew.runStream()`: the procedural shape runs agents, not tasks or a graph,
     * so these are the only two events it emits. `payload` is `{ name }` on start and
     * `{ name, output }` on stop; `at` is epoch milliseconds.
     */
    interface CrewStreamEvent {
        readonly type: "agent.start" | "agent.stop";
        readonly payload: { readonly name: string; readonly output?: unknown };
        readonly at: number;
    }

    /**
     * A method that refuses its argument, and `build()` refusing the crew (two agents of one name:
     * a `DuplicateAgentNameError`), throws an error the script catches (`try … catch`), an
     * `InvalidScriptError` otherwise.
     */
    interface CrewBuilder {
        name(value: string): this;
        /** The crew goal; when omitted, one is synthesized from the name. */
        goal(value: string): this;
        /**
         * `process("graph")` runs the crew on the domain's graph strategy — a
         * retry-and-route topology with a circuit breaker, tuned by `GraphConfig`,
         * not a topology the script draws. To author your own nodes and edges, build a
         * `stateGraph({...})` and call `.run()` on it from an agent `.body()`.
         */
        process(value: Process): this;
        /** A built agent (`agentBuilder()…build()`); a builder callback is refused. */
        withAgent(agent: Agent<unknown, unknown>): this;
        withAgents(agents: readonly Agent<unknown, unknown>[]): this;
        /** A built task (`taskBuilder()…build()`); a builder callback is refused. */
        withTask(task: Task<unknown, unknown>): this;
        withTasks(tasks: readonly Task<unknown, unknown>[]): this;
        /**
         * The crew's manager, one of its agents — YAML `managerAgent:`. `process("hierarchical")`
         * requires one: it assigns each task and reviews its output, on its own `.llm(...)`.
         * `process("consensual")` may have one: it arbitrates the vote when the host's fallback is
         * `ManagerDecision`. Neither runs a task. The four other processes have no manager agent:
         * the crew is refused when it is loaded.
         */
        manager(agent: Agent<unknown, unknown>): this;
        /**
         * The crew's budget. Declarative shape: YAML `budget:`, spent by `process("autonomous")`
         * alone; another process is refused when the run adapts the crew, as YAML and `CrewBuilder`
         * refuse it, and so is a limit that is not 1 or more (zero, a negative or fractional count,
         * an unreadable `wallTime`). A key left out takes its default: no token cap, no wall time,
         * 50 tool calls (tasks handed out), 4 delegations, 10 spawns.
         * Procedural shape: bounds `await crew.run()`, which is refused, before its first agent, for a limit
         * that is not 1 or more (as the `budget` option of `crew.runAgent` is). A key left out takes the value
         * it has when no budget is named: no wall clock, tool-call, token or `contextTokens` cap, depth 2 and
         * 3 spawns.
         */
        budget(opts: ExecutionBudget): this;
        verbose(value?: boolean): this;
        /**
         * YAML parity `memory: true` — the crew remembers: each run stores the result of its tasks
         * and recalls the closest ones before each task, in the host's default memory store, under
         * the crew's name. Off by default. Not `ctx.memory.*`, the scoped key/value stores of a run.
         */
        memory(value?: boolean): this;
        /**
         * YAML parity `planning: true` — before the first task, a planner writes a step-by-step
         * plan for each task, which the task reads in its prompt, in every process. The plan
         * changes neither the order of the tasks nor who runs them. On the host's default LLM
         * profile; skipped, with a warning, on the echo provider. Off by default.
         */
        planning(value?: boolean): this;
        /**
         * YAML parity `maxRpm:` — the model requests the crew may make per minute on the declarative
         * shape, all its agents and its manager together, parallel waves included: the request of too
         * many waits its turn. Left out, no limit of its own; must be 1 or more. The procedural shape
         * applies none, and says so.
         */
        maxRpm(value: number): this;
        /**
         * YAML parity `decision: { mode }` — whether the crew needs System One. `none` never asks it (no decision
         * task, no `system_one_decide`, no decision profile); `optional` runs with it or without it, each decision
         * task declaring a `without` relay; `required` is refused before its first task when the decision circuit
         * is off (`--no-decision`, `Orkeon:Decision:Enabled=false`, no model). Left out, the crew behaves as before.
         * Declarative shape only: the procedural `await crew.run()` neither applies nor warns about the mode.
         */
        decision(spec: { mode: "none" | "optional" | "required" }): this;
        /**
         * The most children (`ctx.spawnBackground`, the `spawn_agent` tool) the crew runs at once.
         * Default 4; must be 1 or more.
         */
        concurrency(n: number): this;
        /** The most agent instances (`crew.instances()`) the crew keeps. Default 32; the oldest ended one goes first. */
        maxInstances(n: number): this;
        onCrewStart(hook: (ctx: ExecutionContext) => Promise<void> | void): this;
        onCrewComplete(hook: (ctx: ExecutionContext, result: CrewResult) => Promise<void> | void): this;
        /** `message` is the displayed message of the failure — the innermost CLR message, or a script error's own. */
        onCrewError(hook: (ctx: ExecutionContext, message: string) => Promise<void> | void): this;
        build(): Crew;
    }

    interface ExecutionBudget {
        readonly toolCalls?: number;
        readonly delegationDepth?: number;
        readonly wallTime?: number | string;
        /**
         * The most tokens the run may spend, as a running sum: the prompt plus the completion of
         * every LLM call. Each call resends its whole context, so the context is counted again on
         * each call, and a turn of n calls pays it about n times: this bounds neither the size of
         * the conversation nor what a provider bills with its cache. When the sum reaches the limit,
         * no further tool runs: `ctx.llm.act` makes one last call that may call no tool (a tool call
         * it returns is never run) and resolves with `budgetExhausted: true`;
         * the error says what it counted, `Token budget exhausted: <sum> tokens sent and received
         * over <n> calls (limit <limit>)`. Measure: the sum of every call's prompt and completion.
         */
        readonly tokens?: number;
        /**
         * The most tokens the run may spend with its context counted once (#224): each call's
         * completion, plus the lesser of the part of its prompt the provider's cache did not serve
         * and what the prompt grew by since the same conversation's previous call (each
         * `ctx.llm.act` is its own conversation, its first call counting its prompt less its cache
         * hit). A turn of n calls on a context of c tokens spends about c plus its completions, not
         * n times c. A call whose provider reports no prompt and completion counts whole, as for `tokens`.
         * Set alone, it leaves `tokens` uncapped; set both, the first spent ends the run. Its end is
         * that of `tokens`: `ctx.llm.act` wraps up with `budgetExhausted: true`, the error's
         * `dimension` is `"tokens"`, and its message starts the same, `Token budget exhausted: <n>
         * context tokens (...) over <n> calls (limit <limit> contextTokens)`. Not for a declarative
         * `process("autonomous")` crew, which counts the tokens of each finished task: refused there.
         */
        readonly contextTokens?: number;
        /**
         * Sub-agents the run may spawn. Spending it never ends an act by itself: the next spawn alone
         * is refused. `spawn_agent` returns a tool error the model reads, and the act goes on with the
         * reports it holds; `ctx.spawnBackground` throws, and `crew.send` rejects with,
         * `BudgetExhaustedError` (`dimension: "spawnedAgents"`), which ends the run only if uncaught.
         * Counted per spawner: without a budget each agent run may spawn 3; with a `crewBuilder().budget(...)`,
         * the crew run's top-level bodies share this count (a `ctx.delegate`/`runAgent` budget is that run's
         * own), and a child's allowance is what its spawner had left.
         */
        readonly spawnedAgents?: number;
    }

    function crewBuilder(): CrewBuilder;
}

export { };
