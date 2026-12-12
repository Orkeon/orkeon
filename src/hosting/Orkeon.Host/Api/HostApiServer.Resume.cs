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
    /// <c>POST /runs/{id}/resume</c> (#546): resumes a run of the API that was suspended on a question, under its own id, once
    /// the question it stopped on is answered. Only a run this daemon recorded, started by the API, whose input the history
    /// kept and whose checkpoint session exists under the key its crew yields today. The run is admitted as any run.
    /// </summary>
    private async Task ResumeRunAsync(HttpListenerContext context, string id, CancellationToken ct)
    {
        if (_input is null || _broker is null)
        {
            await WriteAsync(context, 409, new ApiErrorDto { Error = "input_unavailable", Message = "This host keeps no checkpoints (Orkeon:Checkpointing:Enabled), so no run can be resumed." }).ConfigureAwait(false);
            return;
        }

        if (_history is null)
        {
            await WriteHistoryOffAsync(context).ConfigureAwait(false);
            return;
        }

        var summary = await _history.GetAsync(id, ct).ConfigureAwait(false);
        if (summary is null)
        {
            await (IsRunning(id) ? WriteNotSuspendedAsync(context, "The run is running: there is nothing to resume.") : WriteNoSuchRunAsync(context)).ConfigureAwait(false);
            return;
        }

        // run.finished is recorded before the run closes its folders and frees its slot: in between, the history already
        // reads waiting_for_input. A client that resumes as soon as it reads run.finished is told to retry, not refused.
        if (IsRunning(summary.RunId) && summary.Status == RunStatus.WaitingForInput)
        {
            context.Response.Headers["Retry-After"] = "1";
            await WriteAsync(context, 409, new ApiErrorDto { Error = "run_settling", Message = "The run has just suspended and is still releasing its slot: retry in a moment." }).ConfigureAwait(false);
            return;
        }

        if (IsRunning(summary.RunId) || summary.Status != RunStatus.WaitingForInput)
        {
            await WriteNotSuspendedAsync(context, "The run is not suspended on a question: only a run that ended waiting_for_input is resumed.").ConfigureAwait(false);
            return;
        }

        var events = await _history.ReadEventsAsync(summary.RunId, 1, FirstEventsRead, ct).ConfigureAwait(false);
        var started = events.FirstOrDefault(e => e.Kind == RunEventKinds.RunStarted)?.Payload;
        if (started?["hostRunId"] is null || started["target"]?.ToString() is not { } crew)
        {
            await WriteNotResumableAsync(context, "The run was not started by this host: resume it with orkeon run --resume.").ConfigureAwait(false);
            return;
        }

        // The origin first: a run the API would never resume says so, whether or not its crew is still hosted.
        if (!string.Equals(started["origin"]?.ToString(), CrewRunner.ApiOrigin, StringComparison.Ordinal))
        {
            await WriteNotResumableAsync(context, "Only a run the API started is resumed through the API: this one came from a chat channel or A2A, or was recorded before the host kept the origin.").ConfigureAwait(false);
            return;
        }

        if (_registry.Find(crew) is null)
        {
            await WriteAsync(context, 404, new ApiErrorDto { Error = "unknown_crew", Message = $"No hosted crew named '{crew}': the run's crew is no longer hosted." }).ConfigureAwait(false);
            return;
        }

        if (HostedRunInput.FromPayload(started) is not { } input)
        {
            await WriteNotResumableAsync(context, "The history does not keep the run's input as it was given (it held what the history masks as a secret).").ConfigureAwait(false);
            return;
        }

        var outcome = await ResumeAsync(summary.RunId, crew, input).ConfigureAwait(false);
        if (outcome.Kind == StartKind.Started)
        {
            await WriteAsync(context, 202, new RunResumedDto { RunId = outcome.RunId!, Status = "running" }).ConfigureAwait(false);
            return;
        }

        var refusal = outcome.Refusal!;
        switch (refusal.Outcome)
        {
            case HostedRunOutcome.NotSuspended:
                await WriteNotSuspendedAsync(context, refusal.Message).ConfigureAwait(false);
                break;
            case HostedRunOutcome.InputRequired:
                await WriteAsync(context, 409, new ApiErrorDto { Error = "input_required", Message = refusal.Message }).ConfigureAwait(false);
                break;
            case HostedRunOutcome.NotResumable:
                await WriteNotResumableAsync(context, refusal.Message).ConfigureAwait(false);
                break;
            case HostedRunOutcome.Cancelled when _registry.AdmissionClosed:
                await WriteAsync(context, 503, new ApiErrorDto { Error = "host_stopping", Message = refusal.Message }).ConfigureAwait(false);
                break;
            case HostedRunOutcome.ResumeCheckTimedOut:
                context.Response.Headers["Retry-After"] = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                await WriteAsync(context, 503, new ApiErrorDto { Error = "resume_check_timed_out", Message = refusal.Message }).ConfigureAwait(false);
                break;
            case HostedRunOutcome.Cancelled:
                await WriteNotSuspendedAsync(context, refusal.Message).ConfigureAwait(false);
                break;
            default:
                await WriteRefusalAsync(context, refusal).ConfigureAwait(false);
                break;
        }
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

    private static Task WriteNotSuspendedAsync(HttpListenerContext context, string message) =>
        WriteAsync(context, 409, new ApiErrorDto { Error = "run_not_suspended", Message = message });

    private static Task WriteNotResumableAsync(HttpListenerContext context, string message) =>
        WriteAsync(context, 409, new ApiErrorDto { Error = "run_not_resumable", Message = message });
}
