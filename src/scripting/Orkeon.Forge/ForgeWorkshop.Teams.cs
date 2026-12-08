using Orkeon.Constants.Protocol;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.SharedKernel;
using Orkeon.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Orkeon.Hosting.Runs;
using Orkeon.Application.Interfaces.Ports;

namespace Orkeon.Forge;

public sealed partial class ForgeWorkshop
{
    /// <summary>
    /// Makes sure a session exists for a promoted team folder, so the workshop can be reopened on it (FORGE-09). Fully
    /// offline — no host, no model. Rule R (<c>forge.json</c>'s id) decides which session the folder is linked to; a
    /// linked session is reported as it stands — pointed at the folder when the folder was moved or renamed since. When
    /// none is linked (deleted, imported, forged elsewhere, a copy, a folder without an id), one is <b>rebuilt</b> from
    /// the folder itself and lands at the dry pause.
    /// </summary>
    /// <param name="teamDirectory">The team folder. Absolute.</param>
    /// <param name="conversation">The events and the notices.</param>
    /// <param name="cancellationToken">Cancels the operation before it writes.</param>
    public Task<ForgeOutcome> ReopenAsync(string teamDirectory, ForgeConversation conversation, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentNullException.ThrowIfNull(conversation);

        // Under the guard: the rebuild writes a session, and a disk that refuses must come back as an exit code with a
        // closed event stream.
        var events = NewEvents(conversation);
        return GuardedAsync(
            conversation, events, closesStream: true,
            () => ReopenCoreAsync(teamDirectory, conversation, events, cancellationToken), cancellationToken);
    }

    private async Task<ForgeOutcome> ReopenCoreAsync(
        string teamDirectory, ForgeConversation io, ForgeEventWriter events, CancellationToken cancellationToken)
    {
        // The workspace holds the session a reopen finds or rebuilds: checked as a cycle checks it (#532).
        if (OutsideWorkspace() is { } outside)
            return RefuseOnStream(io, events, ForgeErrorCodes.PathOutside, outside, streamOnly: true);
        if (_files.TryVirtual(teamDirectory) is null)
            return await RefuseReopenAsync(io, events, OutsideTheFileSystem("reopen", teamDirectory)).ConfigureAwait(false);
        if (!_files.DirectoryExists(teamDirectory))
            return await RefuseReopenAsync(io, events, $"reopen names no directory: '{teamDirectory}'.").ConfigureAwait(false);

        var link = ForgeTeamLink.Resolve(_workspace, teamDirectory, _files);
        if (link is { IsLinked: true, Session: { } existing })
            return await ReopenLinkedAsync(io, existing, link.Kind, teamDirectory, events, cancellationToken).ConfigureAwait(false);

        // A copy gets a session of its own (D-05): the rebuild rewrites the id the copy carried, so it can never
        // reopen, nor update, its original's.
        var isCopy = link.Kind == TeamSessionLinkKind.Copy;
        ForgeRebuildResult rebuilt;
        try
        {
            rebuilt = ForgeSessionRebuilder.Rebuild(_workspace, teamDirectory, _clock.GetUtcNow(), isCopy, _files);
        }
        catch (InvalidOperationException ex)
        {
            return await RefuseReopenAsync(io, events, ex.Message).ConfigureAwait(false);
        }

        var session = rebuilt.Session;
        var recorded = rebuilt.BriefSource == ForgeBriefSource.Recorded;
        events.SessionStarted(session, resumed: false);
        if (rebuilt.CrewDecisionDerived)
        {
            events.Warning(
                ForgeCrewDecision.DerivedWarning,
                $"The crew of '{teamDirectory}' declares no decision mode: its plan makes it '{session.Document.CrewDecision}',"
                + $" and the next render writes mode: {session.Document.CrewDecision}.");
        }

        events.Emit(ForgeEventKinds.TeamReopened, new
        {
            slug = session.Document.Slug,
            dir = session.Directory,
            path = teamDirectory,
            state = ForgeEventWriter.Spell(session.State),
            rebuilt = true,
            brief = recorded ? "recorded" : "derived",
        });
        events.SessionFinished("paused", 0);

        var copyOf = isCopy ? link.Session!.Document.PromotedTo : null;
        await TerminalAsync(io, RebuiltSummary(session.Document.Slug, teamDirectory, recorded, copyOf), cancellationToken).ConfigureAwait(false);
        return Outcome(ForgeOutcome.ExitSuccess, session: session, stop: "paused");
    }

    /// <summary>
    /// A reopen that found the session rule R links to the folder: reported as it stands — pointed at the folder first
    /// when the folder was moved or renamed since, so its next promotion updates the folder where it now is.
    /// </summary>
    private async Task<ForgeOutcome> ReopenLinkedAsync(
        ForgeConversation io, ForgeSession existing, TeamSessionLinkKind kind, string teamDirectory, ForgeEventWriter events,
        CancellationToken cancellationToken)
    {
        var moved = kind == TeamSessionLinkKind.Moved;
        if (moved)
        {
            existing.Document.PromotedTo = teamDirectory;
            try
            {
                existing.Save(_clock.GetUtcNow());
            }
            catch (FileAccessDeniedException ex)
            {
                // The session is there and keeps its status: the stream closes on it, never on «failed» (#532).
                return RefuseOnStream(io, events, ForgeErrorCodes.PathOutside, ex.Message, existing, streamOnly: true);
            }
        }

        events.SessionStarted(existing, resumed: true);
        events.Emit(ForgeEventKinds.TeamReopened, new
        {
            slug = existing.Document.Slug,
            dir = existing.Directory,
            path = teamDirectory,
            state = ForgeEventWriter.Spell(existing.State),
            rebuilt = false,
        });
        events.SessionFinished(StatusWord(existing), 0);
        var since = moved ? ", since moved here — it now points here" : "";
        await TerminalAsync(io,
            $"Session '{existing.Document.Slug}' promoted this folder{since}. Reopen it: orkeon forge resume {existing.Document.Slug}",
            cancellationToken).ConfigureAwait(false);
        return Outcome(ForgeOutcome.ExitSuccess, session: existing, stop: StatusWord(existing));
    }

    /// <summary>The terminal's line for a rebuilt session: where it came from, what the brief is, and what to do next.</summary>
    private static string RebuiltSummary(string slug, string teamDirectory, bool briefRecorded, string? copyOf)
    {
        var copy = copyOf is null ? "" : $"This folder is a copy of '{copyOf}': it gets a session of its own. ";
        var brief = briefRecorded
            ? $" with the brief {ForgeTeamRecord.FileName} recorded."
            : $" — no brief recorded here ({ForgeTeamRecord.FileName}), so the brief was derived from the plan.";
        return copy
            + $"Session '{slug}' rebuilt from {Path.Combine(teamDirectory, ForgeYamlRenderer.CrewDirectoryName)}"
            + brief
            + $" Amend it: orkeon forge resume {slug} --edit --dry · try it: orkeon forge resume {slug}"
            + $" · keep it as it is: orkeon forge resume {slug} --adopt";
    }

    /// <summary>
    /// A reopen that could not produce a session: no session started, so the stream carries the error and closes on
    /// «failed» — the verdict is on the operation, there is no session to judge.
    /// </summary>
    private static async Task<ForgeOutcome> RefuseReopenAsync(ForgeConversation io, ForgeEventWriter events, string detail)
    {
        events.Error(ForgeErrorCodes.TeamUnreadable, detail, recoverable: false, terminal: true);
        events.SessionFinished("failed", ForgeOutcome.ExitRefused);
        if (io.IsTerminal)
            await NoticeAsync(io, detail).ConfigureAwait(false);
        return Outcome(ForgeOutcome.ExitRefused, detail);
    }

    /// <summary>
    /// Installs, checks or removes the schedule the operating system runs a team folder on (<see cref="ForgeScheduler"/>).
    /// Fully offline, no session: the stream carries the <c>warning</c>s, then either the folder's
    /// <c>schedule.state</c> — exit 0 — or an <c>error</c> with the command a person can run instead — exit 1.
    /// </summary>
    /// <param name="teamDirectory">The team folder. Absolute.</param>
    /// <param name="action">What to do.</param>
    /// <param name="conversation">The events and the notices.</param>
    /// <param name="cancellationToken">Cancels the operation before it writes.</param>
    public Task<ForgeOutcome> ScheduleAsync(
        string teamDirectory, ForgeScheduleAction action, ForgeConversation conversation, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentNullException.ThrowIfNull(conversation);

        // Under the guard: the operation writes forge.json and schedule/, and a disk that refuses must come back as an
        // exit code, never as an exception.
        var events = NewEvents(conversation);
        return GuardedAsync(
            conversation, events, closesStream: false,
            () => Task.FromResult(Schedule(teamDirectory, action, events)), cancellationToken);
    }

    private ForgeOutcome Schedule(string teamDirectory, ForgeScheduleAction action, ForgeEventWriter events)
    {
        var verb = action == ForgeScheduleAction.Remove ? "unschedule" : "schedule";
        if (_files.TryVirtual(teamDirectory) is null)
        {
            var outside = OutsideTheFileSystem(verb, teamDirectory);
            events.Error(ForgeErrorCodes.TeamUnreadable, outside, recoverable: false, terminal: true);
            return Outcome(ForgeOutcome.ExitRefused, outside);
        }

        if (!_files.DirectoryExists(teamDirectory))
        {
            var detail = $"{verb} names no directory: '{teamDirectory}'.";
            events.Error(ForgeErrorCodes.TeamUnreadable, detail, recoverable: false, terminal: true);
            return Outcome(ForgeOutcome.ExitRefused, detail);
        }

        var scheduler = new ForgeScheduler(ScheduleHost());
        var outcome = action switch
        {
            ForgeScheduleAction.Remove => scheduler.Remove(teamDirectory),
            ForgeScheduleAction.Check => scheduler.Check(teamDirectory),
            _ => scheduler.Install(teamDirectory),
        };

        foreach (var (code, message) in outcome.Warnings)
            events.Warning(code, message);

        if (outcome.Failure is { } failure)
        {
            events.Error(failure.Code, failure.Message, recoverable: true, terminal: true, failure.Command);
            return Outcome(ForgeOutcome.ExitRefused, failure.Message);
        }

        events.ScheduleState(outcome.Report!);
        return Outcome(ForgeOutcome.ExitSuccess);
    }

    /// <summary>
    /// Renames a team: the team folder, the session rule R links to it, every title and generated file and the
    /// schedule the operating system runs take the new name — all of it or nothing (<see cref="ForgeTeamRenamer"/>).
    /// Fully offline, no session started. The stream carries the <c>warning</c>s, <c>session.renamed</c> when the
    /// session's folder moved, <c>schedule.state</c> when the schedule was reinstalled, then <c>team.renamed</c> —
    /// exit 0 — or one <c>error</c> — exit 1, and everything as it was.
    /// </summary>
    /// <param name="teamDirectory">The team folder. Absolute.</param>
    /// <param name="name">The team's new name.</param>
    /// <param name="conversation">The events and the notices.</param>
    /// <param name="cancellationToken">Cancels the operation before it writes.</param>
    public Task<ForgeOutcome> RenameAsync(string teamDirectory, string name, ForgeConversation conversation, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(conversation);

        // Under the guard: the rename undoes what it did itself when a step fails, and anything it did not foresee must
        // still come back as an exit code.
        var events = NewEvents(conversation);
        return GuardedAsync(
            conversation, events, closesStream: false,
            () => Task.FromResult(Rename(teamDirectory, name, events)), cancellationToken);
    }

    private ForgeOutcome Rename(string teamDirectory, string name, ForgeEventWriter events)
    {
        // The workspace holds the session the rename moves with its team: checked as a cycle checks it (#532), and
        // refused the way the rename refuses, one error.
        if (OutsideWorkspace() is { } outside)
        {
            events.Error(ForgeErrorCodes.PathOutside, outside, recoverable: false, terminal: true);
            return Outcome(ForgeOutcome.ExitRefused, outside);
        }

        var outcome = ForgeTeamRenamer.Rename(_workspace, teamDirectory, name, ScheduleHost());
        if (outcome.Failure is { } failure)
        {
            events.Error(failure.Code, failure.Message, failure.Recoverable, terminal: true);
            return Outcome(ForgeOutcome.ExitRefused, failure.Message);
        }

        foreach (var (code, message) in outcome.Warnings)
            events.Warning(code, message);

        var renamed = outcome.Result!;
        if (renamed.Session is { } session)
            events.SessionRenamed(session.From, session.To, session.Directory, session.Suffixed);
        if (renamed.Schedule is { } schedule)
            events.ScheduleState(schedule);
        events.TeamRenamed(renamed.From, renamed.Directory, renamed.Name);
        return Outcome(ForgeOutcome.ExitSuccess);
    }

    /// <summary>
    /// Ships a ready session as an ordinary team folder (SPEC §11). Fully offline — no host, no model. A failed write
    /// leaves the session ready and retryable; only success moves it to promoted. The team's name, when given, titles
    /// the session, <c>FORGE.md</c> and <c>forge.json</c>; once the promotion is written the session folder follows
    /// the team folder's name — a move the disk refuses is a warning, and the operation still succeeds.
    /// </summary>
    /// <param name="request">The session, the destination, the name and the schedule.</param>
    /// <param name="conversation">The events and the notices.</param>
    /// <param name="cancellationToken">Cancels the operation before it writes.</param>
    public Task<ForgeOutcome> PromoteAsync(ForgePromoteRequest request, ForgeConversation conversation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(conversation);
        var events = NewEvents(conversation);
        return GuardedAsync(
            conversation, events, closesStream: true, () => PromoteCoreAsync(request, conversation, events), cancellationToken);
    }

    private async Task<ForgeOutcome> PromoteCoreAsync(ForgePromoteRequest request, ForgeConversation io, ForgeEventWriter events)
    {
        // The workspace holds the session: checked as a cycle checks it (#532), before the session is read.
        if (OutsideWorkspace() is { } outsideWorkspace)
            return RefuseOnStream(io, events, ForgeErrorCodes.PathOutside, outsideWorkspace, streamOnly: true);

        // A slug that names no session, or a session not ready, closes the stream as every refusal does (#532).
        if (!ForgeSession.TryLoadBySlug(_workspace, request.Slug, out var loaded, out var loadError, out var loadCode, _files))
            return RefuseOnStream(io, events, loadCode!, loadError!);

        var session = loaded!;
        if (session.Status != ForgeSessionStatus.Ready)
        {
            return RefuseOnStream(
                io, events, ForgeErrorCodes.InvalidState,
                $"session '{request.Slug}' is {session.Document.Status} — only a ready session can be promoted.", session,
                recoverable: true);
        }

        events.SessionStarted(session, resumed: true);

        // A destination the host's file system does not map is refused before anything is written, and closes the
        // stream as every other promotion failure does: the session stays ready, retryable.
        if (_files.TryVirtual(request.Destination) is null)
        {
            var outside = OutsideTheFileSystem("promote", request.Destination);
            events.Error(ForgeErrorCodes.PromoteFailed, outside, recoverable: true, terminal: true);
            events.SessionFinished("ready", ForgeOutcome.ExitRefused);
            return Outcome(ForgeOutcome.ExitRefused, outside, session);
        }

        // The team's name titles the session before the folder is written, so FORGE.md and forge.json carry it from
        // their first line (D-02). In memory only until the promotion succeeds.
        if (request.TeamName is { } teamName)
            session.Document.Title = teamName;

        var platform = _options.OperatingSystem?.Platform ?? ForgePromoter.DetectPlatform();
        ForgePromotionResult result;
        var now = _clock.GetUtcNow();
        try
        {
            result = ForgePromoter.Promote(
                session,
                request.Destination,
                request.Schedule,
                _options.EngineHosts.LauncherSettingsPath,
                request.WithSettings,
                platform,
                now,
                _useCases);

            session.AppendHistory(ForgeState.Ready, ForgeTrigger.Promote, ForgeState.Promoted, now);
            session.SetState(ForgeState.Promoted);
            session.SetStatus(ForgeSessionStatus.Promoted);
            session.Document.PromotedTo = result.Destination;
            session.Save(now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FileAccessDeniedException)
        {
            events.Error(ForgeErrorCodes.PromoteFailed, ex.Message, recoverable: true, terminal: true);
            events.SessionFinished("ready", ForgeOutcome.ExitRefused);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message, session);
        }

        events.Emit(ForgeEventKinds.Promoted, result.ScheduleDirectory is null
            ? new { path = result.Destination, launcher = result.Launcher, updated = result.Updated }
            : (object)new
            {
                path = result.Destination,
                launcher = result.Launcher,
                schedule = result.ScheduleDirectory,
                install = result.InstallCommand,
                updated = result.Updated,
            });

        // A re-adoption that drops the schedule touches no OS: the registration this folder installed keeps running
        // the team, and saying so is the promotion's whole part.
        if (request.Schedule is null && StillInstalled(result.Destination, platform) is { } stillInstalled)
            events.Warning(ForgeErrorCodes.ScheduleStillInstalled, stillInstalled);

        // A run.cmd that launches nothing — the command is longer than cmd holds — is said, and the promotion stands.
        // As a notice too when a host reads the stream: a person reads the notices.
        if (result.WindowsLauncherTooLong is { } tooLong)
        {
            var warning = ForgePromoter.LauncherTooLongWarning(tooLong);
            events.Warning(ForgeErrorCodes.LauncherTooLong, warning);
            if (!io.IsTerminal)
                await NoticeAsync(io, warning).ConfigureAwait(false);
        }

        // The promotion is written: the session folder follows the team's (D-02). Outside the guard above on purpose —
        // nothing that happens from here may read as a failed promotion.
        ForgeSessionFolder.FollowTeam(session, result.Destination, events, now);
        events.SessionFinished("ready", 0);
        return Outcome(ForgeOutcome.ExitSuccess, session: session, stop: "ready");
    }

    /// <summary>
    /// The warning that a written promotion's folder is still scheduled, null when it is not. Read once the promotion
    /// is written: a record the disk will not let it read is no reason to report the promotion refused (#532), so it is
    /// taken as no warning.
    /// </summary>
    private string? StillInstalled(string destination, ForgePromotePlatform platform)
    {
        try
        {
            return ForgeScheduler.StillInstalled(destination, _options.OperatingSystem?.Host?.Adapter.Family ?? platform, _files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            return null;
        }
    }

    private ForgeScheduleHost ScheduleHost() =>
        (_options.OperatingSystem ?? ForgeOperatingSystem.Current()).ToHost() with { Files = _files };

    /// <summary>
    /// Rewrites a need as a clear brief (<c>orkeon forge rephrase</c>): one call to the host's default model — what
    /// comes in, what comes out and in which shape, every rule the person stated — in the person's own language, adding
    /// nothing. No session is opened, nothing is written. With <paramref name="events"/> the call's <c>llm.call.*</c>,
    /// <c>cost.updated</c> and the answer's <c>need.rephrased</c> are streamed, a refusal or a failure as an <c>error</c>.
    /// Like the verbs, it never throws for what it can describe (#532): a refusal is <see cref="ForgeOutcome.ExitRefused"/>
    /// (a blank need, <c>FORGE-REQUEST-INVALID</c>, included), a model call or an engine host that fails
    /// <see cref="ForgeOutcome.ExitFailed"/> (<c>FORGE-REPHRASE-FAILED</c>), a cancellation
    /// <see cref="ForgeOutcome.ExitCancelled"/>.
    /// </summary>
    /// <param name="need">The need as the person typed it.</param>
    /// <param name="events">Where the events go; null streams none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<ForgeRephraseOutcome> RephraseAsync(string need, IForgeEventSink? events, CancellationToken cancellationToken = default)
    {
        var writer = events is null ? null : new ForgeEventWriter(events, _clock);
        if (string.IsNullOrWhiteSpace(need))
        {
            const string Blank = "there is no need to rephrase: the request is blank.";
            writer?.Error(ForgeErrorCodes.RequestInvalid, Blank, recoverable: false, terminal: true);
            return new ForgeRephraseOutcome { ExitCode = ForgeOutcome.ExitRefused, ErrorCode = ForgeErrorCodes.RequestInvalid, Message = Blank };
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await RephraseOnHostAsync(need, writer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ForgeRephraseOutcome { ExitCode = ForgeOutcome.ExitCancelled, Message = "interrupted." };
        }
#pragma warning disable CA1031 // the library's boundary: a provider or a host that fails is exit 2 with its sentence (#473)
        catch (Exception ex)
        {
            var message = Explain(ex);
            writer?.Error(ForgeErrorCodes.RephraseFailed, message, recoverable: false, terminal: true);
            return new ForgeRephraseOutcome { ExitCode = ForgeOutcome.ExitFailed, ErrorCode = ForgeErrorCodes.RephraseFailed, Message = message };
        }
#pragma warning restore CA1031
    }

    private async Task<ForgeRephraseOutcome> RephraseOnHostAsync(string need, ForgeEventWriter? writer, CancellationToken cancellationToken)
    {
        IForgeEngineHost host;
        try
        {
            host = _options.EngineHosts.Create(new ForgeEngineHostRequest
            {
                Purpose = ForgeEngineHostPurpose.Rephrase,
                MountPlan = new RunnerMountPlan(),
                AddForgeServices = services =>
                {
                    if (writer is not null)
                        services.AddSingleton<ILlmCallObserver>(new RunEventsLlmCallObserver(writer, TimeProvider.System));
                },
            });
        }
        catch (ForgeEngineHostRefusedException ex)
        {
            // A setting the host refuses is a refusal like the operation's others, exit 1 (GAP-35, #473).
            writer?.Error(ForgeRephrase.SettingsRefusedCode, ex.Message, recoverable: false, terminal: true);
            return Refused(ForgeRephrase.SettingsRefusedCode, ex.Message);
        }

        using (host)
        {
            var provider = host.HasLanguageModel ? host.Services.GetService<ILlmProvider>() : null;
            return await AnswerAsync(provider, need, writer, cancellationToken).ConfigureAwait(false);
        }

        static ForgeRephraseOutcome Refused(string code, string message) =>
            new() { ExitCode = ForgeOutcome.ExitRefused, ErrorCode = code, Message = message };
    }

    /// <summary>
    /// The rephrase once the host is built: refuses without <paramref name="provider"/> (<c>FORGE-LLM-UNAVAILABLE</c>),
    /// asks it once, refuses an answer it did not give (<c>FORGE-REPHRASE-EMPTY</c>) or streams the rewritten request.
    /// </summary>
    private static async Task<ForgeRephraseOutcome> AnswerAsync(
        ILlmProvider? provider, string need, ForgeEventWriter? writer, CancellationToken cancellationToken)
    {
        if (provider is null)
        {
            const string Message = "no LLM is configured — run `orkeon init`, or pass --settings.";
            writer?.Error(ForgeRephrase.LlmUnavailableCode, Message, recoverable: false, terminal: true);
            return Refused(ForgeRephrase.LlmUnavailableCode, Message);
        }

        var rewritten = await ForgeRephrase.RewriteAsync(provider, need, writer, cancellationToken).ConfigureAwait(false);
        if (rewritten is null)
        {
            const string Message = "the model gave no rewritten request.";
            writer?.Error(ForgeRephrase.EmptyCode, Message, recoverable: false, terminal: true);
            return Refused(ForgeRephrase.EmptyCode, Message);
        }

        writer?.Emit(ForgeEventKinds.NeedRephrased, new { text = rewritten, original = need });
        return new ForgeRephraseOutcome { ExitCode = ForgeOutcome.ExitSuccess, Text = rewritten };

        static ForgeRephraseOutcome Refused(string code, string message) =>
            new() { ExitCode = ForgeOutcome.ExitRefused, ErrorCode = code, Message = message };
    }
}
