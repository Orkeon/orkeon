using Orkeon.Application.Runs;
using Orkeon.Constants.Cli;
using Orkeon.Constants.FileSystem;
using System.Text.Json;
using CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Crew;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.EventHub;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.Tools;
using Orkeon.Hosting;
using Orkeon.Infrastructure.DependencyInjection;
using Orkeon.Rag.Onnx.DependencyInjection;
using Orkeon.Scripting.Configuration;
using Orkeon.Scripting.Internal;
using Orkeon.Scripting.Toolchain;

namespace Orkeon.Scripting.Cli.Commands;

/// <summary>Parsed CLI options for the <c>run</c> verb.</summary>
internal sealed class RunCommandOptions : CliOptions
{
    /// <summary>
    /// Path to the crew definition: a script (.ork.ts/.js), a YAML crew (.yaml/.yml), or a
    /// directory holding a multi-file YAML crew (config.yaml + agents/ + tasks/).
    /// </summary>
    [Value(0, Required = false,
        HelpText = "Path to the crew definition: .ork.ts/.js (Scripting DSL), .yaml/.yml (YAML crew), " +
                   "or a directory holding a multi-file YAML crew (config.yaml + agents/ + tasks/). " +
                   "Required unless --list-tools.")]
    public string ScriptPath { get; set; } = string.Empty;

        /// <summary>Path to appsettings.json (provides Llm section + RaggableTree).</summary>
        [Option('s', "settings", Required = false,
            HelpText = "Path to appsettings.json (defaults to same dir as script).")]
        public string? SettingsPath { get; set; }

        /// <summary>
        /// Mount strings in Docker-style format. Several go space-separated after ONE flag —
        /// the parser answers RepeatedOptionError to a repeated option (OptionGrammarTests).
        /// </summary>
        [Option('m', "mount", Required = false,
            HelpText = "File system mount(s) in Docker-style format: <physical>:<virtual>:<rights>[;sub:rights]. "
                       + "Several mounts go space-separated after ONE --mount (the flag cannot be repeated).")]
        public IEnumerable<string> Mounts { get; set; } = [];

        /// <summary>
        /// Ids of the settings mounts to use for this run, when several entries declare one
        /// virtual root (VFS-90). Several go space-separated after ONE flag, like <c>--mount</c>.
        /// </summary>
        [Option(RunOptionNames.MountId, Required = false,
            HelpText = "Id(s) of the settings mount to use when several entries declare one virtual root "
                       + "(the <ulid>| prefix of an entry in appsettings.json). "
                       + "Several ids go space-separated after ONE --mount-id (the flag cannot be repeated).")]
        public IEnumerable<string> MountIds { get; set; } = [];

        /// <summary>Allow mounts whose base path is outside the cwd.</summary>
        [Option(RunOptionNames.AllowExternalMounts, Required = false, Default = false,
            HelpText = "Allow mounts from directories outside the workspace root. Mount base paths are added to the security whitelist. " +
                       "Can also be enabled for every invocation via ORKEON_ALLOW_EXTERNAL_MOUNTS=1.")]
        public bool AllowExternalMounts { get; set; }

        /// <summary>
        /// Effective opt-in: the <c>--allow-external-mounts</c> flag OR the
        /// <c>ORKEON_ALLOW_EXTERNAL_MOUNTS</c> environment variable (see <see cref="RunnerEnvironment"/>).
        /// </summary>
        internal bool EffectiveAllowExternalMounts
            => AllowExternalMounts || RunnerEnvironment.AllowExternalMounts;

        /// <summary>
        /// The host LLM profile the run takes as its default: <c>Llm:Profiles:&lt;id&gt;</c>
        /// becomes the <c>Llm</c> section for this run, whole. Null keeps the settings' default.
        /// </summary>
        [Option(RunOptionNames.LlmProfile, Required = false, Default = null,
            HelpText = "Run on the host LLM profile <id> (Llm:Profiles:<id> in the settings) as this run's default: "
                       + "the Llm section becomes that profile, whole, for every call that names no profile of its own. "
                       + "An id the settings do not define is refused, listing the ones they do.")]
        public string? LlmProfile { get; set; }

        /// <summary>A JSONL responses file the run answers every LLM call from, offline.</summary>
        [Option(RunOptionNames.LlmMock, Required = false, Default = null,
            HelpText = "Answer every LLM call from this JSONL file instead of a model, offline and deterministic: "
                       + "one {\"match\", \"regex\"?, \"content\", \"toolCalls\"?} object per line, the first line that matches "
                       + "the prompt wins. Every LLM profile of the run becomes Provider: mock reading this file. "
                       + "The file's folder is mounted read-only at /llm-mock.")]
        public string? LlmMock { get; set; }

        /// <summary>A JSONL cassette the run writes every LLM call and its answer to.</summary>
        [Option(RunOptionNames.LlmRecord, Required = false, Default = null,
            HelpText = "Record every LLM call of the run, with its answer, in this JSONL cassette (API keys and "
                       + "authorization headers are redacted). The file's folder is mounted read-write at /llm-cassette. "
                       + "Exclusive with --llm-replay and --llm-mock.")]
        public string? LlmRecord { get; set; }

        /// <summary>A JSONL cassette the run answers every LLM call from, with no network.</summary>
        [Option(RunOptionNames.LlmReplay, Required = false, Default = null,
            HelpText = "Answer every LLM call of the run from this cassette, recorded by --llm-record, with no network: "
                       + "a call the cassette does not hold fails with a replay miss. The file's folder is mounted "
                       + "read-only at /llm-cassette. Exclusive with --llm-record and --llm-mock.")]
        public string? LlmReplay { get; set; }

        /// <summary>Binds the global <c>test</c> namespace in a script.</summary>
        [Option(RunOptionNames.Test, Required = false, Default = false,
            HelpText = "Bind the global `test` (test.mockLlm, test.mockTool, test.assertLlmCalled...) in a script. "
                       + "An expectation of test.mockLlm answers before the configured LLM; without --test there is no `test`.")]
        public bool Test { get; set; }

        /// <summary>Switches the decision circuit off for this run, whatever the configuration says.</summary>
        [Option(RunOptionNames.NoDecision, Required = false, Default = false,
            HelpText = "Switch the decision circuit off for this run, even when Orkeon:Decision:Enabled is true: "
                       + "no call reaches the decision model. A crew with decision.mode: required is refused before its first "
                       + "task (exit 69); with optional, each decision task is answered by its without: relay; with none or no "
                       + "mode, decision tasks answer from their fallback. system_one_decide "
                       + "is withheld, decision profiles route to their fallback without escalation, a fail-closed LLM "
                       + "judge refuses to start and a fail-open one is left out, the decision reranker keeps the "
                       + "retrieval order, an agent with skills auto carries its fallback skills, llm.profile: auto runs on "
                       + "the host's default profile, thinking effort: auto and enabled: auto run with the thinking the agent "
                       + "would have had without auto, and tool-result pruning prunes nothing. See docs/architecture/decision-models.md.")]
        public bool NoDecision { get; set; }

        /// <summary>Verbosity level 0-2 (aligned with YAML runner).</summary>
        [Option('v', "verbose", Required = false, Default = 0,
            HelpText = "Verbosity level: 0=quiet, 1=LLM & tool exchanges, 2=full debug.")]
        public int Verbose { get; set; }

        /// <summary>Enable LLM exchange logging to JSONL files.</summary>
        [Option(RunOptionNames.LlmLog, Required = false, Default = false,
            HelpText = "Enable LLM exchange logging (writes JSONL to ./llm-logs unless --llm-log-path overrides).")]
        public bool LlmLogEnabled { get; set; }

        /// <summary>Custom directory for LLM exchange logs (implies --llm-log).</summary>
        [Option(RunOptionNames.LlmLogPath, Required = false, Default = null,
            HelpText = "Directory for LLM exchange log files (.jsonl). Implies --llm-log.")]
        public string? LlmLogPath { get; set; }

        /// <summary>Inline JSON inputs forwarded to the script (assigned as global <c>inputs</c>).</summary>
        [Option(RunOptionNames.Inputs, HelpText = "Inline JSON inputs forwarded as a global `inputs` variable.")]
        public string? InputsJson { get; set; }

        /// <summary>Path to a JSON file holding the inputs.</summary>
        [Option(RunOptionNames.InputsFile, HelpText = "Path to a JSON file holding the inputs.")]
        public string? InputsFilePath { get; set; }

        /// <summary>
        /// Override the Jint memory limit for this run. Useful when a script
        /// bundles large knowledge corpora or large prompt fixtures and the
        /// default ceiling is too tight. Set to 0 to disable the limit
        /// (use with care — runaway scripts will then OOM the host).
        /// </summary>
        [Option(RunOptionNames.MemoryLimitMb, Required = false,
            HelpText = "Jint memory limit in megabytes for this run (overrides appsettings). Set 0 to disable; default comes from Orkeon:Scripting:Limits:MemoryLimitBytes.")]
        public long? MemoryLimitMb { get; set; }

        /// <summary>
        /// Repeatable <c>KEY=VALUE</c> variables forwarded to <c>CrewInput</c> — YAML crews only.
        /// Mirrors the standard runner's <c>-V/--var</c>; ignored on the script (.ork.ts) path,
        /// which receives structured inputs via <c>--inputs</c>/<c>--inputs-file</c> instead.
        /// </summary>
        [Option('V', "var", Required = false,
            HelpText = "Variable for a YAML crew's CrewInput (KEY=VALUE). Several variables go space-separated "
                       + "after ONE --var (the flag cannot be repeated). Used by task templates: {KEY} → VALUE. "
                       + "Ignored for .ork.ts scripts.")]
        public IEnumerable<string> Variables { get; set; } = [];

        /// <summary>Initial context string passed to <c>CrewInput</c> — YAML crews only.</summary>
        [Option(RunOptionNames.InitialContext, Required = false, Default = null,
            HelpText = "Initial context string passed to a YAML crew's CrewInput. Ignored for .ork.ts scripts.")]
        public string? InitialContext { get; set; }

        /// <summary>
        /// Emits the versioned event protocol on stdout instead of plain text (BUS-02).
        /// The value is accepted for the spec's spelling (<c>--events jsonl</c>) and for
        /// forward compatibility; <c>jsonl</c> is the only stream format there is.
        /// </summary>
        [Option(RunOptionNames.Events, Required = false, Default = null,
            HelpText = "Emit the versioned JSONL event protocol on stdout (task progress, cost, " +
                       "run outcome) instead of plain text. This is how a client drives a run.")]
        public string? Events { get; set; }

        /// <summary>
        /// Includes token-by-token <c>llm.delta</c> events in the stream. Opt-in: a delta per
        /// token saturates both the pipe and any UI reading it.
        /// </summary>
        [Option(RunOptionNames.Stream, Required = false, Default = false,
            HelpText = "With --events, also emit llm.delta events token by token. Verbose by " +
                       "nature: off unless asked for.")]
        public bool Stream { get; set; }

        /// <summary>
        /// The name the observing process answers to, as it appears in <c>client://{name}</c>.
        /// Agents post to that address to reach it, and a crew authorizes the exchange by
        /// declaring <c>to: "client:{name}"</c> in its <c>links:</c> block. <see cref="DefaultClient"/>
        /// when none is given.
        /// </summary>
        [Option(RunOptionNames.Client, Required = false, Default = DefaultClient,
            HelpText = "With --events, the name of the observing peer on the hub (client://<name>). " +
                       "Agents can post and send to that address; a crew's links: block authorizes it.")]
        public string Client { get; set; } = DefaultClient;

        /// <summary>The observing peer's name when <c>--client</c> gives none: <c>client://client</c>.</summary>
        internal const string DefaultClient = "client";

        /// <summary>Whether the run must emit the event protocol.</summary>
        internal bool EmitsEvents => Events is not null;

        /// <summary>
        /// Dry-run: build the host and load the crew (strict tool resolution) without probing the
        /// LLM endpoint or running a kickoff. Mirrors the standard runner's <c>--validate</c>.
        /// </summary>
        [Option(RunOptionNames.Validate, Required = false, Default = false,
            HelpText = "Dry-run: resolve settings, build the host and load the crew (strict tool " +
                       "resolution) WITHOUT probing the LLM endpoint or running a kickoff. Prints " +
                       "'VALIDATION OK/FAILED: <config> ...' and exits 0 (ok) or non-zero (failed).")]
        public bool Validate { get; set; }

        [Option(RunOptionNames.Resume, Required = false, Default = null,
            HelpText = "Resume the checkpointed run <id> of this crew, or 'latest' for its most recent unfinished run: " +
                       "the tasks it had completed are not run again. Needs Orkeon:Checkpointing:Enabled; " +
                       "refused with --validate. With --events, name the run id (latest is refused).")]
        public string? Resume { get; set; }

        [Option(RunOptionNames.Input, Required = false, Default = null,
            HelpText = "The answer to the question the resumed run stopped on (the run exited 75): only with --resume. " +
                       "The task that asked is replayed and finds the answer; the tasks already done are not run again.")]
        public string? Input { get; set; }

        /// <summary>
        /// Build the host and print the sorted runtime tool registry (one name per line), then exit.
        /// Mirrors the standard runner's <c>--list-tools</c>; no crew is loaded, so the crew path
        /// is not required.
        /// </summary>
        [Option(RunOptionNames.ListTools, Required = false, Default = false,
            HelpText = "Build the host and print the sorted list of registered tool names (one per " +
                       "line) to stdout, then exit 0. No crew is loaded, so the crew path is not " +
                       "required.")]
        public bool ListTools { get; set; }

        /// <summary>Computed log path or null when logging is disabled.</summary>
        internal string? ResolvedLlmLogPath
        {
            get => RunnerLlmLog.ResolvePath(LlmLogEnabled, LlmLogPath);
        }

        /// <summary>
        /// Test seam: services registered last on a procedural script's host, so a hand-written
        /// double — a counting rate limiter — is the one the host resolves.
        /// </summary>
        internal Action<Microsoft.Extensions.Hosting.HostBuilderContext, IServiceCollection>? ConfigureTestServices { get; set; }

        /// <summary>The folder <c>./.orkeon/state</c> is resolved against: null, the process's working directory. Set by tests.</summary>
        internal string? WorkingDirectory { get; set; }
}

/// <summary>
/// <c>orkeon run &lt;crew.ork.ts | crew.yaml | crew-dir/&gt;</c> — runs a crew definition and emits
/// its result on stdout. A directory target is classified by its layout
/// (<see cref="CrewDirectoryLayout"/>); everything else dispatches by file extension:
/// <list type="bullet">
///   <item><description>a directory holding a multi-file YAML crew (<c>config.yaml</c> +
///   <c>agents/</c> + <c>tasks/</c>, or the flat <c>crew.yaml</c>/<c>agents.yaml</c>/<c>tasks.yaml</c>
///   triplet) → the shared one-shot YAML runner, same as a single YAML file.</description></item>
///   <item><description><c>.yaml</c>/<c>.yml</c> → the shared one-shot YAML runner
///   (<see cref="RunnerExecution.RunOneShotAsync"/>), identical to the standalone
///   standard runner — loads the crew, kicks it off, prints the crew output.</description></item>
///   <item><description><c>.ork.ts</c>/<c>.js</c> → the scripting host (esbuild + Jint),
///   which evaluates the script and emits its <c>result</c> value as JSON.</description></item>
/// </list>
/// Both paths share the same host bootstrap surface: <c>--settings</c>, <c>--mount</c>,
/// <c>--allow-external-mounts</c>, <c>--llm-profile</c>, <c>--llm-log[-path]</c>, <c>--verbose</c>.
/// </summary>
internal static partial class RunCommand
{
    /// <summary>Concrete <see cref="RunnerOptionsBase"/> built from <see cref="RunCommandOptions"/> for the YAML path.</summary>
    private sealed class YamlRunnerOptions : RunnerOptionsBase;

    /// <summary>Serialization options for the primary result payload (relaxed escaping).</summary>
    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Serialization options for the ToString() fallback payload.</summary>
    private static readonly JsonSerializerOptions FallbackJsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>Loads the script and executes it; returns the CLI exit code.</summary>
    public static Task<int> ExecuteAsync(IRunnerConsole console, RunCommandOptions options)
    {
        // Validate eagerly (synchronously) so a null argument surfaces at the call
        // site rather than being captured inside the returned Task (S4457).
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);
        return ExecuteCoreAsync(console, options);
    }

    private static async Task<int> ExecuteCoreAsync(IRunnerConsole console, RunCommandOptions options)
    {
        var rejected = await ValidateStreamingOptionsAsync(console, options).ConfigureAwait(false);
        if (rejected is not null)
            return rejected.Value;

        var routed = await TryRouteToSharedRunnerAsync(console, options).ConfigureAwait(false);
        if (routed is not null)
            return routed.Value;

        return await RunProceduralScriptAsync(console, options).ConfigureAwait(false);
    }

    /// <summary>
    /// Vets the streaming options before anything runs, and warns about one that would
    /// otherwise be ignored in silence. Returns the exit code to report, or <c>null</c>
    /// when the invocation is coherent and the run may proceed.
    /// </summary>
    private static async Task<int?> ValidateStreamingOptionsAsync(IRunnerConsole console, RunCommandOptions options)
    {
        // --events accepts exactly one spelling. Any other value used to produce JSONL
        // silently — a caller asking for a format we do not have must hear "no", not receive
        // a stream they did not ask for.
        if (options.Events is not null && !string.Equals(options.Events, "jsonl", StringComparison.OrdinalIgnoreCase))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon run: unsupported --events format '{options.Events}' (only: jsonl).").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        // --client only means something on an evented run: the peer's seat exists on the hub
        // the bridge opens. Saying so beats silently ignoring the option.
        if (!options.EmitsEvents && !string.Equals(options.Client, RunCommandOptions.DefaultClient, StringComparison.Ordinal))
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon run: --client has no effect without --events jsonl.").ConfigureAwait(false);
        }

        // And it must be a legal client:// name — validated here, where the message can name
        // the flag, rather than deep in the bridge as an address-parse failure mid-run.
        if (options.EmitsEvents
            && (string.IsNullOrWhiteSpace(options.Client) || options.Client.Contains('/', StringComparison.Ordinal)))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon run: --client '{options.Client}' is not a valid peer name (non-empty, no '/').").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        if (options.Input is not null && options.Resume is null)
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon run: --input answers the question of a run that stopped, so it needs --resume <id>: without a run to resume there is no question.")
                .ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        // A resumed run is the run it resumes: the stream carries that run's id from run.started on, so
        // it has to be named before the host starts. 'latest' is only known once the store is read.
        if (options.Resume is not null && options.EmitsEvents && !IsRunId(options.Resume))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon run: --resume '{options.Resume}' with --events needs the run id the failed run printed (a 26-character id), not 'latest': the stream carries the run's id from its first line.")
                .ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        return null;
    }

    /// <summary>The id of the run a stream describes: the one resumed when it names one, else a new one.</summary>
    private static Orkeon.Application.Interfaces.Services.ExecutionId RunIdOf(RunCommandOptions options) =>
        options.Resume is { } resume && IsRunId(resume)
            ? Orkeon.Application.Interfaces.Services.ExecutionId.From(resume)
            : Orkeon.Application.Interfaces.Services.ExecutionId.New();

    private static bool IsRunId(string value)
    {
        try
        {
            _ = Orkeon.Application.Interfaces.Services.ExecutionId.From(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>A crew directory: the layout diagnostic when it is not one, else the shared one-shot runner.</summary>
    private static async Task<int> RouteCrewDirectoryAsync(IRunnerConsole console, RunCommandOptions options)
    {
        var inspection = CrewDirectoryLayout.Inspect(options.ScriptPath);
        if (!inspection.IsCrewDirectory)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon run: {inspection.Error}").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        // Same shared one-shot runner as a .yaml crew — it owns --validate, the mounts and
        // the exit codes, so every option behaves identically on a directory and on a file.
        if (await RefuseTestSwitchAsync(console, options, "a crew directory").ConfigureAwait(false) is { } refusedDirectory)
            return refusedDirectory;
        return await RunViaSharedRunnerAsync(console, options).ConfigureAwait(false);
    }

    /// <summary>A <c>--validate</c> run: routed as a run is (#316), so a handoff-less <c>.ork.ts</c> runs on the scripting host.</summary>
    private static async Task<int> RouteValidationAsync(IRunnerConsole console, RunCommandOptions options)
    {
        if (await RefuseTestSwitchAsync(console, options, "a validation run").ConfigureAwait(false) is { } refusedValidation)
            return refusedValidation;
        // Routed as a run is (#316): a .ork.ts whose source never assigns globalThis.crew runs on
        // the scripting host, so it is not judged by the declarative loader either.
        var procedural = RunnerExecution.IsScriptedCrewDefinition(options.ScriptPath)
            && !await DeclaresCrewHandoffAsync(options.ScriptPath).ConfigureAwait(false);
        return await RunViaSharedRunnerAsync(console, options, procedural).ConfigureAwait(false);
    }

    /// <summary>
    /// Routes everything that is not a procedural <c>.ork.ts</c> script to the shared one-shot
    /// runner - the diagnostic modes, a crew directory, a YAML crew, and a script that hands
    /// its crew off - and rejects an invocation that names no crew at all. Returns the exit
    /// code, or <c>null</c> when the target is a procedural script the caller must run itself.
    /// </summary>
    private static async Task<int?> TryRouteToSharedRunnerAsync(IRunnerConsole console, RunCommandOptions options)
    {
        // --list-tools dumps the runtime tool registry and needs no crew definition: it goes
        // straight to the shared runner (same host, same tool set as a real kickoff), so the
        // emitted manifest matches the standard runner byte-for-byte. Handled BEFORE the
        // config-path checks precisely because it must run without a path.
        if (options.ListTools)
            return await RunViaSharedRunnerAsync(console, options).ConfigureAwait(false);

        // Every remaining mode (validate or run) needs a crew definition path.
        if (string.IsNullOrWhiteSpace(options.ScriptPath))
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon run: a crew definition path is required (unless --list-tools).").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        // A crew can also be a DIRECTORY holding a multi-file YAML definition (config.yaml +
        // agents/ + tasks/, or the flat triplet) — at its root, or under its crew/
        // sub-folder, which wins over the root; the shared runner then loads the
        // definition the inspection designates. Classify it before every other branch —
        // including --validate — so an ambiguous or layout-less directory reports the layout
        // diagnostic here instead of falling through to an extension test that cannot describe it.
        // OUT-OF-SCOPE: probing the user-supplied crew path; CLI entry runs outside the VFS
        // abstraction (crews live wherever the user invokes us from).
        if (Directory.Exists(options.ScriptPath))
            return await RouteCrewDirectoryAsync(console, options).ConfigureAwait(false);

        // --validate is a crew-load concern (YAML or .ork.ts crew definition): the shared runner
        // loads the crew strictly and never probes the LLM, dispatching on the config extension.
        if (options.Validate)
            return await RouteValidationAsync(console, options).ConfigureAwait(false);

        // Dispatch by extension BEFORE any script-specific setup (esbuild, /script:ro mount).
        // YAML crews delegate entirely to the shared one-shot runner — the same code path the
        // standalone standard runner uses — so a single published `orkeon` tool runs both
        // crew.ork.ts and crew.yaml without the consumer having to compile a runner.
        if (IsYamlConfig(options.ScriptPath))
        {
            if (await RefuseTestSwitchAsync(console, options, "a YAML crew").ConfigureAwait(false) is { } refusedYaml)
                return refusedYaml;
            return await RunViaSharedRunnerAsync(console, options).ConfigureAwait(false);
        }

        // A .ork.ts that hands its crew off via `globalThis.crew = …` is a DECLARATIVE
        // crew definition, not a procedural script: it runs through the same shared
        // one-shot pipeline as YAML (strict tool resolution — script tools included —
        // deliverables, telemetry, AUTO_SUMMARY), where the lean script path would
        // execute a flat agent loop that ignores tasks, process and manager (EX-01/F6).
        // The handoff is detected on the SOURCE, so the script is evaluated exactly
        // once, by the pipeline.
        if (RunnerExecution.IsScriptedCrewDefinition(options.ScriptPath)
            && await DeclaresCrewHandoffAsync(options.ScriptPath).ConfigureAwait(false))
        {
            if (await RefuseTestSwitchAsync(console, options, "a declarative script").ConfigureAwait(false) is { } refusedScript)
                return refusedScript;
            await WarnAboutScriptOnlyOptionsAsync(console, options).ConfigureAwait(false);
            return await RunViaSharedRunnerAsync(console, options).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// <c>--test</c> binds the global <c>test</c> in a procedural script's engine. A YAML crew, a crew
    /// directory, a declarative script (which only hands its crew to the host) and a validation run
    /// have no such engine: the switch would do nothing, so it is refused, with the exit code of a bad
    /// invocation, rather than ignored.
    /// </summary>
    /// <returns>The exit code when the switch is refused; null when it is not set.</returns>
    private static async Task<int?> RefuseTestSwitchAsync(IRunnerConsole console, RunCommandOptions options, string target)
    {
        if (!options.Test)
            return null;

        await console.ErrorOutput.WriteLineAsync(
            $"orkeon run: --test binds the global `test` in a procedural .ork.ts script, and {target} is not one: "
            + "the switch would do nothing. Remove --test, or run a procedural script.").ConfigureAwait(false);
        return Program.ExitScriptError;
    }

    /// <summary>
    /// Runs a procedural <c>.ork.ts</c> script on the scripting host: SIGINT wind-down, the
    /// optional event stream, and the fault barrier that turns every failure mode into an
    /// exit code.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Top-level CLI fault barrier: after cancellation, file-not-found and esbuild errors are handled specifically, any other unexpected failure is converted to a runtime-error exit code so the tool reports cleanly instead of crashing with a stack trace.")]
    private static async Task<int> RunProceduralScriptAsync(IRunnerConsole console, RunCommandOptions options)
    {
        // A script that runs its crew itself (`await crew.run()`) is a program, not a crew definition: its
        // tasks are not named by a file the host loads again, so there is nothing to resume it from.
        if (options.Resume is not null)
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon run: --resume applies to a crew definition (a .yaml crew, or a .ork.ts that ends with `globalThis.crew = crew`); " +
                "a script that runs its crew itself with `crew.run()` cannot be resumed.").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        using var cts = new CancellationTokenSource();
        using var interrupt = console.OnInterrupt(() =>
        {
            cts.Cancel();
            return true; // let the script wind down rather than crash.
        });

        // BUS-02 on the script path too: the first version consulted EmitsEvents only on the
        // shared-runner branch, so `--events jsonl` on a .ork.ts printed plain text and not a
        // single protocol line — while a client added the flag for both dialects.
        Run.ObservedRunContext? observed = null;
        IDisposable? runIdentity = null;
        var toStdout = options.EmitsEvents;
        if (toStdout || RecordsHistory(options))
        {
            // The run's one identity, opened before run.started: every line of the stream carries it.
            var runScope = new Orkeon.Infrastructure.Orchestration.AsyncLocalRunScope();
            runIdentity = runScope.Enter(new Orkeon.Application.Interfaces.Services.RunScope(
                RunIdOf(options), options.ScriptPath ?? "run"));
#pragma warning disable CA2000 // The publisher holds no native resource: it lives as long as the run.
            var events = Events.RunEventStreams.Create(console.Output, runScope, toStdout);
#pragma warning restore CA2000
            events.Emit(Run.RunEventKinds.RunStarted, new
            {
                target = options.ScriptPath,
                stream = options.Stream,
            });
#pragma warning disable CA2000 // Disposed on every path: FinishAsync below tears the context down, including when the run threw.
            observed = new Run.ObservedRunContext(events, options.Stream, options.Client, console.Input, recordOnly: !toStdout);
#pragma warning restore CA2000
        }

        int exitCode;
        try
        {
            // OUT-OF-SCOPE: probing the user-supplied script path; CLI entry runs outside
            // the VFS abstraction (scripts live wherever the user invokes us from). Checked
            // INSIDE the evented frame: a typo'd script used to produce total silence on an
            // --events run — not even run.started — while the same typo on a .yaml target
            // opened and closed the stream properly.
            if (!File.Exists(options.ScriptPath))
            {
                await console.ErrorOutput.WriteLineAsync($"orkeon run: script not found: {options.ScriptPath}").ConfigureAwait(false);
                exitCode = Program.ExitScriptError;
            }
            else
            {
                exitCode = await RunWithHostAsync(console, options, observed, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            exitCode = Program.ExitCancelled;
        }
        catch (RunnerSettingsException ex)
        {
            // A setting the host refuses is a configuration error here as on the YAML path: the
            // sentence, exit 1 (GAP-35) — not an "unexpected error" with its type in front of it.
            if (RunnerEnvironment.DebugDiagnostics)
                await console.ErrorOutput.WriteLineAsync(ex.ToString()).ConfigureAwait(false);
            await console.ErrorOutput.WriteLineAsync($"orkeon run: {ex.Message}").ConfigureAwait(false);
            exitCode = Program.ExitScriptError;
        }
        catch (FileNotFoundException ex)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon run: {ex.Message}").ConfigureAwait(false);
            exitCode = Program.ExitScriptError;
        }
        catch (EsbuildNotFoundException ex)
        {
            exitCode = ReportEsbuildNotFound(console.ErrorOutput, ex);
        }
        catch (EsbuildTranspileException ex)
        {
            exitCode = ReportEsbuildTranspileError(console.ErrorOutput, ex);
        }
        catch (Exception ex)
        {
            exitCode = ReportUnexpectedError(console.ErrorOutput, ex);
        }

        // The stream closes on the real exit code — a failed transpile is an event, not
        // silence — and the pump/bridge are torn down before the process leaves.
        if (observed is not null)
            exitCode = await observed.FinishAsync(exitCode).ConfigureAwait(false);

        runIdentity?.Dispose();

        return exitCode;
    }

    /// <summary>True when the config path is a YAML crew (<c>.yaml</c>/<c>.yml</c>, case-insensitive).</summary>
    private static bool IsYamlConfig(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".yml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Delegates to the shared one-shot runner (<see cref="RunnerExecution.RunOneShotAsync"/>) — the
    /// same code path the standalone standard runner used. Registers the <c>semantic_search</c> tool
    /// (via <see cref="SemanticSearchToolExtensions.AddSemanticSearchTool"/>) so YAML crews that list
    /// it resolve it, and so <c>--list-tools</c> reports the full runtime manifest. The runner
    /// short-circuits on <c>--list-tools</c> (no crew loaded) and <c>--validate</c> (strict crew load,
    /// no LLM probe / no kickoff), and otherwise runs the crew end-to-end. It owns the file-existence
    /// check, SIGINT/SIGTERM graceful shutdown, mount auto-injection and exit codes (0/1/2/130) —
    /// which already coincide with
    /// <see cref="Program.ExitOk"/>/<see cref="Program.ExitScriptError"/>/<see cref="Program.ExitRuntimeError"/>/<see cref="Program.ExitCancelled"/>,
    /// so we return its code verbatim.
    /// </summary>
    private static async Task<int> RunViaSharedRunnerAsync(
        IRunnerConsole console, RunCommandOptions options, bool proceduralScript = false)
    {
        // The diagnostic modes are not runs: --list-tools prints a manifest and --validate a
        // verdict, both as plain text on stdout by their own contract. Wrapping them in the
        // protocol produced a run.started with an empty target and raw text interleaved with
        // JSONL — worse than either format alone. Say so instead of guessing.
        if (options.EmitsEvents && (options.ListTools || options.Validate))
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon run: --events has no effect with --list-tools or --validate; plain output follows.")
                .ConfigureAwait(false);
        }

        // The history records a run whether or not the stream is asked for: with it on (Orkeon:RunHistory:Enabled), the
        // events go to the history alone, and stdout stays what it was.
        var recordsHistory = !options.EmitsEvents && RecordsHistory(options);
        if ((!options.EmitsEvents && !recordsHistory) || options.ListTools || options.Validate)
        {
            var runnerOptions = ToRunnerOptions(console, options);
            runnerOptions.ProceduralScript = proceduralScript;
            return await RunnerExecution.RunOneShotAsync(
                runnerOptions,
                "orkeon",
                configureServices: (ctx, services) =>
                {
                    services.AddSemanticSearchTool();
                    AddCliRagServices(services);
                    ApplyDecisionSwitch(options, services);
                    options.ConfigureTestServices?.Invoke(ctx, services);
                })
                .ConfigureAwait(false);
        }

        return await RunWithEventsAsync(console, options, toStdout: options.EmitsEvents).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether this run, which asked for no stream, is recorded by the history: <c>Orkeon:RunHistory:Enabled</c> read from the
    /// settings the run will use, before the host exists, so that <c>run.started</c> is the first event of the history. Not a
    /// diagnostic mode, and not <c>--resume latest</c>, whose run the runner names only once it has looked in the store.
    /// </summary>
    private static bool RecordsHistory(RunCommandOptions options)
    {
        if (options.EmitsEvents || options.ListTools || options.Validate || string.IsNullOrEmpty(options.ScriptPath))
            return false;

        if (options.Resume is not null && !IsRunId(options.Resume))
            return false;

        // OUT-OF-SCOPE: locating the settings next to the user-supplied crew path, as the run itself does.
        var full = Path.GetFullPath(options.ScriptPath);
        var configDir = Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
        var settings = RunnerSettings.ResolveSettingsPath(options.SettingsPath, configDir, warnings: null);
        return RunnerRunHistory.IsEnabled(RunnerSettings.ReadConfiguration(settings).GetSection(RunnerRunHistory.SectionPath), byDefault: false);
    }

    /// <summary>
    /// What the CLI adds to the RAG subsystem every runner host registers (GAP-02): the ONNX
    /// cross-encoder the <c>balanced</c> and <c>quality</c> profiles rerank with — the same
    /// registration as <c>orkeon rag</c>. Without it a crew or a script asking for either
    /// profile got "Unknown reranker 'onnx'". Weights are embedded (Orkeon.Rag.Onnx.Model) and
    /// loaded lazily at first use, so a profile that never reranks pays nothing. One method
    /// for the script path, the shared runner path and the forge's trials (GAP-25), so they
    /// cannot drift again.
    /// </summary>
    internal static void AddCliRagServices(IServiceCollection services)
    {
        services.AddOrkeonOnnxReranker();

        // The hosts that run a crew, a script, a tool or the RAG pipeline compose through here; the ones
        // that do none of it (email, drive, runs, forge rephrase) call AddTo themselves (#472). doctor
        // and llm probe read the same list.
        CliLlmProviderModules.AddTo(services);
    }

    // --no-decision: the infrastructure registered the circuit with TryAdd before the
    // host callback; the last registration wins.
    private static void ApplyDecisionSwitch(RunCommandOptions options, IServiceCollection services)
    {
        if (options.NoDecision)
        {
            services.AddSingleton(DecisionCircuit.Off);
        }
    }

    /// <summary>
    /// The observed run (BUS-02): the same shared runner, with the event stream wired onto
    /// the seams that already exist — task completions, the token meter, and generation
    /// deltas under <c>--stream</c>. The stream opens before the host is built and closes
    /// on the runner's own exit code, so a configuration failure is reported as an event
    /// rather than as silence.
    /// </summary>
    private static async Task<int> RunWithEventsAsync(IRunnerConsole console, RunCommandOptions options, bool toStdout = true)
    {
        // The run's one identity, opened before run.started: every line of the stream carries it.
        var runScope = new Orkeon.Infrastructure.Orchestration.AsyncLocalRunScope();
        using var runIdentity = runScope.Enter(new Orkeon.Application.Interfaces.Services.RunScope(
            RunIdOf(options), options.ScriptPath ?? "run"));
        var events = Events.RunEventStreams.Create(console.Output, runScope, toStdout);
        events.Emit(Run.RunEventKinds.RunStarted, new
        {
            target = options.ScriptPath,
            stream = options.Stream,
        });

        var observed = new Run.ObservedRunContext(events, options.Stream, options.Client, console.Input, recordOnly: !toStdout);
        await using var lifetime = observed.ConfigureAwait(false);

        var exitCode = await RunnerExecution.RunOneShotAsync(
            ToRunnerOptions(console, options),
            "orkeon",
            configureServices: (ctx, services) =>
            {
                services.AddSemanticSearchTool();
                AddCliRagServices(services);
                observed.WireServices(services);
                ApplyDecisionSwitch(options, services);
                options.ConfigureTestServices?.Invoke(ctx, services);
            })
            .ConfigureAwait(false);

        return await observed.FinishAsync(exitCode).ConfigureAwait(false);
    }

    /// <summary>
    /// Says out loud that the script-only options do not survive the handoff.
    /// </summary>
    /// <remarks>
    /// <c>ToRunnerOptions</c> deliberately does not carry <c>--inputs</c>,
    /// <c>--inputs-file</c> or <c>--memory-limit-mb</c>: they have no YAML equivalent, and
    /// the shared runner is the YAML pipeline. That is correct and silent, which is the
    /// problem — a script that reads <c>globalThis.inputs</c> and hands its crew off reads
    /// <c>undefined</c>, having been passed the flag it asked for.
    /// </remarks>
    private static async Task WarnAboutScriptOnlyOptionsAsync(IRunnerConsole console, RunCommandOptions options)
    {
        var given = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.InputsJson)) given.Add(RunOptionNames.Inputs);
        if (!string.IsNullOrWhiteSpace(options.InputsFilePath)) given.Add(RunOptionNames.InputsFile);
        if (options.MemoryLimitMb is not null) given.Add(RunOptionNames.MemoryLimitMb);
        if (given.Count == 0) return;

        await console.ErrorOutput.WriteLineAsync(
            $"orkeon run: {string.Join(", ", given)} {(given.Count == 1 ? "has" : "have")} no effect on this script. "
            + "It ends with `globalThis.crew = crew`, so it runs as a crew definition through the shared "
            + "pipeline, where those options have no equivalent — globalThis.inputs is never planted. "
            + "End the script with `await crew.run()` to run it procedurally instead.")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Maps the shared fields of <see cref="RunCommandOptions"/> onto a <see cref="RunnerOptionsBase"/>
    /// for the shared-runner path (YAML run, <c>--validate</c>, <c>--list-tools</c>). Script-only
    /// fields (<c>--inputs</c>, <c>--inputs-file</c>, <c>--memory-limit-mb</c>) have no YAML equivalent
    /// and are intentionally not carried over.
    /// </summary>
    internal static RunnerOptionsBase ToRunnerOptions(IRunnerConsole console, RunCommandOptions options)
        => new YamlRunnerOptions
        {
            RunnerConsole = console,
            MachineReadableStdout = options.EmitsEvents,
            ConfigPath = options.ScriptPath,
            SettingsPath = options.SettingsPath,
            Mounts = options.Mounts,
            MountIds = options.MountIds,
            AllowExternalMounts = options.AllowExternalMounts,
            LlmProfile = options.LlmProfile,
            Verbose = options.Verbose,
            LlmLogEnabled = options.LlmLogEnabled,
            LlmLogPath = options.LlmLogPath,
            LlmMock = options.LlmMock,
            LlmRecord = options.LlmRecord,
            LlmReplay = options.LlmReplay,
            Variables = options.Variables,
            InitialContext = options.InitialContext,
            Validate = options.Validate,
            ListTools = options.ListTools,
            Resume = options.Resume,
            Input = options.Input,
            WorkingDirectory = options.WorkingDirectory,
        };

    private static int ReportEsbuildNotFound(TextWriter error, EsbuildNotFoundException ex)
    {
        // Bundling is mandatory (always-bundle mode) so the user must have esbuild
        // installed somewhere we can find it. Surface the diagnostic verbatim — it
        // already enumerates the resolution chain and points at the install command.
        error.WriteLine($"orkeon run: {ex.Message}");
        error.WriteLine("  hint: a repo-local copy may live in tools/scripting-esbuild/ — run 'npm install' there.");
        return Program.ExitScriptError;
    }

    private static int ReportEsbuildTranspileError(TextWriter error, EsbuildTranspileException ex)
    {
        error.WriteLine($"orkeon run: esbuild rejected the script:");
        error.WriteLine(ex.Message);
        return Program.ExitScriptError;
    }

    private static int ReportUnexpectedError(TextWriter error, Exception ex)
    {
        // Scripts that throw inside agent .body() callbacks bubble out as
        // PromiseRejectedException → AggregateException → real exception.
        // Print the root cause; keep the outer-type prefix so bug reports
        // still capture the wrapper chain. See JsExceptionUnwrap.
        var root = JsExceptionUnwrap.UnwrapToInnermost(ex);
        var outerTypeHint = ReferenceEquals(root, ex)
            ? ex.GetType().FullName
            : $"{ex.GetType().Name} → {root.GetType().FullName}";
        error.WriteLine($"orkeon run: unexpected error [{outerTypeHint}]: {root.Message}");
        // Opt-in diagnostics: ORKEON_DEBUG=1 prints the full wrapper chain + stacks
        // (root.Message alone is useless for NullReferenceException-class bugs). The
        // switch is shared with the runner's own diagnostics, hence RunnerEnvironment.
        if (RunnerEnvironment.DebugDiagnostics)
            error.WriteLine(ex.ToString());
        return Program.ExitRuntimeError;
    }

    private static async Task<int> RunWithHostAsync(
        IRunnerConsole console, RunCommandOptions options, Run.ObservedRunContext? observed, CancellationToken externalCt)
    {
        var fullPath = Path.GetFullPath(options.ScriptPath);
        var scriptDir = Path.GetDirectoryName(fullPath)!;
        var fileName = Path.GetFileName(fullPath);

        // Build the host with the same bootstrap surface as the YAML runner: appsettings,
        // VFS mounts, LLM provider, tools, LLM exchange logging. Plus a /script:ro mount
        // for the script itself.
        var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, scriptDir, console.ErrorOutput);
        if (settingsPath != null)
            await console.ErrorOutput.WriteLineAsync($"Using settings: {settingsPath}").ConfigureAwait(false);

        var cliMounts = options.Mounts.ToList();
        var llmLogPath = options.ResolvedLlmLogPath;
        var llmMockPath = RunnerLlmMock.ResolvePath(options.LlmMock);
        var cassette = RunnerLlmCassette.Resolve(options.LlmRecord, options.LlmReplay);
        if (!RunnerLlmCassette.EnsureExclusive(options.LlmRecord, options.LlmReplay, options.LlmMock, console.ErrorOutput)
            || !RunnerLlmCassette.EnsureReadable(cassette, console.ErrorOutput)
            || !RunnerLlmCassette.EnsureSeparateFrom(cassette, scriptDir, console.ErrorOutput)
            || !RunnerLlmCassette.EnsureWriteAllowed(cassette, options.EffectiveAllowExternalMounts, console.ErrorOutput)
            || !RunnerLlmMock.EnsureReadable(llmMockPath, console.ErrorOutput)
            || !RunnerLlmMock.EnsureSeparateFrom(llmMockPath, scriptDir, console.ErrorOutput))
            return Program.ExitScriptError;

        var cwd = Directory.GetCurrentDirectory();
        var selection = await MountConfigurationIsValidAsync(console, options, cliMounts, settingsPath, llmLogPath, cwd)
            .ConfigureAwait(false);
        if (selection is null)
            return Program.ExitScriptError;

        // Same guard as the YAML runner: an --llm-profile the settings do not
        // define is one line naming the ones they do, not an exception out of the host build.
        if (!RunnerExecution.EnsureLlmProfileIsKnown(options.LlmProfile, settingsPath, console.ErrorOutput))
            return Program.ExitScriptError;

        // Mount the script directory under /script:ro so ScriptHost.RunAsync can resolve
        // the source through the same IFileSystemService the tools will see. We add it as
        // an "allowed-external" mount regardless of cwd because the script is the input.
        cliMounts.Insert(0, $"{FileSystemMount.Quote(scriptDir)}:{RunnerVirtualRoots.Script}:ro");
        // The exchange log is infrastructure — reachable by the VFS, invisible to agents.
        IReadOnlyList<string> internalMounts = [.. RunnerLlmLog.CreateMounts(llmLogPath), .. RunnerLlmMock.CreateMounts(llmMockPath), .. RunnerLlmCassette.CreateMounts(cassette)];
        var verbosity = Math.Clamp(options.Verbose, 0, 2);

        using var host = RunnerHost.Build(
            settingsPath,
            new RunnerMountPlan
            {
                CliMounts = cliMounts,
                InternalMounts = internalMounts,
                // The script is the input: its folder is read without the flag.
                InputDirectories = [scriptDir, .. RunnerLlmMock.InputDirectories(llmMockPath), .. RunnerLlmCassette.InputDirectories(cassette)],
                SelectedMountIds = selection.SelectedMountIds,
                CrewMountReferences = selection.CrewMountReferences,
                AllowExternalMounts = options.EffectiveAllowExternalMounts,
                LlmLogVirtualPath = llmLogPath != null ? RunnerVirtualRoots.LlmLogs : null,
                LlmMockResponses = RunnerLlmMock.VirtualPath(llmMockPath),
                LlmRecordCassette = cassette is { Records: true } ? RunnerLlmCassette.VirtualPath(cassette) : null,
                LlmReplayCassette = cassette is { Records: false } ? RunnerLlmCassette.VirtualPath(cassette) : null,
            },
            configureLogging: verbosity > 0
                ? (ctx, b) => RunnerExecution.ConfigureVerboseLogging(b, verbosity, ctx.Configuration)
                : null,
            configureServices: (ctx, services) =>
            {
                services.AddSingleton(console);
                RunnerHost.RegisterMcpLoginInteraction(services, console);

                // RAG-03/C3: scripts get the first-class `rag.*` namespace plus the
                // auto-exposed tools.ragSearch / tools.ragIngest — the subsystem and its
                // tools come with every runner host (RunnerHost, GAP-02); the CLI adds
                // the ONNX reranker on top, the same way on every path.
                AddCliRagServices(services);

                // --events: same observed seams as the shared-runner path. The script facade
                // resolves its tools and sinks from this very host, so the decorated tools,
                // the delta/usage observer and the hub bridge all flow into ctx.* naturally.
                // The `human_input` tool and its AutoApprove fallback, as the shared runner registers them
                // (#521): without it a script, and a crew it runs with its bodies, had no tools.humanInput.
                // Before the observed wiring, whose provider then replaces the fallback.
                services.AddOrkeonHumanInput();

                observed?.WireServices(services);

                ApplyDecisionSwitch(options, services);

                options.ConfigureTestServices?.Invoke(ctx, services);
                // After the run's own provider is in, so the deadline decorator wraps it.
                services.DecorateHumanInputWithDeadline();
            },
            llmProfile: options.LlmProfile);

        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Orkeon.Scripting.Cli");
        if (llmLogPath != null)
            LogLlmLoggingEnabled(logger, llmLogPath);
        if (verbosity > 0)
            RunnerLogging.LogMounts(cliMounts, logger);

        using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        using var lifetime = RunnerExecution.RegisterGracefulShutdown(linkCts, console.ErrorOutput);

        // The DI-provided IFileSystemService respects the mount list above; tools resolved
        // from the host will use it natively. JsEngineFactory wraps it for the script body.
        var fileSystem = host.Services.GetRequiredService<IFileSystemService>();
        var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
        var configuration = host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        // The declared MCP servers, connected as for a crew: their tools reach the script through
        // the registry, in the tools namespace, an agent's .tools([...]) and act.
        await McpStartup.ConnectConfiguredServersAsync(host, linkCts.Token).ConfigureAwait(false);
        // The tool bridge (#445): the tools it runs replace their local instances before the script sees them.
        await Orkeon.Hosting.ToolBridge.ToolBridgeStartup.ConnectAsync(host.Services, linkCts.Token).ConfigureAwait(false);
        var tools = new Orkeon.Scripting.ScriptToolCatalogue(
            host.Services.GetServices<IBaseTool>(), host.Services.GetService<IToolRegistry>()).ToList();
        // LLM provider is optional — scripts that never call ctx.llm work without one. The host's
        // provider is limited where the host built it (GAP-38): a dynamic fan-out of ctx.llm.* calls
        // honours the RateLimiting block with every other model call, one lease each.
        var llmProvider = host.Services.GetService<ILlmProvider>();

        LogToolsLoaded(logger, tools.Count, llmProvider?.GetType().Name ?? "(none)");

        var cliLimits = ResolveEffectiveLimits(options, configuration, logger);

        // Optional per-tool-call permission gate (F2): opt-in via DI — hosts that register
        // no IPermissionGate keep the ungated ctx.llm.act behaviour.
        var permissionGate = host.Services.GetService<Orkeon.Application.Interfaces.Security.IPermissionGate>();

        // Optional native delta renderer (F5 L3): opt-in via DI — without a sink the act
        // loop keeps its buffered behaviour unless the script passes onDelta.
        // FWK-20: with DLP registered, the sink carries it, so the arguments of a streamed tool call are held
        // until the call ends and written once, redacted.
        var deltaSink = Orkeon.Application.Crew.ToolCallDlpDeltaSink.Wrap(
            host.Services.GetService<Orkeon.Application.Interfaces.Ports.ILlmDeltaSink>(), host.Services);

        var ragBackend = Orkeon.Scripting.Bindings.RagScriptingBackendFactory.Build(host.Services);

        // ctx.llm.pick (#460) and act's prune (#461): System One's pick and the pruning stage are scoped (the run
        // scope's circuit and observer); the script is the run, so its scope lasts as long as this method.
        using var runScope = host.Services.CreateScope();

        var engineFactory = new JsEngineFactory(
            limits: cliLimits,
            loggerFactory: loggerFactory,
            builtInTools: tools,
            llmProvider: llmProvider,
            hostPorts: new ScriptingHostPorts
            {
                PermissionGate = permissionGate,
                DeltaSink = deltaSink,
                ToolCallDlp = Orkeon.Application.Crew.ToolCallDeltaDlp.From(host.Services),
                GraphObserver = host.Services.GetService<Orkeon.Domain.Graph.IGraphNodeObserver>(),
                // A scripted spawn is built outside DI, so no ObservedTool reports it: it reports agent.spawned
                // itself. The run registers its publisher by its own type (ObservedRunContext), null when unobserved.
                RunEvents = host.Services.GetService<Orkeon.Hosting.Runs.RunEventPublisher>(),
                // GAP-09: allowed ctx.llm.act calls go through the same guarded point as a crew's.
                ToolInvocation = host.Services.GetService<Orkeon.Application.Interfaces.Security.IToolInvocationPipeline>(),
                // GAP-17: llm.profile(name) picks among the host's Llm:Profiles.
                LlmProfiles = host.Services.GetService<Orkeon.Application.Interfaces.Ports.ILlmProfileRegistry>(),
                ToolLimits = Microsoft.Extensions.Configuration.ConfigurationBinder.Get<Orkeon.Domain.Tools.ToolResultLimitsOptions>(configuration.GetSection(Orkeon.Domain.Tools.ToolResultLimitsOptions.SectionName)),
                // #461: what an act's prune option asks for, the pruning stage of the crew loops, from the run's scope.
                ConversationPruner = runScope.ServiceProvider.GetService<Orkeon.Application.Crew.Compaction.IConversationPruner>(),
                AgentInstances = Microsoft.Extensions.Configuration.ConfigurationBinder.Get<Orkeon.Scripting.Configuration.ScriptAgentInstanceOptions>(configuration.GetSection(Orkeon.Scripting.Configuration.ScriptAgentInstanceOptions.SectionName)),
                // RT-06: a script agent's .workingRoot(...) is checked against these mounts.
                FileSystem = fileSystem,
                SystemOnePicker = runScope.ServiceProvider.GetService<Orkeon.Application.Crew.Routing.ISystemOnePicker>(),
            },
            ragBackend: ragBackend)
        {
            // --test: the global `test` and the override over the configured provider.
            EnableTestNamespace = options.Test,
        };

        // ScriptHost stores but does not own/dispose the transpiler, so we keep ownership
        // here and dispose it when this method returns (after RunFromFileAsync completes).
        using var transpiler = ResolveTranspiler(configuration);
        var scriptHost = new Orkeon.Scripting.ScriptHost(
            fileSystem,
            transpiler,
            engineFactory,
            loggerFactory.CreateLogger<Orkeon.Scripting.ScriptHost>());

        // Inputs surface (parity with the YAML runner's --var/--initial-context but delivered
        // as a structured `inputs` global to fit the JS DSL). ScriptHost now exposes a
        // pre-execution hook (the `inputsJson` parameter) that parses the JSON into
        // `globalThis.inputs` before evaluation — wire --inputs / --inputs-file through it.
        var inputsJson = await ResolveInputsJsonAsync(options, linkCts.Token).ConfigureAwait(false);

        var virtualPath = $"{RunnerVirtualRoots.Script}/{fileName}";
        // Pass the physical path so esbuild can --bundle relative imports from the
        // entry's directory. ScriptHost still uses virtualPath for VFS reads and logging.
        var result = await scriptHost.RunFromFileAsync(fullPath, virtualPath, linkCts.Token, inputsJson).ConfigureAwait(false);

        // On an observed run stdout belongs to the protocol: the pretty-printed result blob
        // between the last event and run.finished was a parser error handed to every client.
        // Humans (a terminal, a client's raw pane) read it from stderr instead.
        await (observed is null ? console.Output : console.ErrorOutput)
            .WriteLineAsync(SerializeRunResult(result)).ConfigureAwait(false);
        return Program.ExitOk;
    }

    /// <summary>
    /// Vets the mount configuration before the host is built: an exchange log written outside
    /// the workspace needs the explicit opt-in, a user mount may not claim a root the runner
    /// reserves for itself, and every mount source must exist on disk. Returns false when the
    /// run must stop - the diagnostic has already been printed.
    /// </summary>
    /// <returns>The resolved mount selection when every guard passes, else <see langword="null"/>.</returns>
    private static async Task<MountSelectionPlan?> MountConfigurationIsValidAsync(
        IRunnerConsole console, RunCommandOptions options,
        IEnumerable<string> cliMounts,
        string? settingsPath,
        string? llmLogPath,
        string cwd)
    {
        // The script itself is always implicitly readable — it's the CLI's primary
        // input, not a user-declared mount — so we don't gate it behind
        // --allow-external-mounts. Only LLM log directories outside the cwd require
        // explicit opt-in (parity with the YAML runner's safety stance for writes).
        if (!RunnerLlmLog.EnsureAllowed(llmLogPath, options.EffectiveAllowExternalMounts, console.ErrorOutput, cwd))
            return null;

        // Same guards as the YAML runner's TryBuildHost: two --mount arguments on one root, or
        // a user mount claiming a root this runner needs, would otherwise surface as a
        // duplicate-virtual-path exception thrown out of a DI factory, not as the
        // configuration mistake it is. A --mount on a root the settings declare is not a
        // duplicate: the host replaces that settings entry by name.
        if (!RunnerExecution.EnsureVirtualRootsAreUnique(cliMounts, settingsPath, console.ErrorOutput))
            return null;

        if (!RunnerExecution.EnsureReservedRootsAreFree(
                cliMounts, settingsPath, console.ErrorOutput,
                RunnerVirtualRoots.Script, RunnerVirtualRoots.LlmLogs, RunnerVirtualRoots.LlmMock, RunnerVirtualRoots.LlmCassette, RunnerVirtualRoots.Sandbox,
                RunnerVirtualRoots.State, RunnerVirtualRoots.Runs))
        {
            return null;
        }

        // A script has no mounts: block (VFS-90, D-11): only --mount-id and --mount decide
        // between two settings entries of one root, and the guard says so in one line, naming
        // those two and not the crew's block (GAP-49, decision 3).
        if (!RunnerExecution.EnsureMountSelectionIsResolvable(
                cliMounts, options.MountIds, CrewMountDeclarations.None, settingsPath,
                OfferedMountSelectors.MountIdOption | OfferedMountSelectors.MountOption, console.ErrorOutput, out var selection))
        {
            return null;
        }

        // Same guard as the YAML runner: a mount whose host-side directory is missing would
        // otherwise surface as a DirectoryNotFoundException thrown out of the
        // FileSystemRegistry DI factory — a stack trace for a mkdir-sized mistake.
        return RunnerExecution.EnsureMountSourcesExist(cliMounts, settingsPath, selection, console.ErrorOutput) ? selection : null;
    }

    /// <summary>
    /// The inputs surface handed to the script as <c>globalThis.inputs</c>: the inline
    /// <c>--inputs</c> JSON, or the contents of <c>--inputs-file</c> when the inline form is
    /// absent, or null when neither was given.
    /// </summary>
    private static async Task<string?> ResolveInputsJsonAsync(RunCommandOptions options, CancellationToken ct)
    {
        var inputsJson = options.InputsJson;
        if (string.IsNullOrWhiteSpace(inputsJson) && !string.IsNullOrWhiteSpace(options.InputsFilePath))
        {
            // EXCEPTION-BOOTSTRAP: the inputs file is a user-supplied CLI argument resolved before
            // the VFS is mounted; it is read once, not part of the sandboxed workspace.
            inputsJson = await File.ReadAllTextAsync(options.InputsFilePath, ct).ConfigureAwait(false);
        }

        return inputsJson;
    }

    /// <summary>
    /// Whether the entry script declares the <c>globalThis.crew = …</c> handoff —
    /// spelled either bare or through the <c>(globalThis as any)</c> TypeScript cast.
    /// A source-text sniff, deliberately: evaluating the script to find out would run
    /// its top level twice on the pipeline path. See <see cref="CrewHandoffDetector"/>
    /// for why comments and strings are excluded from the sniff.
    /// </summary>
    private static async Task<bool> DeclaresCrewHandoffAsync(string scriptPath)
    {
        // OUT-OF-SCOPE: sniffing the user-supplied entry script before any host exists —
        // the same pre-VFS read the --inputs-file option performs.
        if (!File.Exists(scriptPath))
            return false;
        var source = await File.ReadAllTextAsync(scriptPath).ConfigureAwait(false);
        return CrewHandoffDetector.DeclaresHandoff(source);
    }

    /// <summary>
    /// Resolves the effective Jint sandbox limits for this run: binds the
    /// <c>Orkeon:Scripting:Limits</c> appsettings section over the strict defaults
    /// (the documented opt-in for trusted long runs — e.g. <c>ExecutionTimeout</c>,
    /// which is wall-clock and keeps ticking across awaited tool calls), then applies
    /// the <c>--memory-limit-mb</c> CLI override on top. A value ≤ 0 disables the
    /// memory cap. The CLI flag must MERGE into the bound options, not replace them:
    /// replacing would silently reset <c>ExecutionTimeout</c> back to the 30s default.
    /// </summary>
    internal static ScriptingLimitsOptions ResolveEffectiveLimits(
        RunCommandOptions options,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        ILogger logger)
    {
        var limits = Microsoft.Extensions.Configuration.ConfigurationBinder
            .Get<ScriptingLimitsOptions>(configuration.GetSection(ScriptingLimitsOptions.SectionName))
            ?? new ScriptingLimitsOptions();

        if (!options.MemoryLimitMb.HasValue)
            return limits;

        var mb = options.MemoryLimitMb.Value;
        var bytes = mb <= 0 ? long.MaxValue : mb * 1024L * 1024L;
        LogMemoryLimitOverridden(
            logger,
            mb <= 0 ? "∞" : mb.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return limits with { MemoryLimitBytes = bytes };
    }

    /// <summary>
    /// Best-effort JSON serialization of the script result. Some scripts persist
    /// <c>globalThis.result = await crew.run()</c> where the result is a CLR record carrying
    /// async-state references that System.Text.Json can't serialize; on failure this falls back
    /// to a ToString() summary so the CLI still emits useful stdout without changing the exit code.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Best-effort result serialization: JsonSerializer.Serialize can throw NotSupportedException/InvalidOperationException (or reflection-related errors) on CLR records carrying async-state references, so the failure falls back to a ToString() summary without changing the exit code.")]
    private static string SerializeRunResult(object? result)
    {
        try
        {
            return JsonSerializer.Serialize(new { result }, ResultJsonOptions);
        }
        catch (Exception)
        {
            // JsonSerializer can throw NotSupportedException, InvalidOperationException, or
            // even reflection-related exceptions on CLR objects with async-state fields.
            return JsonSerializer.Serialize(new
            {
                result = result?.ToString() ?? "(null)",
                note = "Result type was not JSON-serializable; emitted ToString() instead.",
            }, FallbackJsonOptions);
        }
    }

    private static EsbuildTranspiler ResolveTranspiler(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        // Always bundle through esbuild — even when the script has no imports — so that:
        //   1. relative 'import { … } from "./helpers.ts"' actually resolves,
        //   2. TS-only syntax (enums, type-only imports, etc.) is consistently stripped
        //      instead of relying on Jint's tolerance for TS-flavoured JS.
        // The host's Orkeon:Scripting:Toolchain section (EsbuildPath, EsbuildTimeout) applies.
        // EsbuildNotFoundException is caught upstream with a clear install hint.
        return EsbuildTranspiler.Create(configuration);
    }

    // --- source-generated logging ---

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "LLM exchange logging enabled → {LogDir}/llm-exchanges-*.jsonl")]
    static partial void LogLlmLoggingEnabled(ILogger logger, string? logDir);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information,
        Message = "Loaded {ToolCount} tool(s); LLM provider: {Llm}")]
    static partial void LogToolsLoaded(ILogger logger, int toolCount, string llm);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information,
        Message = "Jint memory limit overridden to {Mb} MB (--memory-limit-mb)")]
    static partial void LogMemoryLimitOverridden(ILogger logger, string mb);

}
