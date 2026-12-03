using Orkeon.Domain.FileSystem;

namespace Orkeon.Forge;

/// <summary>
/// Rule R (<see cref="TeamSessionLink"/>) over the forge's own files: a team
/// folder's <c>forge.json</c>, the workspace's sessions, and the record of the folder a session
/// names. The rule itself lives in Orkeon.Domain, once for the CLI and any other client; this type only
/// reads what it needs — the verbs that act on a team folder (<c>reopen</c>, the re-adoption of
/// <c>promote</c>) ask here, never by comparing paths themselves.
/// </summary>
/// <param name="Kind">Rule R's verdict on the folder.</param>
/// <param name="Session">
/// The session carrying the folder's id, whenever one does: the linked one, or — for a copy —
/// its original's. Null when no session carries it.
/// </param>
internal sealed record ForgeTeamLink(TeamSessionLinkKind Kind, ForgeSession? Session)
{
    /// <summary>Whether the folder is linked to <see cref="Session"/> — where <c>promotedTo</c> says, or moved there since.</summary>
    public bool IsLinked => TeamSessionLink.IsLinked(Kind);

    /// <summary>Rule R's verdict on <paramref name="teamDirectory"/> among the sessions of <paramref name="workspaceDirectory"/>.</summary>
    public static ForgeTeamLink Resolve(string workspaceDirectory, string teamDirectory, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        files ??= ForgeFiles.Default;

        var teamId = ForgeTeamRecord.ReadSessionId(teamDirectory, files);
        var session = teamId is { } id ? ForgeSession.FindById(workspaceDirectory, id, files) : null;
        return new ForgeTeamLink(
            TeamSessionLink.Resolve(teamDirectory, teamId, session?.Promotion, directory => ForgeTeamRecord.ReadSessionId(directory, files)),
            session);
    }

    /// <summary>
    /// Rule R's verdict on <paramref name="teamDirectory"/> for one given session — the question a
    /// re-adoption asks of a non-empty destination: is it this session's folder? A folder carrying
    /// another id answers <see cref="TeamSessionLinkKind.NoSession"/>.
    /// </summary>
    public static TeamSessionLinkKind Of(ForgeSession session, string teamDirectory)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);

        return TeamSessionLink.Resolve(
            teamDirectory,
            ForgeTeamRecord.ReadSessionId(teamDirectory, session.Files),
            session.Promotion,
            directory => ForgeTeamRecord.ReadSessionId(directory, session.Files));
    }
}
