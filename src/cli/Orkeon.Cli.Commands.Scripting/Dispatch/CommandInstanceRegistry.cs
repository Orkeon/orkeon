using System.Collections.Concurrent;

namespace Orkeon.Cli.Commands.Scripting.Dispatch;

/// <summary>
/// Host-side store of in-flight and recently-completed command instances (design §6, §8.2).
/// Thread-safe: background completions and engine-thread reads run concurrently.
/// </summary>
/// <remarks>
/// Retention (§6, §10 open point): <see cref="CommandInstanceState.Running"/> entries are
/// kept until they complete; terminal entries are kept up to <see cref="RetentionLimit"/>,
/// after which the oldest-completed ones are evicted so <c>result</c> can still read a
/// recent ticket without the store growing unbounded.
/// </remarks>
public sealed class CommandInstanceRegistry
{
    private readonly ConcurrentDictionary<string, CommandInstance> _instances = new(StringComparer.Ordinal);
    private long _ticketSeq;

    // Work in flight: each instance from its registration until its terminal observers have run, plus each
    // piece of work held through BeginWork (a completed() drain). Never read as zero while a completion still
    // settles, so a waiter that sees no work also sees every terminal event.
    private int _inFlight;

    /// <summary>Maximum number of terminal entries kept before the oldest are evicted.</summary>
    public int RetentionLimit { get; init; } = 200;

    /// <summary>Number of instances currently tracked (running + retained terminal).</summary>
    public int Count => _instances.Count;

    /// <summary>Registers a new running instance and returns it. Allocates a fresh ticket.</summary>
    public CommandInstance Register(
        string name,
        CommandInstanceKind kind,
        string targetAgent,
        string intent,
        Guid correlationId)
        => Register(name, kind, targetAgent, intent, correlationId, onMain: false);

    /// <summary>
    /// #502: registers a line that waits for a slot of its command's quota. It has a ticket, is listed as
    /// <see cref="CommandInstanceState.Queued"/> and counts as work in flight until its launch is made or ends
    /// unlaunched (<see cref="Withdraw"/>), or a <c>cancel</c> drops it.
    /// </summary>
    internal CommandInstance RegisterQueued(string name, string intent)
        => Register(name, CommandInstanceKind.Async, string.Empty, intent, Guid.Empty, onMain: false, queued: true);

    /// <summary>
    /// #502: takes a queued line out of the registry because its launch starts. False when the line no longer
    /// waits (it was dropped): the caller then launches nothing. On true the line is still work in flight, and the
    /// launcher ends it exactly once: <see cref="EndWithdrawn"/> once the launch is made, or
    /// <see cref="ReinstateUnlaunched"/> when it threw, was cancelled or failed.
    /// </summary>
    internal bool Withdraw(CommandInstance queued)
    {
        ArgumentNullException.ThrowIfNull(queued);
        if (!queued.TryLeaveQueue()) return false;
        _instances.TryRemove(queued.Ticket, out _);
        return true;
    }

    /// <summary>#502: the launch of a withdrawn line is made: the instances it registered stand for it.</summary>
    internal void EndWithdrawn(CommandInstance queued)
    {
        ArgumentNullException.ThrowIfNull(queued);
        EndWork();
    }

    /// <summary>
    /// #502: the launch of a withdrawn line threw, was cancelled or failed: the line comes back under its ticket, in
    /// <paramref name="state"/> with <paramref name="reason"/>, so <c>result</c> and <c>inspect</c> still find it.
    /// Its terminal observer ends its work in flight.
    /// </summary>
    internal void ReinstateUnlaunched(CommandInstance queued, CommandInstanceState state, string reason)
    {
        ArgumentNullException.ThrowIfNull(queued);
        _instances[queued.Ticket] = queued;
        queued.EndUnlaunched(state, reason);
    }

    /// <summary>Registers a new running instance, on the main thread of the console or not.</summary>
    internal CommandInstance Register(
        string name,
        CommandInstanceKind kind,
        string targetAgent,
        string intent,
        Guid correlationId,
        bool onMain,
        bool queued = false)
    {
        var ticket = "t" + Interlocked.Increment(ref _ticketSeq);
        Interlocked.Increment(ref _inFlight);
        var instance = new CommandInstance(
            ticket, name ?? string.Empty, kind, targetAgent ?? string.Empty,
            intent ?? string.Empty, correlationId, DateTimeOffset.UtcNow)
        {
            OnMain = onMain,
            // Evict once an instance reaches a terminal state — otherwise the most recently
            // completed entry would never trigger the budget check.
            TerminalObserver = settled =>
            {
                try
                {
                    EvictIfNeeded();
                    InstanceTerminated?.Invoke(this, new CommandInstanceEventArgs(settled));
                }
                finally
                {
                    EndWork();
                }
            },
        };
        if (queued) instance.MarkQueued();
        _instances[ticket] = instance;
        EvictIfNeeded();
        InstanceRegistered?.Invoke(this, new CommandInstanceEventArgs(instance));
        return instance;
    }

    /// <summary>Raised once a new instance is registered, on the registering thread.</summary>
    public event EventHandler<CommandInstanceEventArgs>? InstanceRegistered;

    /// <summary>
    /// Raised once an instance reaches a terminal state, on the thread that settled it: a completion signal
    /// for whoever waits for the background work to end (a replay of the REPL), instead of polling.
    /// </summary>
    public event EventHandler<CommandInstanceEventArgs>? InstanceTerminated;

    /// <summary>
    /// Raised, on the thread that ended it, each time a piece of work in flight ended: an instance whose terminal
    /// observers (<see cref="InstanceTerminated"/> among them) have all run, or a piece of work held through
    /// <see cref="BeginWork"/>. A waiter for <see cref="HasRunning"/> to turn false waits on it.
    /// </summary>
    public event EventHandler? WorkSettled;

    /// <summary>
    /// Whether work is still in flight: an instance still <see cref="CommandInstanceState.Running"/>, one whose
    /// terminal transition has not finished settling (its callbacks and <see cref="InstanceTerminated"/> still
    /// run), or a piece of work held through <see cref="BeginWork"/> (a <c>completed()</c> drain).
    /// </summary>
    public bool HasRunning => Volatile.Read(ref _inFlight) > 0;

    /// <summary>
    /// Holds a piece of work in flight until the handle is disposed: <see cref="HasRunning"/> stays true meanwhile.
    /// The runner holds one for each <c>completed()</c> drain, from the moment its instance settles until the drain,
    /// and every launch it made is registered.
    /// </summary>
    public IDisposable BeginWork()
    {
        Interlocked.Increment(ref _inFlight);
        return new WorkHandle(this);
    }

    /// <summary>
    /// Raised, on the draining thread, when the <c>completed()</c> callback of an instance threw or rejected (an engine
    /// limit included): an error of the line that launched it for a replay of the REPL. Raised while the drain is
    /// still work in flight, so a waiter that sees no work has seen it.
    /// </summary>
    public event EventHandler<CommandCompletionFailedEventArgs>? CompletionFailed;

    /// <summary>Reports that the <c>completed()</c> callback of <paramref name="instance"/> failed with <paramref name="error"/>.</summary>
    public void ReportCompletionFailure(CommandInstance instance, string error)
    {
        ArgumentNullException.ThrowIfNull(instance);
        CompletionFailed?.Invoke(this, new CommandCompletionFailedEventArgs(instance, error));
    }

    private void EndWork()
    {
        Interlocked.Decrement(ref _inFlight);
        WorkSettled?.Invoke(this, EventArgs.Empty);
    }

    private sealed class WorkHandle(CommandInstanceRegistry owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndWork();
        }
    }

    /// <summary>Returns the instance for <paramref name="ticket"/>, or <see langword="null"/>.</summary>
    public CommandInstance? Get(string ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        return _instances.TryGetValue(ticket, out var instance) ? instance : null;
    }

    /// <summary>Snapshots of all instances matching <paramref name="filter"/>, newest first.</summary>
    public IReadOnlyList<CommandInstanceView> List(CommandInstanceFilter? filter = null)
    {
        filter ??= CommandInstanceFilter.All;
        return _instances.Values
            .Where(filter.Matches)
            .OrderByDescending(i => i.StartedAt)
            .Select(i => i.Snapshot())
            .ToList();
    }

    /// <summary>All tracked instances (used by the runner's completion drain).</summary>
    internal IReadOnlyCollection<CommandInstance> All() => _instances.Values.ToList();

    private void EvictIfNeeded()
    {
        // Cheap fast-path: only walk the store when it could plausibly be over budget.
        if (_instances.Count <= RetentionLimit) return;

        var terminal = _instances.Values
            .Where(i => i.State.IsTerminal())
            .Select(i => (i.Ticket, View: i.Snapshot()))
            .ToList();

        var overflow = terminal.Count - RetentionLimit;
        if (overflow <= 0) return;

        foreach (var (ticket, _) in terminal
                     .OrderBy(t => t.View.completedAt ?? t.View.startedAt, StringComparer.Ordinal)
                     .Take(overflow))
        {
            _instances.TryRemove(ticket, out _);
        }
    }
}
