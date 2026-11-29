using Jint;
using Jint.Native;
using Orkeon.Scripting.Internal;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// The background children one script context started (<c>ctx.spawnBackground</c>) and the inbox
/// their completions land in. Owned by the script context, not by an <c>act</c> call: a ticket made
/// before an <c>act</c> counts for it, and two acts in sequence read the same inbox. Each completion
/// is a user-role message, delivered once (<see cref="Drain"/>). A child the runtime cancelled (the end
/// of the act that owns it, or <c>crew.stop</c> on its instance) posts nothing (#507): its rejection
/// only takes its ticket off the running ones. A success that raced the cancellation is still delivered.
/// </summary>
internal sealed class BackgroundAgents
{
    private readonly Engine _engine;
    private readonly SpawnAgentScriptTool _spawn;
    private readonly CancellationToken _ct;
    private readonly GatePermit? _permit;
    private readonly Lock _sync = new();
    private readonly Queue<string> _messages = new();
    private readonly Dictionary<int, Running> _running = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<object> _acts = [];
    private int _waiting;
    private int _nextTicket;

    internal BackgroundAgents(Engine engine, SpawnAgentScriptTool spawn, GatePermit? permit, CancellationToken ct)
    {
        _permit = permit;
        _engine = engine;
        _spawn = spawn;
        _ct = ct;
    }

    /// <summary>Test seam over the gate permit this instance holds.</summary>
    internal GatePermit? Permit => _permit;

    /// <summary>Whether a child is still running or a completion waits to be delivered.</summary>
    internal bool HasPendingWork
    {
        get { lock (_sync) return _running.Count > 0 || _messages.Count > 0; }
    }

    /// <summary>Starts <paramref name="agent"/> on the engine thread under the crew gate; returns its ticket.</summary>
    internal JsValue Spawn(string agent, string input)
    {
        _ct.ThrowIfCancellationRequested();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        JsValue promise;
        (AgentInstanceRegistry Registry, string Id, CancellationToken Stop) instance;
        try { promise = _spawn.Start(agent, input, inheritPermit: false, cts.Token, out instance); }
        catch
        {
            cts.Dispose();
            throw;
        }

        int id;
        var running = new Running { Cts = cts, Owner = _acts.Count > 0 ? _acts[^1] : null, Registry = instance.Registry, InstanceId = instance.Id };
        // The instance's own token is cancelled by crew.stop, at the moment it stops: the mark is made then, so
        // a send that restarts the instance, or its eviction, before the rejection settles changes nothing.
        // The callback runs under the registry's lock, so it takes no lock of its own.
        running.StopRegistration = instance.Stop.Register(static state => ((Running)state!).MarkCancelled(), running);
        lock (_sync)
        {
            id = ++_nextTicket;
            _running[id] = running;
        }

        var onCompleted = new Action<JsValue>(output => Settle(id, $"agent {agent} completed: {(output.IsString() ? output.AsString() : output.ToString())}", rejected: false));
        var onFailed = new Action<JsValue>(error => Settle(id, $"agent {agent} failed: {FailureMessage(error)}", rejected: true));
        _engine.Invoke(promise.Get("then"), promise, [JsValue.FromObject(_engine, onCompleted), JsValue.FromObject(_engine, onFailed)]);

        var ticket = new Jint.Native.JsObject(_engine);
        ticket.Set("id", id);
        ticket.Set("agent", agent);
        return ticket;
    }

    /// <summary>The completions posted since the last call, oldest first.</summary>
    internal List<string> Drain()
    {
        lock (_sync)
        {
            var drained = new List<string>(_messages);
            _messages.Clear();
            return drained;
        }
    }

    /// <summary>Waits until a completion is posted or no child is left running.</summary>
    internal async Task WaitForCompletionAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                if (_messages.Count > 0 || _running.Count == 0) return;
                changed = _changed.Task;
            }
            // The permit is handed back for the wait, so the children it waits for can take it, and
            // taken again before the next model turn.
            _permit?.Lend();
            try { await changed.WaitAsync(cancellationToken).ConfigureAwait(false); }
            finally
            {
                if (_permit is not null) await _permit.ReclaimAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits until no child is left running (<c>ctx.waitForChildren</c>, #504), the permit handed back
    /// meanwhile so the children can take it, and taken again before it returns. The completions stay in
    /// the inbox. Cancelled by <paramref name="cancellationToken"/>; a re-take cancelled after the wait
    /// failed never hides that failure.
    /// </summary>
    internal async Task WaitForChildrenAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            // An act's model turns run on the permit: lent away for this wait, they would run past the crew's
            // concurrency(n). The two never overlap in one context; BeginAct refuses the other way round.
            if (_acts.Count > 0)
                throw new InvalidOperationException("ctx.waitForChildren() cannot wait while an act of this context is running: await the act first.");
            if (_running.Count == 0) return;
            _waiting++;
        }

        // Lent once for the whole wait and taken back once, not between two children.
        _permit?.Lend();
        var failed = false;
        try
        {
            while (true)
            {
                Task changed;
                lock (_sync)
                {
                    if (_running.Count == 0) return;
                    changed = _changed.Task;
                }
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            lock (_sync) _waiting--;
            if (_permit is not null)
            {
                try { await _permit.ReclaimAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (failed)
                {
                    // The re-take is cancelled by the same token: the wait's own failure is reported.
                }
            }
        }
    }

    /// <summary>Opens an act: children started until it ends, while it is the innermost one, belong to it.</summary>
    internal object BeginAct()
    {
        var act = new object();
        lock (_sync)
        {
            if (_waiting > 0)
                throw new InvalidOperationException("an act cannot start while ctx.waitForChildren() of this context waits: await it first.");
            _acts.Add(act);
        }
        return act;
    }

    /// <summary>Closes <paramref name="act"/> and cancels the children it owns; children started outside any act stay.</summary>
    internal void EndAct(object act)
    {
        lock (_sync)
        {
            _acts.Remove(act);
            foreach (var running in _running.Values.Where(running => ReferenceEquals(running.Owner, act)))
            {
                // Marked before the cancel, since the rejection it causes may settle at once (#507); only while
                // the instance runs: a child that already failed on its own, whose settlement is still queued
                // on the engine, keeps its failure.
                if (running.Registry.IsRunning(running.InstanceId))
                    running.MarkCancelled();
                running.Cts.Cancel();
            }
        }
    }

    /// <summary>
    /// Takes ticket <paramref name="id"/> off the running ones and posts <paramref name="message"/>, unless the
    /// settlement is the rejection of a child the runtime cancelled (#507): its act ended, or <c>crew.stop</c>
    /// stopped its instance. Waiters wake either way: one child fewer is running.
    /// </summary>
    private void Settle(int id, string message, bool rejected)
    {
        lock (_sync)
        {
            if (!_running.Remove(id, out var running)) return;
            running.StopRegistration.Dispose();
            running.Cts.Dispose();
            if (!(rejected && running.Cancelled))
                _messages.Enqueue(message);
            var settled = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            settled.TrySetResult();
        }
    }

    /// <summary>The displayed message of a rejection: the innermost CLR message, or a script error's own.</summary>
    internal static string FailureMessage(JsValue error)
    {
        if (JsHostError.Unwrap(error) is { } clr)
            return JsExceptionUnwrap.UnwrapToInnermost(clr).Message;
        if (error.IsObject() && error.AsObject().Get("message") is { } message && message.IsString())
            return message.AsString();
        return error.ToString();
    }

    /// <summary>A running child: its token source, the act that owns it (null outside any act) and its agent instance.</summary>
    private sealed class Running
    {
        internal required CancellationTokenSource Cts { get; init; }
        internal required object? Owner { get; init; }
        internal required AgentInstanceRegistry Registry { get; init; }
        internal required string InstanceId { get; init; }

        private volatile bool _cancelled;

        /// <summary>The registration that marks the child when <c>crew.stop</c> stops its instance.</summary>
        internal CancellationTokenRegistration StopRegistration { get; set; }

        /// <summary>Whether the runtime cancelled the child: its act ended, or <c>crew.stop</c> stopped its instance.</summary>
        internal bool Cancelled => _cancelled;

        /// <summary>Marks the child cancelled by the runtime; set by <see cref="EndAct"/> or by the stop of its instance.</summary>
        internal void MarkCancelled() => _cancelled = true;
    }
}
