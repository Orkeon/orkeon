using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Runs;

namespace Orkeon.Host.Api;

/// <summary>
/// <c>GET /events</c> (#545): one stream for the whole host, limited to what changes a run's status (<c>run.started</c>,
/// <c>run.finished</c>, <c>input.needed</c>, <c>input.given</c>), each frame naming its run and crew. The source is
/// <see cref="HostEventHub"/>, which the daemon's own runs publish to: the stream is live only (no cursor, no replay), and a
/// client that reconnects reconciles on <c>GET /runs?status=</c>. It counts in the same <c>MaxEventStreams</c> as the
/// per-run streams.
/// </summary>
internal sealed partial class HostApiServer
{
    private readonly HostEventHub? _hostEvents;

    private async Task StreamHostEventsAsync(HttpListenerContext context, CancellationToken ct)
    {
        if (_hostEvents is null)
        {
            await WriteAsync(context, 501, new ApiErrorDto { Error = "host_events_unavailable", Message = "This host publishes no host-wide event stream." }).ConfigureAwait(false);
            return;
        }

        // ?crew= names a hosted crew ignoring case, as /crews and POST /runs do; the hub matches the hosted name it resolves to.
        var crew = context.Request.QueryString["crew"];
        if (!string.IsNullOrEmpty(crew))
        {
            if (_registry.Find(crew) is not { } hosted)
            {
                await WriteAsync(context, 404, new ApiErrorDto { Error = "unknown_crew", Message = $"No hosted crew named '{crew}'." }).ConfigureAwait(false);
                return;
            }

            crew = hosted.Name;
        }

        if (Interlocked.Increment(ref _streams) > _options.MaxEventStreams)
        {
            Interlocked.Decrement(ref _streams);
            context.Response.Headers["Retry-After"] = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            await WriteAsync(context, 503, new ApiErrorDto { Error = "too_many_streams", Message = $"The host serves {_options.MaxEventStreams} event streams already; try again shortly." }).ConfigureAwait(false);
            return;
        }

        try
        {
            using var subscription = _hostEvents.Subscribe(crew);
            // A client that stops reading without closing blocks the write in progress, which then never sees the queue
            // overflow: the overflow aborts the connection, which fails that write and frees the stream's slot.
            using var overflow = subscription.OnOverflow(context.Response.Abort);
            try
            {
                await ServeHostStreamAsync(context, subscription, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (subscription.Overflowed && ex is IOException or HttpListenerException or ObjectDisposedException)
            {
                // The write the overflow's abort failed: the stream ends here, as the log below says.
            }
            finally
            {
                if (subscription.Overflowed)
                    LogHostStreamOverflowed(HostEventHub.SubscriberCapacity);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _streams);
        }
    }

    private async Task ServeHostStreamAsync(HttpListenerContext context, HostEventHub.Subscription subscription, CancellationToken ct)
    {
        var sse = (context.Request.Headers["Accept"] ?? string.Empty).Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = sse ? "text/event-stream; charset=utf-8" : "application/x-ndjson; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.SendChunked = true;
        var keepAlive = Encoding.UTF8.GetBytes(sse ? ": keep-alive\n\n" : "\n");

        // A first keep-alive frame sends the headers: a client that has them is subscribed, so nothing it starts afterwards
        // is missed.
        await response.OutputStream.WriteAsync(keepAlive, ct).ConfigureAwait(false);
        await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);

        var reader = subscription.Reader;
        var pending = reader.WaitToReadAsync(ct).AsTask();
        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var interval = Task.Delay(_options.SseKeepAliveInterval, _time, quiet.Token);
            if (await Task.WhenAny(pending, interval).ConfigureAwait(false) == interval)
            {
                // Quiet for a keep-alive interval. A client that left makes this write throw, which ends the stream.
                await interval.ConfigureAwait(false);
                await response.OutputStream.WriteAsync(keepAlive, ct).ConfigureAwait(false);
                await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                continue;
            }

            await quiet.CancelAsync().ConfigureAwait(false);
            if (!await pending.ConfigureAwait(false))
                return; // Completed: the stream fell too far behind, or it was disposed.

            while (reader.TryRead(out var hostEvent))
                await WriteHostFrameAsync(response, hostEvent, sse, ct).ConfigureAwait(false);
            await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
            pending = reader.WaitToReadAsync(ct).AsTask();
        }
    }

    private static async Task WriteHostFrameAsync(HttpListenerResponse response, HostRunEvent hostEvent, bool sse, CancellationToken ct)
    {
        // The wire form of the event is kept as the per-run stream writes it; the envelope adds what the URL said there.
        var data = "{\"run_id\":" + JsonSerializer.Serialize(hostEvent.RunId, s_write)
            + ",\"crew\":" + JsonSerializer.Serialize(hostEvent.Crew, s_write)
            + ",\"event\":" + RunEventWire.Serialize(hostEvent.Event) + "}";
        var frame = sse ? $"event: {hostEvent.Event.Kind}\ndata: {data}\n\n" : data + "\n";
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(frame), ct).ConfigureAwait(false);
    }

    /// <summary>The <c>status</c> of <c>GET /runs?status=</c>, as <c>GET /runs/{id}</c> names it; false for an unknown name.</summary>
    private static bool TryParseRunStatus(string? name, out RunStatus? status)
    {
        RunStatus? parsed = name switch
        {
            "running" => RunStatus.Running,
            "succeeded" => RunStatus.Succeeded,
            "failed" => RunStatus.Failed,
            "orphaned" => RunStatus.Orphaned,
            Orkeon.Constants.Protocol.RunFinishedStatuses.WaitingForInput => RunStatus.WaitingForInput,
            _ => null,
        };
        status = parsed;
        return parsed is not null || string.IsNullOrEmpty(name);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Host API: a GET /events stream fell {Capacity} events behind and was ended; its client reconciles on GET /runs")]
    private partial void LogHostStreamOverflowed(int capacity);
}
