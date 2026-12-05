namespace Orkeon.Constants.Protocol;

/// <summary>
/// The event kinds <c>orkeon forge</c> exchanges with whatever drives it, and that the forge library (#526) hands a
/// host.
/// <para>
/// Same protocol as the run stream — one JSON document per line, the envelope of <see cref="RunEventKinds"/> — and the
/// same reason to declare the vocabulary once: the forge emits, a client (Studio, a web host) reads, and a kind one
/// side spells differently is skipped without an error. The model calls of a cycle travel under the run stream's own
/// kinds (<see cref="RunEventKinds.LlmCallStarted"/> and its siblings). <see cref="All"/> is the set a consumer asserts
/// against; <see cref="Inbound"/> the kinds a client writes on stdin.
/// </para>
/// </summary>
public static class ForgeEventKinds
{
    /// <summary>Opening event of a session's operation: its slug, id, state, format, budget and circuits.</summary>
    public const string SessionStarted = "session.started";

    /// <summary>
    /// Closing event of a cycle, a resume, a promotion and a reopen: the session's status word and the exit code.
    /// Schedule, rename and rephrase open no session and emit none: their stream ends with its last event.
    /// </summary>
    public const string SessionFinished = "session.finished";

    /// <summary>The cycle entered a stage (<c>brief</c>, <c>blueprint</c>, <c>render</c>, …).</summary>
    public const string StageEntered = "stage.entered";

    /// <summary>The assistant said something to the person.</summary>
    public const string AssistantMessage = "assistant.message";

    /// <summary>The interview produced the brief.</summary>
    public const string BriefReady = "brief.ready";

    /// <summary>The assistant proposed the folders the team reads and writes.</summary>
    public const string FoldersProposed = "folders.proposed";

    /// <summary>
    /// Both ways. Outbound: the fill step, after <see cref="BriefReady"/> named folders kept inside the team — for each
    /// held folder its <c>path</c> and how many <c>entries</c> the person dropped in it
    /// (<c>{ folders: [{ path, entries }] }</c>, <c>entries</c> a count). Inbound: the person says the fill step is
    /// settled; the line needs only its <c>kind</c>.
    /// </summary>
    public const string FoldersFilled = "folders.filled";

    /// <summary>The draft crew (the blueprint) is ready.</summary>
    public const string BlueprintReady = "blueprint.ready";

    /// <summary>A file of the crew was written.</summary>
    public const string FileWritten = "file.written";

    /// <summary>The crew's validation answered.</summary>
    public const string ValidationResult = "validation.result";

    /// <summary>A repair of a crew the validation refused started.</summary>
    public const string RepairStarted = "repair.started";

    /// <summary>A trial run started.</summary>
    public const string RunStarted = "run.started";

    /// <summary>A task of a trial run completed.</summary>
    public const string TaskCompleted = "task.completed";

    /// <summary>A trial run finished.</summary>
    public const string RunFinished = "run.finished";

    /// <summary>The judge's verdict on the trial.</summary>
    public const string VerdictReady = "verdict.ready";

    /// <summary>The cycle waits for the person's arbitration.</summary>
    public const string DecisionNeeded = "decision.needed";

    /// <summary>The cost and the budget moved.</summary>
    public const string CostUpdated = "cost.updated";

    /// <summary>The forge's own System One answered a question of the cycle.</summary>
    public const string SystemOneAnswered = "systemone.answered";

    /// <summary>A ready session was promoted to a team folder.</summary>
    public const string Promoted = "promoted";

    /// <summary>A promoted team folder was reopened.</summary>
    public const string TeamReopened = "team.reopened";

    /// <summary>A team was renamed.</summary>
    public const string TeamRenamed = "team.renamed";

    /// <summary>A session's folder followed its team's new name.</summary>
    public const string SessionRenamed = "session.renamed";

    /// <summary>Where a team folder's schedule stands with the operating system.</summary>
    public const string ScheduleState = "schedule.state";

    /// <summary>The answer of <c>forge rephrase</c>: the rewritten request and the original.</summary>
    public const string NeedRephrased = "need.rephrased";

    /// <summary>Something the person should know; the operation goes on.</summary>
    public const string Warning = "warning";

    /// <summary>A refusal or a failure, with its code and whether it ends the operation.</summary>
    public const string Error = "error";

    /// <summary>Inbound: the person's message.</summary>
    public const string UserMessage = "user.message";

    /// <summary>Inbound: the person's arbitration, answering <see cref="DecisionNeeded"/>.</summary>
    public const string DecisionMade = "decision.made";

    /// <summary>Inbound: the amended blueprint that follows an <c>edit</c> decision.</summary>
    public const string BlueprintEdited = "blueprint.edited";

    /// <summary>Inbound: the folders the person confirms, answering <see cref="FoldersProposed"/>.</summary>
    public const string FoldersConfirmed = "folders.confirmed";

    /// <summary>Every kind the forge emits.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        SessionStarted, SessionFinished, StageEntered, AssistantMessage, BriefReady, FoldersProposed, FoldersFilled,
        BlueprintReady, FileWritten, ValidationResult, RepairStarted, RunStarted, TaskCompleted, RunFinished,
        VerdictReady, DecisionNeeded, CostUpdated, SystemOneAnswered, Promoted, TeamReopened, TeamRenamed,
        SessionRenamed, ScheduleState, NeedRephrased, Warning, Error,
    ];

    /// <summary>Every kind a client writes on the forge's stdin; <see cref="FoldersFilled"/> goes both ways.</summary>
    public static IReadOnlyList<string> Inbound { get; } = [UserMessage, DecisionMade, BlueprintEdited, FoldersConfirmed, FoldersFilled];
}
