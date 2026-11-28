namespace Orkeon.Cli.Commands.Scripting.Dispatch;

/// <summary>
/// Mutable, thread-safe record of one dispatched command, held by the
/// <see cref="CommandInstanceRegistry"/>. Background completion (the agent's response on a
/// pool thread) and the engine thread (reads via <c>ps</c>/drain) both touch it, so every
/// transition is guarded by <see cref="_gate"/>.
/// </summary>
/// <remarks>
/// JS never sees this type directly — <see cref="Snapshot"/> produces the immutable
/// <see cref="CommandInstanceView"/> handed to scripts.
/// </remarks>
public sealed class CommandInstance
{
    private readonly object _gate = new();
    private CommandInstanceState _state = CommandInstanceState.Running;
    private DateTimeOffset? _completedAt;
    private CommandResponse? _result;
    private string? _error;
    private CommandProgress? _progress;

    private Action<CommandInstance>? _terminalCallback;
    private bool _terminalCallbackFired;

    /// <summary>
    /// Registry-owned observer fired once on terminal transition (separate from the runner's
    /// one-shot <see cref="AttachTerminalCallback"/>). Used to drive retention eviction.
    /// </summary>
    internal Action<CommandInstance>? TerminalObserver { get; set; }

    /// <summary>
    /// The line the user typed to launch this instance (<c>CommandContext.RawInput</c>), set by
    /// the launching <c>ScriptCommand</c>. The <c>completed</c> replay hands it to the script as
    /// <c>ctx.command.rawInput</c>; <see langword="null"/> for an instance no command launched.
    /// </summary>
    internal string? LaunchInput { get; set; }

    /// <summary>
    /// The <c>state</c> the launch attached (#493), serialised as JSON; <see langword="null"/> when it attached none.
    /// Set before the work starts and read by the <c>completed</c> drain, which hands it back as <c>result.state</c>.
    /// </summary>
    internal string? LaunchState { get; set; }

    /// <summary>Chain depth: 0 for a user-launched instance, parent depth + 1 for one launched from a <c>completed</c> handler.</summary>
    internal int Depth { get; set; }

    /// <summary>The work belongs to the main thread of the console: it writes there and is no task of the list.</summary>
    internal bool OnMain { get; init; }

    /// <summary>Somebody asked for this cancellation through <c>cancel</c>, as opposed to a token that expired on its own.</summary>
    internal bool CancelRequested
    {
        get => Volatile.Read(ref _cancelRequested);
        set => Volatile.Write(ref _cancelRequested, value);
    }

    private bool _cancelRequested;

    internal CommandInstance(
        string ticket,
        string name,
        CommandInstanceKind kind,
        string targetAgent,
        string intent,
        Guid correlationId,
        DateTimeOffset startedAt)
    {
        Ticket = ticket;
        Name = name;
        Kind = kind;
        TargetAgent = targetAgent;
        Intent = intent;
        CorrelationId = correlationId;
        StartedAt = startedAt;
    }

    /// <summary>Opaque ticket handle.</summary>
    public string Ticket { get; }

    /// <summary>Originating command name.</summary>
    public string Name { get; }

    /// <summary>Sync or async.</summary>
    public CommandInstanceKind Kind { get; }

    /// <summary>Logical name of the addressed agent.</summary>
    public string TargetAgent { get; }

    /// <summary>Intent the command was dispatched with.</summary>
    public string Intent { get; }

    /// <summary>Host-side completion key.</summary>
    public Guid CorrelationId { get; }

    /// <summary>Start timestamp.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>Current lifecycle state (thread-safe read).</summary>
    public CommandInstanceState State { get { lock (_gate) return _state; } }

    /// <summary>True once the instance reaches a terminal state.</summary>
    /// <remarks>A queued line whose launch started (#502) counts as terminal: it no longer waits and nothing cancels it.</remarks>
    public bool IsTerminal { get { lock (_gate) return _state.IsTerminal() || _leaving; } }

    /// <summary>Marks the instance done with the agent's successful response. No-op if already terminal.</summary>
    public void Complete(CommandResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        _ = TransitionTerminal(CommandInstanceState.Done, response, response.error, DateTimeOffset.UtcNow);
    }

    /// <summary>Marks the instance failed with a reason. No-op if already terminal.</summary>
    public void Fail(string error)
        => _ = TransitionTerminal(CommandInstanceState.Failed, null, error, DateTimeOffset.UtcNow);

    /// <summary>Marks the instance cancelled. No-op if already terminal.</summary>
    public void Cancel(string? reason = null)
        => _ = TransitionTerminal(CommandInstanceState.Cancelled, null, reason ?? "cancelled", DateTimeOffset.UtcNow);

    /// <summary>Marks the instance rejected by the admission quota. No-op if already terminal.</summary>
    public void Reject(string reason)
        => _ = TransitionTerminal(CommandInstanceState.Rejected, null, reason, DateTimeOffset.UtcNow);

    /// <summary>#502: makes a fresh instance a waiting line, before anybody reads it.</summary>
    internal void MarkQueued()
    {
        lock (_gate)
        {
            if (_state == CommandInstanceState.Running) _state = CommandInstanceState.Queued;
        }
    }

    /// <summary>
    /// #502: claims a queued line whose launch starts. The state stays <see cref="CommandInstanceState.Queued"/> (a
    /// listing never sees the line as <c>done</c>) and no terminal callback runs, but the line no longer waits:
    /// <see cref="IsTerminal"/> is true and a <c>cancel</c> can no longer end it. Only the launcher ends it then,
    /// through <see cref="EndUnlaunched"/> when the launch failed. False when it no longer waits (dropped by <c>cancel</c>).
    /// </summary>
    internal bool TryLeaveQueue()
    {
        lock (_gate)
        {
            if (_state != CommandInstanceState.Queued || _leaving) return false;
            _leaving = true;
            return true;
        }
    }

    /// <summary>
    /// #502: ends a queued line claimed by <see cref="TryLeaveQueue"/> whose launch threw, was cancelled or failed:
    /// it reaches <paramref name="state"/> with <paramref name="reason"/>, like any terminal instance. No-op otherwise.
    /// </summary>
    internal void EndUnlaunched(CommandInstanceState state, string reason)
        => _ = TransitionTerminal(state, null, reason, DateTimeOffset.UtcNow, byLauncher: true);

    /// <summary>
    /// #502: drops a line that waits for a slot: it ends <see cref="CommandInstanceState.Cancelled"/>, marked
    /// <see cref="DroppedWhileQueued"/>. False when it no longer waits (its launch started, or it already ended).
    /// </summary>
    internal bool TryDrop(string reason)
    {
        lock (_gate)
        {
            if (_state != CommandInstanceState.Queued || _leaving) return false;
        }
        CancelRequested = true;
        return TransitionTerminal(CommandInstanceState.Cancelled, null, reason, DateTimeOffset.UtcNow);
    }

    /// <summary>#502: the line was dropped while it waited for a slot: it never ran, and is no finished task.</summary>
    internal bool DroppedWhileQueued { get { lock (_gate) return _dropped; } }

    private bool _leaving;
    private bool _dropped;

    /// <summary>Publishes a progress snapshot (ignored once terminal).</summary>
    public void ReportProgress(CommandProgress progress)
    {
        lock (_gate)
        {
            if (_state.IsTerminal()) return;
            _progress = progress;
        }
    }

    private long _tokens;

    /// <summary>
    /// Credits LLM tokens to this instance. Accepted even after a terminal transition —
    /// the usage of the last response legitimately races Complete — so the final count
    /// stays truthful in <c>ps</c>/<c>inspect</c>.
    /// </summary>
    public void AddTokens(long count)
    {
        if (count > 0) Interlocked.Add(ref _tokens, count);
    }

    /// <summary>Total LLM tokens attributed to this instance so far.</summary>
    public long TokensUsed => Interlocked.Read(ref _tokens);

    private CommandInstanceUsage _usage = CommandInstanceUsage.Empty;

    /// <summary>
    /// Credits one LLM call to this instance, split (prompt, completion, cache, reasoning) and priced at
    /// <paramref name="cost"/> (null when nobody priced it); its prompt and completion also move
    /// <see cref="TokensUsed"/>. Accepted after a terminal transition, as <see cref="AddTokens"/> is.
    /// </summary>
    public void AddUsage(Orkeon.Application.Interfaces.Ports.CostUsageEvent usage, decimal? cost)
    {
        ArgumentNullException.ThrowIfNull(usage);
        CommandInstanceUsage current, next;
        do
        {
            current = Volatile.Read(ref _usage);
            next = current.Add(usage, cost);
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _usage, next, current), current));
        AddTokens(usage.PromptTokens + (long)usage.CompletionTokens);
        if (usage.PromptTokens > 0)
        {
            Volatile.Write(ref _lastPromptTokens, usage.PromptTokens);
            Volatile.Write(ref _lastPromptCall, Interlocked.Increment(ref s_promptCalls));
        }
    }

    /// <summary>What the latest model call of this instance sent, in tokens: how full its context is. Zero before any.</summary>
    public long LastPromptTokens => Volatile.Read(ref _lastPromptTokens);

    /// <summary>The rank of that call among the calls of every instance, so a turn tells its latest; zero before any.</summary>
    internal long LastPromptCall => Volatile.Read(ref _lastPromptCall);

    private static long s_promptCalls;
    private long _lastPromptTokens;
    private long _lastPromptCall;

    /// <summary>The usage credited through <see cref="AddUsage"/> so far.</summary>
    public CommandInstanceUsage Usage => Volatile.Read(ref _usage);

    /// <summary>
    /// Attaches a one-shot callback fired when (or immediately, if already) the instance
    /// reaches a terminal state. Used by the runner to release the admission slot and
    /// queue the <c>completed</c> drain without racing the background completion.
    /// </summary>
    internal void AttachTerminalCallback(Action<CommandInstance> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        bool fireNow;
        lock (_gate)
        {
            if (_terminalCallbackFired)
                return;
            if (_state.IsTerminal())
            {
                _terminalCallbackFired = true;
                fireNow = true;
            }
            else
            {
                _terminalCallback = callback;
                fireNow = false;
            }
        }
        if (fireNow)
            callback(this);
    }

    private bool TransitionTerminal(CommandInstanceState target, CommandResponse? result, string? error, DateTimeOffset at, bool byLauncher = false)
    {
        Action<CommandInstance>? callback = null;
        lock (_gate)
        {
            // A queued line whose launch started is ended by its launcher alone (#502).
            if (_state.IsTerminal() || _leaving != byLauncher)
                return false;
            if (_state == CommandInstanceState.Queued && target == CommandInstanceState.Cancelled && !byLauncher)
                _dropped = true;
            _leaving = false;
            _state = target;
            _result = result;
            _error = error;
            _completedAt = at;
            if (_terminalCallback is not null && !_terminalCallbackFired)
            {
                _terminalCallbackFired = true;
                callback = _terminalCallback;
                _terminalCallback = null;
            }
        }
        // The runner's callback first (it holds the completed() drain as work in flight), then the registry's
        // observer, which ends this instance's own work in flight: a waiter never sees a gap between the two.
        try
        {
            callback?.Invoke(this);
        }
        finally
        {
            TerminalObserver?.Invoke(this);
        }
        return true;
    }

    /// <summary>Produces an immutable JS-facing snapshot.</summary>
    public CommandInstanceView Snapshot()
    {
        lock (_gate)
        {
            var end = _completedAt ?? DateTimeOffset.UtcNow;
            var elapsed = (long)Math.Max(0, (end - StartedAt).TotalMilliseconds);
            return new CommandInstanceView(
                new CommandInstanceIdentity(
                    Ticket: Ticket,
                    Name: Name,
                    Kind: Kind.ToToken(),
                    TargetAgent: TargetAgent,
                    Intent: Intent,
                    CorrelationId: CorrelationId.ToString(),
                    OnMain: OnMain),
                new CommandInstanceLifecycle(
                    State: _state.ToToken(),
                    StartedAt: StartedAt,
                    CompletedAt: _completedAt,
                    ElapsedMs: elapsed,
                    Result: _result,
                    Error: _error,
                    Progress: _progress,
                    Tokens: Interlocked.Read(ref _tokens),
                    Dropped: _dropped));
        }
    }
}
