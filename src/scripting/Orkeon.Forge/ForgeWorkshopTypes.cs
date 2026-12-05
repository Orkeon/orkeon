using System.Diagnostics.CodeAnalysis;

namespace Orkeon.Forge;

/// <summary>
/// The sentences the forge says to the person outside its event stream (#526): a refusal before any session exists,
/// a fallback it took, a warning a person must read. The <c>orkeon</c> tool writes them on stderr.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public interface IForgeNotices
{
    /// <summary>Receives one sentence.</summary>
    /// <param name="message">The sentence, without a prefix.</param>
    void Notice(string message);
}

/// <summary>What one forge operation talks through (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeConversation
{
    /// <summary>
    /// Where the operation's events go. <c>seq</c> is numbered per verb call, from 1: a host that keeps one sink across
    /// calls sees it start again, as the <c>orkeon</c> tool does with one process per verb (#532).
    /// </summary>
    public required IForgeEventSink Events { get; init; }

    /// <summary>
    /// The person's side of a design cycle: messages, arbitrations, amended blueprints, folders. Required by
    /// <see cref="ForgeWorkshop.ComposeAsync"/> unless it adopts: without it the cycle is refused
    /// (<see cref="ForgeOutcome.ExitRefused"/>) before anything is written - on a stream an <c>error</c>
    /// (<c>FORGE-REQUEST-INVALID</c>) then <c>session.finished</c> on <c>failed</c> (#532). The other operations ask
    /// nothing.
    /// </summary>
    public IForgeUserChannel? User { get; init; }

    /// <summary>The sentences said outside the stream; null drops them (the outcome still carries a refusal).</summary>
    public IForgeNotices? Notices { get; init; }

    /// <summary>
    /// Set when a person reads the events rendered on a terminal (the <c>orkeon</c> tool without <c>--events</c>):
    /// a refusal found before the verb's work starts is then said as one notice rather than streamed, and the
    /// operation's closing line — where a dry run stopped, what to do next — is written here. The refusals raised once
    /// under way stay events the terminal renders, some with a notice besides (an adoption not at its pause, a reopen of
    /// an unreadable team, <c>FORGE-DECISION-UNAVAILABLE</c>): <see cref="ForgeWorkshop"/> lists them. Null for a host
    /// that reads the events.
    /// </summary>
    public TextWriter? Terminal { get; init; }

    /// <summary>Whether a person reads the rendered stream.</summary>
    internal bool IsTerminal => Terminal is not null;
}

/// <summary>A design cycle to run (#526): a new session from a need, or a session resumed.</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeComposeRequest
{
    /// <summary>The need a new session starts from; null lets the interview ask for it.</summary>
    public string? Need { get; init; }

    /// <summary>The session to resume; null starts a new one.</summary>
    public string? ResumeSlug { get; init; }

    /// <summary>Takes a resumed session's crew as generated, without a trial (the pause a dry run leaves).</summary>
    public bool Adopt { get; init; }

    /// <summary>Amends the blueprint of a session paused before its trial: the amended blueprint comes over the user channel.</summary>
    public bool Edit { get; init; }

    /// <summary>Stops before the trial.</summary>
    public bool Dry { get; init; }

    /// <summary>Answers the arbitration and the folder confirmation alone.</summary>
    public bool Auto { get; init; }

    /// <summary>The crew's format: <c>yaml</c> (the default) or <c>script</c>.</summary>
    public string? Format { get; init; }

    /// <summary>The crew's decision mode: <c>none</c>, <c>optional</c> or <c>required</c>.</summary>
    public string? CrewDecision { get; init; }

    /// <summary>Turns the forge's own System One off for this cycle.</summary>
    public bool NoDecision { get; init; }

    /// <summary>The language the interview speaks; the person's when null.</summary>
    public string? Language { get; init; }

    /// <summary>
    /// The use case a new session is composed from ("inspired by"), by its id in the workshop's catalogue
    /// (<see cref="ForgeWorkshopOptions.UseCases"/>; the built-in one, <see cref="UseCases.UseCaseCatalog.Embedded"/>,
    /// when the host names none). An id that catalogue does not know is refused with <c>USECASES-UNKNOWN-ID</c> before
    /// any session is opened.
    /// </summary>
    public string? Reference { get; init; }

    /// <summary>The directory the cycle reads as <c>/workspace</c>; the workspace itself when null. Absolute.</summary>
    public string? ReadDirectory { get; init; }

    /// <summary>A directory holding the assistant pack to run instead of the embedded one. Absolute.</summary>
    public string? PackDirectory { get; init; }

    /// <summary>The iteration ceiling; a resume may raise it.</summary>
    public int? MaxIterations { get; init; }

    /// <summary>The token ceiling (0: none); a resume may raise it.</summary>
    public long? MaxTokens { get; init; }

    /// <summary>The wall-clock ceiling in seconds (0: none); a resume may raise it.</summary>
    public long? MaxSeconds { get; init; }
}

/// <summary>A ready session to ship as a team folder (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgePromoteRequest
{
    /// <summary>The session.</summary>
    public required string Slug { get; init; }

    /// <summary>The team folder to write. Absolute.</summary>
    public required string Destination { get; init; }

    /// <summary>The team's name; the session's title when null.</summary>
    public string? TeamName { get; init; }

    /// <summary>The schedule the operating system runs the team on; none when null.</summary>
    public ForgeSchedule? Schedule { get; init; }

    /// <summary>Copies the settings file next to the team rather than referencing it.</summary>
    public bool WithSettings { get; init; }
}

/// <summary>What the schedule operation does to a team folder.</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public enum ForgeScheduleAction
{
    /// <summary>Registers what the folder's <c>schedule/</c> describes.</summary>
    Install = 0,

    /// <summary>Compares what the operating system holds with the folder.</summary>
    Check = 1,

    /// <summary>Unregisters the team and deletes its <c>schedule/</c>.</summary>
    Remove = 2,
}

/// <summary>How a forge operation ended (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeOutcome
{
    /// <summary>Success.</summary>
    public const int ExitSuccess = 0;

    /// <summary>A refusal: a session, a setting or a request the operation cannot act on.</summary>
    public const int ExitRefused = 1;

    /// <summary>Something the operation did not foresee.</summary>
    public const int ExitFailed = 2;

    /// <summary>The operation was cancelled; a cycle's session is saved and resumable.</summary>
    public const int ExitCancelled = 130;

    /// <summary>The exit code the <c>orkeon</c> tool ends with.</summary>
    public required int ExitCode { get; init; }

    /// <summary>Whether the operation succeeded.</summary>
    public bool Succeeded => ExitCode == ExitSuccess;

    /// <summary>The last sentence the operation refused or failed with; null on success.</summary>
    public string? Message { get; init; }

    /// <summary>The session the operation acted on, as it stands now; null when there is none.</summary>
    public ForgeSessionSummary? Session { get; init; }

    /// <summary>
    /// Where the operation left its session, as the status its <c>session.finished</c> carries: <c>paused</c> for a dry
    /// run or a rebuilt reopen, else the session's status word - except a promotion, which ends on <c>ready</c> (its
    /// stream's close) although the session is now <c>Promoted</c>, and a cycle its budget stopped, which is
    /// <c>paused</c> here (the session can be resumed) while its stream closes on <c>abandoned</c>. Null when the
    /// operation has no session, and when it was refused or cancelled before a cycle ran.
    /// </summary>
    public string? Stop { get; init; }

    /// <summary>
    /// Whether this refusal is one the <c>orkeon</c> tool also writes on stderr under <c>--events</c>, as 1.5.0 said it
    /// as a notice whatever the output: false for the refusals 1.5.0 streamed alone (a path outside the mounts, an
    /// unknown reference, the settings, the team verbs).
    /// </summary>
    internal bool SaidOutsideTheStream { get; init; }
}

/// <summary>What a rephrase answered (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeRephraseOutcome
{
    /// <summary>
    /// The exit code the <c>orkeon</c> tool ends with: <see cref="ForgeOutcome.ExitSuccess"/> (0, <see cref="Text"/>
    /// holds the answer), <see cref="ForgeOutcome.ExitRefused"/> (1: a blank need, no model, an empty answer, settings
    /// the host refuses), <see cref="ForgeOutcome.ExitFailed"/> (2: the model call or the engine host failed) or
    /// <see cref="ForgeOutcome.ExitCancelled"/> (130).
    /// </summary>
    public required int ExitCode { get; init; }

    /// <summary>The rewritten request on exit 0; null on exit 1, 2 and 130.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// The refusal's or the failure's code (<see cref="Orkeon.Constants.Protocol.ForgeErrorCodes"/>):
    /// <c>FORGE-REQUEST-INVALID</c>, <c>FORGE-LLM-UNAVAILABLE</c>, <c>FORGE-REPHRASE-EMPTY</c> or
    /// <c>FORGE-SETTINGS-REFUSED</c> on exit 1, <c>FORGE-REPHRASE-FAILED</c> on exit 2; null on success, and null on a
    /// cancellation (exit 130), which is no error.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>The refusal's, the failure's or the cancellation's sentence; null on success.</summary>
    public string? Message { get; init; }
}

/// <summary>A session as the workshop lists it (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeSessionSummary
{
    /// <summary>The session's slug, its name in the workshop.</summary>
    public required string Slug { get; init; }

    /// <summary>The session's stable id; null for a session written before the id existed.</summary>
    public Guid? Id { get; init; }

    /// <summary>The team's title; null until one is given.</summary>
    public string? Title { get; init; }

    /// <summary>Where the cycle stands, in the protocol's spelling (<c>brief</c>, <c>blueprint</c>, …, <c>ready</c>).</summary>
    public required string State { get; init; }

    /// <summary>The session's status (<c>Active</c>, <c>Ready</c>, <c>Promoted</c>, …).</summary>
    public required string Status { get; init; }

    /// <summary>The crew's format.</summary>
    public required string Format { get; init; }

    /// <summary>The current iteration.</summary>
    public int Iteration { get; init; }

    /// <summary>The session's folder, in the workshop's file system.</summary>
    public required string Directory { get; init; }

    /// <summary>The team folder the session was promoted to; null until it is.</summary>
    public string? PromotedTo { get; init; }

    /// <summary>When the session was created (ISO-8601).</summary>
    public required string CreatedAt { get; init; }

    /// <summary>When the session last changed (ISO-8601).</summary>
    public required string UpdatedAt { get; init; }
}
