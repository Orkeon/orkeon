using Orkeon.Forge;
using Orkeon.Forge.UseCases;

namespace Orkeon.Scripting.Cli.Commands.UseCases;

/// <summary>
/// How the <c>orkeon</c> tool tells its user where the use-case ids are listed: the library's unknown-id sentence
/// (<see cref="UnknownUseCase.Message"/>) is host-neutral, so the tool adds its own command to it — on
/// <c>orkeon usecases</c> and on <c>orkeon forge --reference</c> alike.
/// </summary>
internal static class UnknownUseCaseHint
{
    /// <summary>The sentence naming the command that lists every id.</summary>
    public const string ListHint = "`orkeon usecases list` shows every id.";

    /// <summary>The library's sentence for <paramref name="id"/>, followed by <see cref="ListHint"/>.</summary>
    public static string Message(string id) => $"{UnknownUseCase.Message(id)} {ListHint}";

    /// <summary>
    /// After <c>orkeon forge</c> composed with <paramref name="request"/>: when the outcome is the refusal of an unknown
    /// reference (<c>USECASES-UNKNOWN-ID</c>), says on <paramref name="errorOutput"/> how to list the ids. The refusal
    /// itself was already written — a notice on a terminal, an error event on the stream; stdout is left untouched.
    /// </summary>
    public static async Task AfterComposeAsync(TextWriter errorOutput, ForgeComposeRequest request, ForgeOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(errorOutput);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.ExitCode == ForgeOutcome.ExitRefused
            && request.Reference is { } id
            && string.Equals(outcome.Message, UnknownUseCase.Message(id), StringComparison.Ordinal))
        {
            await errorOutput.WriteLineAsync($"orkeon forge: {ListHint}").ConfigureAwait(false);
        }
    }
}
