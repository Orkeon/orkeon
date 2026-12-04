namespace Orkeon.Constants.Protocol;

/// <summary>
/// The <c>code</c> a <see cref="ForgeEventKinds.Error"/> or <see cref="ForgeEventKinds.Warning"/> event of the forge
/// carries (SPEC-ORKEON-FORGE §6, #532): what <c>orkeon forge --events jsonl</c> writes and the forge library (#526)
/// hands a host, spelled once so a client compares against a constant rather than a literal. A refusal of a use case
/// the catalogue does not hold carries the catalogue's own code (<c>USECASES-UNKNOWN-ID</c>).
/// </summary>
public static class ForgeErrorCodes
{
    /// <summary>
    /// A <c>warning</c>: the settings declare a virtual root twice and the forge has no selector, so no entry of it is
    /// mounted (CH-12).
    /// </summary>
    public const string MountAmbiguous = "FORGE-MOUNT-AMBIGUOUS";

    /// <summary>The interview could not produce a schema-valid brief.</summary>
    public const string BriefIncomplete = "FORGE-BRIEF-INCOMPLETE";

    /// <summary>
    /// The folder list a client confirmed breaks the rules: a malformed or reserved root, a root twice, no output, a
    /// directory that is not there. Recoverable: the folders are proposed again.
    /// </summary>
    public const string FoldersInvalid = "FORGE-FOLDERS-INVALID";

    /// <summary>The assistant could not produce a schema-valid blueprint.</summary>
    public const string BlueprintInvalid = "FORGE-BLUEPRINT-INVALID";

    /// <summary>A blueprint names a tool absent from the injected catalogue.</summary>
    public const string ToolUnknown = "FORGE-TOOL-UNKNOWN";

    /// <summary>The rendered crew failed validation beyond the repair attempts.</summary>
    public const string ValidationFailed = "FORGE-VALIDATION-FAILED";

    /// <summary>A session file is missing or unreadable where the cycle needs it.</summary>
    public const string SessionCorrupt = "FORGE-SESSION-CORRUPT";

    /// <summary>The promotion could not write its folder; the session stays ready, retryable.</summary>
    public const string PromoteFailed = "FORGE-PROMOTE-FAILED";

    /// <summary>
    /// A <c>warning</c> of <c>forge promote</c>: the team's command is longer than a <c>cmd</c> command holds once
    /// expanded, so its <c>run.cmd</c> launches nothing and says why; <c>run.sh</c> is complete. The promotion stands.
    /// </summary>
    public const string LauncherTooLong = "FORGE-LAUNCHER-TOO-LONG";

    /// <summary>
    /// A settings file the engine host refuses at its start (#473, #475): a cycle's, or the one of <c>forge rephrase</c>.
    /// The message is the host's own sentence.
    /// </summary>
    public const string SettingsRefused = "FORGE-SETTINGS-REFUSED";

    /// <summary>A command was asked of a session that is not where that command applies.</summary>
    public const string InvalidState = "FORGE-INVALID-STATE";

    /// <summary>
    /// A request the verb cannot act on, refused before anything is written (#532): an unknown format or crew decision
    /// mode, a cycle without the person's channel, an adoption without its session, a read folder that is no
    /// directory, a resume that would change the session's format or decision mode, a blank need to rephrase.
    /// </summary>
    public const string RequestInvalid = "FORGE-REQUEST-INVALID";

    /// <summary>
    /// A slug that names no session of the workspace (#532): none by that name, or a slug that is not one - rooted, with
    /// a separator, <c>.</c> or <c>..</c>, ending with a dot or a space, or reaching outside the sessions folder.
    /// </summary>
    public const string SessionUnknown = "FORGE-SESSION-UNKNOWN";

    /// <summary>A session renders a script crew and the script toolchain (esbuild) is not installed.</summary>
    public const string EsbuildMissing = "FORGE-ESBUILD-MISSING";

    /// <summary>
    /// A <c>warning</c>: the promotion is written, but the session folder could not take the team folder's name. The
    /// team is linked to its session by the id either way.
    /// </summary>
    public const string SessionNotRenamed = "FORGE-SESSION-NOT-RENAMED";

    /// <summary>
    /// <c>forge reopen</c> found no crew it can read back into a plan under the team folder; the schedule verbs and
    /// <c>forge rename</c> say it too of a folder outside the forge's file system or not there, and the schedule verbs
    /// of one that holds no launcher, <c>forge rename</c> of one that holds no team.
    /// </summary>
    public const string TeamUnreadable = "FORGE-TEAM-UNREADABLE";

    /// <summary>
    /// A path the host's file system refuses (#532): a workspace, a read folder or a destination outside the folders
    /// the forge's host gave it, or an access its mounts deny on the way. Before any session is opened the stream
    /// closes on <c>failed</c>.
    /// </summary>
    public const string PathOutside = "FORGE-PATH-OUTSIDE";

    /// <summary><c>forge schedule</c> was asked to install the schedule of a folder that declares none.</summary>
    public const string ScheduleNone = "FORGE-SCHEDULE-NONE";

    /// <summary>
    /// The operating system refused a schedule verb; the <c>error</c>'s <c>command</c> is what a person can run
    /// instead.
    /// </summary>
    public const string ScheduleRefused = "FORGE-SCHEDULE-REFUSED";

    /// <summary>The name a folder's schedule takes is already registered for another team folder: never replaced.</summary>
    public const string ScheduleNameTaken = "FORGE-SCHEDULE-NAME-TAKEN";

    /// <summary>
    /// A <c>warning</c>: the registration a folder's record names belongs to the folder it was copied from, and is
    /// left in place.
    /// </summary>
    public const string ScheduleNotOwned = "FORGE-SCHEDULE-NOT-OWNED";

    /// <summary>
    /// A <c>warning</c>: the registration a folder's record names was made on another operating system family.
    /// </summary>
    public const string ScheduleOtherSystem = "FORGE-SCHEDULE-OTHER-SYSTEM";

    /// <summary>A <c>warning</c>: the schedule is removed, but files that described it could not all be deleted.</summary>
    public const string ScheduleFilesKept = "FORGE-SCHEDULE-FILES-KEPT";

    /// <summary>
    /// A <c>warning</c> of <c>forge promote</c>: the folder's registration still runs the team after a re-adoption
    /// dropped the schedule. <c>forge rename</c> refuses with it too.
    /// </summary>
    public const string ScheduleStillInstalled = "FORGE-SCHEDULE-STILL-INSTALLED";

    /// <summary><c>forge rename</c>: the folder the new name gives the team is already there. Nothing moved.</summary>
    public const string RenameTaken = "FORGE-RENAME-TAKEN";

    /// <summary>
    /// <c>forge rename</c>: the disk refused a step. Everything done before it was put back, or the message names what
    /// could not be.
    /// </summary>
    public const string RenameFailed = "FORGE-RENAME-FAILED";

    /// <summary>A <c>warning</c> of <c>forge rename</c>: the team's sidecar could not be read; the rename stands.</summary>
    public const string RenameSidecarUnreadable = "FORGE-RENAME-SIDECAR-UNREADABLE";

    /// <summary>A stage has no runner in this build: an engine invariant, not a user error.</summary>
    public const string EngineIncomplete = "FORGE-ENGINE-INCOMPLETE";

    /// <summary>A stage returned a trigger the state machine refuses from the current stage.</summary>
    public const string EngineInvalidTransition = "FORGE-ENGINE-INVALID-TRANSITION";

    /// <summary>A stage reported an unrecoverable error of its own.</summary>
    public const string StageFailed = "FORGE-STAGE-FAILED";

    /// <summary>A budget dimension ran out: hard stop, the session stays resumable.</summary>
    public const string BudgetExhausted = "FORGE-BUDGET-EXHAUSTED";

    /// <summary>A stage threw something nobody expected: reported, never swallowed.</summary>
    public const string EngineCrashed = "FORGE-ENGINE-CRASHED";

    /// <summary>No language model is configured: the forge refuses rather than interview a fallback.</summary>
    public const string LlmUnavailable = "FORGE-LLM-UNAVAILABLE";

    /// <summary><c>forge rephrase</c>: the model answered nothing usable.</summary>
    public const string RephraseEmpty = "FORGE-REPHRASE-EMPTY";

    /// <summary>
    /// <c>forge rephrase</c>: the model call failed (#532) — the provider threw, or the engine host could not be built
    /// for a reason other than its settings. The message is the failure's sentence; the operation ends with exit 2.
    /// </summary>
    public const string RephraseFailed = "FORGE-REPHRASE-FAILED";

    /// <summary>
    /// The refusal of a <c>required</c> crew's trial when the host's decision circuit is off (#431); the <c>error</c>
    /// carries its <c>cause</c>.
    /// </summary>
    public const string DecisionUnavailable = "FORGE-DECISION-UNAVAILABLE";

    /// <summary>
    /// A <c>warning</c>: a session older than the crew decision mode, or a reopened crew that declares none, was given
    /// the mode its plan implies.
    /// </summary>
    public const string DecisionModeDerived = "FORGE-DECISION-MODE-DERIVED";

    /// <summary>A <c>warning</c>: an <c>optional</c> crew's trial could not run its pass with the circuit on.</summary>
    public const string DecisionPassSkipped = "FORGE-DECISION-PASS-SKIPPED";

    /// <summary>A <c>warning</c>: an advice call of the forge's own System One failed; the stage carries on without it.</summary>
    public const string SystemOneFailed = "FORGE-SYSTEMONE-FAILED";

    /// <summary>A <c>warning</c>: an advice call of the forge's own System One was not made, the session's budget spent.</summary>
    public const string SystemOneSkipped = "FORGE-SYSTEMONE-SKIPPED";
}
