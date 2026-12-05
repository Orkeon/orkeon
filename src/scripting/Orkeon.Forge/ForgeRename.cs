using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orkeon.Constants.FileSystem;
using Orkeon.Constants.Protocol;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Forge;

/// <summary>The linked session's folder, moved after its team's: what <c>session.renamed</c> says.</summary>
/// <param name="From">The session's slug before.</param>
/// <param name="To">Its slug now: the team folder's name, suffixed when another session held it.</param>
/// <param name="Directory">Its folder now.</param>
/// <param name="Suffixed">Whether the team folder's name was another session's, so a <c>-2</c>… was added.</param>
internal sealed record ForgeRenamedSession(string From, string To, string Directory, bool Suffixed);

/// <summary>What a rename that stands did.</summary>
internal sealed record ForgeRenameResult
{
    /// <summary>The team folder before.</summary>
    public required string From { get; init; }

    /// <summary>The team folder now — <see cref="From"/> itself when the new name keeps the folder.</summary>
    public required string Directory { get; init; }

    /// <summary>The name every title now carries.</summary>
    public required string Name { get; init; }

    /// <summary>The linked session's folder move; null when no session is linked or its folder already had the name.</summary>
    public ForgeRenamedSession? Session { get; init; }

    /// <summary>The schedule reinstalled under the new name; null when none was installed.</summary>
    public ForgeScheduleReport? Schedule { get; init; }
}

/// <summary>
/// Why a rename did not happen: the code, and the sentence — which says whether everything was put back. The verb
/// returns after it, so its <c>error</c> event is always terminal (#453).
/// </summary>
internal sealed record ForgeRenameFailure(string Code, string Message, bool Recoverable = true);

/// <summary>What <c>forge rename</c> produced: the rename, or the refusal — and what it could not do while succeeding.</summary>
internal sealed record ForgeRenameOutcome
{
    /// <summary>The rename; null when it was refused.</summary>
    public ForgeRenameResult? Result { get; init; }

    /// <summary>The refusal; null when the rename stands.</summary>
    public ForgeRenameFailure? Failure { get; init; }

    /// <summary>Non-fatal messages of a rename that stands, each a <c>warning</c> on the stream.</summary>
    public IReadOnlyList<(string Code, string Message)> Warnings { get; init; } = [];
}

/// <summary>
/// <c>forge rename &lt;team-folder&gt; --name &lt;name&gt;</c>: renames a team, all of it
/// or nothing. In order:
/// <list type="number">
/// <item><description>the new folder name, by the one folder rule (<see cref="FolderSlug"/>) — refused when something is already there (D-03);</description></item>
/// <item><description>the team folder, moved to it;</description></item>
/// <item><description>the session rule R links to the team, its folder following the team's — a copy's original is never touched;</description></item>
/// <item><description>the titles: <c>session.json</c> (and <c>promotedTo</c>), <c>forge.json</c>, the team sidecar <c>team.json</c>, <c>FORGE.md</c>'s title line, the launchers' header;</description></item>
/// <item><description><c>schedule/</c>, regenerated for the folder as it is now — the record of what was installed kept;</description></item>
/// <item><description>the registration the operating system holds, reinstalled under the new name when one ran the team.</description></item>
/// </list>
/// Everything a step changes is journaled first — the folders moved, the files' bytes — and a step
/// that fails puts back everything done before it, the registration last: it reads the former
/// <c>schedule/</c>, which has to be back where it was. Fully offline, no LLM.
/// </summary>
internal static class ForgeTeamRenamer
{
    /// <summary>
    /// The sidecar's writing contract: two spaces, LF line breaks on every
    /// platform, non-ASCII text as the letters themselves — a local file people open, never HTML —
    /// and a final newline at the write.
    /// </summary>
    private static readonly JsonSerializerOptions SidecarOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Renames the team at <paramref name="teamDirectory"/> <paramref name="name"/>. The sessions
    /// rule R reads are <paramref name="workspace"/>'s; the operating system is
    /// <paramref name="host"/>'s, whose clock stamps what is saved.
    /// </summary>
    public static ForgeRenameOutcome Rename(string workspace, string teamDirectory, string name, ForgeScheduleHost host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(host);

        var files = host.Files;
        var team = Path.TrimEndingDirectorySeparator(teamDirectory);
        if (files.TryVirtual(team) is null)
        {
            return Refused(ForgeErrorCodes.TeamUnreadable,
                $"rename names a folder outside the folders the forge's host gave it: '{team}'.", recoverable: false);
        }

        if (!files.DirectoryExists(team) || Path.GetDirectoryName(team) is not { Length: > 0 } parent)
            return Refused(ForgeErrorCodes.TeamUnreadable, $"rename names no team folder: '{team}'.", recoverable: false);

        // Run from the wrong directory, the verb must never move a folder that is not a team's.
        if (!HoldsATeam(files, team))
        {
            return Refused(ForgeErrorCodes.TeamUnreadable,
                $"'{team}' holds no team: no {ForgeTeamRecord.FileName}, no {ConventionalNames.TeamSidecarFile}, no crew — nothing to rename.",
                recoverable: false);
        }

        // (1) The folder rule's name, with a team folder's fallback — the very name a client would
        // give the team at its adoption.
        var folderName = FolderSlug.From(name) ?? FolderSlug.TeamFallback;
        var destination = Path.Combine(parent, folderName);
        var moves = !ForgeScheduler.SamePath(team, destination);
        if (moves && Occupant(files, destination) is { } occupant)
        {
            return Refused(ForgeErrorCodes.RenameTaken,
                $"The name's folder '{destination}' is taken: {occupant} is already there. Choose another name.");
        }

        // Read before anything moves: which session rule R links to the team, what its record
        // says, and whether the operating system runs it.
        var link = ForgeTeamLink.Resolve(workspace, team, files);
        var record = ForgeTeamRecord.TryRead(team, files);
        var warnings = new List<(string Code, string Message)>();
        IReadOnlyList<string> former = [];
        if (moves)
        {
            former = RegistrationToFollow(team, host, warnings, out var refusal);
            if (refusal is not null)
                return new ForgeRenameOutcome { Failure = refusal };
        }

        var now = host.Clock();
        var journal = new RenameJournal(files);
        try
        {
            // (2) The team folder.
            var directory = team;
            if (moves)
            {
                files.MoveDirectory(team, destination);
                journal.Moved(team, destination);
                directory = destination;
            }

            // (3) The linked session follows, then (4) every title.
            var (session, sessionMove) = FollowAndRetitleSession(link, folderName, name, directory, journal, now);
            var artifactName = ForgePromoter.ArtifactName(directory);
            RetitleArtifacts(files, team, directory, name, session?.Document.Slug ?? folderName, artifactName, journal, warnings);

            // (5) schedule/ describes the folder as it is now...
            RegenerateSchedule(files, directory, artifactName, record, journal, now);

            // (6) ...and the registration runs it, under its new name. Last: its undo needs every
            // other undo done first, the former schedule/ back where it was.
            ForgeScheduleReport? reinstalled = null;
            if (former.Count > 0)
            {
                journal.Last($"the registration '{former[0]}'", () => Reregister(host, former, team, artifactName));
                var outcome = new ForgeScheduler(host).Install(directory);
                if (outcome.Failure is { } failure)
                {
                    return RolledBack(journal, failure.Code,
                        $"The team was not renamed: its schedule could not be reinstalled under the new name — {failure.Message}");
                }

                reinstalled = outcome.Report;
                warnings.AddRange(outcome.Warnings);
            }

            return new ForgeRenameOutcome
            {
                Result = new ForgeRenameResult
                {
                    From = team,
                    Directory = directory,
                    Name = name,
                    Session = sessionMove,
                    Schedule = reinstalled,
                },
                Warnings = warnings,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            return RolledBack(journal, ForgeErrorCodes.RenameFailed, $"The team was not renamed: {ex.Message}");
        }
    }

    /// <summary>
    /// Step (3): the session rule R links to the team follows it and is retitled, saved under its
    /// new title and folder. No session: nothing, and no move to report.
    /// </summary>
    private static (ForgeSession? Session, ForgeRenamedSession? Move) FollowAndRetitleSession(
        ForgeTeamLink link, string folderName, string name, string directory, RenameJournal journal, DateTimeOffset now)
    {
        if (link is not { IsLinked: true, Session: { } linked })
            return (null, null);

        var (session, sessionMove) = FollowTeam(linked, folderName, journal, now);
        session.Document.Title = name;
        session.Document.PromotedTo = directory;
        session.Save(now);
        return (session, sessionMove);
    }

    /// <summary>Step (4): every title the folder carries — the record, the sidecar, the card and both launchers.</summary>
    private static void RetitleArtifacts(
        ForgeFiles files,
        string team,
        string directory,
        string name,
        string slug,
        string artifactName,
        RenameJournal journal,
        List<(string Code, string Message)> warnings)
    {
        var formerName = ForgePromoter.ArtifactName(team);
        RetitleRecord(files, directory, name, slug, journal);
        RenameInSidecar(files, directory, name, journal, warnings);
        RewriteFile(files, journal, Path.Combine(directory, ForgePromoter.CardFileName),
            card => ForgePromoter.RetitleCard(card, name));
        foreach (var launcher in new[] { ForgePromoter.PosixLauncherName, ForgePromoter.WindowsLauncherName })
        {
            RewriteFile(files, journal, Path.Combine(directory, launcher),
                text => ForgePromoter.RenameLauncher(text, formerName, artifactName));
        }
    }

    /// <summary>What sits where the team would move: null when nothing does.</summary>
    private static string? Occupant(ForgeFiles files, string path)
    {
        if (files.FileExists(path))
            return "a file";
        if (!files.DirectoryExists(path))
            return null;

        return HoldsATeam(files, path) ? "another team" : "a folder that holds no team";
    }

    /// <summary>The extensions of a crew definition file at a team's root.</summary>
    private static readonly string[] CrewFileExtensions = [".yaml", ".yml", ".ork.ts"];

    /// <summary>
    /// Whether <paramref name="folder"/> holds a team: a promotion's record, the team sidecar, a
    /// <c>crew/</c>, or a crew definition at its root — what an import keeps of a crew folder or of a
    /// single crew file.
    /// </summary>
    private static bool HoldsATeam(ForgeFiles files, string folder) =>
        files.FileExists(Path.Combine(folder, ForgeTeamRecord.FileName))
        || files.FileExists(Path.Combine(folder, ConventionalNames.TeamSidecarFile))
        || files.DirectoryExists(Path.Combine(folder, ForgeYamlRenderer.CrewDirectoryName))
        || files.EnumerateFiles(folder).Any(file =>
            CrewFileExtensions.Any(extension => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The names of this folder's registration that the rename must carry over — one the operating
    /// system still holds, running this team. Empty when there is none: never installed, removed
    /// outside Orkeon since, a copy's inherited block, or installed on another system (said as a
    /// warning). A registration that runs the team although it declares no schedule any more cannot
    /// follow it, and neither can one the OS cannot be asked about: both refuse the rename, nothing
    /// touched. One disabled by hand follows it, and is enabled again — as <c>forge schedule</c> does.
    /// </summary>
    private static IReadOnlyList<string> RegistrationToFollow(
        string team,
        ForgeScheduleHost host,
        List<(string Code, string Message)> warnings,
        out ForgeRenameFailure? refusal)
    {
        refusal = null;
        if (ForgeScheduleInstallation.TryRead(team, host.Files) is not { Names.Count: > 0 } installed)
            return [];

        var check = new ForgeScheduler(host).Check(team);
        if (check.Failure is { } unanswered)
        {
            refusal = new ForgeRenameFailure(unanswered.Code,
                $"The team was not renamed: whether its schedule is installed could not be checked — {unanswered.Message}");
            return [];
        }

        var report = check.Report!;
        if (report.State == ForgeScheduleState.Absent)
        {
            if (report.Reason == ForgeScheduleReasons.OtherSystem)
            {
                warnings.Add((ForgeErrorCodes.ScheduleOtherSystem,
                    $"This team's schedule was installed on {installed.Family}: there, '{string.Join("', '", installed.Names)}' still runs its former folder — reinstall it there with `orkeon forge schedule`."));
            }

            return [];
        }

        if (report.Reason == ForgeScheduleReasons.Undeclared)
        {
            refusal = new ForgeRenameFailure(ForgeErrorCodes.ScheduleStillInstalled,
                $"The team was not renamed: '{string.Join("', '", installed.Names)}' still runs it although it declares no schedule any more,"
                + $" and would be left running a folder that no longer exists. Remove it with `orkeon forge unschedule \"{team}\"`, then rename.");
            return [];
        }

        return installed.Names;
    }

    /// <summary>
    /// The session's folder takes the team folder's name, journaled: the move, and the
    /// bytes <c>session.json</c> had before — the move itself rewrites it under the new slug.
    /// </summary>
    private static (ForgeSession Session, ForgeRenamedSession? Move) FollowTeam(
        ForgeSession session, string folderName, RenameJournal journal, DateTimeOffset now)
    {
        var file = Path.Combine(session.Directory, ForgeSession.SessionFileName);
        var original = session.Files.ReadAllBytes(file);
        if (session.FolderNameAfter(folderName) is not { } slug)
        {
            journal.Keep(file, original);
            return (session, null);
        }

        var moved = session.MoveTo(slug, now);
        journal.Moved(session.Directory, moved.Directory);
        journal.Keep(Path.Combine(moved.Directory, ForgeSession.SessionFileName), original);
        return (moved, new ForgeRenamedSession(
            session.Document.Slug, slug, moved.Directory, Suffixed: !string.Equals(slug, ForgeSession.FolderBaseName(folderName), StringComparison.Ordinal)));
    }

    /// <summary>The record's title and slug; a folder without a readable record keeps having none.</summary>
    private static void RetitleRecord(ForgeFiles files, string directory, string name, string slug, RenameJournal journal)
    {
        if (ForgeTeamRecord.TryRead(directory, files) is null)
            return;

        journal.Snapshot(Path.Combine(directory, ForgeTeamRecord.FileName));
        ForgeTeamRecord.Retitle(directory, name, slug, files);
    }

    /// <summary>
    /// The name in the team sidecar, every other field — known to this build or not — as
    /// it was. A sidecar that is not a JSON object is left alone and said: the rename stands.
    /// </summary>
    private static void RenameInSidecar(
        ForgeFiles files, string directory, string name, RenameJournal journal, List<(string Code, string Message)> warnings)
    {
        var file = Path.Combine(directory, ConventionalNames.TeamSidecarFile);
        if (!files.FileExists(file))
            return;

        JsonObject? sidecar;
        try
        {
            sidecar = JsonNode.Parse(files.ReadAllText(file)) as JsonObject;
        }
        catch (JsonException)
        {
            sidecar = null;
        }

        if (sidecar is null)
        {
            warnings.Add((ForgeErrorCodes.RenameSidecarUnreadable,
                $"{ConventionalNames.TeamSidecarFile} could not be read: the name it records was left as it was."));
            return;
        }

        journal.Snapshot(file);
        sidecar["name"] = name;
        files.WriteAllText(file, sidecar.ToJsonString(SidecarOptions) + "\n");
    }

    /// <summary><paramref name="file"/> rewritten by <paramref name="rewrite"/>, journaled; absent, or unchanged, it is not touched.</summary>
    private static void RewriteFile(ForgeFiles files, RenameJournal journal, string file, Func<string, string> rewrite)
    {
        if (!files.FileExists(file))
            return;

        var text = files.ReadAllText(file);
        var rewritten = rewrite(text);
        if (string.Equals(text, rewritten, StringComparison.Ordinal))
            return;

        journal.Snapshot(file);
        files.WriteAllText(file, rewritten);
    }

    /// <summary><c>schedule/</c> regenerated when the team declares a schedule and its artifacts describe another folder or name.</summary>
    private static void RegenerateSchedule(
        ForgeFiles files,
        string directory, string artifactName, ForgeTeamRecord? record, RenameJournal journal, DateTimeOffset now)
    {
        if (record?.Schedule?.Expression is not { } expression || !ForgeSchedule.TryParse(expression, out var schedule, out _))
            return;

        journal.SnapshotDirectory(Path.Combine(directory, ForgePromoter.ScheduleDirectoryName));
        ForgePromoter.EnsureScheduleArtifacts(directory, artifactName, schedule!, now, files);
    }

    /// <summary>
    /// The undo of a reinstall, once <paramref name="team"/> and its <c>schedule/</c> are back: the
    /// new name's registration removed, and the former one registered again from that
    /// <c>schedule/</c> — the artifacts it was made from — unless the OS still holds it running the
    /// team's launcher. Throws what the OS answered, for the journal to name.
    /// </summary>
    private static void Reregister(ForgeScheduleHost host, IReadOnlyList<string> formerNames, string team, string artifactName)
    {
        var adapter = host.Adapter;
        var names = adapter.NamesFor(artifactName);
        if (!names.SequenceEqual(formerNames, StringComparer.Ordinal))
            Ensure(adapter.Remove(names));

        var launcher = adapter.LauncherOf(team);
        var probe = adapter.Probe(formerNames);
        if (probe.Refusal is { } refusal)
            throw new IOException(refusal);
        if (probe.Exists && ForgeScheduler.SameLauncher(probe.Launcher, launcher))
            return;

        Ensure(adapter.Install(new ForgeScheduleTarget(
            team, Path.Combine(team, ForgePromoter.ScheduleDirectoryName), launcher, formerNames)
        {
            Files = host.Files,
        }));
    }

    private static void Ensure(ForgeScheduleOsOutcome outcome)
    {
        if (outcome.Refusal is { } refusal)
            throw new IOException(refusal);
    }

    private static ForgeRenameOutcome Refused(string code, string message, bool recoverable = true) =>
        new() { Failure = new ForgeRenameFailure(code, message, recoverable) };

    /// <summary>Everything undone, and the refusal says so — or names what could not be put back.</summary>
    private static ForgeRenameOutcome RolledBack(RenameJournal journal, string code, string message)
    {
        var kept = journal.Rollback();
        return Refused(code, kept.Count == 0
            ? $"{message} Everything is as it was."
            : $"{message} These could not be put back: {string.Join("; ", kept)}.");
    }

    /// <summary>
    /// What a rename did, and how to undo it: each folder moved, each file's bytes before its first
    /// rewrite, each directory's files before it was regenerated. The undo runs backwards — a file
    /// is put back while its folder is still where the rename took it, then the folder goes back —
    /// and what must wait for every folder to be back runs after all of it.
    /// </summary>
    private sealed class RenameJournal(ForgeFiles files)
    {
        private readonly List<(string What, Action Undo)> _undo = [];
        private readonly List<(string What, Action Undo)> _last = [];
        private readonly HashSet<string> _kept = new(StringComparer.Ordinal);

        /// <summary>A folder moved from <paramref name="from"/> to <paramref name="to"/>.</summary>
        public void Moved(string from, string to) =>
            _undo.Add(($"'{to}' back to '{from}'", () => files.MoveDirectory(to, from)));

        /// <summary><paramref name="file"/>'s bytes, as they were before the rename touched it — read before this call.</summary>
        public void Keep(string file, byte[] content)
        {
            if (_kept.Add(file))
                _undo.Add(($"'{file}'", () => files.WriteAllBytes(file, content)));
        }

        /// <summary><paramref name="file"/>'s bytes, as they are now — before its first rewrite.</summary>
        public void Snapshot(string file)
        {
            if (!_kept.Contains(file))
                Keep(file, files.ReadAllBytes(file));
        }

        /// <summary><paramref name="directory"/>'s files as they are now — or that there is no such directory.</summary>
        public void SnapshotDirectory(string directory)
        {
            var kept = files.DirectoryExists(directory)
                ? files.EnumerateFiles(directory, recursive: true)
                    .Select(file => (Path.GetRelativePath(directory, file), files.ReadAllBytes(file)))
                    .ToList()
                : null;

            _undo.Add(($"'{directory}'", () =>
            {
                files.DeleteDirectory(directory, recursive: true);
                if (kept is null)
                    return;

                files.CreateDirectory(directory);
                foreach (var (relative, content) in kept)
                {
                    var path = Path.Combine(directory, relative);
                    files.CreateDirectory(Path.GetDirectoryName(path)!);
                    files.WriteAllBytes(path, content);
                }
            }));
        }

        /// <summary>An undo that runs once every other one ran: the folders are back.</summary>
        public void Last(string what, Action undo) => _last.Add((what, undo));

        /// <summary>Undoes everything, backwards; returns what could not be put back, in words.</summary>
        public List<string> Rollback()
        {
            var failed = new List<string>();
            foreach (var (what, undo) in Enumerable.Reverse(_undo).Concat(Enumerable.Reverse(_last)))
            {
                try
                {
                    undo();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
                {
                    failed.Add($"{what} ({ex.Message})");
                }
            }

            return failed;
        }
    }
}
