using Orkeon.Domain.SharedKernel;
using Orkeon.Forge;
using Orkeon.Hosting;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>
/// The terminal side of <c>orkeon forge rephrase &lt;request&gt;</c> (#526): the forge library asks the host's default
/// model once; with <c>--events jsonl</c> the answer is one <c>need.rephrased</c> line, in the terminal the text itself,
/// a refusal the one sentence on stderr. Exit 1 for a refusal.
/// </summary>
internal static class ForgeRephraseVerb
{
    /// <summary>Runs the verb on <paramref name="workshop"/>, whose engine hosts are built on the settings.</summary>
    public static async Task<int> RunAsync(IRunnerConsole console, ForgeWorkshop workshop, ForgeCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(workshop);
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            var events = options.Events ? new JsonLinesForgeEventSink(console.Output) : null;
            var outcome = await workshop.RephraseAsync(options.Need!, events).ConfigureAwait(false);
            return await WriteAsync(console, options, outcome).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the CLI boundary: a model call that fails is exit 2 with its sentence (#473)
        catch (Exception ex)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {ForgeWorkshop.Explain(ex)}").ConfigureAwait(false);
            return ForgeOutcome.ExitFailed;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// The verb once the host is built: what <paramref name="provider"/> answers, written the verb's way — the stream
    /// when <paramref name="events"/> is given, the terminal otherwise.
    /// </summary>
    internal static async Task<int> AnswerAsync(
        IRunnerConsole console, ForgeCommandOptions options, ForgeEventWriter? events, ILlmProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);

        var outcome = await ForgeWorkshop.AnswerAsync(provider, options.Need!, events, CancellationToken.None).ConfigureAwait(false);
        return await WriteAsync(console, options with { Events = events is not null }, outcome).ConfigureAwait(false);
    }

    /// <summary>The host of the verb, as the forge library asks the tool for it.</summary>
    internal static Microsoft.Extensions.Hosting.IHost BuildHost(IRunnerConsole console, string? settingsPath, ForgeEventWriter? events) =>
        CliForgeEngineHostFactory.BuildRephraseHost(console, settingsPath, events is null
            ? null
            : services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Orkeon.Application.Interfaces.Ports.ILlmCallObserver>(
                services, new Orkeon.Hosting.Runs.RunEventsLlmCallObserver(events, TimeProvider.System)));

    private static async Task<int> WriteAsync(IRunnerConsole console, ForgeCommandOptions options, ForgeRephraseOutcome outcome)
    {
        // With --events the stream already carries the answer or the refusal.
        if (options.Events)
            return outcome.ExitCode;

        if (outcome.Text is { } text)
            await console.Output.WriteLineAsync(text).ConfigureAwait(false);
        else
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {outcome.Message}").ConfigureAwait(false);
        return outcome.ExitCode;
    }
}
