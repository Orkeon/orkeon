using Orkeon.Constants.Protocol;


namespace Orkeon.Forge;

/// <summary>
/// The Atelier's view of the shared event protocol: the envelope and the emission come from
/// <see cref="ForgeEventStream"/> (BUS-01), this type only adds the typed helpers of the
/// cycle. Forge events carry no crew identity — during the interview no crew is running —
/// so they emit with an empty scope, and the identity fields simply do not appear on the line.
/// </summary>
internal sealed class ForgeEventWriter : ForgeEventStream
{
    /// <summary>Creates a writer of JSON lines over <paramref name="output"/> (stdout in the CLI).</summary>
    public ForgeEventWriter(TextWriter output, TimeProvider? clock = null)
        : base(output, clock)
    {
    }

    /// <summary>Creates a writer over <paramref name="sink"/>, the host's.</summary>
    public ForgeEventWriter(IForgeEventSink sink, TimeProvider? clock = null)
        : base(sink, clock)
    {
    }

    /// <summary>
    /// The forge's own decision circuit (#435) that <c>session.started</c> names; null for a command that designs
    /// nothing, whose line then carries no <c>forgeCircuit</c>.
    /// </summary>
    public ForgeSystemOne? SystemOne { get; set; }

    /// <summary>The warnings held until <c>session.started</c> opens the stream.</summary>
    private readonly List<(string Code, string Message)> _afterStart = [];

    private bool _started;

    /// <summary>Whether <c>session.started</c> was written: the operation announced its session.</summary>
    public bool HasStarted => _started;

    /// <summary>
    /// Whether <c>session.finished</c> was written: the stream is closed, and a failure found later is said as a notice,
    /// never as a second close (#532).
    /// </summary>
    public bool IsFinished { get; private set; }

    /// <summary>
    /// A warning about the session itself, written right after <c>session.started</c> — at once when the session was
    /// already announced. The same order as <c>forge reopen</c>: the stream names the session before it warns about it.
    /// </summary>
    public void WarningAfterStart(string code, string message)
    {
        if (_started)
            Warning(code, message);
        else
            _afterStart.Add((code, message));
    }

    /// <summary>Opening event of a run of the engine, then the warnings held for it.</summary>
    public void SessionStarted(ForgeSession session, bool resumed)
    {
        ArgumentNullException.ThrowIfNull(session);
        EmitSessionStarted(session, resumed);
        _started = true;
        foreach (var (code, message) in _afterStart)
            Warning(code, message);
        _afterStart.Clear();
    }

    private void EmitSessionStarted(ForgeSession session, bool resumed)
    {
        Emit(ForgeEventKinds.SessionStarted, new
        {
            slug = session.Document.Slug,
            // The session's stable id: what its team's forge.json carries, and the
            // one name that survives the folder being moved, renamed or copied. Absent for a
            // session written before the id existed.
            id = session.Document.Id,
            dir = session.Directory,
            format = session.Document.Format,
            // The decision mode of the crew being designed (#431).
            crewDecision = session.CrewDecisionOrDerived(),
            // The forge's own System One circuit (#435), next to the crew's mode and orthogonal to it.
            forgeCircuit = SystemOne?.CircuitName,
            forgeCircuitCause = SystemOne?.Cause,
            // The host circuit's sentence when it has one (#467): where a missing key is read from, never the key.
            forgeCircuitDetail = SystemOne?.Detail,
            // The use case the session is composed from: what a client reopening the
            // session shows again. Absent for a session started from nothing.
            reference = session.Document.Reference,
            resumed,
            // Which build is answering. A client that shows it can tell «this engine reports
            // nothing» from «this engine is too old to report it» — two states that look
            // identical on screen and are fixed in completely different ways.
            engine = ForgeEngineVersion.Current,
            budget = session.Document.Budget.ToEventPayload(),
        });
    }

    /// <summary>The cycle entered a stage.</summary>
    public void StageEntered(ForgeState stage, int iteration) =>
        Emit(ForgeEventKinds.StageEntered, new { stage = Spell(stage), iteration });

    /// <summary>
    /// An anomaly. <paramref name="recoverable"/> says whether the SESSION stays resumable;
    /// <paramref name="terminal"/> whether this process goes no further — a <c>session.finished</c>
    /// follows, or the command returns. Two independent answers: a budget stop is recoverable and
    /// terminal, an invalid edit at the arbitration recoverable and not terminal (#453).
    /// </summary>
    public void Error(string code, string message, bool recoverable, bool terminal) =>
        Emit(ForgeEventKinds.Error, new { code, message, recoverable, terminal });

    /// <summary>
    /// An anomaly with the command a person can run instead: the operating
    /// system refused a schedule verb, and <paramref name="command"/> does by hand what Orkeon
    /// could not. Omitted from the line when there is none.
    /// </summary>
    public void Error(string code, string message, bool recoverable, bool terminal, string? command) =>
        Emit(ForgeEventKinds.Error, new { code, message, recoverable, terminal, command });

    /// <summary>
    /// An anomaly with its <paramref name="cause"/>: the machine-readable reason a refusal
    /// happened — the decision circuit's <c>disabled</c> or <c>no-key</c> when the crew's
    /// decision mode is <c>required</c>. Same <paramref name="terminal"/> obligation as the others.
    /// <paramref name="detail"/> is the circuit's own sentence when it has one (#467), omitted otherwise.
    /// </summary>
    public void ErrorWithCause(string code, string message, bool recoverable, bool terminal, string? cause, string? detail = null) =>
        Emit(ForgeEventKinds.Error, new { code, message, recoverable, terminal, cause, detail });

    /// <summary>
    /// Where a team folder's schedule stands after <c>forge schedule</c>, <c>--check</c> or
    /// <c>forge unschedule</c>: <c>installed</c>, <c>absent</c> or <c>stale</c> — to
    /// reinstall, <c>reason</c> saying why — with the schedule the folder declares, this machine's
    /// OS family, the names of the registration concerned, and for a removal whether one was removed.
    /// </summary>
    public void ScheduleState(ForgeScheduleReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        Emit(ForgeEventKinds.ScheduleState, new
        {
            path = report.TeamDirectory,
            state = Spell(report.State),
            reason = report.Reason,
            expression = report.Expression,
            family = report.Family,
            names = report.Names.Count > 0 ? report.Names : null,
            removed = report.Removed,
        });
    }

    /// <summary>
    /// The session folder followed its team: <paramref name="from"/> and
    /// <paramref name="to"/> are its slugs, <paramref name="dir"/> its new absolute folder — what a
    /// client that reads the session's files next must read from — and <paramref name="suffixed"/>
    /// says the team's own name was already another session's (D-04).
    /// </summary>
    public void SessionRenamed(string from, string to, string dir, bool suffixed) =>
        Emit(ForgeEventKinds.SessionRenamed, new { from, to, dir, suffixed });

    /// <summary>
    /// <c>forge rename</c> renamed a team: <paramref name="from"/> is the folder it
    /// had, <paramref name="path"/> the folder it has now — the same one when the new name keeps
    /// its folder — and <paramref name="name"/> the name every title now carries. The last line of
    /// a rename that stands.
    /// </summary>
    public void TeamRenamed(string from, string path, string name) =>
        Emit(ForgeEventKinds.TeamRenamed, new { from, path, name });

    /// <summary>
    /// Something the command could not do while everything it was asked for stands — a session
    /// folder the disk would not rename after a written promotion. Never an
    /// <c>error</c>: a client that stops on one must not stop here, and the exit code is the
    /// command's own.
    /// </summary>
    public void Warning(string code, string message) =>
        Emit(ForgeEventKinds.Warning, new { code, message });

    /// <summary>Closing event; mirrors the process exit code.</summary>
    public void SessionFinished(string status, int exitCode)
    {
        Emit(ForgeEventKinds.SessionFinished, new { status, exitCode });
        IsFinished = true;
    }

    /// <summary>A schedule state's wire spelling.</summary>
    internal static string Spell(ForgeScheduleState state) => state switch
    {
        ForgeScheduleState.Installed => "installed",
        ForgeScheduleState.Stale => "stale",
        _ => "absent",
    };

    /// <summary>Stage names on the wire are lowercase; the enum spelling stays a C# detail.</summary>
#pragma warning disable CA1308 // lowercase is the wire spelling of the protocol contract, not a comparison normalization
    internal static string Spell(ForgeState state) => state.ToString().ToLowerInvariant();
#pragma warning restore CA1308
}
