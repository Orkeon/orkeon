// Orkeon Scripting DSL — Agent builder
// Declares Agent, AgentBuilder, the onCommand envelope, and the ErrorAction outcomes an onError handler returns.

declare global {
    interface Agent<TIn = unknown, TOut = unknown> {
        readonly name: string;
        readonly id: string;
        readonly role: string;
    }

    /**
     * A method that refuses its argument, and `build()` missing a field, throws an
     * `InvalidScriptError` the script catches (`try … catch`) — a plain `Error`, its `clrType`
     * `"ArgumentException"`, for a role or goal over the domain's length limit.
     */
    interface AgentBuilder<TIn = unknown, TOut = unknown, TState = unknown> {
        name(value: string): this;
        role(value: string): this;
        goal(value: string): this;
        backstory(value: string): this;
        /**
         * The model this agent runs on: `llm.default_`, `llm.model("…")` or `.with(...)` on
         * either. The provider is the host's — an agent cannot pick another one. A model name or
         * a `{ provider, model }` literal is refused: the runtime used to drop it without a word.
         */
        llm(config: LlmConfig): this;
        /**
         * Forces this agent's output format on the providers that support it. Declarative shape.
         * `"text"` keeps the provider default.
         */
        withResponseFormat(type: ResponseFormatType): this;
        /**
         * Constrains this agent's output to a JSON Schema, on the providers whose API validates
         * one server-side. Implies `json_schema`. `strict` defaults to true. Declarative shape.
         */
        withResponseSchema(name: string, schema: JsonSchema | string, strict?: boolean): this;
        allowDelegation(value: boolean): this;
        /**
         * The turns the agent may take on a task. Default 20 — YAML parity `maxIter:`. Must be 1 or more.
         * When they run out, the agent gets one tool-free turn to answer, and the task, still successful,
         * is flagged `endedOnIterationCap`.
         */
        maxIterations(value: number): this;
        /**
         * Turns the provider's thinking on at this effort. A provider whose field knows fewer levels (three, the
         * default, for Ollama's `think`, Gemini, Azure OpenAI and Mistral; `low` to `xhigh` for OpenAI and Grok; `low`,
         * `medium`, `high` and `max` for Z.ai; all five for Anthropic, OpenRouter, DeepSeek, Kimi, Qwen, Together AI,
         * Hugging Face, MiniMax and Mammouth AI) sends the highest it knows below the one asked, and warns. The model's
         * entry in the capability table narrows the levels further (GLM-5.3 takes `low`, `high` and `max` only).
         * Applies to the agent's `ctx.llm` calls too, unless a call sets its own. `"auto"` (#439) leaves the level to
         * System One, picked at each task's start among the host's levels.
         */
        effort(level: AgentEffort): this;
        /**
         * YAML parity `cache:` — asks the provider's prompt cache to keep the system prompt, the
         * tool definitions and the conversation. Only a provider whose cache is explicit (Anthropic) needs it; the others cache
         * by their own rules and say so in their log when a `ttl` cannot be sent. Wins over the `cache` of
         * the `LlmConfig` given to `.llm(...)` and over the host default `Llm:Cache`; an object that marks
         * nothing cacheable (`cache({})`) turns caching off, the host default included. Applies to the
         * agent's `ctx.llm` calls too.
         * Any other key or value throws. Declarative shape.
         */
        cache(options: LlmCacheOptions): this;
        /**
         * YAML parity `maxRpm:` — the model requests this agent may make per minute, each of its
         * turns on the declarative shape: the request of too many waits its turn, it never fails the
         * task. Bounded too by the host's `RateLimiting:AgentRequestsPerMinute`, the stricter winning.
         * Left out, no limit of its own; must be 1 or more. The procedural shape's `ctx.llm` calls are
         * no agent turns: it applies none, and says so.
         */
        maxRpm(value: number): this;
        /** The agent's execution time limit, in whole seconds. */
        maxExecutionTime(seconds: number): this;
        verbose(value?: boolean): this;
        /**
         * YAML parity `working_root:` (RT-06) — the virtual directory the agent's file and shell tools
         * (`file_*`, `node_*`, `edit_batch`, `shell_command`) stay inside, whether `ctx.llm.act(...)`
         * or the body's code (`ctx.tools`, `tools`) calls them: a relative path resolves under it, a
         * path outside it is refused, a command runs there. An absolute VFS path under a mount, with
         * no `..`; one that is not refuses the agent's run when it starts, never at build. A child
         * started by `spawn_agent` or `ctx.spawnBackground` without a root of its own runs under its
         * parent's, and so does each later `crew.send` to it. Left out, the run is unrooted.
         */
        workingRoot(path: string): this;
        /**
         * YAML parity `filesystem:` (#349) — the only virtual paths the agent's tools may touch, each a
         * path or `{ path, access }` with `access` one of `"ro"`, `"rw"`, `"rwnd"` (left out: the
         * mount's own rights). An entry selects and narrows the mount that holds it, never widens it:
         * a path under no mount, or an access the mount does not grant, refuses the agent's run when it
         * starts, never at build. Every other path is refused on every mount, by the file tools,
         * `list_mounts`, the search and RAG tools and `shell_command` alike. A `.workingRoot(...)` must
         * lie inside it. A child started by `spawn_agent` or `ctx.spawnBackground` runs under its
         * parent's scope, which its own can only narrow. Left out, the run's mounts apply.
         */
        filesystem(entries: ReadonlyArray<string | { path: string; access?: "ro" | "rw" | "rwnd" }>): this;
        /**
         * YAML parity `announce_mounts:` (#348) — whether the agent's declarative turns list its
         * virtual paths (its `.filesystem([...])`, else the run's mounts) and its working root in the
         * system prompt, when it has a file-system tool. On by default. A body places that section itself,
         * from `ctx.fileSystem.prompt`, which is `""` when this is off.
         */
        announceMounts(value: boolean): this;
        concurrency(n: number): this;
        /**
         * Declares that the agent only reads (#500). Every `ctx.llm.act` of its runs is held to
         * `permissionMode: "plan"` whatever mode it asks and whatever mode its spawner holds, and the act
         * loop denies a call its tool does not declare a read for, with or without a permission gate; a
         * `ctx.tools.*` call of its body is refused unless the tool declares a read for that call, and
         * the global `tools` refuses such a call while any read-only agent runs. Its run never starts or
         * adds an agent that is not read-only too (`spawn_agent`, `ctx.spawnBackground`,
         * `ctx.delegate`, `ctx.spawn` refuse it). `spawn_agent` of this agent declares a read, so an act
         * in `plan` can spawn it, and the read-only spawns of one model response run together; one agent
         * still runs one instance at a time, so spawns that should overlap name distinct agents. Procedural shape only: a declarative crew (`globalThis.crew = crew`)
         * holding a read-only agent is refused at load.
         */
        readOnly(): this;
        withState<S>(factory: (() => S) | S): AgentBuilder<TIn, TOut, S>;
        /**
         * Registers built-in tool names resolved by `IToolRegistry` at runtime.
         * Mirror of YAML `tools: [...]` on an agent block. Accepts a single name or
         * an array; tool instances belong to `withAutonomousTool`.
         *
         * @example
         * agentBuilder().tools(["file_read", "count_pattern"])
         */
        tools(names: string | readonly string[]): this;
        /**
         * A `toolBuilder()` tool this agent may call: offered to the model by the declarative
         * shape and by `ctx.llm.act` alike, where its `execute` runs in the script. Built-in tools
         * are named with `tools([...])`; anything that is not a built tool is refused.
         */
        withAutonomousTool(tool: Tool<unknown, unknown>): this;
        withAutonomousTools(tools: readonly Tool<unknown, unknown>[]): this;
        body(fn: (input: TIn, ctx: AgentContext<TState>) => Promise<TOut> | TOut): this;
        onError(handler: (err: ErrorContext, ctx: AgentContext<TState>) => Promise<ErrorAction> | ErrorAction): this;
        onAgentStart(hook: (ctx: AgentContext<TState>) => Promise<void> | void): this;
        onAgentStop(hook: (ctx: AgentContext<TState>) => Promise<void> | void): this;
        /**
         * Declare that this agent answers dispatched CLI commands. With one argument the handler
         * answers any intent; with two, the first is the intent it answers. The handler receives
         * the command envelope and returns the response payload (string) or
         * `{ success?, payload, error? }`. This is the seam a `.cmd.ts` command reaches by name.
         */
        onCommand(handler: (env: AgentCommandEnvelope) => AgentCommandReply): this;
        onCommand(intent: string, handler: (env: AgentCommandEnvelope) => AgentCommandReply): this;
        build(): Agent<TIn, TOut>;
    }

    /** Request envelope handed to an `onCommand` handler. */
    interface AgentCommandEnvelope {
        readonly intent: string;
        readonly payload: string;
        readonly from: string;
        readonly correlationId: string;
    }

    /** What an `onCommand` handler may return: a payload string, an object, or a promise of either. */
    type AgentCommandReply =
        | string
        | { success?: boolean; payload?: string; error?: string }
        | Promise<string | { success?: boolean; payload?: string; error?: string }>;

    // LlmConfig is declared once, in llm.d.ts, as what the `llm.*` factories return. A
    // second copy lived here — mutable where the other is readonly, `model` optional where
    // the other requires it — so the two merged into a global interface TypeScript refuses
    // (TS2687 on all six members, TS2717 on `model`). It also documented a shape the runtime
    // discards: JsCrewConfigurationAdapter.ExtractLlmConfig returns null for anything that is
    // not a JsLlmConfig, so a hand-written `{ provider: "openai", model: "x" }` literal was
    // silently ignored while this declaration promised it worked.

    /** What an `onError` handler receives first; the failed attempt's context comes second. */
    interface ErrorContext {
        /** The normalized code of the failure. */
        readonly code: ErrorCode;
        /** The failure's message (the innermost .NET message for a host error). */
        readonly message: string;
        /** The .NET exception behind the failure; a script's own `throw` arrives wrapped in one. */
        readonly exception: unknown;
        /** 1-based number of the attempt that just failed. */
        readonly attempt: number;
        /** The agent whose body failed. */
        readonly agent: { readonly id: string; readonly name: string };
    }

    // ErrorAction was declared here as a union of plain object literals
    // (`{ kind: "retry"; afterMs?: number }` and friends). The runtime accepts no such
    // thing: the run loop's decideAction helper (JsCrew.Run.cs) converts the handler's
    // return value and keeps it only when it is a JsErrorAction instance, i.e. something the
    // global `ErrorAction` factory produced — anything else becomes `fail()`. A handler
    // written against the old declaration therefore compiled, ran, and silently turned every
    // retry into a failed run. What follows is the surface ErrorActionBinding actually registers.

    /**
     * The outcome an `onError` handler returns. Opaque by design: build one with the global
     * {@link ErrorAction} factory below. A plain object is treated as `ErrorAction.fail()`.
     */
    interface ErrorAction {
        readonly kind: "fail" | "retry" | "skip" | "fallback";
    }

    /** The four outcomes an `onError` handler can return. */
    const ErrorAction: {
        /** Give up and fail the run with the original error. */
        fail(): ErrorAction;
        /** Swallow the error and continue with no output for this agent. */
        skip(): ErrorAction;
        /** Swallow the error and use <paramref name="value" /> as the agent's output. */
        fallback(value: unknown): ErrorAction;
        /**
         * Run the body again. `delay` is milliseconds or a duration string ("250ms", "2s");
         * `max` caps the attempts, and reaching it rethrows the original error. A `delay` that is
         * not a finite number throws an `Error` the script catches.
         */
        retry(options?: { delay?: number | string; max?: number }): ErrorAction;
    };

    function agentBuilder<TIn = unknown, TOut = unknown, TState = unknown>(): AgentBuilder<TIn, TOut, TState>;
}

export { };
