using System.Text.Json;

namespace Orkeon.Forge;

/// <summary>
/// Where the user's side of the conversation comes from: the terminal in interactive mode,
/// the JSONL stdin in <c>--events</c> mode, a script in the tests. Returning null means the
/// channel closed — the engine treats it as an interruption, never as an answer.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public interface IForgeUserChannel
{
    /// <summary>Reads the user's next message.</summary>
    Task<string?> ReadUserMessageAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads the user's arbitration among <paramref name="options"/> (a
    /// <c>decision.needed</c> was emitted first). Anything outside the options is asked
    /// again; null means the channel closed.
    /// </summary>
    Task<string?> ReadDecisionAsync(IReadOnlyList<string> options, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the amended blueprint that must follow a <c>decision.made {edit}</c>, as raw
    /// JSON. The engine validates it in full — this only carries it. Null means the
    /// channel closed.
    /// </summary>
    Task<string?> ReadBlueprintAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads the folder list the user confirms after a <c>folders.proposed</c>:
    /// <paramref name="proposed"/> as it is, or amended — renamed, re-roled, bound to a real
    /// directory. The engine validates what comes back; this only carries it. Null means the
    /// channel closed.
    /// </summary>
    Task<IReadOnlyList<ForgeFolder>?> ReadFoldersAsync(
        IReadOnlyList<ForgeFolder> proposed, CancellationToken cancellationToken);

    /// <summary>
    /// Waits for the user to settle the fill step after a <c>brief.ready</c> that named folders
    /// kept inside the team: the files are in <paramref name="held"/>, or there is
    /// nothing to put there. False means the channel closed.
    /// </summary>
    Task<bool> ReadFolderFillAsync(IReadOnlyList<ForgeFolder> held, CancellationToken cancellationToken);
}
