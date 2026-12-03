using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orkeon.Constants.Configuration;
using Orkeon.Constants.FileSystem;
using Orkeon.Forge;
using Orkeon.Hosting;
using Orkeon.Infrastructure.LLMs.Profiles;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>
/// The engine hosts of <c>orkeon forge</c> (#526): <see cref="RunnerHost"/> on the settings chain of <c>orkeon run</c>
/// (explicit <c>--settings</c> → next to the workspace → global), the tool's provider modules (agent-cli) and the ONNX
/// reranker, logging on stderr. The forge library asks; this answers the way the verb always did.
/// </summary>
internal sealed class CliForgeEngineHostFactory : IForgeEngineHostFactory
{
    /// <summary>The embedding fingerprint's default home: the session's writable mount.</summary>
    private const string ForgeFingerprintPath = "/forge/embedding-fingerprint.json";

    private readonly IRunnerConsole _console;
    private readonly string? _settingsOverride;
    private readonly string _workspace;
    private bool _resolved;
    private string? _settingsPath;

    /// <summary>Creates the factory of one verb.</summary>
    /// <param name="console">The terminal: the settings chain warns on its stderr, and the host registers it.</param>
    /// <param name="settingsOverride">The <c>--settings</c> path; the chain decides when null.</param>
    /// <param name="workspace">The workspace the chain looks next to.</param>
    public CliForgeEngineHostFactory(IRunnerConsole console, string? settingsOverride, string workspace)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _settingsOverride = settingsOverride;
        _workspace = workspace;
    }

    /// <summary>The settings file, resolved once — what the chain says about it goes to stderr then.</summary>
    private string? SettingsPath
    {
        get
        {
            if (!_resolved)
            {
                _settingsPath = RunnerSettings.ResolveSettingsPath(_settingsOverride, _workspace, _console.ErrorOutput);
                _resolved = true;
            }

            return _settingsPath;
        }
    }

    /// <summary>The settings file, resolved quietly: the operations that need only its path say nothing about it.</summary>
    private string? QuietSettingsPath =>
        _resolved ? _settingsPath : RunnerSettings.ResolveSettingsPath(_settingsOverride, _workspace, null);

    /// <inheritdoc />
    public string? LauncherSettingsPath => QuietSettingsPath;

    /// <inheritdoc />
    /// <remarks>
    /// The transpiler's own chain (config → env → bundled → repo-local → PATH) — the exact resolution
    /// <c>orkeon run</c> will use, not a parallel probe that could drift.
    /// </remarks>
    public bool IsScriptToolchainAvailable()
    {
        try
        {
            using var transpiler = Orkeon.Scripting.Toolchain.EsbuildTranspiler.Create(
                RunnerSettings.ReadConfiguration(QuietSettingsPath));
            transpiler.ResolveBinary();
            return true;
        }
        catch (Orkeon.Scripting.Toolchain.EsbuildNotFoundException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public IForgeEngineHost Create(ForgeEngineHostRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Purpose == ForgeEngineHostPurpose.Rephrase ? CreateRephrase(request) : CreateCycle(request);
    }

    private CliForgeEngineHost CreateCycle(ForgeEngineHostRequest request)
    {
        var settingsPath = SettingsPath;

        // The forge takes no --mount, no --mount-id, no crew: its three roots replace every settings entry of
        // /workspace, /forge and /output, and a root declared twice with nothing to pick one is withdrawn and said so
        // (CH-12). The one root the forge does not mount itself is /sandbox: the file system registers it in every
        // host, and only this guard turns a settings entry there into one line instead of a crash.
        if (!RunnerExecution.EnsureReservedRootsAreFree([], settingsPath, _console.ErrorOutput, RunnerVirtualRoots.Sandbox)
            || !RunnerExecution.EnsureMountSelectionIsResolvable(
                request.MountPlan.CliMounts, [], CrewMountDeclarations.None, settingsPath, OfferedMountSelectors.None, _console.ErrorOutput,
                out var selection))
        {
            throw new ForgeEngineHostRefusedException("the settings cannot place the forge's mounts.") { Reported = true };
        }

        IHost host;
        try
        {
            host = BuildCycleHost(_console, settingsPath, request.MountPlan, request.AddForgeServices);
        }
        catch (RunnerSettingsException ex)
        {
            // The mounts withdrawn before the refusal are still said, ahead of it (FORGE-MOUNT-AMBIGUOUS).
            throw new ForgeEngineHostRefusedException(ex.Message, ex) { MountWarnings = selection.Warnings };
        }

        var hasModel = host.Services.GetRequiredService<IConfiguration>().GetSection(ConfigurationKeys.LlmSection).Exists();
        return new CliForgeEngineHost(host, hasModel, selection.Warnings);
    }

    private CliForgeEngineHost CreateRephrase(ForgeEngineHostRequest request)
    {
        IHost host;
        try
        {
            host = BuildRephraseHost(_console, SettingsPath, request.AddForgeServices);
        }
        catch (RunnerSettingsException ex)
        {
            throw new ForgeEngineHostRefusedException(ex.Message, ex);
        }

        // The host's own predicate: a section holding profiles alone wires the echo provider, not a model.
        return new CliForgeEngineHost(host, LlmSettings.HasDefault(host.Services.GetRequiredService<IConfiguration>()), []);
    }

    /// <summary>
    /// The engine host of a cycle. stdout carries the --events jsonl protocol, so the host's log goes to stderr: a
    /// warning line in the middle of the event stream would make every consumer guess which lines are events.
    /// </summary>
    internal static IHost BuildCycleHost(
        IRunnerConsole console, string? settingsPath, RunnerMountPlan mountPlan, Action<IServiceCollection> addForgeServices) =>
        RunnerHost.Build(
            settingsPath,
            mountPlan,
            configureLogging: (_, logging) =>
            {
                logging.AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss.fff ";
                });
                logging.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                    o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                logging.SetMinimumLevel(LogLevel.Warning);
                // The host's own decisions stay visible above that floor: the LLM it resolved, and a settings entry one
                // of the forge's mounts replaced (D-01) — the trial writes into the session's bench, not into the folder
                // the settings name as /output, and the log is where that is said.
                logging.AddFilter("Orkeon.Hosting.RunnerHost", LogLevel.Information);
            },
            configureServices: (_, services) =>
            {
                services.AddSingleton(console);
                addForgeServices(services);
                // A trial runs the crew `orkeon run` will run once it is promoted, so it offers the same RAG profiles
                // (GAP-25) and the same provider modules: without the ONNX cross-encoder a forged crew's rag_search on a
                // balanced or quality host failed its trial with "Unknown reranker 'onnx'", and worked once promoted.
                RunCommand.AddCliRagServices(services);
            },
            configureBuilder: b => EmbeddingFingerprintDefault.Apply(b, ForgeFingerprintPath));

    /// <summary>The host of a rephrase: the settings, the console, the tool's provider modules, no agent-facing mount.</summary>
    internal static IHost BuildRephraseHost(IRunnerConsole console, string? settingsPath, Action<IServiceCollection>? addForgeServices) =>
        RunnerHost.Build(
            settingsPath,
            new RunnerMountPlan(),
            configureLogging: (_, logging) =>
            {
                // stdout carries the answer; everything the host says goes to stderr.
                logging.AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss.fff ";
                });
                logging.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                    o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                logging.SetMinimumLevel(LogLevel.Warning);
            },
            configureServices: (_, services) =>
            {
                services.AddSingleton(console);
                // The verb refuses without a default LLM: the host's echo fallback is never taken (#466).
                services.AddSingleton<RunnerHost.EchoFallbackUnannounced>();
                // The provider modules of the tool: a settings file `orkeon run` accepts is accepted here (#472).
                CliLlmProviderModules.AddTo(services);
                addForgeServices?.Invoke(services);
            });

    /// <summary>A <see cref="RunnerHost"/> as the forge sees it.</summary>
    private sealed class CliForgeEngineHost(IHost host, bool hasLanguageModel, IReadOnlyList<string> mountWarnings) : IForgeEngineHost
    {
        public IServiceProvider Services => host.Services;

        public bool HasLanguageModel => hasLanguageModel;

        public IReadOnlyList<string> MountWarnings => mountWarnings;

        public void Dispose() => host.Dispose();
    }
}
