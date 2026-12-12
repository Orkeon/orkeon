using System.Collections.Immutable;
using System.Threading.Channels;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;

namespace Orkeon.Host;

/// <summary>One run-status event of a hosted run, as the host-wide stream carries it (#545).</summary>
/// <param name="RunId">The run, which the event's wire form does not name.</param>
/// <param name="Crew">The run's crew key: the hosted name of a run this daemon started.</param>
/// <param name="Event">The event, redacted as the history records it.</param>
internal sealed record HostRunEvent(string RunId, string Crew, RunEvent Event);

/// <summary>
/// The in-process source of <c>GET /events</c> (#545): the runs this daemon executes publish their run-status events here
/// (<see cref="HostRunRecording"/> adds <see cref="SinkFor"/> to each run's publisher, behind the history's redaction), and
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
    public IRunEventSink SinkFor(string runId, string crew)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId);
        ArgumentException.ThrowIfNullOrEmpty(crew);
        return new RunSink(this, runId, crew);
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

        internal void Offer(HostRunEvent hostEvent)
        {
            if (_crew is not null && !string.Equals(_crew, hostEvent.Crew, StringComparison.Ordinal))
                return;

            if (_queue.Writer.TryWrite(hostEvent))
                return;

            // Set before the completion the reader observes, so a stream that ends on it knows why.
            Overflowed = true;
            _queue.Writer.TryComplete();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _hub.Remove(this);
            _queue.Writer.TryComplete();
        }
    }

    private sealed class RunSink(HostEventHub hub, string runId, string crew) : IRunEventSink
    {
        public System.Threading.Tasks.Task WriteAsync(RunEvent runEvent, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(runEvent);
            hub.Publish(new HostRunEvent(runId, crew, runEvent));
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }
}
