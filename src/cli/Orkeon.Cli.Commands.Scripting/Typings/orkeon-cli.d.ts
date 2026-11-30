// Orkeon CLI scripted-commands TypeScript declarations.
// Shipped inside the `orkeon` tool: `orkeon typings` writes this file (and orkeon.d.ts) into
// ./.orkeon/ — run it again after updating the tool.
//
// Reference at the top of each script:
//   /// <reference path="./.orkeon/orkeon-cli.d.ts" />

declare global {
  /**
   * Register a scripted command. Called at module top level — calling it from inside a
   * handler throws (the loader freezes the collector after evaluation).
   */
  function defineCommand<TArgs extends ArgsSchema | undefined = undefined>(
    desc: CommandDescriptor<TArgs>,
  ): void;

  /**
   * Register an asynchronous scripted command. `dispatch` launches and returns
   * the prompt immediately; the optional `completed` is replayed on the engine thread when the
   * agent responds. Called at module top level (same freeze rule as `defineCommand`).
   */
  function defineAsyncCommand<TArgs extends ArgsSchema | undefined = undefined>(
    desc: AsyncCommandDescriptor<TArgs>,
  ): void;
}

/** Descriptor passed to `defineAsyncCommand`. */
export interface AsyncCommandDescriptor<TArgs extends ArgsSchema | undefined = undefined> {
  name: string;
  aliases?: readonly string[];
  /**
   * Group `/help` lists the command under (`^[a-z][a-z0-9-]*$`). When omitted, the name of the folder
   * holding the `*.cmd.ts` (none for a file at the root of the commands mount).
   */
  group?: string;
  description: string;
  /** Typed args spec. When omitted, `dispatch` receives `{ raw: string[] }`. */
  args?: TArgs;
  /**
   * Per-command admission quota: the max number of in-flight instances of THIS command.
   * Omitted ⇒ unbounded (∞). Must be an integer ≥ 1 when present.
   */
  maxConcurrent?: number;
  /**
   * What happens to a line typed while `maxConcurrent` instances run. `"reject"` (the default) refuses it at
   * once: `dispatch` never runs. `"queue"` keeps the line and launches it, in the order typed, when a running
   * instance ends: it has a ticket, is listed as `queued` (`ps`, `commands.list`, the tasks list) and
   * `cancel` drops it (it ends `cancelled` with `dropped: true`, and is no finished task). Its launch writes
   * `Launching queued [t2]: <line>` on the console it was typed on and becomes the prompt turn (Esc interrupts it,
   * not the lines still waiting); a launch that throws or is cancelled writes `Queued [t2] was not launched:
   * <reason>` and leaves `t2` `failed` (or `cancelled`), and the next line still gets its turn. Needs
   * `maxConcurrent`; any other value than `"reject"` or `"queue"` is refused at load time. The queue lives in
   * the session's memory: a line still waiting when the session ends is not launched.
   */
  whenBusy?: "reject" | "queue";
  /**
   * With `whenBusy: "queue"`, the most lines kept waiting (an integer ≥ 1, default 8); a line typed past it
   * is refused. Refused at load time without `whenBusy: "queue"`, or when it is not an integer ≥ 1.
   */
  maxQueued?: number;
  /** Launches the work and returns immediately (do not block). Typically returns `{ ticket }`. */
  dispatch: (args: ParsedArgs<TArgs>, ctx: CommandRuntimeContext) => unknown;
  /**
   * Replayed on the engine thread, under the script's engine lock, when the agent (or the crew of a
   * `runCrewAsync`) responds. It may be `async`: when it returns a promise the drain awaits it before
   * going on (to the next completion, to the next command of the same script), so its whole body,
   * every `await` included, must settle there — a host read (`ctx.services.get(...)`), then a
   * `runCrewAsync`, is the intended use. Work left pending past the promise (a promise not awaited)
   * is not waited for, and a launch it makes is not chained to this command.
   *
   * A rejection, or a throw, does not stop the drain: the console shows
   * `Error in completed('<name>'): <first line of the reason>`, the host log keeps the whole error,
   * and the registry reports a completion failure for the instance (`ReportCompletionFailure`;
   * `orkeon-repl --replay` stops on the line that launched it). The instance keeps its own state
   * (`done` or `failed`), and a launch made before the rejection still runs and drains.
   *
   *   completed: async (result, ctx) => {
   *     // A host service of the application whose method returns a Task, which the script sees as a promise.
   *     const saved = await ctx.services.get("session").save();
   *     ctx.writeLine(`session saved to ${saved}`);
   *     ctx.services.get("script-host").runCrewAsync("next-step", { previous: result.payload });
   *   },
   */
  completed?: (result: CommandResponse, ctx: CommandRuntimeContext) => void | Promise<void>;
}

/**
 * The command-dispatch facade — `ctx.services.get<CommandsFacade>("commands")`.
 * Addresses agents by name; the host routes over `IAgentChannel` and correlates completion.
 */
export interface CommandsFacade {
  /** Dispatch to an agent and return its response (a sync command blocks until it arrives). */
  request(agent: string, intent: string, payload: string): CommandResponse;
  /**
   * Dispatch to an agent in the background; returns a ticket immediately. Its completion drains to the
   * `completed` of the command that posted it. Called from a `completed`, the new instance is one hop deeper
   * in the chain, bounded by `MaxChainDepth` like {@link ScriptHostFacade.runCrewAsync}: at the limit it throws
   * `chain depth 8 reached (MaxChainDepth 8, /<command>)`. `options.state` attaches a value its `completed` receives
   * back as `result.state`, under the rules of {@link CrewLaunchOptions.state}.
   */
  post(agent: string, intent: string, payload: string, options?: PostOptions): string;
  /** List in-flight / recent instances, optionally filtered. */
  list(filter?: CommandInstanceFilter | string): readonly CommandInstanceView[];
  /** Full view for a ticket, or `undefined`. */
  get(ticket: string): CommandInstanceView | undefined;
  /**
   * Request cancellation of an in-flight ticket. An exclusive target stays held until the cancelled work has
   * actually ended: a relaunch is refused until then.
   */
  cancel(ticket: string): boolean;
}

/** Options of {@link CommandsFacade.post}. */
export interface PostOptions {
  /** A JSON value handed back to the instance's `completed` as `result.state`: see {@link CrewLaunchOptions.state}. */
  state?: unknown;
}

/** Agent response — resolved value of `request()` / argument to `completed()`. */
export interface CommandResponse {
  readonly agent: string;
  readonly intent: string;
  readonly success: boolean;
  readonly payload: string;
  /**
   * True when any turn of this request was written to the console in the foreground
   * (`Orkeon:Cli:ConsoleStreaming:Enabled`): skip your own print of `payload`, or the answer shows twice.
   * Background and labelled output report false: streaming off, an agent that did not stream, and a
   * background instance (`post`, `runCrewAsync`), whose turns are written as whole lines prefixed with
   * its ticket (`[t2] `).
   */
  readonly streamed: boolean;
  readonly error?: string;
  /** In `completed`: the ticket of the instance that ended, the one its launch returned. Absent on a `request()` answer. */
  readonly ticket?: string;
  /**
   * In `completed`: the value the launch attached (`runCrewAsync(name, input, { state })`, `commands.post(..., { state })`),
   * parsed again for this call; `undefined` when the launch attached none. A launch chained from a `completed` carries
   * the state it was given, never its parent's. Not the instance's lifecycle state (`CommandInstanceView.state`).
   */
  readonly state?: unknown;
}

/**
 * The lifecycle of an instance. `queued`: a line that waits for a slot of its command's quota
 * (`whenBusy: "queue"`); nothing ran yet. It leaves the registry when its launch is made, or ends `cancelled`
 * (dropped by `cancel`, `dropped: true`), `failed` or `cancelled` (its launch threw or was cancelled).
 */
export type CommandInstanceState = "running" | "done" | "failed" | "cancelled" | "rejected" | "queued";

/** Read filter for `commands.list`. Any omitted field is a wildcard. */
export interface CommandInstanceFilter {
  state?: CommandInstanceState | "all";
  name?: string;
  agent?: string;
}

/** Snapshot of a dispatched command instance. */
export interface CommandInstanceView {
  readonly ticket: string;
  readonly name: string;
  readonly kind: "sync" | "async";
  readonly targetAgent: string;
  readonly intent: string;
  readonly correlationId: string;
  /** The lifecycle state (`running`, `done`, ...), not the value a launch attaches: that one is `result.state` in `completed`. */
  readonly state: CommandInstanceState;
  /** Launched with `{ onMain: true }`: it writes on the main screen and is no task of the list. */
  readonly onMain: boolean;
  /** A waiting line dropped by `cancel` (`state` is `cancelled`): it never ran, and is no finished task of the list. */
  readonly dropped: boolean;
  readonly startedAt: string;
  readonly completedAt?: string;
  readonly elapsedMs: number;
  readonly result?: CommandResponse;
  readonly error?: string;
  readonly progress?: { step?: number; percent?: number; message?: string };
  /** LLM tokens attributed to this instance so far; 0 when none were observed. */
  readonly tokens: number;
}

/** Descriptor passed to `defineCommand`. */
export interface CommandDescriptor<TArgs extends ArgsSchema | undefined = undefined> {
  /** Primary identifier, lowercase kebab-case (`^[a-z][a-z0-9-]*$`). */
  name: string;
  /** Alternate identifiers; must not duplicate `name`. */
  aliases?: readonly string[];
  /**
   * Group `/help` lists the command under (`^[a-z][a-z0-9-]*$`). When omitted, the name of the folder
   * holding the `*.cmd.ts` (none for a file at the root of the commands mount).
   */
  group?: string;
  /** Single-line description (≤ 200 chars, no newline). */
  description: string;
  /** Typed args spec. When omitted, the handler receives `{ raw: string[] }`. */
  args?: TArgs;
  /** Handler invoked when the user types the command. */
  handler: (
    args: ParsedArgs<TArgs>,
    ctx: CommandRuntimeContext,
  ) => Promise<CommandActionResult | void> | CommandActionResult | void;
}

/** Result returned by a handler. Use `ctx.continue()` / `ctx.exit()` to build one. */
export interface CommandActionResult {
  exit?: boolean;
  message?: string;
}

/** Rich runtime context. */
export interface CommandRuntimeContext {
  readonly command: { readonly name: string; readonly rawInput: string };

  readonly log: {
    debug(msg: string, data?: object): void;
    info(msg: string, data?: object): void;
    warn(msg: string, data?: object): void;
    error(msg: string, data?: object): void;
  };

  write(text: string): void;
  writeLine(text: string): void;
  /**
   * Writes a typed block on lines of its own. The split-pane console styles it; any other console
   * shows `text` as plain lines. The caller hands over the source, never a colour.
   */
  writeBlock(spec: { kind: "markdown" | "diff"; text: string }): void;
  /** The console's palette; null on a console without palettes. */
  readonly theme: "dark" | "light" | "none" | null;
  /**
   * Paints the console in a palette, what is already on screen included. Returns false on a console without
   * palettes, which stays as it is. The choice lasts for the session: the start palette is the setting
   * `Orkeon:Cli:Tui:Theme`.
   */
  setTheme(name: "dark" | "light" | "none"): boolean;
  clear(): void;

  /**
   * Asks the operator. On a console with panels (`interactive`) `select` and `confirm` open one, and Esc answers
   * `null` to a `select` and the default to a `confirm`; elsewhere they are numbered lines. A `form` asks its
   * questions together, one tab each, and answers one entry per question, or `null` when left with Esc.
   */
  prompt(spec: FormPromptSpec): Promise<readonly FormPromptAnswer[] | null>;
  prompt(spec: SelectPromptSpec & { detailed: true }): Promise<PromptChoiceAnswer | null>;
  prompt(spec: SelectPromptSpec & { detailed: boolean }): Promise<PromptChoiceAnswer | string | null>;
  prompt(spec: PromptSpec): Promise<PromptResult>;
  /** Whether `prompt` asks a choice with a panel; a replay and a plain console answer false. */
  readonly interactive: boolean;
  progress(spec: { total?: number; label: string }): ProgressHandle;
  table<T extends object>(rows: readonly T[], columns?: readonly (keyof T)[]): void;

  /**
   * Cooperative cancellation token, exposed directly by Jint. Properties are PascalCase
   * (CLR convention preserved through reflection):
   *   if (ctx.signal.IsCancellationRequested) return ctx.continue("cancelled");
   *   ctx.signal.ThrowIfCancellationRequested();
   */
  readonly signal: CommandSignal;

  readonly services: ServiceLocator;

  continue(message?: string): CommandActionResult;
  exit(farewell?: string): CommandActionResult;
}

/** Backing shape — what Jint actually exposes from the underlying CLR CancellationToken. */
export interface CancellationTokenLike {
  readonly IsCancellationRequested: boolean;
  ThrowIfCancellationRequested(): void;
}

/**
 * Documentation alias. The actual runtime object is a CLR `CancellationToken` —
 * write `ctx.signal.IsCancellationRequested`, not `ctx.signal.aborted`.
 */
export type CommandSignal = CancellationTokenLike;

export type PromptSpec =
  | { type: "text"; message: string; default?: string }
  | { type: "confirm"; message: string; default?: boolean }
  | SelectPromptSpec
  | FormPromptSpec
  | { type: "password"; message: string };

/**
 * Several questions asked together: one tab each, then a review before they are submitted. The spec is checked
 * before anything is asked, with the rules of the `human_input` tool's form, and a wrong one throws an error
 * naming `questions[i]`: ids non-blank and unique, a non-blank `prompt`, option labels non-blank and unique
 * (ignoring case), a `multi` question with options, a question without options taking a free answer,
 * `recommended` an integer index of its options, and every field of its declared type.
 *
 * Without panels each question is a numbered line: a number or a label picks an option; for `multi`, items
 * are comma-separated and those naming no option are joined back with ", " into the free answer; an empty
 * line answers the recommended option, or leaves the question unanswered; an invalid line is said so and the
 * question is asked again.
 */
export interface FormPromptSpec {
  type: "form";
  /** A line above the tabs. */
  message?: string;
  questions: readonly FormPromptQuestion[];
  /**
   * False: Esc does not leave the form, which then answers only once submitted. Default: true. A cancelled
   * command (`ctx.signal`) still closes it and the prompt rejects as cancelled.
   */
  cancellable?: boolean;
}

export interface FormPromptQuestion {
  /** What the answer is matched by, unique in the form. */
  id: string;
  /** The tab's label: a word or two. Blank or absent: `Question N`. */
  header?: string;
  /** The question put above the options; required, never blank. */
  prompt: string;
  /** A text set apart under the question. */
  detail?: string;
  /**
   * A string is its label alone; a number is its text. Labels are non-blank and unique ignoring case. None
   * leaves the free answer alone.
   */
  options?: readonly (string | number | { label: string; description?: string })[];
  /** True: several options may be checked. Needs options. */
  multi?: boolean;
  /** Integer index (from 0) of the option recommended, selected on opening and answered by an empty line. */
  recommended?: number;
  /** False: no free answer in place of the options. Default: true. */
  allowOther?: boolean;
}

export interface FormPromptAnswer {
  readonly id: string;
  /** Labels of the options picked, in the order of the options. */
  readonly values: readonly string[];
  /** The free answer typed, when one was. */
  readonly other: string | null;
  /** False when the question was left without an answer. */
  readonly answered: boolean;
}

export interface SelectPromptSpec {
  type: "select";
  message: string;
  /** A string is its own value and label. */
  choices: readonly (string | PromptChoice)[];
  default?: string;
  title?: string;
  description?: string;
  /** The line of keys under the options, in place of the default one. */
  keys?: string;
  /** A value adjusted with the side arrows; read it with `detailed: true`. */
  control?: { label: string; values: readonly string[]; value?: string };
  /** False: Esc does not leave the panel. Default: true. */
  cancellable?: boolean;
  /** True: the answer is a `PromptChoiceAnswer` rather than the value alone. */
  detailed?: boolean;
}

export interface PromptChoice {
  value: string;
  label?: string;
  /** Aligned in a column after the label. */
  description?: string;
  /** Shown only while the option is selected. */
  hint?: string;
  /** The value in force, marked in the list and selected on opening. */
  current?: boolean;
}

export interface PromptChoiceAnswer {
  readonly value: string;
  readonly control: string | null;
}

export type PromptResult = string | boolean | readonly FormPromptAnswer[] | null;

export interface ProgressHandle {
  advance(label?: string): void;
  set(value: number, label?: string): void;
  done(label?: string): void;
}

/** Whitelisted service locator: `get` throws for a key that is not whitelisted. */
export interface ServiceLocator {
  /**
   * Resolve a whitelisted host service. Keys of the default whitelist:
   * - `"fs"` → IFileSystemService, `"tools"` → IBaseTool[],
   *   `"runtime"` → {@link RuntimeInfo} (the version and install channel of the runtime that runs the command);
   * - present only when the host wired them (check with `has`): `"llm"` → ILlmProvider,
   *   `"logger"` → ILogger, `"commands"` → CommandsFacade (agent dispatch),
   *   `"script-host"` → {@link ScriptHostFacade} (run a crew by name),
   *   `"permissions"` → {@link PermissionRulesFacade} (the session's tool-call rules, in `orkeon-repl`),
   *   `"approvals"` → {@link PendingApprovals} (the tool approvals waiting for the operator, read-only, in `orkeon-repl`),
   *   `"session"` → {@link SessionFacade} (save the persisted session now, here or to another file, load a saved one, in `orkeon-repl`),
   *   `"usage"` → {@link SessionUsage} (the session's LLM usage by model and by command, with its cost, read-only),
   *   `"pick"` → {@link PickService} (System One's profile and thinking-level pick, as `ctx.llm.pick`, in a host that runs scripted commands and wires an `ISystemOnePicker` — `orkeon-repl` among the shipped ones; `orkeon run`, `orkeon-host` and `mcp serve --crew` load no scripted command; experimental, ORKEXP008).
   *
   * The host configuration is deliberately not served: it carries API keys and connection
   * strings (SEC-009), so `get("configuration")` throws.
   */
  get(name: "commands"): CommandsFacade;
  get(name: "script-host"): ScriptHostFacade;
  get(name: "permissions"): PermissionRulesFacade;
  get(name: "approvals"): PendingApprovals;
  get(name: "session"): SessionFacade;
  get(name: "runtime"): RuntimeInfo;
  get(name: "usage"): SessionUsage;
  get(name: "pick"): PickService;
  get<T = unknown>(name: string): T;
  has(name: string): boolean;
}

/** A thinking level of a pick. */
export type PickEffortLevel = "low" | "medium" | "high" | "xhigh" | "max";

/** The profile part of a pick: profiles the host declares, cheapest first. */
export interface PickProfileOptions {
  /** Two or more profiles the host declares, each once, none blank nor `"auto"`. Left out: `Orkeon:Decision:Route:Ladder`. */
  readonly ladder?: readonly string[];
  /** The lowest rung the answer may be: a rung of the ladder. A pick under it answers it, reason `"floor"`. */
  readonly floor?: string;
  /** The highest rung the answer may be: a rung of the ladder. A pick above it answers it, reason `"ceiling"`. */
  readonly ceiling?: string;
  /** What stands without a pick: any profile the host declares. Left out: the host's `"default"`. */
  readonly fallback?: string;
}

/** The thinking-level part of a pick: the levels of `Orkeon:Decision:Effort:Levels` between `min` and `max`. */
export interface PickEffortOptions {
  readonly min?: PickEffortLevel;
  readonly max?: PickEffortLevel;
  /** The level that stands without a pick. Left out: `null`, and the profile's own thinking stands. */
  readonly fallback?: PickEffortLevel;
}

/** What a pick asks: a profile, a thinking level, or both (one decision call). */
export interface PickOptions {
  readonly profile?: PickProfileOptions;
  readonly effort?: PickEffortOptions;
}

/** One answer of a pick. */
export interface PickAnswer<TValue, TReason> {
  /** The profile or level to use: the model's pick (held between floor and ceiling), else the fallback. */
  readonly value: TValue;
  readonly reason: TReason;
  /** What the decision model answered, when it answered one of the options; else `null`. */
  readonly picked: string | null;
  /** The probability the answer gave `picked`; else `null`. */
  readonly probability: number | null;
}

/** The answer of a pick: a key for each part asked, the other absent. */
export interface PickResult {
  readonly profile?: PickAnswer<string, "model" | "low-confidence" | "no-answer" | "circuit-off" | "no-ladder" | "floor" | "ceiling">;
  readonly effort?: PickAnswer<PickEffortLevel | null, "model" | "low-confidence" | "no-answer" | "circuit-off" | "single-level">;
}

/**
 * System One's pick for a command — `ctx.services.get("pick")`, present when `ctx.services.has("pick")`.
 * Experimental (ORKEXP008). The contract of `ctx.llm.pick`, with these differences: a refusal is
 * prefixed `services.get("pick").pick { <option> } ...` (not `ctx.llm.pick { <option> } ...`); the call follows
 * the running command's cancellation (`ctx.signal`) by itself; the LLM usage is metered like the command's other
 * LLM calls (a `decision` call, in the session's total); there is no agent role (the decision model reads an empty
 * one). The service is bound to the run that got it: get it inside the handler, never once at module scope (a value
 * kept there follows the first run's cancellation).
 */
export interface PickService {
  pick(request: string, options: PickOptions): Promise<PickResult>;
}

/**
 * The crew-launching facade — `ctx.services.get<ScriptHostFacade>("script-host")`.
 * Runs a `crews/<name>/crew.ork.ts` (which honours `.body()` + `ctx.llm`), passing `input`
 * as the crew's `globalThis.inputs` object.
 */
export interface ScriptHostFacade {
  /**
   * Run the crew and wait for its output (short crews; call from a sync handler). The call
   * blocks and returns the output itself, not a promise: `.then(...)` on it throws a
   * `TypeError`. `await` on it is harmless (it resolves to the same value). In `orkeon-repl`
   * with the permission gate on, a tool call of the crew that needs an approval is asked here,
   * while the call waits, and the time the operator takes to answer does not count in
   * `RunCrewTimeout`. Refused with an `ExclusiveLaunchRefusedException` when the same crew is held by an
   * exclusive `runCrewAsync`.
   */
  runCrew(name: string, input?: Record<string, unknown>): CrewRunOutput;
  /**
   * Post the crew on a pool thread and return a ticket immediately. The completion is drained
   * to a `defineAsyncCommand`'s `completed(result)` (the same ticket cycle as `commands.post`);
   * `result.payload` carries the crew summary. Use for long workflows. It may be called from a
   * `completed` handler: the second crew's completion drains to its own command (the same command
   * name). The chain is bounded by `MaxChainDepth` (default 8, `ScriptCommandsConfiguration.MaxChainDepth`);
   * a deeper call throws `chain depth 8 reached (MaxChainDepth 8, /<command>)`. A driver relaunching
   * itself passes `{ chain: "continue" }` (see {@link CrewLaunchOptions}) to keep the parent's depth.
   */
  runCrewAsync(name: string, input?: Record<string, unknown>, options?: CrewLaunchOptions): string;
  /** The discovered crew names. */
  listCrews(): readonly string[];
}

/** Options of {@link ScriptHostFacade.runCrewAsync}. */
export interface CrewLaunchOptions {
  /**
   * `"continue"`: called from a `completed`, the new instance takes the chain depth of the instance whose
   * `completed` runs instead of that depth plus one, so a driver that relaunches its own work after each
   * cycle (command -> crew -> the same command's `completed` -> crew) is not stopped by `MaxChainDepth`.
   * The parent is always an instance of the same command: a command runs only the `completed` of its own
   * instances, and what that `completed` launches is keyed to it. Outside a `completed` (a `dispatch`, a
   * handler) it changes nothing: the launch takes the depth it takes without it (a first hop is depth 1).
   * Any other value throws.
   */
  chain?: "continue";
  /**
   * `true`: refused while another exclusive launch of the same crew runs — a crew that must not run twice at a
   * time (a review, the writer of a shared store). The check and the launch are one step, so two lines typed in
   * the same tick cannot both pass. The refusal is a throw, before any LLM call, naming the running instance:
   * `crew 'code-review' already running (ticket t2)`. The crew is free again when that instance's work has ended
   * (completed, failed, or stopped after `cancel()`, at its next cooperative checkpoint); a synchronous `runCrew` of
   * the same crew is refused meanwhile. A launch without the option
   * is neither refused nor counted. Boolean or absent: any other value, an explicit `null` included, throws.
   */
  exclusive?: boolean;
  /**
   * `true`: the crew is the conversation itself rather than a task beside it. In the split-pane console what it
   * writes, its calls and its approvals land on the main screen, and the list of tasks leaves it out; `ps` and `get`
   * still report it. Its end line shows only when it failed or its token expired; cancelled on request, it writes no
   * end line and its `completed` does not run. While another `onMain` crew runs, this one is an ordinary task beside
   * it. Boolean or absent: any other value throws.
   */
  onMain?: boolean;
  /**
   * A value the instance's `completed` receives back as `result.state`, beside `result.ticket`: a fact the launcher keeps
   * for its own completion (the mode a turn ran in, the run a batch belongs to), so two instances of one command can be
   * in flight at once. Any JSON value of at most 16 KiB once serialised, kept in memory with the instance and parsed
   * again for each `completed`. A value above the cap, or one JSON cannot hold (a cycle, a function), throws before
   * anything runs. A launch chained from a `completed` carries the state it was given, never its parent's.
   */
  state?: unknown;
}

/**
 * The session's tool-call rules — `ctx.services.get("permissions")`, in `orkeon-repl`. The permission
 * gate reads them before the mode: a deny rule refuses a call in every mode, an allow rule lets it run
 * without asking in every mode but `plan`. A rule covers every call of a tool, or the calls whose
 * argument matches a pattern whole, `*` standing for any run of characters. They last until the REPL
 * exits.
 */
export interface PermissionRulesFacade {
  /**
   * Whether the host registered a permission gate (`Orkeon:Security:PermissionGate:Enabled = true`).
   * False, the gate does not run: the session's rules and the permission modes check nothing, and every
   * tool call runs. A crew reads the same fact as `ctx.llm.permissionGate.enabled`.
   */
  readonly enabled: boolean;
  /** Lets the calls run without asking: `allow("shell_command", "command", "npm test*")`. */
  allow(tool: string, argument?: string, pattern?: string): void;
  /** Refuses the calls in every mode: `deny("shell_command", "command", "git push*")`. */
  deny(tool: string, argument?: string, pattern?: string): void;
  /** Removes every rule. */
  clear(): void;
  /** The rules in force, one line each: `allow shell_command command=npm test*`. */
  list(): readonly string[];
}

/**
 * The tool approvals waiting for the operator — `ctx.services.get("approvals")`, in `orkeon-repl`.
 * Read-only: the operator answers them. Each `list()` reads the questions waiting at that moment.
 */
export interface PendingApprovals {
  /** The approvals waiting, the one the next answer settles first; empty when none waits. */
  list(): readonly PendingApproval[];
}

/**
 * The REPL's persisted session — `ctx.services.get("session")`, in `orkeon-repl` while
 * `Orkeon:Cli:Session:Persist` is on (the REPL's default). Paths are virtual (`/workspace/...`).
 */
export interface SessionFacade {
  /**
   * Writes the session now and resolves to the virtual path written. Without `path`, to its own file —
   * the file and the shape the REPL writes at exit (`<SessionsDirectory>/<project>/last.json`). With
   * `path`, to that virtual file instead, in the same shape, so {@link SessionFacade.load} reads it back.
   * A blank `path` rejects. The session goes on saving to its own file, so archive the current one with
   * `save(path)` before a `load`: the loaded session overwrites the own file at the next save.
   */
  save(path?: string): Promise<string>;
  /**
   * Swaps the conversation buffer and the state bag (with the session's id and title) for those of a
   * file the REPL saved, and resolves to the number of messages loaded: the next turn continues the
   * loaded conversation. The running command instances (`commands.list`) are untouched, and the
   * session goes on saving to its own file (archive the current one first with `save(path)`). A
   * missing file, or one not of the shape the REPL writes, rejects and leaves the session as it was.
   * A load while another command's turn runs is not supported: the last writer wins.
   */
  load(path: string): Promise<number>;
}

/** One tool approval waiting for the operator. */
export interface PendingApproval {
  /** The ticket of the background task that asks (`t1`); null outside a task. */
  readonly taskId: string | null;
  /** The name of the command that runs that task (`dev-batches`); null outside a task. */
  readonly command: string | null;
  /** The tool the call names (`shell_command`). */
  readonly tool: string;
  /** The call's input as the status line shows it: its JSON arguments, cut at 60 characters with `…`. */
  readonly input: string;
}

/**
 * The runtime that runs the command — `ctx.services.get("runtime")`, always present. The version and
 * the channel are the ones `orkeon doctor` prints; `version + "+" + commit` is the full build version.
 */
export interface RuntimeInfo {
  /** The release, build metadata removed (`1.0.0`); `"unknown"` when the host carries none. */
  readonly version: string;
  /** The commit sha the build was made from (the metadata after `+`); null when the version carries none. */
  readonly commit: string | null;
  /**
   * The channel the runtime was installed through: `dotnet-tool`, `deb`, `tarball`, `zip`, `msi`,
   * `homebrew`, `source`…, `"unknown"` when nothing names one (a build tree, an installation older than the marker).
   */
  readonly channel: string;
}

/**
 * The session's LLM usage — `ctx.services.get("usage")`, present when the host keeps a cost manager or
 * command instances (`orkeon-repl`). Read-only. Each `report()` reads the figures of that moment.
 */
export interface SessionUsage {
  /** The session's usage now: its totals, one row per model, one row per command instance. */
  report(): SessionUsageReport;
}

/** The token split every usage row carries. The cache counts are a part of the prompt, the reasoning a part of the completion. */
export interface UsageTokens {
  readonly promptTokens: number;
  readonly completionTokens: number;
  /** Prompt tokens served from the provider's cache; null when no call reported a cache count (not measured, never 0). */
  readonly cacheHitTokens: number | null;
  /** Prompt tokens written to the provider's cache; null when no call reported a cache count (not measured, never 0). */
  readonly cacheWriteTokens: number | null;
  /** Completion tokens spent reasoning (Z.AI, OpenRouter report them); null when no call reported them. */
  readonly reasoningTokens: number | null;
}

/** What {@link SessionUsage.report} returns. */
export interface SessionUsageReport extends UsageTokens {
  /** `promptTokens + completionTokens`. */
  readonly totalTokens: number;
  /** The LLM calls of the session. */
  readonly calls: number;
  /** The calls nobody priced (no vendor charge, no registry price): `cost` counts them as 0, a lower bound while this is not 0. */
  readonly unpricedCalls: number;
  /** The session's cost (USD for the registry's prices); null when no price is known for any call it made. */
  readonly cost: number | null;
  /**
   * One row per model, by name. A call whose provider named no model has no row: the session's totals count it,
   * so they may exceed the sum of these rows.
   */
  readonly byModel: readonly ModelUsageRow[];
  /** One row per command instance the session keeps (a crew run with `runCrewAsync` included), the newest first. */
  readonly byCommand: readonly CommandUsageRow[];
}

/** The usage of one model. */
export interface ModelUsageRow extends UsageTokens {
  /** The model, as the provider named it in its answer. */
  readonly model: string;
  /** The LLM calls of the model. */
  readonly calls: number;
  /** The calls nobody priced: `cost` counts them as 0. */
  readonly unpricedCalls: number;
  /** The model's cost; null when the vendor billed nothing and no price is configured for it. */
  readonly cost: number | null;
}

/** The usage of one command instance. */
export interface CommandUsageRow extends UsageTokens {
  /** The instance's ticket (`t1`). */
  readonly ticket: string;
  /** The command's name. */
  readonly name: string;
  /** The instance's lifecycle state, not the value its launch attached (`result.state` in `completed`). */
  readonly state: CommandInstanceState;
  /** The LLM calls of the instance. */
  readonly calls: number;
  /** The calls nobody priced: `cost` counts them as 0. */
  readonly unpricedCalls: number;
  /** The instance's cost; null while none of its calls was priced. */
  readonly cost: number | null;
}

/** Result of a crew run launched via {@link ScriptHostFacade}. */
export interface CrewRunOutput {
  readonly ok: boolean;
  readonly summary?: string;
  readonly artifacts?: unknown;
  readonly error?: string;
  /**
   * True when any turn of this run was written to the console in the foreground; background and
   * labelled output report false: streaming off, a crew task's lines (`[task] `), and `runCrewAsync`.
   */
  readonly streamed: boolean;
}

// ── Args schema: `args: { who: { type: "string" } }` gives the handler `args.who: string`. ──

export type ArgSpec =
  | { type: "string"; required?: boolean; default?: string; choices?: readonly string[] }
  | { type: "number"; required?: boolean; default?: number; min?: number; max?: number }
  | { type: "boolean"; required?: boolean; default?: boolean }
  | { type: "string[]"; required?: boolean; default?: readonly string[] };

export type ArgsSchema = Readonly<Record<string, ArgSpec>>;

export type ParsedArgs<TArgs> = TArgs extends ArgsSchema
  ? { readonly [K in keyof TArgs]: ResolveArgType<TArgs[K]> }
  : { readonly raw: readonly string[] };

export type ResolveArgType<S> =
  S extends { type: "string" } ? string
  : S extends { type: "number" } ? number
  : S extends { type: "boolean" } ? boolean
  : S extends { type: "string[]" } ? readonly string[]
  : unknown;
