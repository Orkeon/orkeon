using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;

namespace Orkeon.Host;

/// <summary>One run-status event of a hosted run, as the host-wide stream carries it (#545).</summary>
/// <param name="RunId">The run, which the event's wire form does not name.</param>
/// <param name="Crew">The run's crew key: the hosted name of a run this daemon started.</param>
/// <param name="Event">The event, numbered and redacted as the history records it; a <c>run.started</c> keeps its status fields only.</param>
internal sealed record HostRunEvent(string RunId, string Crew, RunEvent Event);

/// <summary>
/// The in-process source of <c>GET /events</c> (#545): the runs this daemon executes publish their run-status events here
/// (<see cref="HostRunRecording"/> adds <see cref="SinkFor"/> to each run's publisher, which redacts as the history does), and
/// each connected stream reads them through its own <see cref="Subscription"/>. Only <c>run.started</c>, <c>run.finished</c>,
/// <c>input.needed</c> and <c>input.given</c> are kept; nothing is stored, so a stream sees what happens while it is
/// connected and nothing before. A run another process records in the same history never reaches it.
/// </summary>
internal sealed class HostEventHub
{
    /// <summary>The frames one stream may lag behind; beyond it the stream is ended, and its client reconciles on <c>GET /runs</c>.</summary>
    public const int SubscriberCapacity = 1024;

    private readonly Lock _gate = new();
    private ImmutableArray<Subscription> _subscribers = [];

    /// <summary>Whether the host-wide stream carries events of <paramref name="kind"/>.</summary>
    public static bool Carries(string kind) =>
        kind is RunEventKinds.RunStarted or RunEventKinds.RunFinished or RunEventKinds.InputNeeded or RunEventKinds.InputGiven;

    /// <summary>How many streams are subscribed now.</summary>
    public int SubscriberCount => _subscribers.Length;

    /// <summary>The destination one run's publisher writes to: it names the run and its crew on every event it hands on.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="crew">The run's crew key.</param>
    /// <param name="history">
    /// The history the run is recorded in, or null when the host keeps none. A run resumed under its id continues the
    /// sequence the history holds for it: read here at the run's <c>run.started</c> (or, with no stream connected then, at the
    /// first frame a stream wants), as the history's own sink reads it, so
    /// a frame carries the <c>seq</c> (and <c>resumed</c>) the history stores. The run's publisher must write to this sink
    /// before the history. Without a history the API resumes no run, and <c>seq</c> is the run's own count from 1.
    /// </param>
    public IRunEventSink SinkFor(string runId, string crew, IRunHistoryReader? history = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId);
        ArgumentException.ThrowIfNullOrEmpty(crew);
        return new RunSink(this, runId, crew, history);
    }

    /// <summary>Subscribes a stream; disposing the result unsubscribes it.</summary>
    /// <param name="crew">Only the runs of this crew key; null for every run.</param>
    public Subscription Subscribe(string? crew)
    {
        var subscription = new Subscription(this, string.IsNullOrEmpty(crew) ? null : crew);
        lock (_gate)
            _subscribers = _subscribers.Add(subscription);
        return subscription;
    }

    /// <summary>Hands one event to every subscribed stream that wants it.</summary>
    internal void Publish(HostRunEvent hostEvent)
    {
        if (!Carries(hostEvent.Event.Kind))
            return;

        foreach (var subscriber in _subscribers)
            subscriber.Offer(hostEvent);
    }

    /// <summary>Whether a stream subscribed to <paramref name="crew"/>'s runs, or to every run, is connected now.</summary>
    internal bool Wants(string crew)
    {
        foreach (var subscriber in _subscribers)
        {
            if (subscriber.Wants(crew))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The host-wide stream's copy of <c>run.started</c>: what a status client needs (the crew, the origin, the daemon's run
    /// id, whether it resumed), never the caller's input nor the API's idempotency key and request hash, which the history
    /// and the per-run stream keep.
    /// </summary>
    internal static JsonObject? StatusOfStart(JsonObject? payload)
    {
        if (payload is null)
            return null;

        var kept = new JsonObject();
        foreach (var name in s_startFields)
        {
            if (payload[name] is { } value)
                kept[name] = value.DeepClone();
        }

        return kept;
    }

    private static readonly string[] s_startFields = ["target", "crewKey", "hostRunId", "origin", "resumed"];

    private void Remove(Subscription subscription)
    {
        lock (_gate)
            _subscribers = _subscribers.Remove(subscription);
    }

    /// <summary>One connected stream: a bounded queue of the events it has not written yet.</summary>
    internal sealed class Subscription : IDisposable
    {
        private readonly HostEventHub _hub;
        private readonly string? _crew;
        private readonly Channel<HostRunEvent> _queue = Channel.CreateBounded<HostRunEvent>(
            new BoundedChannelOptions(SubscriberCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

        private bool _overflowed;
        private Action? _onOverflow;

        internal Subscription(HostEventHub hub, string? crew)
        {
            _hub = hub;
            _crew = crew;
        }

        /// <summary>The events, in the order they were published; completed once the stream fell too far behind.</summary>
        public ChannelReader<HostRunEvent> Reader => _queue.Reader;

        /// <summary>True once an event could not be queued: the stream lost events and ends after what it holds.</summary>
        public bool Overflowed
        {
            get => Volatile.Read(ref _overflowed);
            private set => Volatile.Write(ref _overflowed, value);
        }

        /// <summary>
        /// Calls <paramref name="action"/> once if the stream overflows (at once if it already did); disposing the result
        /// cancels it. The server aborts the connection then: a writer blocked on a client that stopped reading never sees
        /// the queue complete.
        /// </summary>
        public IDisposable OnOverflow(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            Volatile.Write(ref _onOverflow, action);
            if (Overflowed)
                Interlocked.Exchange(ref _onOverflow, null)?.Invoke();
            return new Unregistration(this);
        }

        internal bool Wants(string crew) => _crew is null || string.Equals(_crew, crew, StringComparison.Ordinal);

        internal void Offer(HostRunEvent hostEvent)
        {
            if (!Wants(hostEvent.Crew))
                return;

            if (_queue.Writer.TryWrite(hostEvent))
                return;

            // Set before the completion the reader observes, so a stream that ends on it knows why.
            Overflowed = true;
            _queue.Writer.TryComplete();
            // On the publisher's thread: a callback that throws must not keep the event from the other streams, nor reach
            // the run that published it. The stream is ended all the same.
            try
            {
                Interlocked.Exchange(ref _onOverflow, null)?.Invoke();
            }
#pragma warning disable CA1031 // Whatever the abort of one connection throws is that connection's matter.
            catch (Exception)
#pragma warning restore CA1031
            {
                // The queue is completed: the stream ends once its writer drains what it holds.
            }
        }

        private sealed class Unregistration(Subscription owner) : IDisposable
        {
            public void Dispose() => Volatile.Write(ref owner._onOverflow, null);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _hub.Remove(this);
            _queue.Writer.TryComplete();
        }
    }

    /// <summary>
    /// One run's way into the hub. It numbers the run's events as the history does, then does no further work for a kind the
    /// stream does not carry or while no stream wants the run: the redaction and the copy are paid for a frame that goes out.
    /// The history is read only for a frame that goes out too: at <c>run.started</c> when a stream wants the run then, else
    /// at the first frame a stream connected since wants.
    /// </summary>
    private sealed class RunSink(HostEventHub hub, string runId, string crew, IRunHistoryReader? history) : IRunEventSink
    {
        private const int PageSize = 500;

        private int _offset;
        private bool _offsetUnread;

        public async System.Threading.Tasks.Task WriteAsync(RunEvent runEvent, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(runEvent);
            var wanted = Carries(runEvent.Kind) && hub.Wants(crew);
            if (runEvent.Kind == RunEventKinds.RunStarted && history is not null)
            {
                // Nothing stored yet of this run: what the history holds is what came before it.
                _offsetUnread = !wanted;
                if (wanted)
                    _offset = await LastStoredSeqAsync(history, runEvent.RunId ?? runId, ct).ConfigureAwait(false);
            }
            else if (wanted && _offsetUnread && history is not null)
            {
                // A stream connected mid-run. The publisher writes here before the history, one event after the other: the
                // history holds what came before this run, then this run's events up to the one before this.
                _offsetUnread = false;
                var last = await LastStoredSeqAsync(history,runEvent.RunId ?? runId, ct).ConfigureAwait(false);
                _offset = Math.Max(0, last - (runEvent.Seq - 1));
            }

            if (!wanted)
                return;

            var payload = runEvent.Kind == RunEventKinds.RunStarted ? StatusOfStart(runEvent.Payload) : runEvent.Payload;
            if (runEvent.Kind == RunEventKinds.RunStarted && _offset > 0)
                (payload ??= [])["resumed"] = true;
            payload = payload is null ? null : (JsonObject?)Orkeon.Infrastructure.Runs.RedactingRunEventSink.Redact(payload);
            hub.Publish(new HostRunEvent(runId, crew, runEvent with { Seq = runEvent.Seq + _offset, Payload = payload }));
        }

        /// <summary>The highest seq the history holds for the run before this start: 0 for a run it has never seen.</summary>
        private static async System.Threading.Tasks.Task<int> LastStoredSeqAsync(IRunHistoryReader history, string id, CancellationToken ct)
        {
            var last = 0;
            while (true)
            {
                var page = await history.ReadEventsAsync(id, last + 1, PageSize, ct).ConfigureAwait(false);
                if (page.Count == 0)
                    return last;
                last = Math.Max(last, page.Max(e => e.Seq));
                if (page.Count < PageSize)
                    return last;
            }
        }
    }
}
