using System.Collections.Concurrent;
using Jint;
using Jint.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Cli.Commands.Scripting.Progress;
using Orkeon.Domain.Common;

namespace Orkeon.Cli.Commands.Scripting.Dispatch;

#pragma warning disable IDE1006 // camelCase methods: this CLR type is exposed to scripts as ctx.services.get("commands")
/// <summary>
/// Host-side facade exposed to scripts as <c>commands</c> (design §4, §8 item 1). Turns the
/// name-addressed <c>request</c>/<c>post</c>/<c>list</c>/<c>get</c>/<c>cancel</c> verbs into
/// correlated <see cref="IAgentChannel"/> traffic and bookkeeping in the
/// <see cref="CommandInstanceRegistry"/>.
/// </summary>
/// <remarks>
/// <para>
/// A singleton: the agent that registers (<c>onCommand</c>) and the command that dispatches
/// must share the same channel, directory, and registry even across different Jint engines
/// (design §3 — completion lives host-side, keyed by correlation id).
/// </para>
/// <para>
/// <c>request</c> returns a <see cref="Task{TResult}"/> Jint awaits as a Promise; <c>post</c>
/// fires the request on a pool thread and returns a ticket immediately. JS is never called
/// back from the pool thread — the agent's response only mutates host-side state (§2, §4.3).
/// </para>
/// </remarks>
public sealed partial class CommandDispatchService
{
    private readonly IAgentChannel _channel;
    private readonly AgentCommandDirectory _directory;
    private readonly CommandInstanceRegistry _registry;
    private readonly ILogger _logger;
    private readonly ProgressBroker? _progress;
    private readonly AgentId _cliAgentId = AgentId.Create();

    // Per-instance CTS for detached async work, so cancel(ticket) can interrupt an in-flight
    // post without affecting the (already-returned) REPL command's token.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _asyncCts = new(StringComparer.Ordinal);
    private readonly Lock _mainThreadGate = new();

    // The instance holding each target launched exclusively (#239): the holder releases it as it turns terminal.
    private readonly Dictionary<string, CommandInstance> _exclusive = new(StringComparer.Ordinal);
    private readonly object _exclusiveGate = new();

    private static readonly AsyncLocal<CommandDispatchScope?> _ambient = new();

    private volatile CommandDispatchScope? _promptScope;

    private readonly int _maxChainDepth;

    public CommandDispatchService(
        IAgentChannel channel,
        AgentCommandDirectory directory,
        CommandInstanceRegistry registry,
        ILogger<CommandDispatchService>? logger = null,
        ProgressBroker? progress = null,
        int maxChainDepth = 8)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _progress = progress;
        _maxChainDepth = maxChainDepth;
    }

    /// <summary>The instance registry (used by built-in ps/inspect/result/cancel commands).</summary>
    public CommandInstanceRegistry Registry => _registry;

    /// <summary>The name→id directory (used by the agent-side onCommand seam).</summary>
    public AgentCommandDirectory Directory => _directory;

    /// <summary>The shared transport — the same channel agents must register on (design §3).</summary>
    public IAgentChannel Channel => _channel;

    // ---- Ambient command scope ------------------------------------------------------------

    /// <summary>
    /// Pushes the ambient command scope. The runner wraps each handler / <c>dispatch</c> call
    /// in this so <c>request</c>/<c>post</c> can read the command name + token and record the
    /// async instances created during <c>dispatch</c>.
    /// </summary>
    /// <param name="commandName">The command whose handler, <c>dispatch</c> or <c>completed</c> runs in the scope.</param>
    /// <param name="ct">The cooperative cancellation token of the scope.</param>
    /// <param name="timeout">The per-request timeout, or <see langword="null"/> for the channel default.</param>
    /// <param name="promptLine">The line the operator typed, when the scope is the one of a prompt.</param>
    /// <param name="parentDepth">The chain depth of the instance whose <c>completed</c> runs in the scope; 0 at a prompt.</param>
    /// <param name="fromCompleted">Whether the scope is the one of a <c>completed</c> drain.</param>
    public CommandDispatchScope BeginCommand(string commandName, CancellationToken ct, TimeSpan? timeout = null, string? promptLine = null, int parentDepth = 0, bool fromCompleted = false)
    {
        var previous = _ambient.Value;
        var scope = new CommandDispatchScope(commandName ?? string.Empty, timeout, () => _ambient.Value = previous, ct, new ScopeChain(promptLine is not null, previous?.PromptOwner, parentDepth, fromCompleted));
        if (promptLine is not null) _promptScope = scope;
        _ambient.Value = scope;
        return scope;
    }

    /// <summary>Tickets of the latest prompt scope that are still running.</summary>
    /// <remarks>Work on the main thread stays in the turn whatever was typed since: it has no row to reach it by.</remarks>
    public IReadOnlyList<string> PromptTurnTickets()
    {
        var turn = _promptScope?.Turn.Select(i => _registry.Get(i.Ticket)).Where(i => i is { State: CommandInstanceState.Running }).Select(i => i!.Ticket) ?? [];
        return [.. turn.Union(RunningOnMain())];
    }

    private IEnumerable<string> RunningOnMain()
        => _registry.List(new CommandInstanceFilter(CommandInstanceState.Running)).Where(v => v.onMain).Select(v => v.ticket);

    /// <summary>What the latest model call of the latest prompt scope sent, in tokens; zero before any.</summary>
    public long PromptTurnContextTokens()
        => _promptScope?.Turn.MaxBy(i => i.LastPromptCall)?.LastPromptTokens ?? 0;

    // ---- JS surface -----------------------------------------------------------------------

    /// <summary>
    /// Dispatches to an agent and returns its response (design §4.1). Returns the value directly
    /// (not a Task): a sync command blocks on the engine thread, and JS <c>await</c> on a plain
    /// value resolves to it — this avoids depending on Jint's CLR-Task→Promise conversion, which
    /// the rest of the DSL doesn't rely on either.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Service-boundary fault barrier: any agent/dispatch failure is recorded on the instance and returned as a failure CommandResponse so one request cannot crash the script engine; cancellation is rethrown.")]
    public CommandResponse request(string agent, string intent, string payload)
    {
        var scope = _ambient.Value;
        var agentId = ResolveAgent(agent);
        var correlationId = Guid.NewGuid();
        var instance = _registry.Register(scope?.CommandName ?? "request", CommandInstanceKind.Sync, agent, intent, correlationId);
        var ct = scope?.CancellationToken ?? CancellationToken.None; // Ctrl-C interrupts the wait.
        try
        {
            var response = SendAsync(agentId, agent, intent, payload, correlationId, scope?.Timeout, ct).GetAwaiter().GetResult();
            if (response.success) instance.Complete(response);
            else instance.Fail(response.error ?? "agent returned a failure response");
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            instance.Cancel();
            throw;
        }
        catch (Exception ex)
        {
            LogRequestFailed(ex, instance.Name, agent);
            var concise = Runtime.ConciseErrors.Message(ex);
            instance.Fail(concise);
            return new CommandResponse(agent, intent, success: false, payload: string.Empty, error: concise);
        }
    }

    /// <summary>
    /// Dispatches to an agent in the background and returns a ticket immediately. Design §4.2. The new instance
    /// counts in the chain depth like a <see cref="postWork"/>
    /// launch: the parent's depth plus one, refused at <c>MaxChainDepth</c> with a script error carrying the
    /// <see cref="ChainDepthExceededException"/> message (<c>chain depth N reached (MaxChainDepth N, /command)</c>).
    /// </summary>
    public string post(string agent, string intent, string payload)
        => post(agent, intent, payload, options: null);

    /// <summary>
    /// <see cref="post(string, string, string)"/> with launch options: <c>{ state }</c> attaches a JSON value of at
    /// most 16 KiB serialised that the instance's <c>completed</c> receives back as <c>result.state</c> (#493). A
    /// value JSON cannot hold, or one above the cap, is refused as a script error before anything is posted.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fire-and-forget dispatch fault barrier: a background agent failure is logged and recorded on the instance so it cannot crash the detached task; cancellation marks the instance cancelled.")]
    public string post(string agent, string intent, string payload, JsValue? options)
    {
        if (options is not null && !options.IsUndefined() && !options.IsNull() && !options.IsObject())
            throw new Jint.Runtime.JavaScriptException(new JsString("commands.post: options must be an object, e.g. { state: { turn: 1 } }."));
        var launchState = LaunchState.Read(options, "commands.post");
        var scope = _ambient.Value;
        var agentId = ResolveAgent(agent);
        var command = scope?.CommandName ?? "post";
        int depth;
        try { depth = ChainDepthOf(scope, command, continueChain: false); }
        catch (ChainDepthExceededException refused)
        {
            // A bare CLR exception unwinds through the script (SCR-25): hand the refusal over as a JS throw,
            // as script-host.runCrewAsync does.
            throw new Jint.Runtime.JavaScriptException(new JsString(refused.Message));
        }
        var correlationId = Guid.NewGuid();
        var instance = _registry.Register(command, CommandInstanceKind.Async, agent, intent, correlationId);
        instance.Depth = depth;
        instance.LaunchState = launchState;
        scope?.Capture(instance);

        // Detached: a fresh CTS unlinked from the REPL command token (which is disposed the
        // instant the fast dispatch returns). cancel(ticket) cancels this one.
        var cts = scope?.Timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        _asyncCts[instance.Ticket] = cts;

        _ = Task.Run(async () =>
        {
            // Progress attribution: anything reporting inside this flow (a ProgressHandle,
            // the progress_report tool) finds its owning instance ambiently.
            ProgressAmbient.CurrentInstance = instance;
            try
            {
                var response = await SendAsync(agentId, agent, intent, payload, correlationId, scope?.Timeout, cts.Token).ConfigureAwait(false);
                if (response.success) instance.Complete(response);
                else instance.Fail(response.error ?? "agent returned a failure response");
            }
            catch (OperationCanceledException)
            {
                instance.Cancel();
            }
            catch (Exception ex)
            {
                LogAsyncCommandFailed(ex, instance.Name, instance.Ticket, agent);
                instance.Fail(Runtime.ConciseErrors.Message(ex));
            }
            finally
            {
                ProgressAmbient.CurrentInstance = null;
                _progress?.ClearTicket(instance.Ticket);
                if (_asyncCts.TryRemove(instance.Ticket, out var owned)) owned.Dispose();
            }
        }, CancellationToken.None);

        return instance.Ticket;
    }

    /// <summary>
    /// Runs arbitrary host-side work in the background and returns a ticket immediately, reusing
    /// the exact ticket → terminal → <c>completed</c> drain cycle as <see cref="post(string, string, string)"/>. Unlike
    /// <see cref="post(string, string, string)"/> (which dispatches to a named agent over the channel), the work is an
    /// opaque <see cref="Func{T, TResult}"/> — used by <c>script-host.runCrewAsync</c> to launch a
    /// crew. The instance is captured in the ambient scope so the runner wires its
    /// completion onto the engine's drain queue. JS is never called back from the pool thread.
    /// </summary>
    /// <param name="label">Logical name for the instance (e.g. the crew name). Used as the intent.</param>
    /// <param name="target">Target label (e.g. "crew:project-init"). Cosmetic — for ps/inspect.</param>
    /// <param name="work">The host work; receives the per-ticket cancellation token.</param>
    /// <param name="continueChain">
    /// The chain depth the new instance takes (#221). <see langword="false"/> (the default): the parent's depth plus
    /// one, refused at <c>MaxChainDepth</c>. <see langword="true"/> from a <c>completed</c>: the parent's depth, so a
    /// driver that relaunches itself does not climb. A <c>completed</c> always runs in its own command's scope (a
    /// command drains only its own completions), so the parent instance is always one of the same command. Outside a
    /// <c>completed</c> (a handler or a <c>dispatch</c>) the flag has no effect: the launch climbs as without it.
    /// </param>
    /// <param name="exclusive">
    /// <see langword="true"/>: refused while another exclusive launch of the same <paramref name="target"/> is not
    /// terminal (#239). The check and the registration are one step, so two launches in the same tick cannot both
    /// pass; the target is free again when the holder's work has ended (completed, failed, or stopped after cancel()). A launch without the
    /// flag is neither refused nor counted.
    /// </param>
    /// <param name="onMain">
    /// <see langword="true"/>: the work belongs to the main thread of the console. What it writes lands there, and the
    /// console's list of tasks leaves it out. The main thread holds one conversation at a time: while one runs, this
    /// work is an ordinary task beside it.
    /// </param>
    /// <exception cref="ChainDepthExceededException">The depth reached <c>MaxChainDepth</c> on a launch that climbs.</exception>
    /// <exception cref="ExclusiveLaunchRefusedException">An exclusive launch of <paramref name="target"/> still runs.</exception>
    public string postWork(string label, string target, Func<CancellationToken, Task<CommandResponse>> work, bool continueChain = false, bool exclusive = false, bool onMain = false)
        => PostWorkCore(label, target, work, continueChain, exclusive, onMain, launchState: null);

    /// <summary>
    /// <see cref="postWork(string, string, Func{CancellationToken, Task{CommandResponse}}, bool, bool, bool)"/> with the
    /// serialised <c>state</c> the launch attaches (#493), handed back to its <c>completed</c> as <c>result.state</c>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fire-and-forget host-work fault barrier: a background work failure is logged and recorded on the instance so it cannot crash the detached task; cancellation marks the instance cancelled.")]
    internal string PostWorkCore(string label, string target, Func<CancellationToken, Task<CommandResponse>> work, bool continueChain, bool exclusive, bool onMain, string? launchState)
    {
        ArgumentNullException.ThrowIfNull(work);
        var scope = _ambient.Value;
        var command = scope?.CommandName ?? label ?? "postWork";
        var depth = ChainDepthOf(scope, command, continueChain);
        CommandInstance instance;
        // The check and the registration are one step, and the instance is published already marked: a poll of the
        // list never sees it as a task, and two launches in the same tick cannot both take the main thread.
        lock (_mainThreadGate)
        {
            var mainThread = onMain && !RunningOnMain().Any();
            instance = exclusive
                ? RegisterExclusive(command, target ?? string.Empty, label ?? string.Empty, mainThread)
                : _registry.Register(command, CommandInstanceKind.Async, target ?? string.Empty, label ?? string.Empty, Guid.NewGuid(), mainThread);
        }
        instance.Depth = depth;
        instance.LaunchState = launchState;
        scope?.Capture(instance);
        if (exclusive)
        {
            // The release is the work's own finally, before the instance turns terminal: a `completed` that relaunches finds the target free.
            var exclusiveTarget = target ?? string.Empty;
            var inner = work;
            work = async ct =>
            {
                try { return await inner(ct).ConfigureAwait(false); }
                finally { ReleaseExclusive(exclusiveTarget, instance); }
            };
        }

        var cts = scope?.Timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        _asyncCts[instance.Ticket] = cts;

        _ = Task.Run(async () =>
        {
            // Progress attribution: the crew body launched by this work reports through
            // the progress_report tool, which reads the owning instance ambiently.
            ProgressAmbient.CurrentInstance = instance;
            try
            {
                var response = await work(cts.Token).ConfigureAwait(false);
                if (response.success) instance.Complete(response);
                else instance.Fail(response.error ?? "host work returned a failure response");
            }
            catch (OperationCanceledException)
            {
                instance.Cancel();
            }
            catch (Exception ex)
            {
                LogAsyncHostWorkFailed(ex, label, instance.Ticket);
                instance.Fail(Runtime.ConciseErrors.Message(ex));
            }
            finally
            {
                ProgressAmbient.CurrentInstance = null;
                _progress?.ClearTicket(instance.Ticket);
                if (_asyncCts.TryRemove(instance.Ticket, out var owned)) owned.Dispose();
            }
        }, CancellationToken.None);

        return instance.Ticket;
    }

    /// <summary>Lists in-flight / recent instances matching an optional filter. Design §6.</summary>
    public IReadOnlyList<CommandInstanceView> list(JsValue? filter)
        => _registry.List(ParseFilter(filter));

    /// <summary>Lists all in-flight / recent instances.</summary>
    public IReadOnlyList<CommandInstanceView> list() => _registry.List(CommandInstanceFilter.All);

    /// <summary>Returns the full view for a ticket, or <see langword="null"/>. (<c>poll ⊂ get</c>, design §6.)</summary>
    public CommandInstanceView? get(string ticket) => _registry.Get(ticket)?.Snapshot();

    /// <summary>The reason a line dropped by <c>cancel</c> while it waited for a slot ends with (#502).</summary>
    internal const string DroppedReason = "dropped while waiting for a slot, never ran";

    /// <summary>Requests cancellation of an in-flight ticket. Returns false when the ticket is unknown or already terminal.</summary>
    public bool cancel(string ticket)
    {
        var instance = _registry.Get(ticket);
        if (instance is null || instance.IsTerminal) return false;
        // A line that waits for a slot (#502) is dropped, unless its launch started meanwhile: one of the two ends it.
        if (instance.State == CommandInstanceState.Queued) return instance.TryDrop(DroppedReason);
        instance.CancelRequested = true;
        if (_asyncCts.TryGetValue(ticket, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* completed concurrently */ }
        }
        instance.Cancel("cancelled via cancel()");
        return true;
    }

    // ---- internals ------------------------------------------------------------------------

    private async Task<CommandResponse> SendAsync(
        AgentId agentId, string agent, string intent, string payload, Guid correlationId, TimeSpan? timeout, CancellationToken ct)
    {
        var request = new AgentChannelRequest(correlationId, _cliAgentId, agentId, intent ?? string.Empty, payload ?? string.Empty);
        // The agent's flow: a turn of it written unprefixed on the console marks the response as streamed (#228).
        var receipt = Streaming.InlineStreamReceipt.Open();
        var response = await _channel.RequestAsync(request, timeout, ct).ConfigureAwait(false);
        return new CommandResponse(agent, intent ?? string.Empty, response.Success, response.Payload, response.Error)
        {
            streamed = receipt.Streamed,
        };
    }

    /// <summary>Refuses when an exclusive launch of <paramref name="target"/> still holds it (its work has not ended).</summary>
    /// <exception cref="ExclusiveLaunchRefusedException">An exclusive launch of <paramref name="target"/> still runs.</exception>
    internal void ThrowIfExclusivelyHeld(string target)
    {
        lock (_exclusiveGate)
        {
            if (_exclusive.TryGetValue(target, out var holder))
                throw new ExclusiveLaunchRefusedException(target, holder.Ticket);
        }
    }

    private void ReleaseExclusive(string target, CommandInstance instance)
    {
        lock (_exclusiveGate)
        {
            if (_exclusive.TryGetValue(target, out var holder) && ReferenceEquals(holder, instance))
                _exclusive.Remove(target);
        }
    }

    /// <summary>Registers an instance of <paramref name="target"/> unless an exclusive holder has it.</summary>
    /// <exception cref="ExclusiveLaunchRefusedException">The holder of <paramref name="target"/> has not ended.</exception>
    private CommandInstance RegisterExclusive(string command, string target, string label, bool onMain)
    {
        lock (_exclusiveGate)
        {
            if (_exclusive.TryGetValue(target, out var holder))
                throw new ExclusiveLaunchRefusedException(target, holder.Ticket);
            var instance = _registry.Register(command, CommandInstanceKind.Async, target, label, Guid.NewGuid(), onMain);
            _exclusive[target] = instance;
            return instance;
        }
    }

    /// <summary>
    /// The chain depth a launch of <paramref name="command"/> from <paramref name="scope"/> takes: the scope's depth
    /// plus one, or the scope's depth when <paramref name="continueChain"/> is asked from a <c>completed</c> (#221).
    /// </summary>
    /// <exception cref="ChainDepthExceededException">The depth reached <c>MaxChainDepth</c> on a launch that climbs.</exception>
    private int ChainDepthOf(CommandDispatchScope? scope, string command, bool continueChain)
    {
        var depth = scope?.Depth ?? 0;
        if (continueChain && scope is { FromCompleted: true }) return depth;
        if (depth >= _maxChainDepth) throw new ChainDepthExceededException(depth, _maxChainDepth, command);
        return depth + 1;
    }

    private AgentId ResolveAgent(string agent)
    {
        if (string.IsNullOrWhiteSpace(agent))
            throw new InvalidOperationException("commands: an agent name is required.");
        if (_directory.Resolve(agent) is { } resolved)
            return resolved;

        var names = _directory.GetNames();
        throw new InvalidOperationException(
            $"commands: unknown agent '{agent}'. Registered: {(names.Count == 0 ? "(none)" : string.Join(", ", names))}.");
    }

    private static CommandInstanceFilter ParseFilter(JsValue? filter)
    {
        if (filter is null || filter.IsUndefined() || filter.IsNull())
            return CommandInstanceFilter.All;

        // Allow a bare state token: commands.list("running").
        if (filter.IsString())
            return new CommandInstanceFilter(State: ParseState(filter.AsString()));

        if (!filter.IsObject())
            return CommandInstanceFilter.All;

        var obj = filter.AsObject();
        var stateVal = obj.Get("state");
        var nameVal = obj.Get("name");
        var agentVal = obj.Get("agent");
        return new CommandInstanceFilter(
            State: stateVal.IsString() ? ParseState(stateVal.AsString()) : null,
            Name: nameVal.IsString() ? nameVal.AsString() : null,
            Agent: agentVal.IsString() ? agentVal.AsString() : null);
    }

    private static CommandInstanceState? ParseState(string token) =>
#pragma warning disable CA1308 // normalized key for a switch; lowercase is the required form, not a comparison normalization
        token?.ToLowerInvariant() switch
    {
        "running" => CommandInstanceState.Running,
        "done" => CommandInstanceState.Done,
        "failed" => CommandInstanceState.Failed,
        "cancelled" or "canceled" => CommandInstanceState.Cancelled,
        "rejected" => CommandInstanceState.Rejected,
        "queued" => CommandInstanceState.Queued,
        "all" or "" or null => null,
        _ => null,
    };
#pragma warning restore CA1308

    // --- source-generated logging ---

    [LoggerMessage(EventId = 1, Level = LogLevel.Error,
        Message = "Command '{Command}' request to agent '{Agent}' failed")]
    partial void LogRequestFailed(Exception ex, string command, string agent);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error,
        Message = "Async command '{Command}' (ticket {Ticket}) to agent '{Agent}' failed")]
    partial void LogAsyncCommandFailed(Exception ex, string command, string ticket, string agent);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error,
        Message = "Async host work '{Label}' (ticket {Ticket}) failed")]
    partial void LogAsyncHostWorkFailed(Exception ex, string? label, string ticket);
}
#pragma warning restore IDE1006
