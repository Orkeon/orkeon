using Jint;
using Jint.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Cli.Abstractions.Commands;
using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.Commands.Scripting.Args;
using Orkeon.Cli.Commands.Scripting.Bindings;
using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Cli.Commands.Scripting.Loading;
using Orkeon.Cli.Commands.Scripting.Progress;
using Orkeon.Cli.Commands.Scripting.Telemetry;
using Orkeon.Scripting.Telemetry;

namespace Orkeon.Cli.Commands.Scripting.Runtime;

/// <summary>
/// <see cref="IInteractiveCommand"/> implementation backed by a JS closure defined via
/// <c>defineCommand</c> (sync) or <c>defineAsyncCommand</c> (async) in a <c>*.cmd.ts</c> file.
/// </summary>
/// <remarks>
/// <para>
/// Aiguillage (design §8 item 8): a sync command awaits its <c>handler</c> before the prompt
/// returns; an async command runs <c>dispatch</c>, detaches, and replays <c>completed</c> on
/// the next engine pump. Both are framed by the per-command admission gate (§5) and a
/// completion drain (§4.3).
/// </para>
/// <para>
/// The Jint <see cref="Engine"/> is owned by the loader and shared across invocations of the
/// same script; a per-engine <see cref="SemaphoreSlim"/> serialises them (Jint is not
/// thread-safe — §6.3 spec).
/// </para>
/// </remarks>
public sealed partial class ScriptCommand : IInteractiveCommand
{
    private readonly Engine _engine;
    private readonly CommandDescriptor _descriptor;
    private readonly SemaphoreSlim _engineLock;
    private readonly CompletionDrainQueue _drainQueue;
    private readonly ScriptServiceLocator _services;
    private readonly CommandDispatchService? _dispatch;
    private readonly Progress.ProgressBroker? _progress;
    private readonly ILogger _logger;

    // Per-command admission quota (design §5). Non-null only for async commands declaring
    // maxConcurrent; a sync command is naturally serialised by the engine lock.
    private readonly SemaphoreSlim? _admissionGate;

    // #502: the lines kept while the quota is full (whenBusy: "queue"), oldest first. Only touched under the
    // engine lock; a line dropped by cancel() stays here, terminal, until the walk reaches it.
    private readonly Queue<QueuedLine> _queued = new();

    private sealed record QueuedLine(CommandContext Context, JsValue Args, CommandInstance Placeholder);

    internal ScriptCommand(
        ScriptCommandBinding binding,
        ScriptCommandServices? hostServices = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        _engine = binding.Engine ?? throw new ArgumentNullException(nameof(binding));
        _descriptor = binding.Descriptor ?? throw new ArgumentNullException(nameof(binding));
        _engineLock = binding.EngineLock ?? throw new ArgumentNullException(nameof(binding));
        _drainQueue = binding.DrainQueue ?? throw new ArgumentNullException(nameof(binding));

        var services = hostServices ?? ScriptCommandServices.Empty;
        _services = services.Services ?? ScriptServiceLocator.Empty;
        _dispatch = services.Dispatch;
        _progress = services.Progress;
        _logger = services.Logger ?? NullLogger.Instance;
        _admissionGate = _descriptor.MaxConcurrent is { } max ? new SemaphoreSlim(max, max) : null;
    }

    /// <summary>Descriptor backing this command (exposed for the <c>help-cmd</c> formatter).</summary>
    public CommandDescriptor Descriptor => _descriptor;

    /// <inheritdoc />
    public string Name => _descriptor.Name;

    /// <inheritdoc />
    public IReadOnlyList<string> Aliases => _descriptor.Aliases;

    /// <inheritdoc />
    public string Description => _descriptor.Description;

    /// <inheritdoc />
    public string? Group => _descriptor.EffectiveGroup;

    /// <summary>Virtual path of the source script — used by telemetry and diagnostics.</summary>
    public string SourceVirtualPath => _descriptor.SourceVirtualPath;

    /// <inheritdoc />
    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ExecuteCoreAsync(context, cancellationToken);
    }

    private async Task<CommandResult> ExecuteCoreAsync(CommandContext context, CancellationToken cancellationToken)
    {
        using var activity = ScriptingActivitySource.Instance.StartActivity("cli.command", System.Diagnostics.ActivityKind.Internal);
        activity?.SetTag(CliScriptingTags.CommandSource, $"script:{_descriptor.SourceVirtualPath}");
        activity?.SetTag(CliScriptingTags.CommandName, _descriptor.Name);

        try
        {
            await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The operator gave up waiting for the engine: a completed() that holds it, waiting for a promise only
            // cancellation bounds, gives it back. No other key reaches a drain, which no command runs.
            _drainQueue.CancelDrain();
            throw;
        }

        try
        {
            // Pump point: replay this command's async completions that settled since its last
            // invocation (design §4.3) — under the lock, on the engine thread.
            // When an exception escapes it, a slot it freed still goes to the waiting lines: the release schedules a
            // pump of its own (AdmissionCount, #502).
            await DrainCompletionsAsync(context.Console, cancellationToken).ConfigureAwait(false);

            // A slot that drain freed goes to the oldest waiting line, before the line typed now (#502). Each launch
            // runs under a token of its own, never this line's, and none of its failures fails this line.
            await LaunchQueuedAsync().ConfigureAwait(false);

            // Parse args once; both sync handlers and async dispatch receive the same shape.
            if (!TryBuildArgs(context, out var argsObj, out var argsError))
                return CommandResult.Fail($"Error: {argsError}");

            return _descriptor.Kind == CommandKind.Async
                ? await ExecuteAsyncCommand(context, argsObj!, cancellationToken).ConfigureAwait(false)
                : await ExecuteSyncCommand(context, argsObj!, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _engineLock.Release();
        }
    }

    // ---- sync (defineCommand) -------------------------------------------------------------

    private async Task<CommandResult> ExecuteSyncCommand(CommandContext context, JsValue argsObj, CancellationToken ct)
    {
        var ctxObj = PushContext(context.Console, context.RawInput, ct);
        using var scope = _dispatch is not null ? _dispatch.BeginCommand(_descriptor.Name, ct, promptLine: context.RawInput) : null;

        JsValue result;
        try
        {
            result = _engine.Invoke(_descriptor.Handler!, new[] { argsObj, ctxObj });
        }
        catch (Jint.Runtime.JavaScriptException jsEx)
        {
            LogSyncCommandThrew(jsEx, _descriptor.Name, _descriptor.SourceVirtualPath);
            return CommandResult.Fail($"Error: {jsEx.Message}");
        }

        if (result.IsPromise())
        {
            try
            {
                result = await result.UnwrapIfPromiseAsync(ct).ConfigureAwait(false);
            }
            catch (Jint.Runtime.PromiseRejectedException rejected)
            {
                LogSyncCommandRejected(_descriptor.Name, rejected.RejectedValue);
                return CommandResult.Fail($"Error: {rejected.RejectedValue}");
            }
        }

        return MapResult(result);
    }

    // ---- async (defineAsyncCommand) -------------------------------------------------------

    private async Task<CommandResult> ExecuteAsyncCommand(CommandContext context, JsValue argsObj, CancellationToken ct)
    {
        // Admission (design §5): non-blocking acquire; refusal rejects immediately and the
        // dispatch never runs, unless the command keeps the line (whenBusy: "queue", #502).
        var gateAcquired = false;
        if (_admissionGate is not null)
        {
            // A line typed while others wait goes behind them, even when a slot is free (#502).
            if (HasWaitingLine() || !_admissionGate.Wait(0, ct))
            {
                return _descriptor.WhenBusy == CommandBusyPolicy.Queue && _dispatch is not null
                    ? Enqueue(context, argsObj)
                    : Reject($"quota of {_descriptor.MaxConcurrent} instance(s) of '{_descriptor.Name}' reached");
            }
            gateAcquired = true;
        }

        return (await RunAdmittedAsync(context, argsObj, gateAcquired, ct).ConfigureAwait(false)).Result;
    }

    // #502: a line still waits for its slot (one dropped by cancel stays in _queued, terminal, until the walk).
    private bool HasWaitingLine() => _descriptor.WhenBusy == CommandBusyPolicy.Queue && _queued.Any(q => !q.Placeholder.IsTerminal);

    private CommandResult Reject(string msg)
    {
        _dispatch?.Registry.Register(_descriptor.Name, CommandInstanceKind.Async, "—", "—", Guid.Empty).Reject(msg);
        return CommandResult.Fail($"Rejected: {msg}.");
    }

    // #502: keeps the line the quota refuses. It gets a ticket of its own, listed as queued, that cancel() drops.
    private CommandResult Enqueue(CommandContext context, JsValue argsObj)
    {
        var registry = _dispatch!.Registry;
        var waiting = _queued.Where(q => !q.Placeholder.IsTerminal).ToList();
        if (waiting.Count >= _descriptor.MaxQueued)
            return Reject($"queue of {_descriptor.MaxQueued} line(s) of '{_descriptor.Name}' is full");

        // Behind the line queued last, else behind the oldest running instance of the command.
        var running = registry.List(new CommandInstanceFilter(CommandInstanceState.Running, Name: _descriptor.Name));
        string? ahead = null;
        if (waiting.Count > 0)
            ahead = waiting[^1].Placeholder.Ticket;
        else if (running.Count > 0)
            ahead = running[^1].ticket;
        var placeholder = registry.RegisterQueued(_descriptor.Name, ahead is null ? "queued" : $"queued behind {ahead}");
        placeholder.LaunchInput = context.RawInput;
        _queued.Enqueue(new QueuedLine(context, argsObj, placeholder));
        return CommandResult.Continue(ahead is null ? $"Queued [{placeholder.Ticket}]." : $"Queued [{placeholder.Ticket}] behind {ahead}.");
    }

    /// <summary>
    /// #502: launches the waiting lines the quota now admits, oldest first, each with the line and the console
    /// it was typed on. Runs under the engine lock, after a drain released a slot. A line dropped meanwhile is skipped.
    /// Never throws: a launch that fails ends its own line (<see cref="LaunchOneAsync"/>) and the walk goes on, so it
    /// returns only when no line waits or no slot is free.
    /// </summary>
    private async Task LaunchQueuedAsync()
    {
        if (_admissionGate is null || _dispatch is null) return;
        while (_queued.Count > 0)
        {
            var next = _queued.Peek();
            if (next.Placeholder.IsTerminal)
            {
                _queued.Dequeue();
                continue;
            }

            if (!_admissionGate.Wait(0, CancellationToken.None)) return;
            _queued.Dequeue();
            if (!_dispatch.Registry.Withdraw(next.Placeholder))
            {
                // Dropped between the look and the launch: the slot goes to the next line.
                _admissionGate.Release();
                continue;
            }

            await LaunchOneAsync(next, _dispatch.Registry).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #502: launches one withdrawn line, holding the slot <see cref="LaunchQueuedAsync"/> took for it. The launch runs
    /// under a drain token of its own, which an operator who gives up waiting for the engine cancels
    /// (<see cref="CompletionDrainQueue.CancelDrain"/>), so a dispatch that never settles stays bounded. A launch that
    /// throws, is cancelled or fails before launching anything puts the line back under its ticket, terminal, and says
    /// so on the console it was typed on.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Queued-launch fault barrier: whatever a launch throws ends that line visibly (failed or cancelled), and the lines behind it still get their turn.")]
    private async Task LaunchOneAsync(QueuedLine line, CommandInstanceRegistry registry)
    {
        var console = line.Context.Console;
        var ticket = line.Placeholder.Ticket;
        console.WriteLine($"Launching queued [{ticket}]: {line.Context.RawInput}");

        string? failure = null;
        var failedState = CommandInstanceState.Failed;
        string? message = null;
        var token = _drainQueue.BeginDrain();
        try
        {
            var (result, launched) = await RunAdmittedAsync(line.Context, line.Args, gateAcquired: true, token).ConfigureAwait(false);
            if (result.Failed && !launched)
                failure = StripErrorPrefix(result.Message);
            else
                message = result.Message;
        }
        catch (OperationCanceledException)
        {
            failedState = CommandInstanceState.Cancelled;
            failure = "cancelled";
        }
        catch (Exception ex)
        {
            LogQueuedLaunchFailed(ex, _descriptor.Name, ticket);
            failure = ex.Message;
        }
        finally
        {
            _drainQueue.EndDrain();
        }

        if (failure is null)
        {
            registry.EndWithdrawn(line.Placeholder);
            if (!string.IsNullOrEmpty(message))
                console.WriteLine(message);
            return;
        }

        registry.ReinstateUnlaunched(line.Placeholder, failedState, failure);
        console.WriteLine($"Queued [{ticket}] was not launched: {failure}");
    }

    private static string StripErrorPrefix(string? message)
    {
        const string prefix = "Error: ";
        if (string.IsNullOrEmpty(message)) return "the dispatch failed";
        return message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
    }

    /// <summary>
    /// #502: a slot may have been freed on a path that cannot launch the waiting lines itself (an exception escaped a
    /// drain): a pump of its own takes the engine lock afresh and launches them. Called under the engine lock; it does
    /// nothing when no line waits, so it never spins. The pump is work in flight until it ended.
    /// </summary>
    private void ScheduleQueuedPump()
    {
        if (_dispatch is null || _admissionGate is null || _queued.Count == 0) return;
        _ = PumpQueuedAsync(_dispatch.Registry.BeginWork());
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fire-and-forget pump fault barrier: a failure is logged and must not crash the detached task.")]
    private async Task PumpQueuedAsync(IDisposable work)
    {
        try
        {
            await _engineLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await LaunchQueuedAsync().ConfigureAwait(false);
            }
            finally
            {
                _engineLock.Release();
            }
        }
        catch (Exception ex)
        {
            LogPushDrainFailed(ex, _descriptor.Name);
        }
        finally
        {
            work.Dispose();
        }
    }

    // The launch of an admitted line: the one typed now, or one that waited for its slot. Launched: the dispatch
    // registered instances, wired to drain and holding the slot, whatever happened after.
    private async Task<(CommandResult Result, bool Launched)> RunAdmittedAsync(CommandContext context, JsValue argsObj, bool gateAcquired, CancellationToken ct)
    {
        var releaseGate = gateAcquired;
        var launched = false;
        CommandDispatchScope? scope = null;

        // Wires the instances the dispatch registered, once, handing them the slot: also when it threw after
        // registering them, so they drain and hold the slot like any launch.
        void WireCaptured()
        {
            var captured = scope?.Captured ?? Array.Empty<CommandInstance>();
            if (launched || captured.Count == 0) return;
            launched = true;
            WireCompletions(context.Console, context.RawInput, captured, gateAcquired ? new AdmissionCount(_admissionGate!, captured.Count, ScheduleQueuedPump) : null);
            releaseGate = false; // ownership handed to the completion countdown
        }

        try
        {
            var ctxObj = PushContext(context.Console, context.RawInput, ct);

            // The dispatch is work in flight until its completions are wired: an instance it launches can settle
            // before WireCompletions attaches the completed() drain, and its own end of work must not let a waiter
            // see no work while that drain is still to come.
            using var launching = _dispatch?.Registry.BeginWork();
            scope = _dispatch?.BeginCommand(_descriptor.Name, ct, promptLine: context.RawInput);
            try
            {
                JsValue result;
                try
                {
                    result = _engine.Invoke(_descriptor.Dispatch!, new[] { argsObj, ctxObj });

                    // An `async dispatch` suspends at its first real await (e.g. a Task-backed
                    // service call) and Invoke returns a PENDING promise: the rest of the body —
                    // the actual launch — would then only run at the NEXT engine pump, i.e. when
                    // the user happens to type another command. Await it here (same pattern as
                    // the sync path above) so the launch always completes before the prompt
                    // returns. The dispatch contract stays "launch fast and detach": the await
                    // covers the launch preamble, never the detached background work.
                    if (result.IsPromise())
                        result = await result.UnwrapIfPromiseAsync(ct).ConfigureAwait(false);
                }
                catch (Jint.Runtime.JavaScriptException jsEx)
                {
                    LogAsyncDispatchThrew(jsEx, _descriptor.Name);
                    WireCaptured();
                    return (CommandResult.Fail($"Error: {jsEx.Message}"), launched);
                }
                catch (Jint.Runtime.PromiseRejectedException rejected)
                {
                    LogAsyncDispatchRejected(_descriptor.Name, rejected.RejectedValue);
                    WireCaptured();
                    return (CommandResult.Fail($"Error: {ConciseErrors.Message(rejected)}"), launched);
                }

                WireCaptured();
                return (MapResult(result), launched);
            }
            finally
            {
                WireCaptured();
                scope?.Dispose();
            }
        }
        finally
        {
            if (releaseGate)
                _admissionGate?.Release();
        }
    }

    /// <summary>
    /// Attaches the terminal callback to each instance a <c>dispatch</c> created: enqueue the
    /// <c>completed</c> drain, emit terse host feedback, and release the admission slot once
    /// every instance of this invocation, chained <c>completed</c> launches included, is terminal
    /// and its last <c>completed</c> drained (design §4.3, §5). Each instance keeps the
    /// line that launched it, so its <c>completed</c> replay reads that line in
    /// <c>ctx.command.rawInput</c> — not the line of whichever later invocation pumps the queue.
    /// </summary>
    private void WireCompletions(IConsoleAdapter console, string rawInput, IReadOnlyList<CommandInstance> instances, AdmissionCount? admission)
    {
        foreach (var instance in instances)
        {
            instance.LaunchInput = rawInput;
            if (admission is not null) _admissionOf.Add(instance, admission);
            instance.AttachTerminalCallback(settled =>
            {
                _drainQueue.Enqueue(_descriptor.Completed, settled);

                // The callback runs at the end of the task's own flow, whose ambient still names the task
                // (ConsoleThread, ProgressAmbient). The end line and the completed() drain belong to the main
                // thread (split-pane console: the main screen carries the lifecycle lines and the results), so
                // both run with that ambient cleared, restored once the drain is started.
                var task = ProgressAmbient.CurrentInstance;
                var thread = ConsoleThread.Current;
                ProgressAmbient.CurrentInstance = null;
                try
                {
                    // Immediate host-side feedback so the operator sees something without waiting
                    // for the next pump (design §4.3). Thread-safe vs the engine: console only. On main,
                    // the ticket names the task the line is about.
                    var view = settled.Snapshot();
                    // Work on the main thread that ended well has nothing to report (its reply is there), nor has
                    // work interrupted there on request. A token that expired on its own is reported like a failure.
                    if (!view.onMain || (view.state != "done" && !IsInterrupted(settled)))
                    {
                        var mark = view.state == "done" ? "✓" : "✗";
                        console.WriteLine($"  {mark} [{view.ticket}] {view.name} → {view.targetAgent}: {view.state}");
                    }

                    // Push-render: run the JS completed(result) callback now, instead of deferring
                    // it to this command's next invocation. Off the pool thread, serialised on the
                    // engine lock. Without this, an async reply (e.g. /assistant) stays invisible
                    // until the user happens to re-run the same command - other commands pump only
                    // their own queue, and built-ins don't pump at all.
                    // The drain is work in flight until it ends, so a replay of the REPL waits for it (and for every
                    // launch it makes, registered before the handle is released). It captures the cleared ambient.
                    _ = PushDrainAsync(console, _dispatch?.Registry.BeginWork());
                }
                finally
                {
                    ProgressAmbient.CurrentInstance = task;
                    ConsoleThread.Current = thread;
                }
            });
        }
    }

    /// <summary>
    /// Push variant of the completion pump (design §4.3): acquires the engine lock off the pool
    /// thread the moment async work settles and runs <see cref="DrainCompletionsAsync"/>, so the
    /// <c>completed(result)</c> callback fires immediately rather than waiting for this command's
    /// next invocation. Serialised with command execution via <see cref="_engineLock"/>; the
    /// pull-path drain in <see cref="ExecuteCoreAsync"/> stays as a safety net (the queue's
    /// dequeue is idempotent, so a completion is never rendered twice).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fire-and-forget push-drain fault barrier: a failure running a JS completion callback off the pool thread is logged and must not crash the detached drain task.")]
    private async Task PushDrainAsync(IConsoleAdapter console, IDisposable? work)
    {
        try
        {
            await _engineLock.WaitAsync().ConfigureAwait(false);
            try
            {
                try
                {
                    var drain = _drainQueue.BeginDrain();
                    await DrainCompletionsAsync(console, drain).ConfigureAwait(false);
                }
                finally
                {
                    _drainQueue.EndDrain();

                    // The slot that drain released goes to the oldest waiting line (#502), whatever escaped the drain
                    // (a cancelled wait, an engine limit). Each launch has a drain token of its own and never throws.
                    await LaunchQueuedAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _engineLock.Release();
            }
        }
        catch (Exception ex)
        {
            LogPushDrainFailed(ex, _descriptor.Name);
        }
        finally
        {
            work?.Dispose();
        }
    }

    // Static: keyed by instance, so the drain finds the count of the invocation that launched it
    // whichever ScriptCommand object of the file wired it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CommandInstance, AdmissionCount> _admissionOf = new();

    /// <summary>
    /// Instances of one invocation still unsettled; the slot is released when it reaches zero, exactly once, and
    /// <c>released</c> then runs (under the engine lock, as every settle does): a waiting line may take the slot (#502).
    /// </summary>
    private sealed class AdmissionCount
    {
        private readonly SemaphoreSlim _gate;
        private readonly Action _released;
        private int _remaining;

        public AdmissionCount(SemaphoreSlim gate, int count, Action released)
        {
            _gate = gate;
            _released = released;
            _remaining = count;
        }

        public void Join(int n) => Interlocked.Add(ref _remaining, n);

        public void Settle()
        {
            if (Interlocked.Decrement(ref _remaining) != 0) return;
            _gate.Release();
            _released();
        }
    }

    private async Task DrainCompletionsAsync(IConsoleAdapter console, CancellationToken ct)
    {
        // Only this command's completions: a sibling of the same file pumps its own (they share the queue).
        var pending = _drainQueue.DrainFor(_descriptor.Name);
        if (pending.Count == 0) return;

        var next = 0;
        try
        {
            while (next < pending.Count)
                await DrainOneAsync(console, pending[next++], ct).ConfigureAwait(false);
        }
        finally
        {
            // Items taken by DrainFor but not reached (an engine limit escaped) still free their slot.
            for (; next < pending.Count; next++)
                if (_admissionOf.TryGetValue(pending[next].Instance, out var skipped)) skipped.Settle();
        }
    }

    private static bool IsInterrupted(CommandInstance instance)
        => instance is { OnMain: true, CancelRequested: true, State: CommandInstanceState.Cancelled };

    private async Task DrainOneAsync(IConsoleAdapter console, PendingCompletion item, CancellationToken ct)
    {
        _admissionOf.TryGetValue(item.Instance, out var admission);
        try
        {
            if (item.Completed is null) return;

            var view = item.Instance.Snapshot();
            if (IsInterrupted(item.Instance)) return;

            var response = (view.result ?? new CommandResponse(view.targetAgent, view.intent, success: false, payload: string.Empty, error: view.error))
                .ForCompletion(item.Instance.Ticket, LaunchState.Restore(_engine, item.Instance.LaunchState));
            var resultVal = JsValue.FromObject(_engine, response);
            var launchInput = item.Instance.LaunchInput ?? _descriptor.Name;
            var ctxObj = PushContext(console, launchInput, ct);

            // A completed() may launch more async work (runCrewAsync): give it an ambient scope of
            // this command so the new instances are captured and wired to drain like any dispatch.
            using var scope = _dispatch is not null ? _dispatch.BeginCommand(_descriptor.Name, CancellationToken.None, parentDepth: item.Instance.Depth, fromCompleted: true) : null;
            try
            {
                var r = _engine.Invoke(item.Completed, new[] { resultVal, ctxObj });
                // Same pending-promise rule as dispatch: an async completed() must finish
                // its body now, not at some future engine pump.
                if (r.IsPromise()) await r.UnwrapIfPromiseAsync(ct).ConfigureAwait(false);
            }
            catch (Jint.Runtime.JavaScriptException jsEx)
            {
                LogCompletedThrew(jsEx, item.Instance.Name, item.Instance.Ticket);
                console.WriteLine($"Error in completed('{item.Instance.Name}'): {jsEx.Message}");
                _dispatch?.Registry.ReportCompletionFailure(item.Instance, jsEx.Message);
            }
            catch (Jint.Runtime.PromiseRejectedException rejected)
            {
                LogCompletedThrew(rejected, item.Instance.Name, item.Instance.Ticket);
                console.WriteLine($"Error in completed('{item.Instance.Name}'): {ConciseErrors.Message(rejected)}");
                _dispatch?.Registry.ReportCompletionFailure(item.Instance, ConciseErrors.Message(rejected));
            }
            catch (Exception ex) when (ReportEscapingCompletionFailure(item.Instance, ex))
            {
                // Never reached: the filter reports an engine limit (memory, statements, time) and lets it escape.
            }

            if (scope is { Captured.Count: > 0 })
            {
                admission?.Join(scope.Captured.Count);
                WireCompletions(console, launchInput, scope.Captured, admission);
            }
        }
        finally
        {
            admission?.Settle();
        }
    }

    // Reports a failure that escapes completed() (an engine limit) to the registry, then lets it go on: false.
    private bool ReportEscapingCompletionFailure(CommandInstance instance, Exception ex)
    {
        if (ex is not OperationCanceledException)
            _dispatch?.Registry.ReportCompletionFailure(instance, ex.Message);
        return false;
    }

    // ---- shared helpers -------------------------------------------------------------------

    private JsValue PushContext(IConsoleAdapter console, string rawInput, CancellationToken ct)
    {
        var runtimeCtx = new CommandRuntimeContext(
            engine: _engine,
            console: console,
            command: new CommandMeta(_descriptor.Name, rawInput),
            ct: ct,
            logger: _logger,
            services: _services,
            progressBroker: _progress);
        return ContextBinding.Push(_engine, runtimeCtx);
    }

    private bool TryBuildArgs(CommandContext context, out JsValue? argsObj, out string? error)
    {
        error = null;
        if (_descriptor.HasArgsSchema)
        {
            var parsed = ArgsTokenParser.Parse(context.Args, _descriptor.ArgsSchema);
            var verdict = ArgsValidator.Validate(parsed, _descriptor.ArgsSchema);
            if (!verdict.IsSuccess)
            {
                argsObj = null;
                error = string.Join("; ", verdict.Errors);
                return false;
            }
            argsObj = BuildTypedArgs(_engine, verdict.Values!);
            return true;
        }

        argsObj = JsValue.FromObject(_engine, new { raw = context.Args.ToArray() });
        return true;
    }

    private static JsValue BuildTypedArgs(Engine engine, System.Collections.Immutable.ImmutableDictionary<string, object?> values)
    {
        var bag = new Dictionary<string, object?>(values.Count);
        foreach (var kv in values)
        {
            bag[kv.Key] = kv.Value switch
            {
                System.Collections.Immutable.ImmutableArray<string> arr => arr.ToArray(),
                _ => kv.Value,
            };
        }
        return JsValue.FromObject(engine, bag);
    }

    private static CommandResult MapResult(JsValue result)
    {
        if (result.IsUndefined() || result.IsNull())
            return CommandResult.Continue();

        var clr = result.ToObject();
        if (clr is CommandActionResult action)
            return BuildCommandResult(action.exit, action.message);

        if (result.IsObject())
            return MapObjectResult(result.AsObject());

        return CommandResult.Continue();
    }

    private static CommandResult MapObjectResult(Jint.Native.Object.ObjectInstance obj)
    {
        var exitVal = obj.Get("exit");
        var messageVal = obj.Get("message");
        var exit = !exitVal.IsUndefined() && exitVal.IsBoolean() && exitVal.AsBoolean();
        var message = messageVal.IsString() ? messageVal.AsString() : null;
        return BuildCommandResult(exit, message);
    }

    private static CommandResult BuildCommandResult(bool exit, string? message)
    {
        var hasMessage = !string.IsNullOrEmpty(message);
        if (exit)
        {
            return hasMessage ? CommandResult.Exit(message!) : CommandResult.Exit();
        }

        return hasMessage ? CommandResult.Continue(message!) : CommandResult.Continue();
    }

    // --- source-generated logging ---

    [LoggerMessage(EventId = 1, Level = LogLevel.Error,
        Message = "Scripted command '{Command}' from {Source} threw")]
    partial void LogSyncCommandThrew(Exception ex, string command, string source);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error,
        Message = "Scripted command '{Command}' rejected: {Reason}")]
    partial void LogSyncCommandRejected(string command, object? reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error,
        Message = "Async command '{Command}' dispatch threw")]
    partial void LogAsyncDispatchThrew(Exception ex, string command);

    [LoggerMessage(EventId = 6, Level = LogLevel.Error,
        Message = "Async command '{Command}' dispatch rejected: {Reason}")]
    partial void LogAsyncDispatchRejected(string command, object? reason);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error,
        Message = "Push-drain of completions for '{Command}' failed")]
    partial void LogPushDrainFailed(Exception ex, string command);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error,
        Message = "Async command '{Command}' completed() threw (ticket {Ticket})")]
    partial void LogCompletedThrew(Exception ex, string command, string ticket);

    [LoggerMessage(EventId = 7, Level = LogLevel.Error,
        Message = "Queued line of '{Command}' could not be launched (ticket {Ticket})")]
    partial void LogQueuedLaunchFailed(Exception ex, string command, string ticket);
}

/// <summary>
/// The Jint engine binding a <see cref="ScriptCommand"/> runs against: the shared engine, its
/// descriptor, the per-engine serialisation lock, and the completion drain. Grouped to keep the
/// <see cref="ScriptCommand"/> constructor narrow. Prompt handling is provided by the static
/// <see cref="PromptDispatcher"/>, so it is no longer carried here.
/// </summary>
internal sealed record ScriptCommandBinding
{
    public required Engine Engine { get; init; }
    public required CommandDescriptor Descriptor { get; init; }
    public required SemaphoreSlim EngineLock { get; init; }
    public required CompletionDrainQueue DrainQueue { get; init; }
}

/// <summary>
/// Optional host services injected into a <see cref="ScriptCommand"/>: the script service
/// locator, the dispatch service for async commands, and a logger. All optional — defaults
/// fall back to empty/null-object instances.
/// </summary>
public sealed record ScriptCommandServices
{
    public static ScriptCommandServices Empty { get; } = new();

    public ScriptServiceLocator? Services { get; init; }
    public CommandDispatchService? Dispatch { get; init; }
    public Progress.ProgressBroker? Progress { get; init; }
    public ILogger? Logger { get; init; }
}
