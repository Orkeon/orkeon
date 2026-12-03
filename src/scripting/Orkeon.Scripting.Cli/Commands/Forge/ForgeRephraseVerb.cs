using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.SharedKernel;
using Orkeon.Forge;
using Orkeon.Hosting;
using Orkeon.Hosting.Runs;
using Orkeon.Infrastructure.LLMs.Profiles;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>The terminal side of <c>orkeon forge rephrase</c>: the host on the settings file, the answer on the console.</summary>
internal static class ForgeRephraseVerb
{
    private const int ExitError = 1;
    private const string SettingsRefusedCode = ForgeRephrase.SettingsRefusedCode;
    private const string LlmUnavailableCode = ForgeRephrase.LlmUnavailableCode;
    private const string EmptyCode = ForgeRephrase.EmptyCode;
    private const string EventKind = ForgeRephrase.EventKind;

    /// <summary>Runs the verb: builds the host on the settings, asks the default LLM once, answers.</summary>
    public static async Task<int> RunAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(options);

        var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, workspace, console.ErrorOutput);
        var events = options.Events ? new ForgeEventWriter(console.Output) : null;
        IHost host;
        try
        {
            host = BuildHost(console, settingsPath, events);
        }
        catch (RunnerSettingsException ex)
        {
            // A setting the host refuses is a refusal like the verb's others, exit 1 (GAP-35, #473):
            // the error line for a client that reads the events, the sentence on stderr otherwise.
            if (events is not null)
                events.Error(SettingsRefusedCode, ex.Message, recoverable: false, terminal: true);
            else
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {ex.Message}").ConfigureAwait(false);
            return ExitError;
        }

        using (host)
        {
            // The host's own predicate: a section holding profiles alone wires the echo provider, not a model.
            var provider = LlmSettings.HasDefault(host.Services.GetRequiredService<IConfiguration>())
                ? host.Services.GetService<ILlmProvider>()
                : null;
            return await AnswerAsync(console, options, events, provider).ConfigureAwait(false);
        }
    }

    /// <summary>The verb's host: the settings, the console, the tool's provider modules, no agent-facing mount.</summary>
    internal static IHost BuildHost(IRunnerConsole console, string? settingsPath, ForgeEventWriter? events) =>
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
                if (events is not null)
                    services.AddSingleton<ILlmCallObserver>(new RunEventsLlmCallObserver(events, TimeProvider.System));
            });

    /// <summary>
    /// The verb once the host is built: refuses without <paramref name="provider"/>
    /// (<c>FORGE-LLM-UNAVAILABLE</c>), asks it once, refuses an answer it did not give
    /// (<c>FORGE-REPHRASE-EMPTY</c>) or writes the rewritten request.
    /// </summary>
    internal static async Task<int> AnswerAsync(
        IRunnerConsole console, ForgeCommandOptions options, ForgeEventWriter? events, ILlmProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);

        if (provider is null)
        {
            const string Message = "no LLM is configured — run `orkeon init`, or pass --settings.";
            if (events is not null)
                events.Error(LlmUnavailableCode, Message, recoverable: false, terminal: true);
            else
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {Message}").ConfigureAwait(false);
            return ExitError;
        }

        var rewritten = await ForgeRephrase.RewriteAsync(provider, options.Need!, events, CancellationToken.None).ConfigureAwait(false);
        if (rewritten is null)
        {
            const string Message = "the model gave no rewritten request.";
            if (events is not null)
                events.Error(EmptyCode, Message, recoverable: false, terminal: true);
            else
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {Message}").ConfigureAwait(false);
            return ExitError;
        }

        if (events is not null)
            events.Emit(EventKind, new { text = rewritten, original = options.Need });
        else
            await console.Output.WriteLineAsync(rewritten).ConfigureAwait(false);
        return 0;
    }

}
