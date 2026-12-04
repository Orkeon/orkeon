using Orkeon.Forge;
using Orkeon.Hosting;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>
/// The terminal side of <c>orkeon forge rephrase &lt;request&gt;</c> (#526): the forge library asks the host's default
/// model once; with <c>--events jsonl</c> the answer is one <c>need.rephrased</c> line, in the terminal the text itself,
/// a refusal or a failure the one sentence on stderr. Exit 1 for a refusal, 2 for a failure.
/// </summary>
internal static class ForgeRephraseVerb
{
    /// <summary>Runs the verb on <paramref name="workshop"/>, whose engine hosts are built on the settings.</summary>
    public static async Task<int> RunAsync(IRunnerConsole console, ForgeWorkshop workshop, ForgeCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(workshop);
        ArgumentNullException.ThrowIfNull(options);

        // The library answers every failure with an outcome (#532): a failing model call is exit 2 with its sentence.
        var events = options.Events ? new JsonLinesForgeEventSink(console.Output) : null;
        var outcome = await workshop.RephraseAsync(options.Need!, events).ConfigureAwait(false);
        return await WriteAsync(console, options, outcome).ConfigureAwait(false);
    }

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
