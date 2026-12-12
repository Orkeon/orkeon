using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;

namespace Orkeon.Host.Api;

/// <summary>The answer of <c>POST /runs/{id}/resume</c> (#546).</summary>
internal sealed record RunResumedDto
{
    /// <summary>The run's id, which the resumed run keeps.</summary>
    [JsonPropertyName("run_id")]
    public required string RunId { get; init; }

    /// <summary>Always <c>running</c>: the resume was admitted.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

internal sealed partial class HostApiServer
{
    /// <summary>How far into a run's history its first <c>run.started</c> is looked for.</summary>
    private const int FirstEventsRead = 16;

    /// <summary>
    /// What an attempt to resume a run came to: the id of the run admitted, or the refusal as <c>POST /runs/{id}/resume</c>
    /// answers it (the status, the error, and the seconds of its <c>Retry-After</c> when it has one).
    /// </summary>
    private readonly record struct ResumeAttempt(string? RunId, int Status, ApiErrorDto? Error, int? RetryAfter)
    {
        public static ResumeAttempt Admitted(string runId) => new(runId, 202, null, null);

        public static ResumeAttempt Refused(int status, string error, string message, int? retryAfter = null) =>
            new(null, status, new ApiErrorDto { Error = error, Message = message }, retryAfter);
    }

    /// <summary>
    /// <c>POST /runs/{id}/resume</c> (#546): resumes a run of the API that was suspended on a question, under its own id, once
    /// the question it stopped on is answered. Only a run this daemon recorded, started by the API, whose input the history
    /// kept and whose checkpoint session exists under the key its crew yields today. The run is admitted as any run.
    /// </summary>
    private async Task ResumeRunAsync(HttpListenerContext context, string id, CancellationToken ct)
    {
        var attempt = await TryResumeAsync(id, ct).ConfigureAwait(false);
        if (attempt.RunId is { } runId)
        {
            await WriteAsync(context, 202, new RunResumedDto { RunId = runId, Status = "running" }).ConfigureAwait(false);
            return;
        }

        if (attempt.RetryAfter is { } seconds)
            context.Response.Headers["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture);
        await WriteAsync(context, attempt.Status, attempt.Error!).ConfigureAwait(false);
    }

    /// <summary>
    /// The resume itself, with every check of the route, and nothing written: <c>POST /runs/{id}/resume</c> answers what it
    /// returns, and <c>POST /runs/{id}/input</c> reports it under <c>Orkeon:Host:Api:ResumeOnAnswer</c> (#551).
    /// </summary>
    private async Task<ResumeAttempt> TryResumeAsync(string id, CancellationToken ct)
    {
        if (_input is null || _broker is null)
            return ResumeAttempt.Refused(409, "input_unavailable", "This host keeps no checkpoints (Orkeon:Checkpointing:Enabled), so no run can be resumed.");

        if (_history is null)
            return ResumeAttempt.Refused(501, HistoryOffError, HistoryOffMessage);

        var summary = await _history.GetAsync(id, ct).ConfigureAwait(false);
        if (summary is null)
        {
            return IsRunning(id)
                ? NotSuspended("The run is running: there is nothing to resume.")
                : ResumeAttempt.Refused(404, NoSuchRunError, NoSuchRunMessage);
        }

        // run.finished is recorded before the run closes its folders and frees its slot: in between, the history already
        // reads waiting_for_input. A client that resumes as soon as it reads run.finished is told to retry, not refused.
        if (IsRunning(summary.RunId) && summary.Status == RunStatus.WaitingForInput)
            return ResumeAttempt.Refused(409, SettlingError, "The run has just suspended and is still releasing its slot: retry in a moment.", retryAfter: 1);

        if (IsRunning(summary.RunId) || summary.Status != RunStatus.WaitingForInput)
            return NotSuspended("The run is not suspended on a question: only a run that ended waiting_for_input is resumed.");

        var events = await _history.ReadEventsAsync(summary.RunId, 1, FirstEventsRead, ct).ConfigureAwait(false);
        var started = events.FirstOrDefault(e => e.Kind == RunEventKinds.RunStarted)?.Payload;
        if (started?["hostRunId"] is null || started["target"]?.ToString() is not { } crew)
            return NotResumable("The run was not started by this host: resume it with orkeon run --resume.");

        // The origin first: a run the API would never resume says so, whether or not its crew is still hosted.
        if (!string.Equals(started["origin"]?.ToString(), CrewRunner.ApiOrigin, StringComparison.Ordinal))
            return NotResumable("Only a run the API started is resumed through the API: this one came from a chat channel or A2A, or was recorded before the host kept the origin.");

        if (_registry.Find(crew) is null)
            return ResumeAttempt.Refused(404, "unknown_crew", $"No hosted crew named '{crew}': the run's crew is no longer hosted.");

        if (HostedRunInput.FromPayload(started) is not { } input)
            return NotResumable("The history does not keep the run's input as it was given (it held what the history masks as a secret).");

        var outcome = await ResumeAsync(summary.RunId, crew, input).ConfigureAwait(false);
        if (outcome.Kind == StartKind.Started)
            return ResumeAttempt.Admitted(outcome.RunId!);

        var refusal = outcome.Refusal!;
        return refusal.Outcome switch
        {
            HostedRunOutcome.NotSuspended => NotSuspended(refusal.Message),
            HostedRunOutcome.InputRequired => ResumeAttempt.Refused(409, "input_required", refusal.Message),
            HostedRunOutcome.NotResumable => NotResumable(refusal.Message),
            HostedRunOutcome.Cancelled when _registry.AdmissionClosed => ResumeAttempt.Refused(503, "host_stopping", refusal.Message),
            HostedRunOutcome.ResumeCheckTimedOut => ResumeAttempt.Refused(503, "resume_check_timed_out", refusal.Message, RetryAfterSeconds),
            HostedRunOutcome.Cancelled => NotSuspended(refusal.Message),
            _ => StartRefusal(refusal),
        };
    }

    /// <summary>Launches the resume and returns once it is admitted (<c>onStarted</c>), or as soon as the runner refused it.</summary>
    private async Task<StartOutcome> ResumeAsync(string runId, string crew, HostedRunInput input)
    {
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = _runner.ResumeAsync(runId, crew, input, onStarted: admitted =>
        {
            started.TrySetResult(admitted);
            return Task.CompletedTask;
        });

        await Task.WhenAny(started.Task, run).ConfigureAwait(false);
        if (started.Task.IsCompletedSuccessfully)
        {
            var key = Interlocked.Increment(ref _sequence);
            _runs[key] = ObserveAsync(run, key);
            return StartOutcome.Started(await started.Task.ConfigureAwait(false));
        }

        return StartOutcome.Refused(await run.ConfigureAwait(false));
    }

    private static ResumeAttempt NotSuspended(string message) => ResumeAttempt.Refused(409, "run_not_suspended", message);

    private static ResumeAttempt NotResumable(string message) => ResumeAttempt.Refused(409, "run_not_resumable", message);
}
