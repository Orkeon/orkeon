using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.Decision;
using Orkeon.Constants.Llm;
using Jint;
using Jint.Native;
using Orkeon.Domain.Execution;
using Orkeon.Domain.Security;
using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools;
using Orkeon.Scripting.Exceptions;
using Orkeon.Scripting.Internal;
using Orkeon.Scripting.Telemetry;
using ToolCallMode = Orkeon.Domain.Tools.Protocol.ToolCallMode;
using ProtocolToolCallRequest = Orkeon.Domain.Tools.Protocol.ToolCallRequest;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// Surface exposed to JS as <c>ctx.llm</c>. Wraps an injected
/// <see cref="ILlmProvider"/> when available; otherwise falls back to an "undefined
/// LLM" echo behaviour described in chapter 03 §<c>UndefinedLlm</c>.
/// </summary>
#pragma warning disable IDE1006
#pragma warning disable CS1591 // JS-interop mirror of LlmFacade (ctx.llm) in Typings/context.d.ts; that declaration is the contract scripts read.
public sealed partial class JsLlmFacade
{
    private const int DefaultActMaxIterations = 10;

    private readonly Engine _engine;
    private readonly ILlmProvider? _provider;
    private readonly CancellationToken _hostCt;
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _ct;
    private readonly IReadOnlyList<IBaseTool> _tools;
    private readonly Orkeon.Domain.Autonomous.AgentExecutionBudget? _budget;
    private readonly Orkeon.Application.Interfaces.Security.IPermissionGate? _permissionGate;
    private readonly Orkeon.Application.Interfaces.Security.IToolInvocationPipeline? _toolInvocation;

    /// <summary>The configured result limits and fan-out bound of the act loop.</summary>
    public ToolResultLimitsOptions ToolLimits { get; init; } = new();

    /// <summary>
    /// The effort and the prompt cache the agent itself set (<c>agentBuilder().effort(...)</c>,
    /// <c>.cache(...)</c>, or the LlmConfig <c>.llm(...)</c> received): every <c>ctx.llm</c> call runs
    /// with them unless its own options set another. Only <see cref="LlmConfig.Thinking"/> and
    /// <see cref="LlmConfig.Cache"/> are read; null sets neither.
    /// </summary>
    internal LlmConfig? AgentSettings { get; init; }
    private readonly Orkeon.Application.Interfaces.Ports.ILlmDeltaSink? _deltaSink;
    private readonly Orkeon.Application.Crew.ToolCallDeltaDlp? _toolCallDlp;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly string _crewName;
    private readonly string _agentName;
    private readonly UnknownAgentTools? _unknownTools;
    private readonly BackgroundAgents? _background;
    private readonly AgentInstanceRun? _instance;
    private readonly string? _permissionFloor;
    // #500: the agent's name when it declared .readOnly(); null otherwise.
    private readonly string? _readOnlyAgent;

    // The run scope of the agent body this facade belongs to (JsAgentContext), attached once and
    // ended by the context's Dispose; null for a context outside any agent body (a crew hook, a
    // script's top level), where each act() opens and ends its own.
    private AgentRunScope? _agentRunScope;

    /// <summary>Builds the facade of one execution context.</summary>
    /// <param name="engine">The engine the facade's JS functions belong to.</param>
    /// <param name="provider">The provider every call goes to.</param>
    /// <param name="ct">The context's token.</param>
    /// <param name="tools">The tools <c>act</c> offers.</param>
    /// <param name="guards">
    /// What <c>act</c> checks before running a tool: the run's budget, the host's permission
    /// gate, and the agent's tools the host does not offer (GAP-27).
    /// </param>
    /// <param name="observability">The sinks and the attribution of the calls.</param>
    /// <param name="picking">System One's pick behind <c>pick</c> and the agent it picks for (#460).</param>
    /// <param name="pruner">The pruning an act's <c>prune</c> option asks for (#461); null leaves it without effect.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Internal constructor already grouped into guards, observability and picking records; the remaining arguments are distinct collaborators of the facade.")]
    internal JsLlmFacade(
        Engine engine,
        ILlmProvider? provider,
        CancellationToken ct,
        IReadOnlyList<IBaseTool>? tools = null,
        JsLlmActGuards? guards = null,
        JsLlmObservability? observability = null,
        JsLlmPicking? picking = null,
        Orkeon.Application.Crew.Compaction.IConversationPruner? pruner = null)
    {
        _engine = engine;
        _pruner = pruner;
        _provider = provider;
        _hostCt = ct;
        // Linked source so ctx.llm.interrupt() cancels in-flight/future llm calls of this
        // context without touching the host token; host cancellation keeps its hard
        // OperationCanceledException semantics.
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = _cts.Token;
        _tools = tools ?? System.Array.Empty<IBaseTool>();
        _budget = guards?.Budget;
        _permissionGate = guards?.PermissionGate;
        _unknownTools = guards?.UnknownTools;
        _background = guards?.Background;
        _instance = guards?.Instance;
        _permissionFloor = guards?.PermissionFloor;
        _readOnlyAgent = guards?.ReadOnlyAgent;
        _deltaSink = observability?.DeltaSink;
        _toolCallDlp = observability?.ToolCallDlp;
        _logger = observability?.Logger;
        _crewName = observability?.CrewName ?? string.Empty;
        _agentName = observability?.AgentName ?? string.Empty;
        _toolInvocation = observability?.ToolInvocation;
        embed = EmbedAsync;
        _picking = picking;
    }

    /// <summary>
    /// Opens the attribution scope of one <c>ctx.llm.*</c> call: the method's name as the kind
    /// of work, and the crew and agent this context runs for. The call itself is reported by
    /// the metered provider the host hands the engine — once, whatever path it takes, a
    /// streamed <c>act</c> turn included. The facade used to report each response
    /// itself, and nothing else in the runtime did.
    /// </summary>
    /// <param name="method">The <c>ctx.llm.*</c> entry point, reported as the operation.</param>
    private IDisposable BeginUsageScope(string method) =>
        Orkeon.Application.Interfaces.Ports.LlmUsageScope.Begin(method, crewId: _crewName, agentId: _agentName);

    /// <summary>
    /// Cancels the in-flight and future llm calls of this context (script-facing). Once the attempt
    /// has ended (its source disposed) there is nothing left to cancel: a late call, from a topic
    /// handler that outlives the agent, does nothing.
    /// </summary>
    public void interrupt()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The attempt is over: no call of this context can still run.
        }
    }

    /// <summary>Whether <see cref="interrupt"/> was requested (or the host token cancelled).</summary>
    public bool isInterrupted => _cts.IsCancellationRequested;

    /// <summary>
    /// What a script can learn about the host's permission gate (#128), read-only:
    /// <c>ctx.llm.permissionGate.enabled</c> is false when the host registered none, and every tool
    /// call of <see cref="act"/> then runs unchecked, whatever <c>permissionMode</c> the script poses.
    /// </summary>
    public JsPermissionGateState permissionGate => _permissionGate is null ? JsPermissionGateState.Off : JsPermissionGateState.On;

    /// <summary>True when the cancellation is a local interrupt(), not a host cancellation.</summary>
    private bool IsLocalInterrupt => _cts.IsCancellationRequested && !_hostCt.IsCancellationRequested;

    /// <summary>Releases the linked interrupt source. Called by <see cref="JsAgentContext.Dispose"/>.</summary>
    internal void DisposeInterruptSource() => _cts.Dispose();

    /// <summary>
    /// Attaches the run scope of the agent body that owns this facade: every <c>act</c> of the body
    /// runs its tools inside it, so what they register lives until the body's attempt closes.
    /// Called by the <see cref="JsAgentContext"/> constructor.
    /// </summary>
    internal void AttachRunScope(AgentRunScope scope) => _agentRunScope = scope;

    /// <summary>The working root of the run scope an <c>act</c> creates for itself, without an attached agent run scope (a hook's context).</summary>
    internal string? OwnedRunRoot { get; init; }

    /// <summary>The file-system scope (#349) of the run scope an <c>act</c> creates for itself, without an attached agent run scope.</summary>
    internal Orkeon.Domain.FileSystem.AgentFileSystemScope? OwnedRunFileSystem { get; init; }

    // chat {model} spans with the gen_ai.* attributes (Orkeon.Constants.Llm.GenAiAttributes),
    // like the C# execution loop: one backend view for both runtimes.
    private Activity? StartChatActivity(string method, ILlmProvider? provider)
    {
        // A provider configured without a model runs its own default, which only it knows.
        var model = provider?.BaseConfig?.Model is { } configured && !string.IsNullOrWhiteSpace(configured) ? configured : null;
        var activity = ScriptingActivitySource.Instance.StartActivity(
            GenAiAttributes.SpanName(ScriptingActivitySource.LlmCallSpan, model), ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag(GenAiAttributes.OperationName, GenAiAttributes.OperationChat);
        activity.SetTag(GenAiAttributes.ProviderName, Application.Telemetry.OrkeonActivitySources.ProviderName(provider?.Name));
        activity.SetTag(GenAiAttributes.RequestModel, model);
        activity.SetTag(GenAiAttributes.AgentName, _agentName);
        activity.SetTag("orkeon.llm.method", method);
        return activity;
    }

    private static void CompleteChatActivity(Activity? activity, LlmResponse response)
    {
        if (activity is null) return;
        activity.SetTag(GenAiAttributes.ResponseModel, response.Model);
        activity.SetTag(GenAiAttributes.UsageInputTokens, response.PromptTokens);
        activity.SetTag(GenAiAttributes.UsageOutputTokens, response.CompletionTokens);
    }

    /// <summary>
    /// <c>complete</c> as the script calls it: <see cref="CompleteAsync"/> behind the async bridge, so a
    /// call a decision stage blocked rejects with a <c>DecisionBlockedError</c>, not a wrapped CLR
    /// exception (#269). <c>chat</c>, <c>extract</c>, <c>decide</c> and <c>stream</c> do the same.
    /// </summary>
    public JsValue complete => _completeJs ??= JsHostError.BridgeAsync(_engine, CompleteAsync);

    /// <summary><c>chat</c> as the script calls it: <see cref="ChatAsync"/> behind the async bridge.</summary>
    public JsValue chat => _chatJs ??= JsHostError.BridgeAsync(_engine, ChatAsync);

    /// <summary>
    /// <c>reasoning(opts)</c> (#360): what the call these options name sends for the effort, judged on the
    /// provider and configuration <see cref="CallFrom"/> resolves for it (the agent's provider, model and
    /// effort, the call's own options over them) - the report <c>complete</c> and <c>extract</c>, which
    /// return the bare answer, cannot carry. Null when no effort is asked or no provider answers. A
    /// profile the host lacks is a refusal the script catches (#364).
    /// </summary>
    public Func<JsValue?, JsLlmReasoning?> reasoning => options => JsHostError.Guard(_engine, () =>
    {
        var (provider, config) = CallFrom(options);
        return JsLlmReasoning.From(provider?.ReportEffort(config));
    });

    /// <summary>
    /// <c>capabilities(opts)</c> (#359): what the model of the call these options name takes for
    /// reasoning, on the provider <see cref="CallFrom"/> resolves for it. Null when no provider answers. A
    /// profile the host lacks is a refusal the script catches (#364).
    /// </summary>
    public Func<JsValue?, JsLlmCapabilities?> capabilities => options => JsHostError.Guard(_engine, () =>
    {
        var (provider, config) = CallFrom(options);
        return JsLlmCapabilities.From(provider?.DescribeReasoning(config?.Model));
    });

    /// <summary><c>extract</c> as the script calls it: <see cref="ExtractAsync"/> behind the async bridge.</summary>
    public JsValue extract => _extractJs ??= JsHostError.BridgeAsync(_engine, ExtractAsync);

    /// <summary><c>decide</c> as the script calls it: <see cref="DecideAsync"/> behind the async bridge.</summary>
    public JsValue decide => _decideJs ??= JsHostError.BridgeAsync(_engine, DecideAsync);

    private JsValue? _completeJs;
    private JsValue? _chatJs;
    private JsValue? _extractJs;
    private JsValue? _decideJs;

    /// <summary>The CLR side of <c>complete</c>: one prompt, the rendered answer.</summary>
    internal Func<string, JsValue?, Task<string>> CompleteAsync => async (prompt, options) =>
    {
        var (provider, config) = CallFrom(options);
        using var activity = StartChatActivity("complete", provider);
        activity?.SetTag("orkeon.llm.prompt.length", prompt.Length);
        if (provider is null) return $"<undefined-llm:{prompt}>";
        using var usage = BeginUsageScope("complete");
        var resp = await provider.GenerateAsync(prompt, config, _ct).ConfigureAwait(false);
        CompleteChatActivity(activity, resp);
        return RenderAnswer(resp);
    };

    /// <summary>
    /// Renders one provider answer for the script surface, and it is the ONLY place that
    /// decides what an unusable provider looks like — <c>complete</c> and <c>stream</c> both
    /// call it, so the two surfaces cannot drift apart again.
    /// </summary>
    /// <remarks>
    /// A response with no content that carries a provider error is not an empty answer: it is a
    /// call that never happened, and returning its empty <c>Content</c> handed a script the same
    /// bytes as a model with nothing to say. It becomes the same
    /// <c>&lt;undefined-llm:…&gt;</c> marker the missing-provider case already produced, with
    /// the provider's own sentence inside it, so a script can both see it and read why.
    /// </remarks>
    /// <param name="response">The provider's answer.</param>
    private static string RenderAnswer(LlmResponse response)
    {
        ThrowIfBlocked(response);
        if (!string.IsNullOrEmpty(response.Content))
            return response.Content;

        return ProviderErrorOf(response) is { } error
            ? $"<undefined-llm:{error}>"
            : response.Content;
    }

    /// <summary>
    /// A call a decision stage blocked is a decision, not a provider failure: it throws a
    /// <see cref="DecisionBlockedException"/>, which the script receives as a
    /// <c>DecisionBlockedError</c> carrying the profile, the stage and the risk (#269).
    /// </summary>
    private static void ThrowIfBlocked(LlmResponse? response)
    {
        if (response is not null && DecisionBlockedException.FromResponse(response) is { } blocked)
            throw blocked;
    }

    /// <summary>The provider's own error sentence, when the response carries one.</summary>
    private static string? ProviderErrorOf(LlmResponse response) =>
        response.Metadata.TryGetValue(ProviderErrorMetadataKey, out var value)
        && value?.ToString() is { Length: > 0 } message
            ? message
            : null;

    /// <summary>Metadata key every provider writes its refusal under (<c>LlmResponseMetadata</c>).</summary>
    private const string ProviderErrorMetadataKey = "error";

    // Every async surface below resolves a CLR object, never a JsValue built here: the
    // continuation after ConfigureAwait(false) is on a thread-pool thread, and only the
    // engine's own event loop may convert it. See IteratorResult for the incident.
    /// <summary>The CLR side of <c>chat</c>: a message list, the answer with its usage.</summary>
    internal Func<JsValue, JsValue?, Task<object>> ChatAsync => async (messages, options) =>
    {
        var msgs = ToMessages(messages);
        var (provider, config) = CallFrom(options);
        if (provider is null)
            return new { content = $"<undefined-llm:chat:{msgs.Length} msgs>", tokensUsed = 0, model = string.Empty, reasoning = (JsLlmReasoning?)null };
        using var usage = BeginUsageScope("chat");
        var resp = await provider.ChatAsync(msgs, config, _ct).ConfigureAwait(false);
        // A failed call answers with the provider's sentence in the marker complete, stream and act give,
        // never an empty content (#354).
        return new
        {
            content = RenderAnswer(resp),
            tokensUsed = resp.TokensUsed,
            model = resp.Model ?? string.Empty,
            reasoning = JsLlmReasoning.From(provider.ReportEffort(config)),
        };
    };

    /// <summary>
    /// Streams the completion as 1+ chunks. Streams per-token when the provider exposes a
    /// real SSE path (<see cref="Orkeon.Application.Interfaces.Ports.IStreamingLlmProvider"/>);
    /// otherwise falls back to a single full-text chunk.
    /// </summary>
    public Func<string, JsValue?, JsValue> stream => (prompt, options) => JsHostError.Guard(_engine, () =>
    {
        // The profile and the options are read when stream() is called, not at the first next():
        // an unknown profile throws here, a refusal the script catches (#364), and a bag the script
        // changes afterwards changes nothing.
        var call = CallFrom(options);
        var observations = new StreamObservations { reasoning = JsLlmReasoning.From(call.Provider?.ReportEffort(call.Config)) };
        return AsAsyncIterable(StreamCore(prompt, call, observations), observations);
    });

    /// <summary>
    /// CLR-facing sibling of <c>stream</c>: the raw chunk sequence, without the JS
    /// async-iterable wrapper. Exists so C# callers and tests can consume the
    /// sequence directly — but note that asserting on THIS proves nothing about the
    /// script surface. A C# test over this method passed for months while
    /// <c>for await</c> in a script threw "The value is not iterable"; the JS
    /// protocol needs its own test.
    /// </summary>
    internal IAsyncEnumerable<string> StreamChunks(string prompt, JsValue? options)
        => StreamCore(prompt, CallFrom(options), new StreamObservations());

    /// <summary>
    /// Wraps an <see cref="IAsyncEnumerable{T}"/> into a JS async-iterable object so
    /// scripts can write <c>for await (const chunk of ctx.llm.stream(p))</c>.
    /// </summary>
    /// <remarks>
    /// Returning the CLR <see cref="IAsyncEnumerable{T}"/> directly does NOT work:
    /// Jint sees a plain interop object with neither <c>Symbol.asyncIterator</c> nor
    /// <c>Symbol.iterator</c>, and <c>for await</c> fails with "The value is not
    /// iterable" — measured 2026-08-03, while the ambient typings advertised
    /// <c>AsyncIterable&lt;string&gt;</c>. The protocol is therefore built here: an
    /// object whose <c>Symbol.asyncIterator</c> returns an iterator whose
    /// <c>next()</c> resolves to <c>{ value, done }</c>. The enumerator is created
    /// once per call and disposed when the sequence completes or the consumer
    /// breaks out early (<c>return()</c>).
    /// </remarks>
    private JsValue AsAsyncIterable(IAsyncEnumerable<string> source, StreamObservations observations)
    {
        var (next, ret) = AsyncIteratorCallbacks(source, _ct);

        // `usage` / `reasoningChunks` / `reasoning` are getters onto the CLR observations object,
        // so the script reads them when IT is executing (after the loop) instead of
        // the stream calling into the engine from another thread.
        // `next` goes through the async bridge: a stream a decision stage blocked rejects with a
        // DecisionBlockedError, as `complete` does.
        return _engine.Invoke(JsTrampolineFactories.StreamIterable.For(_engine),
            JsHostError.BridgeAsync(_engine, next), JsValue.FromObject(_engine, ret), JsValue.FromObject(_engine, observations));
    }

    /// <summary>
    /// The bare protocol over a CLR sequence — what <see cref="ActSession.deltas"/> is built
    /// with: the iterator without the side-channel getters of <c>stream()</c>.
    /// </summary>
    private JsValue AsAsyncIterable(IAsyncEnumerable<string> source, CancellationToken ct)
    {
        var (next, ret) = AsyncIteratorCallbacks(source, ct);
        return _engine.Invoke(JsTrampolineFactories.AsyncIterable.For(_engine), next, ret);
    }

    // Both factories are evaluated once per engine (JsTrampolineFactories) and invoked once per
    // sequence: a script streaming in a loop must not re-parse the same source every turn.
    internal const string StreamIterableFactorySource = """
        (next, ret, obs) => ({
            [Symbol.asyncIterator]() { return { next: next, return: ret }; },
            get usage() { return obs.usage; },
            get reasoningChunks() { return obs.reasoningChunks; },
            get reasoning() { return obs.reasoning; }
        })
        """;

    /// <summary>
    /// The bare async-iterable protocol over a CLR sequence: what <c>stream()</c> returns
    /// minus its side-channel getters. <see cref="ActSession.deltas"/> is built with it.
    /// </summary>
    internal const string AsyncIterableFactorySource = """
        (next, ret) => ({ [Symbol.asyncIterator]() { return { next: next, return: ret }; } })
        """;

    /// <summary>
    /// The <c>next</c> / <c>return</c> pair of one async iterator over <paramref name="source"/>,
    /// enumerated under <paramref name="ct"/>. Both resolve a CLR <see cref="IteratorResult"/>.
    /// </summary>
    private static (Func<Task<object>> next, Func<Task<object>> ret) AsyncIteratorCallbacks(
        IAsyncEnumerable<string> source, CancellationToken ct)
    {
        var enumerator = source.GetAsyncEnumerator(ct);
        var disposed = false;

        async Task<object> DisposeOnceAsync()
        {
            if (!disposed)
            {
                disposed = true;
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            return IteratorResult(null, done: true);
        }

        // `next` pulls one chunk. Disposal happens as soon as the sequence ends so a
        // fully-consumed stream does not depend on the consumer calling `return()`.
        // Both callbacks resolve to a CLR object, never a JsValue: see IteratorResult.
        var next = new Func<Task<object>>(async () =>
        {
            if (disposed)
                return IteratorResult(null, done: true);
            try
            {
                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    return IteratorResult(enumerator.Current ?? string.Empty, done: false);
            }
            catch
            {
                await DisposeOnceAsync().ConfigureAwait(false);
                throw;
            }
            return await DisposeOnceAsync().ConfigureAwait(false);
        });

        // `return` is what a `break` inside `for await` calls: it must release the
        // enumerator, otherwise an abandoned stream leaks the underlying HTTP read.
        var ret = new Func<Task<object>>(DisposeOnceAsync);

        return (next, ret);
    }

    /// <summary>
    /// One <c>{ value, done }</c> step of the async-iterator protocol, as a CLR object.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT a <see cref="JsValue"/>. <c>next()</c> resolves after
    /// <c>ConfigureAwait(false)</c>, i.e. on a thread-pool thread, and
    /// <see cref="JsValue.FromObject(Engine, object)"/> enters the engine — Jint's
    /// <c>Engine</c> is single-threaded, and seven streams consumed under one
    /// <c>Promise.all</c> converted their steps concurrently and crashed with a
    /// NullReferenceException inside <c>DefaultObjectConverter</c> (flaky in CI,
    /// 2026-09-11). Handing Jint the CLR value instead lets its task-to-promise bridge
    /// (<c>RegisterPromiseWithClrValue</c>) run the conversion on the engine's own event
    /// loop, which is the only thread allowed to touch it. A dictionary rather than a
    /// record so the member names are <c>value</c>/<c>done</c> under any member-naming
    /// policy the engine is configured with.
    /// </remarks>
    private static Dictionary<string, object?> IteratorResult(string? value, bool done)
        => new()
        {
            ["value"] = value,
            ["done"] = done,
        };

    /// <summary>
    /// The chunk sequence behind <c>stream</c>: visible content deltas, in order.
    /// Reasoning and usage go to <paramref name="observations"/>, never into the chunks.
    /// </summary>
    /// <remarks>
    /// <para>Goes through <see cref="Orkeon.Application.Interfaces.Ports.IStreamingLlmProvider.ChatStreamingAsync"/>
    /// rather than <c>GenerateStreamingAsync</c>. The two read the same SSE stream and
    /// differ in what they ask for and what they keep:</para>
    /// <list type="bullet">
    /// <item><description><b>Usage.</b> The chat path sends
    /// <c>stream_options: { include_usage: true }</c>; the plain path does not. Without it
    /// most providers emit no usage chunk at all, so a streamed call had NO token
    /// accounting — measured on a real agent run whose two streamed calls carried usage only
    /// because Moonshot volunteers it. On OpenAI the same run would have reported nothing,
    /// and the calls that stream are the long, expensive ones.</description></item>
    /// <item><description><b>Reasoning.</b> The plain path yields
    /// <c>delta.content</c> only. A thinking model emits its reasoning as
    /// <c>delta.reasoning_content</c>, so the stream is SILENT for as long as the model
    /// thinks — one deliverable of that run spent 22 673 of its 32 627 completion tokens
    /// there, i.e. most of a nine-minute call during which nothing arrived. A consumer had
    /// no way to tell that from a dead stream. Reasoning deltas are counted, logged through
    /// the HOST logger every <see cref="ReasoningLogEvery"/>, and deliberately NOT yielded
    /// as chunks: they are not part of the answer, and a caller writing chunks to a file
    /// must not find them there.</description></item>
    /// </list>
    /// <para>Nothing here calls back into JS. See
    /// <see cref="StreamObservations"/> for why that constraint is not negotiable.</para>
    /// <para>A provider without a real SSE path still yields a single full-text chunk, and
    /// the observations still carry that response's usage — the side-channel does not
    /// silently stop working on a non-streaming provider.</para>
    /// <para>That single-chunk branch is also what an UNCONFIGURED provider now takes: it
    /// declares <c>SupportsStreaming = false</c> (LLM-00 §8), so the answer a script gets from
    /// <c>for await</c> is the one <c>complete</c> gives it, rendered by the same
    /// <see cref="RenderAnswer"/> — an explicit <c>&lt;undefined-llm:…&gt;</c> naming the
    /// missing credential, never an empty sequence that reads as "the model said nothing".</para>
    /// </remarks>
    private async IAsyncEnumerable<string> StreamCore(
        string prompt, (ILlmProvider? Provider, LlmConfig? Config) call, StreamObservations observations)
    {
        var (provider, config) = call;
        if (provider is null)
        {
            yield return $"<undefined-llm:{prompt}>";
            yield break;
        }

        // Open before the first yield: the metered provider reads the attribution when the
        // stream starts, and this iterator resumes from a yield without it.
        using var usage = BeginUsageScope("stream");

        if (provider is Orkeon.Application.Interfaces.Ports.IStreamingLlmProvider sp && sp.SupportsStreaming)
        {
            await foreach (var ev in sp.ChatStreamingAsync([LlmMessage.User(prompt)], config, _ct)
                               .ConfigureAwait(false))
            {
                switch (ev.Kind)
                {
                    case LlmStreamEventKind.ContentDelta when !string.IsNullOrEmpty(ev.Delta):
                        yield return ev.Delta;
                        break;
                    case LlmStreamEventKind.ReasoningDelta:
                        observations.reasoningChunks++;
                        if (observations.reasoningChunks % ReasoningLogEvery == 0)
                            LogReasoningProgress(observations.reasoningChunks);
                        break;
                    case LlmStreamEventKind.Completed:
                        ThrowIfBlocked(ev.FinalResponse);
                        observations.usage = ToStreamUsage(ev.FinalResponse);
                        break;
                    default:
                        break;
                }
            }
            yield break;
        }

        var resp = await provider.GenerateAsync(prompt, config, _ct).ConfigureAwait(false);
        yield return RenderAnswer(resp);
        observations.usage = ToStreamUsage(resp);
    }

    /// <summary>
    /// Reasoning deltas are numerous and arrive during the phase where nothing else does,
    /// so they get a coarse interval: enough to show life, not enough to flood a log.
    /// </summary>
    private const int ReasoningLogEvery = 200;

    private void LogReasoningProgress(int count)
    {
        if (_logger is not null)
            LogReasoningProgressCore(_logger, count);
    }

    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 1, Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "llm.stream: {Count} reasoning delta(s) so far, no visible output yet")]
    static partial void LogReasoningProgressCore(Microsoft.Extensions.Logging.ILogger logger, int count);

    /// <summary>
    /// Maps a response's counts onto the JS-facing shape. Returns null when the provider
    /// reported nothing at all: "no usage" and "zero tokens" must not read the same way.
    /// </summary>
    private static StreamUsage? ToStreamUsage(LlmResponse? response)
    {
        if (response is null)
            return null;
        if (response.TokensUsed == 0 && response.PromptTokens is null && response.CompletionTokens is null)
            return null;
        return new StreamUsage
        {
            tokensUsed = response.TokensUsed,
            promptTokens = response.PromptTokens,
            completionTokens = response.CompletionTokens,
            cacheHitTokens = response.CacheHitTokens,
            model = response.Model ?? string.Empty,
        };
    }

    /// <summary>
    /// The CLR side of <c>extract</c>. The first argument is a prompt string, a message array
    /// or an object carrying a <c>messages</c> array (the forms <c>chat</c> takes), so a re-ask
    /// can carry the refused answer as an assistant turn (#285).
    /// </summary>
    internal Func<JsValue, JsValue, JsValue?, Task<object?>> ExtractAsync => async (prompt, schema, options) =>
    {
        var (provider, _) = CallFrom(options);
        if (provider is null)
        {
            using var empty = JsonDocument.Parse("{}");
            return JsonElementToObject(empty.RootElement);
        }

        // The contract of extract is to return structured JSON. Three things make that reliable instead
        // of best-effort. First, the schema argument is folded into the instruction so the model knows the
        // target shape, and is sent as a json_schema constraint when the provider validates one.
        // Second, response_format defaults to json_object otherwise, unless the caller explicitly asked
        // for text, so OpenAI-compatible providers (DeepSeek, OpenAI, Grok and others) emit raw JSON.
        // Third, the reply is stripped of markdown json fences before parsing, tolerating models that wrap
        // the object anyway. Without these, any prose or markdown reply threw and aborted the whole crew.
        var instruction = ExtractInstruction(schema);
        var system = ResolveSystem(options);
        var cfg = ConfigForExtract(options, schema, provider);
        using var usage = BeginUsageScope("extract");
        var resp = prompt.IsString() && system is null
            ? await provider.GenerateAsync(Append(prompt.AsString(), instruction), cfg, _ct).ConfigureAwait(false)
            : await provider.ChatAsync(ExtractMessages(prompt, system, instruction), cfg, _ct).ConfigureAwait(false);
        ThrowIfBlocked(resp);
        ThrowIfProviderFailed("extract", resp);
        var content = StripJsonFences(resp.Content);
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException(DescribeUnparsableReply(resp, cfg, provider, null));
        try
        {
            using var doc = JsonDocument.Parse(content);
            return JsonElementToObject(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(DescribeUnparsableReply(resp, cfg, provider, ex), ex);
        }
    };

    /// <summary>
    /// A provider that failed (an HTTP error, a timeout, a refused request) never reaches a script as an
    /// empty answer: its own sentence, with the status and the vendor's message, is raised (#354).
    /// </summary>
    private static void ThrowIfProviderFailed(string verb, LlmResponse response)
    {
        if (response.Error is { } error)
            throw new InvalidOperationException($"ctx.llm.{verb}: the provider failed: {error}");
    }

    /// <summary>
    /// Says why an <c>extract</c> reply is not JSON (#353): the finish reason and token counts the provider
    /// gave, an empty reply named as such (with the output budget when it ended on <c>length</c>), and for a
    /// reply that does not parse, where the JSON error is and how the reply begins and ends.
    /// </summary>
    private static string DescribeUnparsableReply(LlmResponse response, LlmConfig config, ILlmProvider provider, JsonException? error)
    {
        var finish = response.Metadata.TryGetValue(LlmResponseMetadataKeys.FinishReason, out var f) ? f?.ToString() : null;
        var cutByLength = IsBudgetStop(finish);
        var text = new System.Text.StringBuilder("ctx.llm.extract: ");
        if (error is null)
        {
            text.Append("the provider returned an empty reply");
            if (cutByLength)
                text.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $": the output budget ({(config.ResolveMaxTokens(provider.Name, provider.BaseConfig?.Model) is { } max ? $"MaxTokens = {max}" : "Llm:MaxTokens")}) ran out, reasoning included; raise Llm:MaxTokens or lower Llm:Thinking:Effort");
        }
        else
        {
            text.Append("the provider returned non-JSON content");
            if (cutByLength)
                text.Append(" (cut short: the output budget ran out)");
            text.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"; JSON error at line {(error.LineNumber ?? 0) + 1}, byte {(error.BytePositionInLine ?? 0) + 1}: {error.Message}");
        }

        var facts = UnparsableReplyFacts(response, finish);
        if (facts.Count > 0)
            text.Append(" [").Append(string.Join(", ", facts)).Append(']');

        if (error is not null)
        {
            var raw = response.Content;
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $". Reply ({raw.Length} chars) starts: {Truncate(raw, 200)}");
            if (raw.Length > 200)
                text.Append(" ... ends: ").Append(Tail(raw, 200));
        }
        return text.ToString();
    }

    /// <summary>The finish reason and token counts a provider gave for a reply, as <c>name: value</c> facts.</summary>
    private static List<string> UnparsableReplyFacts(LlmResponse response, string? finish)
    {
        var facts = new List<string>();
        if (finish is not null) facts.Add($"finish_reason: {finish}");
        if (response.PromptTokens is { } prompt) facts.Add($"prompt_tokens: {prompt}");
        if (response.CompletionTokens is { } completion) facts.Add($"completion_tokens: {completion}");
        if (response.Metadata.TryGetValue(Orkeon.Application.Common.DTOs.LlmUsageMetadataKeys.ReasoningTokens, out var reasoningTokens) && reasoningTokens is not null)
            facts.Add($"reasoning_tokens: {reasoningTokens}");
        return facts;
    }

    /// <summary>
    /// The strict "JSON only, no prose, no fences" instruction, with the requested JSON shape when
    /// a schema object is supplied. Appended to the prompt, to the <c>system</c> option or to the
    /// last user message, so the caller's own text is sent untouched.
    /// </summary>
    private static string ExtractInstruction(JsValue? schema)
    {
        var schemaText = TryDescribeSchema(schema);
        return schemaText is null
            ? "Respond with ONLY a valid JSON object — no prose, no markdown code fences."
            : "Respond with ONLY a valid JSON object matching this schema — no prose, no " +
              $"markdown code fences:\n{schemaText}";
    }

    private static string Append(string text, string instruction) => text + "\n\n" + instruction;

    /// <summary>
    /// The conversation of a messages-form or system-form <c>extract</c>: the caller's turns in
    /// order (a prompt string is one user message). With <paramref name="system"/> the instruction
    /// rides on a leading system message; otherwise it is appended to the last user message, or
    /// carried by a leading system message when there is none.
    /// </summary>
    private static LlmMessage[] ExtractMessages(JsValue prompt, string? system, string instruction)
    {
        LlmMessage[] turns = prompt.IsString()
            ? [new LlmMessage { Role = "user", Content = prompt.AsString() }]
            : ToMessages(prompt);
        if (system is not null)
            return [new LlmMessage { Role = "system", Content = Append(system, instruction) }, .. turns];

        var lastUser = Array.FindLastIndex(turns, m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase));
        if (lastUser < 0)
            return [new LlmMessage { Role = "system", Content = instruction }, .. turns];
        var result = (LlmMessage[])turns.Clone();
        result[lastUser] = turns[lastUser] with { Content = Append(turns[lastUser].Content, instruction) };
        return result;
    }

    private static string? TryDescribeSchema(JsValue? schema)
    {
        if (schema is null || schema.IsUndefined() || schema.IsNull() || !schema.IsObject())
            return null;
        try
        {
            return JsonSerializer.Serialize(schema.ToObject());
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the config for <c>extract</c>: caller options win (an explicit <c>responseFormat</c>,
    /// <c>text</c> included). Otherwise a schema object goes as a <c>json_schema</c> constraint
    /// when the provider validates one (<see cref="ResponseFormatSupport.JsonSchema"/>), and the
    /// format falls back to <c>json_object</c>; a provider that honours no format is left to the
    /// prompted instruction, as before. The caller's schema goes with <c>strict = false</c>: a
    /// strict schema needs <c>additionalProperties: false</c> and a full <c>required</c> on every
    /// object, which a hand-written extract schema rarely carries.
    /// </summary>
    private LlmConfig ConfigForExtract(JsValue? options, JsValue? schema, ILlmProvider provider)
    {
        var cfg = ConfigFromOptions(options, provider) ?? provider.BaseConfig ?? LlmConfig.OnProfile();
        if (cfg.ResponseFormat is not null || CallerForcedText(options))
            return cfg;
        var schemaJson = TryDescribeSchema(schema);
        var support = provider.Capabilities.ResponseFormat;
        if (schemaJson is not null && support >= ResponseFormatSupport.JsonSchema)
            return cfg with { ResponseFormat = LlmResponseFormat.JsonSchema("extract", schemaJson, strict: false) };
        return cfg with { ResponseFormat = LlmResponseFormat.JsonObject() };
    }

    private static bool CallerForcedText(JsValue? options)
    {
        if (options is null || !options.IsObject()) return false;
        var rf = options.Get("responseFormat");
        return rf.IsString() && string.Equals(rf.AsString(), "text", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes a single leading <c>```json</c>/<c>```</c> fence and trailing <c>```</c> (with optional
    /// surrounding whitespace) so a fenced JSON object parses. Leaves unfenced content untouched.
    /// </summary>
    private static string StripJsonFences(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return content;
        var trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        var firstNewline = trimmed.IndexOf('\n', StringComparison.Ordinal);
        if (firstNewline < 0) return trimmed;
        var body = trimmed[(firstNewline + 1)..];
        var lastFence = body.LastIndexOf("```", StringComparison.Ordinal);
        return (lastFence >= 0 ? body[..lastFence] : body).Trim();
    }

    /// <summary>The CLR side of <c>decide</c>.</summary>
    internal Func<string, JsValue, JsValue?, Task<string>> DecideAsync => async (prompt, choices, options) =>
    {
        var allowed = ToStringArray(choices);
        if (allowed.Length == 0)
            throw new ArgumentException("ctx.llm.decide requires a non-empty choices array.", nameof(choices));
        var decidePrompt = $"{prompt}\n\nReply with exactly one of: {string.Join(", ", allowed)}";
        var (provider, config) = CallFrom(options);
        using var usage = BeginUsageScope("decide");
        var resp = provider is null
            ? new LlmResponse { Content = allowed[0] }
            : await provider.GenerateAsync(decidePrompt, config, _ct).ConfigureAwait(false);
        ThrowIfBlocked(resp);
        ThrowIfProviderFailed("decide", resp);
        var picked = allowed.FirstOrDefault(c =>
            resp.Content.Trim().StartsWith(c, StringComparison.OrdinalIgnoreCase));
        if (picked is null)
            throw new InvalidOperationException(
                $"ctx.llm.decide: provider returned '{Truncate(resp.Content, 200)}', not one of [{string.Join(", ", allowed)}].");
        return picked;
    };

    public Func<JsValue, JsValue?, Task<object>> embed { get; }

    private async Task<object> EmbedAsync(JsValue text, JsValue? options)
    {
        _ = options;
        await Task.Yield();
        // Embedding interface lives outside ILlmProvider; SCR-09 emits a deterministic
        // 8-dim hash-based vector so scripts can exercise the API without a real model.
        var inputs = text is Jint.Native.Array.ArrayInstance arr
            ? Enumerable.Range(0, (int)Jint.Runtime.TypeConverter.ToInteger(arr.Get("length")))
                .Select(i => arr.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToString())
                .ToArray()
            : [text.ToString() ?? string.Empty];
        var vectors = inputs.Select(StubEmbedding).ToArray();
        return vectors;
    }

    /// <summary>
    /// Autonomous tool-calling loop: sends the prompt + the agent's tool catalogue to the LLM,
    /// executes each returned tool call against the matching <see cref="IBaseTool"/>, feeds the
    /// result back, and repeats until the model answers without a tool call or the iteration cap
    /// is hit. Uses the provider's <see cref="ILlmProvider.BaseConfig"/> so the configured
    /// model/credentials are preserved while the tool schemas are added per call.
    /// </summary>
    /// <remarks>
    /// An async JS function built once per facade from <see cref="ActFactorySource"/>, not a
    /// CLR delegate. The loop itself runs no JS and stays CLR (<see cref="RunActAsync"/>), but
    /// its one contact point with the script — the <c>onDelta</c> callback — cannot be invoked
    /// from the streaming continuation: that is a thread-pool thread, while the body may be
    /// draining the engine on another (measured by thread id, SCR-25 scenario 10, and Jint
    /// guards nothing on <c>Engine.Invoke</c>). So the deltas cross over as data, through a
    /// channel the script pulls from exactly like <c>stream()</c>, and the callback is driven
    /// by a JS pump — promise reactions on whichever thread drains, the only one allowed inside
    /// the engine.
    /// </remarks>
    public JsValue act => _actJs ??= BuildActFunction();

    private JsValue? _actJs;

    // `beginAct` is synchronous and Guard-bridged: it reads the options while the script is
    // still executing (a JsValue is never read after an await) and hands back the session.
    // `onDelta` is read exactly once, as the CLR side used to: a getter or a Proxy on the
    // options object observes one read per call, not two.
    // `s.run()` is the loop as a Task whose result is a CLR object, settled on the engine's own
    // loop; `s.deltas` an async iterable over the delta channel. The pump is awaited in
    // `finally` so that every delta is delivered before `act` settles and a pump failure is
    // never an unhandled rejection. A callback that throws abandons the run (`s.abort()`,
    // observed at the next delta or iteration) instead of letting the loop pay for turns nobody
    // consumes; the run's cancellation is then superseded by the callback's own error, which
    // `await pump` rethrows from the finally.
    // The agent's toolBuilder() tools (withAutonomousTool) run the same way (GAP-12): the loop,
    // on a pool thread, posts each call to `s.toolRequests` and awaits its settlement; the
    // second pump runs the tool's `execute` here, on the thread draining the engine, and hands
    // the result — or the failure — back through `s.settleTool`, which never throws. A tool
    // instance cannot run from the loop itself: JsTool.CallAsync is a root pump and needs the
    // engine at rest, and the engine is busy running the body that awaits `act`.
    // The `onToolCall` option (RT-04) rides the same pump: the loop posts a request of kind
    // `onToolCall`, the pump runs the callback here and settles its verdict as JSON; a throwing
    // callback settles as a failure, which the loop reads as a deny with the exception message.
    // `onToolResult` rides it too: after the tool ran, a request of kind `onToolResult` carries the
    // call and its result; a returned `{ context }` replaces the line the model is shown.
    internal const string ActFactorySource = """
        (beginAct) => async function act(prompt, options) {
            const cb = options ? options.onDelta : undefined;
            const onDelta = typeof cb === "function" ? cb : null;
            const onToolCall = options && typeof options.onToolCall === "function" ? options.onToolCall : null;
            const onToolResult = options && typeof options.onToolResult === "function" ? options.onToolResult : null;
            const onContextPressure = options && typeof options.onContextPressure === "function" ? options.onContextPressure : null;
            const tcb = options ? options.onToolCallDelta : undefined;
            const onToolCallDelta = typeof tcb === "function" ? tcb : null;
            const s = beginAct(prompt, options, onDelta !== null, onToolCallDelta !== null);
            const toolCallPump = onToolCallDelta
                ? (async () => {
                    try { for await (const d of s.toolCallDeltas) onToolCallDelta(JSON.parse(d)); }
                    catch (e) { s.abort(); throw e; }
                })()
                : null;
            const pump = onDelta
                ? (async () => {
                    try { for await (const d of s.deltas) onDelta(d); }
                    catch (e) { s.abort(); throw e; }
                })()
                : null;
            // #504: each request is settled from its own promise and the pump keeps draining, so the
            // calls of a parallel group (read-only spawns) overlap; the loop bounds how many run at once.
            const handle = async (id) => {
                try {
                    const kind = s.kindOf(id);
                    s.settleTool(id, true, kind === "onToolCall"
                        ? JSON.stringify(await onToolCall(JSON.parse(s.argumentsOf(id))))
                        : kind === "onToolResult"
                            ? JSON.stringify(await onToolResult(...(a => [a.call, a.result])(JSON.parse(s.argumentsOf(id)))))
                            : kind === "onContextPressure"
                                ? JSON.stringify((await onContextPressure(JSON.parse(s.argumentsOf(id)))) ?? null)
                            : kind === "spawn"
                                ? await s.spawn(id)
                                : await s.toolOf(id).execute(JSON.parse(s.argumentsOf(id))));
                }
                catch (e) { s.settleTool(id, false, e); }
            };
            const tools = s.hasPumpWork
                ? (async () => {
                    const inflight = [];
                    for await (const id of s.toolRequests) inflight.push(handle(id));
                    await Promise.all(inflight);
                })()
                : null;
            try { return await s.run(); }
            catch (e) { throw s.declared(e); }
            finally {
                if (pump) await pump;
                if (toolCallPump) await toolCallPump;
                if (tools) await tools;
            }
        }
        """;

    private JsValue BuildActFunction()
    {
        Func<string, JsValue?, bool, bool, ActSession> beginAct = (prompt, options, streamDeltas, streamToolCallDeltas) =>
            JsHostError.Guard(_engine, () => new ActSession(this, prompt, options, streamDeltas, streamToolCallDeltas));
        var factory = JsTrampolineFactories.Act.For(_engine);
        return _engine.Invoke(factory, beginAct);
    }

    /// <summary>
    /// The CLR half of one <c>act</c> call. Built synchronously by <c>beginAct</c> while the
    /// script executes, so every option is parsed before the first await and the loop never
    /// touches a <see cref="JsValue"/> again. The members the trampoline calls are the public
    /// lowercase ones; the rest is internal, which Jint does not expose to the script.
    /// </summary>
    private sealed class ActSession
    {
        private readonly JsLlmFacade _facade;
        private readonly Channel<string>? _deltas;
        private readonly Channel<string>? _toolCallDeltas;
        private JsValue? _deltasJs;
        private JsValue? _toolCallDeltasJs;
        private volatile bool _aborted;

        /// <summary>
        /// The prompt size of this conversation's previous model call, 0 before the first: what the next
        /// prompt's growth is read against (<see cref="ContextShare"/>).
        /// </summary>
        internal int PreviousPromptTokens;

        /// <summary>The effort the turns ask for and the one the provider sends (#360); null when none is asked.</summary>
        internal JsLlmReasoning? Reasoning { get; }

        public ActSession(JsLlmFacade facade, string prompt, JsValue? options, bool streamDeltas, bool streamToolCallDeltas)
        {
            // What the agent's .tools([...]) names is what the loop offers (GAP-27): a name the
            // host does not answer to fails the call here, before a single model turn, as the
            // declarative shape fails its load on it. Thrown under beginAct's Guard, it rejects
            // act with the declared UnknownToolError.
            if (facade._unknownTools is { } unknown)
                throw new UnknownToolException(facade._agentName, unknown.Names, unknown.Available);

            _facade = facade;
            Prompt = prompt;
            MaxIterations = ResolveMaxIterations(options);
            WaitsForChildren = WaitsForChildrenOf(options);
            // SEC-7: a spawned run never loosens the mode of the act that spawned it.
            // #500: an agent declared read-only runs every act in plan, whatever it asks and whatever the
            // floor (a plan floor alone keeps a dontAsk, whose gate honours allow rules).
            PermissionMode = facade._readOnlyAgent is not null
                ? Orkeon.Domain.Security.PermissionMode.Plan.ToWireName()
                : Floored(ResolvePermissionMode(options), facade._permissionFloor);
            // A mode the script poses on a host without a gate checks nothing: say so once for
            // this call rather than drop it in silence (#128).
            if (facade._permissionGate is null && facade._logger is not null && DeclaresPermissionMode(options))
                LogUngatedPermissionMode(facade._logger, PermissionMode, facade._agentName);
            (Provider, var config) = facade.CallFrom(options);
            Config = config ?? Provider?.BaseConfig ?? LlmConfig.OnProfile();
            // Every turn goes out on this configuration: the effort it sends is judged once (#360).
            Reasoning = JsLlmReasoning.From(Provider?.ReportEffort(Config));
            // A script tool instance is offered through a proxy bound to this session: its calls
            // cross over to the JS tool pump instead of running on the loop's thread.
            var offered = TryResolveToolSubset(options, out var subset)
                ? SelectSubset(facade, subset)
                : facade._tools;
            Tools = offered
                .Select(t => t switch
                {
                    JsTool script => new ScriptToolProxy(script, this),
                    SpawnAgentScriptTool spawn => new SpawnToolProxy(spawn, this),
                    _ => t,
                })
                .ToList();
            ToolSchemas = Tools.Count > 0 ? Tools.Select(t => t.Schema).ToList() : null;
            HasToolCallback = HasCallback(options, "onToolCall");
            HasToolResultCallback = HasCallback(options, "onToolResult");
            HasContextPressureCallback = HasCallback(options, "onContextPressure");
            Pressure = ContextPressureSettings.From(options);
            // prune (#461): refused next to onContextPressure or contextPressure, before a single model turn.
            var prune = PruneSettings.From(options);
            if (HasToolCallback || HasToolResultCallback || HasContextPressureCallback || Tools.Any(t => t is ScriptToolProxy or SpawnToolProxy))
                _toolRequests = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

            // A conversation-level system message wins over any LlmConfig.SystemMessage fallback
            // (OpenAICompatibleProviderBase.PrependConfiguredSystemMessage / Anthropic
            // SeparateSystemMessages both give the in-list message precedence).
            var system = ResolveSystem(options);
            if (system is not null)
                Messages.Add(LlmMessage.System(system));
            ThinkingPrefix = ThinkingPrefixOf(system ?? Config.SystemMessage, ToolSchemas);
            SeedFromInstance(facade);
            // The context goes in a user message of its own, before the prompt: the prompt stays the
            // last user message, the request the decision stages judge and route on (#276), and the
            // system message keeps its prompt-cache prefix while the context changes on every call.
            if (ResolveContext(options) is { } context)
                Messages.Add(new LlmMessage { Role = "user", Content = context });
            Messages.Add(new LlmMessage { Role = "user", Content = prompt });
            // What came before is the call's own: the system message, the instance's seed, the context, the prompt (#461).
            if (prune is not null)
                Pruning = new ActPruning(prune, Messages, Messages.Count);

            (_deltas, _toolCallDeltas) = OpenDeltaChannels(streamDeltas, streamToolCallDeltas);

            // Taken here, on the engine thread inside act(): a spawnBackground made while this act
            // runs finds it as the innermost active act.
            Owner = facade._background?.BeginAct();
            run = () => facade.RunActAsync(this);
        }

        /// <summary>Appends the instance's seed to the conversation, dropping thinking recorded under another prefix.</summary>
        private void SeedFromInstance(JsLlmFacade facade)
        {
            if (facade._instance is not { } instance)
                return;
            var seedStart = Messages.Count;
            Messages.AddRange(instance.Seed);
            // The seed's thinking recorded the system prompt and the tools of the run that produced it: a send
            // under others would replay it bound to a different conversation (#498).
            if (!string.Equals(instance.SeedPrefix, ThinkingPrefix, StringComparison.Ordinal))
                LlmThinkingBinding.DropFrom(Messages, seedStart);
        }

        /// <summary>
        /// One reader (the pump), one writer (the streaming continuation), never bounded:
        /// the writer must not block on a script that is slow to consume.
        /// </summary>
        private static (Channel<string>? Deltas, Channel<string>? ToolCallDeltas) OpenDeltaChannels(bool streamDeltas, bool streamToolCallDeltas)
        {
            var options = new UnboundedChannelOptions { SingleReader = true, SingleWriter = true };
            return (streamDeltas ? Channel.CreateUnbounded<string>(options) : null,
                    streamToolCallDeltas ? Channel.CreateUnbounded<string>(options) : null);
        }

        /// <summary>Whether the options say <c>waitFor: "children"</c>.</summary>
        private static bool WaitsForChildrenOf(JsValue? options) =>
            options is not null && options.IsObject() && options.Get("waitFor") is { } waitFor
            && waitFor.IsString() && string.Equals(waitFor.AsString(), "children", StringComparison.Ordinal);

        /// <summary>Whether the options hold a function under <paramref name="name"/>.</summary>
        private static bool HasCallback(JsValue? options, string name) =>
            options is not null && options.IsObject() && options.Get(name) is Jint.Native.Function.Function;

        /// <summary>The agent's tools named by <paramref name="subset"/>; a name the agent does not hold fails the call.</summary>
        private static List<IBaseTool> SelectSubset(JsLlmFacade facade, List<string> subset)
        {
            var available = facade._tools.Select(t => t.Name).ToList();
            var missing = subset.Where(n => !available.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            if (missing.Count > 0)
                throw new UnknownToolException(facade._agentName, missing, available);
            return facade._tools.Where(t => subset.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>The background-children owner of this act; <c>null</c> without a background registry.</summary>
        internal object? Owner { get; }

        internal string Prompt { get; }
        internal int MaxIterations { get; }

        /// <summary>Whether the call ends its wait only once every background child has settled (<c>waitFor: "children"</c>).</summary>
        internal bool WaitsForChildren { get; }
        internal string PermissionMode { get; }
        internal LlmConfig Config { get; }

        /// <summary>The provider every turn of this call goes to: the agent's, or the one its <c>llm.profile</c> names (#331).</summary>
        internal ILlmProvider? Provider { get; }
        internal IReadOnlyList<Orkeon.Domain.Tools.Protocol.ToolSchema>? ToolSchemas { get; }

        /// <summary>
        /// What the signed thinking of this call records before its messages: the system prompt and the tools offered.
        /// An instance's transcript is kept with it, and its thinking is replayed only under the same (#498).
        /// </summary>
        internal string ThinkingPrefix { get; }

        /// <summary>The system prompt and the tool definitions, one string a later send compares (#498).</summary>
        private static string ThinkingPrefixOf(string? system, IReadOnlyList<Orkeon.Domain.Tools.Protocol.ToolSchema>? tools)
            => (system ?? string.Empty) + "\u0000"
                + (tools is null ? string.Empty : JsonSerializer.Serialize(tools.Select(t => t.ToDocument()).ToList()));

        /// <summary>The tools this call offers: the built-ins as they are, the script tools behind a <see cref="ScriptToolProxy"/>.</summary>
        internal List<IBaseTool> Tools { get; }
        internal List<LlmMessage> Messages { get; } = new(capacity: 2);
        internal bool StreamsDeltas => _deltas is not null || _toolCallDeltas is not null;

        /// <summary>Whether the call declared an <c>onToolCall</c> function; fixed at construction.</summary>
        internal bool HasToolCallback { get; }

        /// <summary>Whether the call declared an <c>onToolResult</c> function; fixed at construction.</summary>
        internal bool HasToolResultCallback { get; }

        /// <summary>Whether the call declared an <c>onContextPressure</c> function; fixed at construction (#327).</summary>
        internal bool HasContextPressureCallback { get; }

        /// <summary>The <c>contextPressure</c> settings of the call, defaults filled in.</summary>
        internal ContextPressureSettings Pressure { get; }

        /// <summary>The pruning the call asked for with <c>prune</c> (#461); null when it asked none.</summary>
        internal ActPruning? Pruning { get; }

        /// <summary>The results of the read tools the loop ran and added to <see cref="Messages"/>, in order: what <c>onContextPressure</c> is offered.</summary>
        internal List<ActToolRecord> ToolRecords { get; } = [];

        /// <summary>The loop's current iteration, 0 for the first model turn.</summary>
        internal int Iteration { get; set; }

        /// <summary>The loop, as a Task of a CLR object — Jint settles it on the engine's own loop.</summary>
        public Func<Task<object>> run { get; }

        /// <summary>
        /// The content deltas as a JS async iterable, built on first access — by the script,
        /// on the draining thread. Without a channel it completes at once.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Read by the act trampoline (ActFactorySource) through Jint: `s.deltas` is the JS pump's source. The type is private so the script sees nothing else.")]
        public JsValue deltas => _deltasJs ??= _facade.AsAsyncIterable(
            // No cancellation token on purpose: run's finally completes the channel in every
            // outcome, so the read always ends — and an interrupt must not reject the pump,
            // whose failure would supersede the graceful { interrupted: true } result.
            _deltas?.Reader.ReadAllAsync() ?? AsyncEnumerable.Empty<string>(), CancellationToken.None);

        /// <summary>
        /// The tool-call fragments (one JSON object each: index, id, name, argumentsDelta) as a JS async iterable, for
        /// the <c>onToolCallDelta</c> pump; built on first access like <see cref="deltas"/>.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Read by the act trampoline (ActFactorySource) through Jint: `s.toolCallDeltas` is the JS pump's source. The type is private so the script sees nothing else.")]
        public JsValue toolCallDeltas => _toolCallDeltasJs ??= _facade.AsAsyncIterable(
            _toolCallDeltas?.Reader.ReadAllAsync() ?? AsyncEnumerable.Empty<string>(), CancellationToken.None);

        /// <summary>Abandons the run: the pump's callback threw. Cannot throw, so needs no bridge.</summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint when the onDelta callback throws. The type is private so the script sees nothing else.")]
        public void abort() => _aborted = true;

        internal void ThrowIfAborted()
        {
            if (_aborted)
                throw new OperationCanceledException("ctx.llm.act: the onDelta callback failed; the run was abandoned.");
        }

        internal void OfferDelta(string delta) => _deltas?.Writer.TryWrite(delta);

        internal void OfferToolCallDelta(ToolCallDelta fragment)
        {
            if (_toolCallDeltas is null)
                return;

            var json = new System.Text.Json.Nodes.JsonObject { ["index"] = fragment.Index };
            if (!string.IsNullOrEmpty(fragment.Id))
                json["id"] = fragment.Id;
            if (!string.IsNullOrEmpty(fragment.Name))
                json["name"] = fragment.Name;
            json["argumentsDelta"] = fragment.ArgumentsDelta;
            _toolCallDeltas.Writer.TryWrite(json.ToJsonString());
        }

        /// <summary>
        /// The loop's rejection as the class <c>errors.d.ts</c> declares — a spent budget is a
        /// <c>BudgetExhaustedError</c> — instead of the wrapped CLR exception of a faulted task.
        /// Runs in the trampoline's catch, on the engine thread; returns the value unchanged when
        /// it has no declared class.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public JsValue declared(JsValue rejected) => JsHostError.ToDeclaredError(_facade._engine, rejected);

        internal void CompleteDeltas()
        {
            _deltas?.Writer.TryComplete();
            _toolCallDeltas?.Writer.TryComplete();
            _toolRequests?.Writer.TryComplete();
        }

        // ---- script tools: the loop posts, the JS tool pump runs and settles ----

        private readonly Channel<string>? _toolRequests;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingScriptToolCall> _pending = new(StringComparer.Ordinal);
        private JsValue? _toolRequestsJs;

        /// <summary>Whether the trampoline must start the pump: script tools or an <c>onToolCall</c> callback.</summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Read by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public bool hasPumpWork => _toolRequests is not null;

        /// <summary>The ids of the script-tool calls the loop posted, as a JS async iterable; ends with the run.</summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Read by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public JsValue toolRequests => _toolRequestsJs ??= _facade.AsAsyncIterable(
            _toolRequests?.Reader.ReadAllAsync() ?? AsyncEnumerable.Empty<string>(), CancellationToken.None);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public JsTool? toolOf(string id) => _pending[id].Tool;

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public string kindOf(string id) => _pending[id].Kind;

        /// <summary>Starts the child of a <c>spawn_agent</c> call, on the engine thread; returns its promise.</summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public JsValue spawn(string id)
        {
            return JsHostError.Guard(_facade._engine, () =>
            {
                var call = _pending[id];
                return SpawnTool!.Start(call.ArgumentsJson, PermissionMode, inheritPermit: !call.Parallel);
            });
        }

        /// <summary>The <c>spawn_agent</c> this act offers; null when it offers none.</summary>
        internal SpawnAgentScriptTool? SpawnTool => Tools.OfType<SpawnToolProxy>().SingleOrDefault()?.Tool;

        /// <summary>
        /// Posts one <c>spawn_agent</c> call to the JS pump and awaits the child's output. #504: a call of a
        /// parallel group (<paramref name="parallel"/>) starts its child under a permit of its own, while the
        /// loop hands the parent's back for the group; any other runs under the permit its caller holds.
        /// </summary>
        internal Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallSpawnAsync(
            IReadOnlyDictionary<string, object?> arguments, bool parallel, CancellationToken cancellationToken)
            => PostAsync(new PendingScriptToolCall("spawn", null, JsonSerializer.Serialize(arguments)) { Parallel = parallel }, cancellationToken);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        public string argumentsOf(string id) => _pending[id].ArgumentsJson;

        /// <summary>
        /// Settles one call, on the engine thread: the result is converted here, where a JsValue may
        /// be read, and handed to the loop as CLR data. Never throws — the pump has no one to throw to.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
            Justification = "Called by the act trampoline (ActFactorySource) through Jint. The type is private so the script sees nothing else.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Tool-boundary fault barrier: a result that cannot be converted becomes a failed tool call fed back to the model, never an exception on the JS pump.")]
        public void settleTool(string id, bool ok, JsValue value)
        {
            if (!_pending.TryRemove(id, out var call)) return;
            try
            {
                call.Completion.TrySetResult(ok
                    ? new Orkeon.Domain.Tools.Protocol.ToolCallResponse(true, value.ToObject(), null)
                    : new Orkeon.Domain.Tools.Protocol.ToolCallResponse(false, null, BackgroundAgents.FailureMessage(value)));
            }
            catch (Exception ex)
            {
                call.Completion.TrySetResult(new Orkeon.Domain.Tools.Protocol.ToolCallResponse(false, null, ex.Message));
            }
        }

        /// <summary>Posts one call of <paramref name="tool"/> to the JS tool pump and awaits its settlement.</summary>
        internal async Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallScriptToolAsync(
            JsTool tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
        {
            return await PostAsync(new PendingScriptToolCall("execute", tool, JsonSerializer.Serialize(arguments)), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Posts one <c>onToolCall</c> request to the JS pump; the response carries the verdict as JSON.</summary>
        internal Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallToolCallbackAsync(
            string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
            => PostAsync(new PendingScriptToolCall("onToolCall", null, JsonSerializer.Serialize(new { name = toolName, input = arguments })), cancellationToken);

        /// <summary>Posts one <c>onToolResult</c> request to the JS pump; the response carries the callback's return as JSON.</summary>
        internal Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallToolResultCallbackAsync(
            string toolName, IReadOnlyDictionary<string, object?> arguments, string result, CancellationToken cancellationToken)
        {
            object? shown = result;
            try { shown = JsonSerializer.Deserialize<JsonElement>(result); }
            catch (JsonException) { /* not JSON: the callback sees the text as is */ }
            var payload = JsonSerializer.Serialize(new { call = new { name = toolName, input = arguments }, result = shown });
            return PostAsync(new PendingScriptToolCall("onToolResult", null, payload), cancellationToken);
        }

        /// <summary>Posts one <c>onContextPressure</c> request to the JS pump; the response carries the verdicts as JSON.</summary>
        internal Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallContextPressureCallbackAsync(string payload, CancellationToken cancellationToken)
            => PostAsync(new PendingScriptToolCall("onContextPressure", null, payload), cancellationToken);

        private async Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> PostAsync(PendingScriptToolCall call, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid().ToString("N");
            _pending[id] = call;
            using var registration = cancellationToken.Register(() =>
            {
                _pending.TryRemove(id, out _);
                call.Completion.TrySetCanceled(cancellationToken);
            });
            if (!_toolRequests!.Writer.TryWrite(id))
            {
                _pending.TryRemove(id, out _);
                return new Orkeon.Domain.Tools.Protocol.ToolCallResponse(false, null, "the act call has ended");
            }
            return await call.Completion.Task.ConfigureAwait(false);
        }
    }

    /// <summary><c>spawn_agent</c> as the act loop sees it: calls cross over to the session's JS tool pump.</summary>
    private sealed class SpawnToolProxy : IBaseTool
    {
        private readonly ActSession _session;

        public SpawnToolProxy(SpawnAgentScriptTool tool, ActSession session)
        {
            Tool = tool;
            _session = session;
        }

        internal SpawnAgentScriptTool Tool { get; }

        public string Name => Tool.Name;
        public string Description => Tool.Description;
        public Orkeon.Domain.Tools.Protocol.ToolSchema Schema => Tool.Schema;
        public ToolAccess Access => Tool.Access;

        /// <summary>#500: a read for a spawn of an agent declared read-only, as the tool says.</summary>
        public ToolAccess AccessFor(IReadOnlyDictionary<string, object?> arguments) => Tool.AccessFor(arguments);

        public Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallAsync(ProtocolToolCallRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _session.CallSpawnAsync(request.Parameters, s_inParallelGroup.Value, cancellationToken);
        }

        public async Task<ToolResult> ExecuteAsync(string input, CancellationToken cancellationToken = default)
        {
            var arguments = string.IsNullOrWhiteSpace(input)
                ? new Dictionary<string, object?>()
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(input) ?? new Dictionary<string, object?>();
            var response = await CallAsync(new ProtocolToolCallRequest(Name, arguments), cancellationToken).ConfigureAwait(false);
            return response.Success
                ? ToolResult.CreateSuccess(JsonSerializer.Serialize(response.Result))
                : ToolResult.CreateError(response.Error ?? "Tool execution failed.");
        }

        public bool ValidateInput(string input) => Tool.ValidateInput(input);
    }

    private sealed record PendingScriptToolCall(string Kind, JsTool? Tool, string ArgumentsJson)
    {
        /// <summary>#504: a <c>spawn_agent</c> call of a parallel group; its child takes a permit of its own.</summary>
        public bool Parallel { get; init; }

        public TaskCompletionSource<Orkeon.Domain.Tools.Protocol.ToolCallResponse> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// A script tool as the act loop sees it: the tool's name, schema and access class, and a
    /// <see cref="CallAsync"/> that crosses over to the session's JS tool pump. Goes through the
    /// permission gate and the host's tool-invocation pipeline like any other tool.
    /// </summary>
    private sealed class ScriptToolProxy : IBaseTool
    {
        private readonly JsTool _tool;
        private readonly ActSession _session;

        public ScriptToolProxy(JsTool tool, ActSession session)
        {
            _tool = tool;
            _session = session;
        }

        public string Name => _tool.Name;
        public string Description => _tool.Description;
        public Orkeon.Domain.Tools.Protocol.ToolSchema Schema => _tool.Schema;
        public ToolAccess Access => _tool.Access;

        public Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> CallAsync(ProtocolToolCallRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _session.CallScriptToolAsync(_tool, request.Parameters, cancellationToken);
        }

        public async Task<ToolResult> ExecuteAsync(string input, CancellationToken cancellationToken = default)
        {
            var arguments = string.IsNullOrWhiteSpace(input)
                ? new Dictionary<string, object?>()
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(input) ?? new Dictionary<string, object?>();
            var response = await CallAsync(new ProtocolToolCallRequest(Name, arguments), cancellationToken).ConfigureAwait(false);
            return response.Success
                ? ToolResult.CreateSuccess(JsonSerializer.Serialize(response.Result))
                : ToolResult.CreateError(response.Error ?? "Tool execution failed.");
        }

        public bool ValidateInput(string input) => _tool.ValidateInput(input);
    }

    /// <summary>
    /// The LLM ⇄ tool loop behind <see cref="act"/>: pre-flight budget gate, one chat turn, every
    /// tool call it returns run in order (each through the permission gate), the calls and their
    /// results fed back in the provider's own tool protocol — until the model answers without a
    /// tool call, the iteration cap, or an interrupt. Runs no JS: its results are CLR objects, and
    /// the deltas it observes go to the native sink and the session's channel, never to the
    /// script directly.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The act-owned run scope is ended in the finally on every path; the analyzer does not follow the conditional ownership (null when the agent body owns the scope).")]
    private async Task<object> RunActAsync(ActSession session)
    {
        var completedIterations = 0;
        using var usage = BeginUsageScope("act");
        // The tools this loop runs see the agent's run scope (AgentRunScope.Current): the agent
        // body's when there is one, else a scope of this act() alone, ended in the finally, under the
        // agent's working root and file-system scope (a hook's context).
        var ownedRunScope = _agentRunScope is null ? AgentRunScope.Create(null, _agentName, OwnedRunRoot, OwnedRunFileSystem) : null;
        IDisposable? enteredRunScope = null;
        try
        {
            enteredRunScope = (_agentRunScope ?? ownedRunScope!).Enter();
            if (session.Provider is null)
                return new { output = $"<undefined-llm:act:{session.Prompt}>", iterations = 0, reasoning = (JsLlmReasoning?)null };

            for (var i = 0; i < session.MaxIterations; i++)
            {
                completedIterations = i;
                var result = await RunActIterationAsync(session, i).ConfigureAwait(false);
                if (result is not null)
                    return result;
            }
        }
        catch (OperationCanceledException) when (IsLocalInterrupt)
        {
            // ctx.llm.interrupt(): graceful settle instead of a crash — the script keeps
            // control and can inspect { interrupted: true }. Host cancellation is excluded
            // by the filter and keeps propagating as OperationCanceledException.
            KeepTranscript(session, interrupted: true);
            return session.Pruning?.Pruned is { } prunedSoFar
                ? new
                {
                    output = "(interrupted)",
                    iterations = completedIterations,
                    interrupted = true,
                    reasoning = session.Reasoning,
                    pruned = prunedSoFar,
                }
                : (object)new
                {
                    output = "(interrupted)",
                    iterations = completedIterations,
                    interrupted = true,
                    reasoning = session.Reasoning,
                };
        }
        finally
        {
            await EndActAsync(session, enteredRunScope, ownedRunScope).ConfigureAwait(false);
        }

        KeepTranscript(session, interrupted: false);
        return session.Pruning?.Pruned is { } pruned
            ? new
            {
                output = "(max tool-call iterations reached without a final answer)",
                iterations = session.MaxIterations,
                exhausted = true,
                reasoning = session.Reasoning,
                pruned,
            }
            : (object)new
            {
                output = "(max tool-call iterations reached without a final answer)",
                iterations = session.MaxIterations,
                exhausted = true,
                reasoning = session.Reasoning,
            };
    }

    /// <summary>
    /// One turn of the act loop: the gates, one chat call and the tool calls it returns. Returns the
    /// act's result when this turn ends it, or null when the loop goes on with another turn.
    /// </summary>
    private async Task<object?> RunActIterationAsync(ActSession session, int i)
    {
        var messages = session.Messages;
        session.Iteration = i;
        _ct.ThrowIfCancellationRequested();
        session.ThrowIfAborted();
        // Each completion of a background child is one user turn, delivered once.
        if (_background is not null)
            messages.AddRange(_background.Drain().Select(m => new LlmMessage { Role = "user", Content = m }));
        // Pre-flight gate: refuse to pay for another LLM turn once any budget
        // dimension is spent. Throws BudgetExhaustedException (surfaced typed to the
        // host via JsCrew.TryUnwrapTypedHostException), except a spent token budget,
        // which ends the act with one last call that may call no tool (#218).
        try
        {
            _budget?.ThrowIfExhausted();
        }
        catch (Orkeon.Domain.Autonomous.BudgetExhaustedException spent)
            when (spent.Dimension == Orkeon.Domain.Autonomous.BudgetDimension.Tokens)
        {
            return await WrapUpAsync(session, messages, spent, i).ConfigureAwait(false);
        }
        using var activity = StartChatActivity("act", session.Provider);
        activity?.SetTag("orkeon.llm.act.iteration", i);

        var cfg = session.ToolSchemas is null
            ? session.Config
            : session.Config with { Tools = session.ToolSchemas, ToolMode = ToolCallMode.Auto };
        await RelieveContextPressureAsync(session).ConfigureAwait(false);
        await RelievePruneAsync(session).ConfigureAwait(false);
        var resp = await SendChatAsync(messages.ToArray(), cfg, session).ConfigureAwait(false);
        RecordCallTokens(resp, session);
        // The provider got this answer only by sending no thinking: the act's history drops its own too (#498).
        LlmThinkingBinding.ApplyRecovery(resp, messages);

        var (calls, assistantTurn) = ReadToolCalls(resp);
        // A token budget this very call spent runs none of the tools it asked for: the act
        // ends with the wrap-up, whatever iteration this is (#218).
        if (assistantTurn is not null && TokenBudgetSpent() is { } spentByThisCall)
            return await WrapUpAsync(session, messages, spentByThisCall, i + 1).ConfigureAwait(false);
        if (assistantTurn is null)
            return await AnswerOrWaitAsync(session, resp, i).ConfigureAwait(false);

        activity?.SetTag("orkeon.llm.act.tool", string.Join(",", calls.Select(c => c.ToolName)));

        // The assistant turn that asked, then one tool turn per call, in order: the
        // provider replays them in its own protocol (OpenAI tool_calls and tool messages,
        // Anthropic tool_use and tool_result blocks). Every call gets its answer, a refusal
        // or an error included, since a provider rejects a call left unanswered. The tool
        // schemas stay in `cfg` every iteration, so the model can chain further calls or answer.
        messages.Add(assistantTurn);
        await RunToolCallsAsync(session, calls, messages, activity).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// The model answered without a tool call: the act ends with that answer, unless background children
    /// are still out, in which case the answer is kept, their next completion awaited, and null returned
    /// so the loop takes another turn.
    /// </summary>
    private async Task<object?> AnswerOrWaitAsync(ActSession session, LlmResponse resp, int i)
    {
        var messages = session.Messages;
        var answer = RenderAnswer(resp);
        messages.Add(new LlmMessage { Role = "assistant", Content = answer });
        if (!session.WaitsForChildren || _background is not { HasPendingWork: true })
        {
            KeepTranscript(session, interrupted: false);
            return session.Pruning?.Pruned is { } pruned
                ? new { output = answer, iterations = i + 1, reasoning = session.Reasoning, pruned }
                : (object)new { output = answer, iterations = i + 1, reasoning = session.Reasoning };
        }

        // The model answered while children are out: wait for their next completion
        // (or for the last of them to settle) and take another turn.
        await _background.WaitForCompletionAsync(_ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// What the act tells the model when its token budget is spent: the last call it gets, which may
    /// call no tool, asks for the answer it can give from what it has.
    /// </summary>
    internal const string WrapUpNote =
        "Your token budget for this task is spent: this is your last turn, and no tool can be called. "
        + "Answer now with what you have, saying briefly what you could not finish.";

    /// <summary>
    /// Records the tokens of one call of the act loop and logs the running sum next to the limit, or
    /// says it has none (#436). A
    /// spent budget - tokens or wall time - does not throw here: the tokens are recorded whatever the
    /// budget says, the answer in hand is kept, and the gates that follow end the act. The call's share of
    /// the context counted once (#224) is read on <paramref name="session"/>, the conversation it belongs
    /// to: the budget is shared by every act of a run, in a row or at once.
    /// </summary>
    private void RecordCallTokens(LlmResponse resp, ActSession session)
    {
        if (_budget is null) return;
        var tokens = resp.TokensUsed;
        var context = ContextShare(tokens, resp.PromptTokens, resp.CompletionTokens, resp.CacheHitTokens, ref session.PreviousPromptTokens);
        try
        {
            _budget.RecordTokens(tokens, context);
        }
        catch (Orkeon.Domain.Autonomous.BudgetExhaustedException)
        {
            // Recorded already: the gate after this call, or before the next one, sees it.
        }
        finally
        {
            if (_logger is not null)
            {
                var calls = _budget.CurrentTokenCalls;
                var callWord = calls == 1 ? "call" : "calls";
                if (_budget.MaxTokensConsumed == int.MaxValue)
                    LogActCallTokensUncapped(_logger, _agentName, tokens, _budget.CurrentTokensConsumed, calls, callWord);
                else
                    LogActCallTokens(_logger, _agentName, tokens, _budget.CurrentTokensConsumed, _budget.MaxTokensConsumed,
                        calls, callWord);
                if (_budget.MaxContextTokens != int.MaxValue)
                    LogActCallContextTokens(_logger, _agentName, _budget.CurrentContextTokens, _budget.MaxContextTokens);
            }
        }
    }

    /// <summary>
    /// One call's share of the context counted once (#224, #495): its completion plus the lesser of the
    /// part of its prompt the cache did not serve (its whole prompt when the provider reports no hit) and
    /// what its prompt grew by since the conversation's previous call - <paramref name="previousPrompt"/>,
    /// which this updates. A hit that covers less than the previous prompt never charges the conversation
    /// again; the first call (0) counts its prompt less its hit, and a prompt that shrank (compaction)
    /// counts nothing.
    /// Without a prompt or a completion count the call counts <paramref name="tokens"/> whole.
    /// </summary>
    internal static int ContextShare(int tokens, int? promptTokens, int? completionTokens, int? cacheHitTokens, ref int previousPrompt)
    {
        if (promptTokens is not { } prompt || completionTokens is not { } completion)
            return tokens;
        var previous = previousPrompt;
        previousPrompt = prompt;
        var uncached = Math.Min(prompt - (cacheHitTokens ?? 0), prompt - previous);
        return Math.Max(0, uncached) + Math.Max(0, completion);
    }

    /// <summary>
    /// The token refusal of the budget when its tokens are spent, else null. Any other spent dimension
    /// throws, as the gate before each call does.
    /// </summary>
    private Orkeon.Domain.Autonomous.BudgetExhaustedException? TokenBudgetSpent()
    {
        try
        {
            _budget?.ThrowIfExhausted();
            return null;
        }
        catch (Orkeon.Domain.Autonomous.BudgetExhaustedException spent)
            when (spent.Dimension == Orkeon.Domain.Autonomous.BudgetDimension.Tokens)
        {
            return spent;
        }
    }

    /// <summary>
    /// The end of an act whose token budget is spent (#218): one last chat call that may call no tool, told
    /// the budget is spent, whose answer is the act's result marked <c>budgetExhausted</c>. The
    /// session's tools stay in the request - a provider refuses a history of tool calls when the request
    /// defines no tool - with <see cref="ToolCallMode.None"/>, and a tool call the model returns anyway
    /// is never run: only its text is the answer. Its tokens are recorded but never start another
    /// wrap-up, and a wall time it outlasts keeps its answer. When it fails or answers nothing, the act
    /// rejects with the budget's own error, as before.
    /// </summary>
    private async Task<object> WrapUpAsync(
        ActSession session, List<LlmMessage> messages, Orkeon.Domain.Autonomous.BudgetExhaustedException spent, int iteration)
    {
        if (_logger is not null)
            LogTokenBudgetSpent(_logger, _agentName, spent.Message);

        messages.Add(new LlmMessage { Role = "user", Content = WrapUpNote });
        LlmResponse resp;
        using (var activity = StartChatActivity("act", session.Provider))
        {
            activity?.SetTag("orkeon.llm.act.iteration", iteration);
            activity?.SetTag("orkeon.llm.act.budget_exhausted", true);
            var cfg = session.Config with { Tools = session.ToolSchemas ?? session.Config.Tools, ToolMode = ToolCallMode.None };
            try
            {
                resp = await SendChatAsync(messages.ToArray(), cfg, session).ConfigureAwait(false);
                // The transcript an instance keeps drops the refused thinking too (#498).
                LlmThinkingBinding.ApplyRecovery(resp, messages);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(spent);
                throw;
            }
        }

        RecordCallTokens(resp, session);
        var answer = RenderAnswer(resp);
        if (string.IsNullOrWhiteSpace(answer) || ProviderErrorOf(resp) is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(spent);

        messages.Add(new LlmMessage { Role = "assistant", Content = answer });
        KeepTranscript(session, interrupted: false);
        return session.Pruning?.Pruned is { } pruned
            ? new { output = answer, iterations = iteration + 1, budgetExhausted = true, reasoning = session.Reasoning, pruned }
            : (object)new { output = answer, iterations = iteration + 1, budgetExhausted = true, reasoning = session.Reasoning };
    }

    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 3, Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "act: agent '{Agent}' call used {Tokens} tokens, running sum {Sum}/{Limit} tokens over {Calls} {CallWord}")]
    static partial void LogActCallTokens(
        Microsoft.Extensions.Logging.ILogger logger, string agent, int tokens, int sum, int limit, int calls, string callWord);

    // #436: a running sum with no cap is logged without one, never as "/2147483647".
    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 7, Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "act: agent '{Agent}' call used {Tokens} tokens, running sum {Sum} tokens over {Calls} {CallWord}, no limit")]
    static partial void LogActCallTokensUncapped(
        Microsoft.Extensions.Logging.ILogger logger, string agent, int tokens, int sum, int calls, string callWord);

    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 5, Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "act: agent '{Agent}' context counted once {Sum}/{Limit} contextTokens")]
    static partial void LogActCallContextTokens(
        Microsoft.Extensions.Logging.ILogger logger, string agent, int sum, int limit);

    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 4, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "act: agent '{Agent}' ran out of budget - {Reason}; one last call that may call no tool asks for its answer")]
    static partial void LogTokenBudgetSpent(Microsoft.Extensions.Logging.ILogger logger, string agent, string reason);

    /// <summary>
    /// The end of an <c>act</c> call, whatever ended it — return, interrupt, throw or cancellation:
    /// the pump reading <c>deltas</c> must always see the end of the channel, or <c>act</c> would
    /// never settle; the background children the act owns are cancelled, and its run scope left.
    /// </summary>
    private async Task EndActAsync(ActSession session, IDisposable? enteredRunScope, AgentRunScope? ownedRunScope)
    {
        session.CompleteDeltas();
        if (session.Owner is { } owner)
            _background?.EndAct(owner);
        enteredRunScope?.Dispose();
        if (ownedRunScope is not null)
            await ownedRunScope.DisposeAsync().ConfigureAwait(false);
    }

    private void KeepTranscript(ActSession session, bool interrupted)
        => _instance?.Registry.Keep(_instance.Id, session.Messages, interrupted, session.ThinkingPrefix, _instance.Generation);

    /// <summary>
    /// One chat turn for the tool-call loop. When the script asked for deltas (<c>onDelta</c>) —
    /// or the host registered a native delta sink (F5 L3, e.g. the REPL's incremental
    /// renderer) — and the provider streams, consume the SSE chat path: content deltas feed the
    /// sink (plain C# call) and the session's channel (read by the script's pump, on the
    /// engine's thread), and the Completed event yields a response iso-shape with ChatAsync.
    /// Otherwise falls back to the buffered <see cref="ILlmProvider.ChatAsync"/>.
    /// </summary>
    private async Task<LlmResponse> SendChatAsync(LlmMessage[] messages, LlmConfig cfg, ActSession session)
    {
        if ((session.StreamsDeltas || _deltaSink is not null) &&
            session.Provider is Orkeon.Application.Interfaces.Ports.IStreamingLlmProvider streamingProvider &&
            streamingProvider.SupportsStreaming)
            return await ChatViaStreamAsync(streamingProvider, messages, cfg, session).ConfigureAwait(false);
        return await session.Provider!.ChatAsync(messages, cfg, _ct).ConfigureAwait(false);
    }

    private static IBaseTool? FindTool(ActSession session, string toolName) =>
        session.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase));

    private readonly record struct PreparedToolCall(
        Orkeon.Application.Interfaces.LLM.ParsedToolCall Call, IBaseTool? Tool, Dictionary<string, object?> Arguments, string? Refusal, bool Ask = false);

    /// <summary>
    /// Runs the calls of one model turn group by group (<see cref="ToolCallScheduler"/>): per group the
    /// <c>onToolCall</c> of each call first, then its gate, one by one in call order; then the group's reads
    /// together (a write, or any call not allow-listed, is a group of one); then <c>onToolResult</c> and the
    /// tool messages in call order. Through a host pipeline that gates, the gate is the pipeline's and judges
    /// each call as it runs: a refusal comes back as that call's <c>DENIED: …</c> result, which
    /// <c>onToolResult</c> sees; a refusal at preparation skips it. A call whose gate or callback faults leaves its siblings to complete;
    /// the first fault is rethrown after the group.
    /// </summary>
    private async Task RunToolCallsAsync(
        ActSession session, IReadOnlyList<Orkeon.Application.Interfaces.LLM.ParsedToolCall> calls,
        List<LlmMessage> messages, System.Diagnostics.Activity? activity)
    {
        var groups = ToolCallScheduler.Partition(calls, c => IsParallelCall(FindTool(session, c.ToolName), c.ToolName, c.Arguments));
        foreach (var group in groups)
        {
            var (prepared, fault) = await PrepareGroupAsync(session, group, activity).ConfigureAwait(false);
            var outputs = await RunGroupAsync(session, group, prepared).ConfigureAwait(false);
            await AppendGroupResultsAsync(session, prepared, outputs, messages).ConfigureAwait(false);
            fault?.Throw();
        }
    }

    /// <summary>Prepares each call of a group in call order; the first fault is kept to be rethrown after the group.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fault barrier: the siblings of a faulted call complete first; the first fault is rethrown after the group.")]
    private async Task<(List<PreparedToolCall> Prepared, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Fault)> PrepareGroupAsync(
        ActSession session, ToolCallGroup<Orkeon.Application.Interfaces.LLM.ParsedToolCall> group, System.Diagnostics.Activity? activity)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? fault = null;
        var prepared = new List<PreparedToolCall>(group.Calls.Count);
        foreach (var call in group.Calls)
        {
            _ct.ThrowIfCancellationRequested();
            session.ThrowIfAborted();
            try
            {
                prepared.Add(await PrepareToolCallAsync(session, call, activity).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fault ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }
        return (prepared, fault);
    }

    /// <summary>Runs the prepared calls of a group that were not refused: together when the group is parallel, else one by one.</summary>
    private async Task<IReadOnlyList<string>> RunGroupAsync(
        ActSession session, ToolCallGroup<Orkeon.Application.Interfaces.LLM.ParsedToolCall> group, List<PreparedToolCall> prepared)
    {
        var toRun = prepared.Where(p => p.Refusal is null).ToList();
        // #504: an onToolCall may have rewritten a call out of the reads: the group then runs one by one.
        var parallel = group.IsParallel && toRun.TrueForAll(p => IsParallelCall(p.Tool, p.Call.ToolName, p.Arguments));
        var spawns = parallel ? toRun.Count(p => p.Tool is SpawnToolProxy) : 0;
        // Several children at once each take a permit of their own: the parent's is handed back for the
        // group, so a crew gate of one still lets them run one after another, and taken again after.
        var permit = spawns > 1 ? session.SpawnTool?.Permit : null;
        permit?.Lend();
        var failed = false;
        try
        {
            return await ToolCallScheduler.RunAsync(
                toRun, _ => parallel,
                (p, _) => parallel && spawns > 1 && p.Tool is SpawnToolProxy
                    ? ExecuteInParallelGroupAsync(p, session.PermissionMode)
                    : ExecuteToolAsync(p.Tool, p.Call.ToolName, p.Arguments, session.PermissionMode, p.Ask),
                ToolLimits.MaxParallelToolCalls, _ct).ConfigureAwait(false);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            // A cancelled re-take never hides the failure of the group: the permit is then not held,
            // and its owner's final release has nothing to hand back.
            if (permit is not null)
            {
                try { await permit.ReclaimAsync(_ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (failed) { /* the group's own failure propagates */ }
            }
        }
    }

    /// <summary>Adds the tool messages of a group in call order, applying <c>onToolResult</c> to the calls that ran.</summary>
    private async Task AppendGroupResultsAsync(
        ActSession session, List<PreparedToolCall> prepared, IReadOnlyList<string> outputs, List<LlmMessage> messages)
    {
        var executed = 0;
        foreach (var p in prepared)
        {
            var text = p.Refusal;
            if (text is null)
            {
                text = outputs[executed++];
                if (session.HasToolResultCallback)
                    text = await ApplyToolResultCallbackAsync(session, p.Call.ToolName, p.Arguments, text).ConfigureAwait(false);
            }
            // Only a read that ran is offered to onContextPressure: running it again to get the result
            // back changes nothing, unlike a write, a command or a refusal line.
            if (p.Refusal is null && p.Tool?.Access == ToolAccess.Read)
            {
                session.ToolRecords.Add(new ActToolRecord(messages.Count, $"call-{session.ToolRecords.Count + 1}", p.Call.ToolName, p.Arguments, session.Iteration));
                NoteReadForPruning(session, session.ToolRecords[^1]);
            }
            messages.Add(new LlmMessage { Role = "tool", Content = text, ToolCallId = p.Call.Id });
        }
    }

    /// <summary>Marks a <c>spawn_agent</c> call as one of a parallel group, down to <see cref="SpawnToolProxy.CallAsync"/>.</summary>
    private static readonly AsyncLocal<bool> s_inParallelGroup = new();

    /// <summary>
    /// #504: a call that may run with the other reads of its turn: an allow-listed read, or a
    /// <c>spawn_agent</c> of an agent declared read-only (decided from this call's arguments).
    /// </summary>
    private static bool IsParallelCall(IBaseTool? tool, string toolName, IReadOnlyDictionary<string, object?> arguments)
        => tool is SpawnToolProxy spawn
            ? spawn.AccessFor(arguments) == ToolAccess.Read
            : ToolCallScheduler.IsParallelRead(toolName, tool?.Access ?? ToolAccess.Unspecified);

    private async Task<string> ExecuteInParallelGroupAsync(PreparedToolCall p, string permissionMode)
    {
        s_inParallelGroup.Value = true;
        return await ExecuteToolAsync(p.Tool, p.Call.ToolName, p.Arguments, permissionMode, p.Ask).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies <c>onToolCall</c>, then the permission gate, to one tool call. The callback runs first so the
    /// gate judges the input it returns (#303): a script that brings a model's <c>C:\proj\a.ts</c> back to
    /// <c>/workspace/a.ts</c> has the canonical path judged, once. A callback denial or a non-Allow verdict
    /// becomes the <c>DENIED: …</c> refusal fed back to the model; otherwise the call is ready to execute,
    /// with the arguments the callback may have rewritten.
    /// </summary>
    private async Task<PreparedToolCall> PrepareToolCallAsync(
        ActSession session, Orkeon.Application.Interfaces.LLM.ParsedToolCall call, System.Diagnostics.Activity? activity)
    {
        var toolName = call.ToolName;
        var toolArgs = call.Arguments;
        var permissionMode = session.PermissionMode;
        // Resolved before the gate so the tool's self-declared access class for this call
        // (IBaseTool.AccessFor, which defaults to IBaseTool.Access) informs the verdict.
        var tool = FindTool(session, toolName);
        // A tool this call does not offer could never run: refused at once, before the gate
        // and onToolCall, so no operator is asked to approve it (#193).
        if (tool is null)
        {
            activity?.SetTag("orkeon.llm.act.permission", "unavailable");
            return new(call, null, toolArgs, NotAvailable(toolName));
        }
        var ask = false;
        if (session.HasToolCallback)
        {
            var callback = await RunToolCallbackAsync(session, toolName, toolArgs).ConfigureAwait(false);
            if (callback.DenyReason is not null)
            {
                activity?.SetTag("orkeon.llm.act.permission", "denied");
                return new(call, tool, toolArgs, $"DENIED: {callback.DenyReason}");
            }
            toolArgs = callback.Arguments;
            ask = callback.Ask;
        }

        // #500: a read-only agent is held to reads by the loop itself, before any gate is consulted: on a host
        // without a gate, or whose pipeline gates, the forced plan mode alone would check nothing here.
        if (_readOnlyAgent is not null && tool.AccessFor(toolArgs) != ToolAccess.Read)
        {
            activity?.SetTag("orkeon.llm.act.permission", "denied");
            return new(call, tool, toolArgs,
                $"DENIED: tool '{toolName}' is not permitted in plan mode (read-only): agent '{_readOnlyAgent}' is declared read-only.");
        }

        var verdict = await GateAsync(toolName, toolArgs, permissionMode, tool.AccessFor(toolArgs)).ConfigureAwait(false);
        if (verdict is not null && verdict.Action != Orkeon.Application.Interfaces.Security.PermissionAction.Allow)
        {
            // Deny (an operator's refusal included, when an approval channel answered) and an
            // Ask the gate let through undecided become a motivated refusal fed back as the
            // tool result — no exception, the model can adapt. Denied calls consume no
            // tool-call budget. Through the host's pipeline the gate is the pipeline's: this
            // verdict is null, and the budget is charged by the pipeline once the gate admits
            // the call (ToolInvocationCaller.Admitted).
            activity?.SetTag("orkeon.llm.act.permission", "denied");
            return new(call, tool, toolArgs, $"DENIED: {verdict.Message ?? $"tool '{toolName}' is not permitted in mode '{permissionMode}'."}");
        }

        // An onToolCall 'ask' is a question of its own, put once the mode admitted the call: to the
        // operator as a default-mode edit here, or handed to the pipeline as a call to approve.
        if (ask && !PipelineGates)
        {
            var asked = await GateAsync(toolName, toolArgs, "default", ToolAccess.Edit, always: true).ConfigureAwait(false);
            if (DenialOf(asked, toolName, "default") is { } refusal)
            {
                activity?.SetTag("orkeon.llm.act.permission", "denied");
                return new(call, tool, toolArgs, $"DENIED: {refusal}");
            }
            ask = false;
        }

        // Without the host's pipeline the gate has decided: the call is charged here. Through the pipeline it is
        // charged once the pipeline's gate admits it, so a refused call costs nothing (ExecuteToolAsync lets the
        // BudgetExhaustedException through its fault barrier).
        if (_toolInvocation is null)
            _budget?.RecordToolCall();
        return new(call, tool, toolArgs, null, ask);
    }

    /// <summary>
    /// Runs <c>onToolResult</c> through the session's pump: a returned <c>{ context }</c> replaces the
    /// line the model is shown; a void return, or a callback that fails, leaves it.
    /// </summary>
    private async Task<string> ApplyToolResultCallbackAsync(ActSession session, string toolName, Dictionary<string, object?> toolArgs, string text)
    {
        var response = await session.CallToolResultCallbackAsync(toolName, toolArgs, text, _ct).ConfigureAwait(false);
        if (!response.Success || response.Result is not string json)
            return text;
        using var returned = JsonDocument.Parse(json);
        return returned.RootElement.ValueKind == JsonValueKind.Object
            && returned.RootElement.TryGetProperty("context", out var context)
            && context.ValueKind == JsonValueKind.String
                ? context.GetString()!
                : text;
    }

    /// <summary>
    /// The permission gate's verdict on one call; <c>null</c> when the host registered no gate, or when the
    /// call goes through the host's invocation pipeline, which consults the gate itself (FWK-06: one
    /// consultation per call). <paramref name="always"/> asks the gate whatever the path: an
    /// <c>onToolCall</c> that answers <c>ask</c> is a question of its own.
    /// </summary>
    private async Task<Orkeon.Application.Interfaces.Security.PermissionVerdict?> GateAsync(
        string toolName, Dictionary<string, object?> toolArgs, string permissionMode, ToolAccess access, bool always = false)
    {
        if (_permissionGate is null || (PipelineGates && !always)) return null;
        // The gate may hold the call while an operator answers an approval: that time is not
        // the script's, so the engine's wall-clock limit and the agent's wall-time budget
        // both stop while the gate decides (#127).
        using var paused = PauseClocks();
        return await _permissionGate.CheckAsync(toolName, toolArgs, permissionMode, access, _ct).ConfigureAwait(false);
    }

    /// <summary>Whether the host's invocation pipeline puts the calls to the permission gate itself.</summary>
    private bool PipelineGates => _toolInvocation is { GatesPermissions: true };

    /// <summary>
    /// Stops the engine's wall-clock limit and the agent's wall-time budget until the handle is disposed: the
    /// time an operator takes to answer an approval is not the script's (#127).
    /// </summary>
    private PausedClocks PauseClocks() => new PausedClocks(
        _engine.Constraints.Find<PausableTimeConstraint>()?.Pause(), _budget?.PauseWallClock());

    private sealed class PausedClocks(IDisposable? engine, IDisposable? budget) : IDisposable
    {
        public void Dispose()
        {
            budget?.Dispose();
            engine?.Dispose();
        }
    }

    private readonly record struct ToolCallbackOutcome(string? DenyReason, Dictionary<string, object?> Arguments, bool Ask = false);

    /// <summary>
    /// Runs the <c>onToolCall</c> callback through the session's pump and reads its verdict: a deny, the
    /// input to run (rewritten or not), and whether it asks for approval. The gate comes after, on that
    /// input. A callback failure, or a verdict this version does not know, denies.
    /// </summary>
    private async Task<ToolCallbackOutcome> RunToolCallbackAsync(
        ActSession session, string toolName, Dictionary<string, object?> toolArgs)
    {
        var response = await session.CallToolCallbackAsync(toolName, toolArgs, _ct).ConfigureAwait(false);
        if (!response.Success)
            return new(response.Error ?? "onToolCall failed", toolArgs);

        if (response.Result is not string json)
            return new(NoValidVerdict, toolArgs);
        JsonDocument verdict;
        try { verdict = JsonDocument.Parse(json); }
        catch (JsonException) { return new(NoValidVerdict, toolArgs); }
        using var disposeVerdict = verdict;
        var root = verdict.RootElement;
        return root.ValueKind switch
        {
            JsonValueKind.String => FollowWordVerdict(root.GetString(), toolArgs),
            JsonValueKind.Object => FollowObjectVerdict(root, toolArgs),
            _ => new(NoValidVerdict, toolArgs),
        };
    }

    private const string NoValidVerdict = "onToolCall returned no valid verdict";

    /// <summary>An <c>onToolCall</c> verdict of one word: <c>allow</c>, or <c>ask</c> for approval once the mode admits the call.</summary>
    private ToolCallbackOutcome FollowWordVerdict(string? word, Dictionary<string, object?> toolArgs)
    {
        if (word == "allow")
            return new(null, toolArgs);
        if (word != "ask")
            return new(NoValidVerdict, toolArgs);
        if (_permissionGate is null)
            return new("onToolCall asked for approval but no permission gate is registered", toolArgs);
        return new(null, toolArgs, Ask: true);
    }

    /// <summary>An <c>onToolCall</c> verdict object: <c>{ deny }</c> or <c>{ input }</c> (the input the gate judges); any other shape denies.</summary>
    private static ToolCallbackOutcome FollowObjectVerdict(JsonElement root, Dictionary<string, object?> toolArgs)
    {
        if (root.TryGetProperty("deny", out var reason))
            return new(reason.ToString(), toolArgs);
        if (root.TryGetProperty("input", out var input))
        {
            if (input.ValueKind != JsonValueKind.Object)
                return new(NoValidVerdict, toolArgs);
            return new(null, JsonSerializer.Deserialize<Dictionary<string, object?>>(input.GetRawText())!);
        }
        return new(NoValidVerdict, toolArgs);
    }

    private static string? DenialOf(Orkeon.Application.Interfaces.Security.PermissionVerdict? verdict, string toolName, string mode) =>
        verdict is null || verdict.Action == Orkeon.Application.Interfaces.Security.PermissionAction.Allow
            ? null
            : verdict.Message ?? $"tool '{toolName}' is not permitted in mode '{mode}'.";

    private static string NotAvailable(string name) => $"ERROR: tool '{name}' is not available to this agent.";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Tool-boundary fault barrier: any tool failure is converted to an 'ERROR: ...' string fed back to the model as the tool result, so one faulty tool cannot crash the scripted LLM tool-call loop.")]
    private async Task<string> ExecuteToolAsync(IBaseTool? tool, string name, Dictionary<string, object?> arguments, string permissionMode, bool requireApproval = false)
    {
        if (tool is null)
            return NotAvailable(name);
        using var activity = Orkeon.Scripting.Telemetry.ScriptingActivitySource.StartToolCall(tool.Name);
        try
        {
            // The loop reaches here on the engine thread when the model call completed synchronously:
            // what the tool allocates there is not the script's (#247).
            var memory = _engine.Constraints.Find<HostWorkMemoryConstraint>();
            if (_toolInvocation is not null)
            {
                Task<string> guarded;
                using (HostWorkMemoryConstraint.Exclude(memory))
                    guarded = InvokeThroughPipelineAsync(_toolInvocation, tool, arguments, permissionMode, requireApproval);
                return await guarded.ConfigureAwait(false);
            }

            Task<Orkeon.Domain.Tools.Protocol.ToolCallResponse> call;
            using (HostWorkMemoryConstraint.Exclude(memory))
                call = tool.CallAsync(new ProtocolToolCallRequest(name, arguments), _ct);
            var resp = await call.ConfigureAwait(false);
            if (!resp.Success)
                return $"ERROR: {resp.Error ?? "tool failed"}";
            // Without the host's pipeline, the bound it would have applied: one rule for both paths.
            return resp.Result is null
                ? "(no output)"
                : ToolResultLimitsOptions.Cut(JsonSerializer.Serialize(resp.Result), ToolLimits.ResolveFor(tool.Name));
        }
        catch (Exception ex) when (ex is not Orkeon.Domain.Autonomous.BudgetExhaustedException)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    /// <summary>
    /// The guarded path (GAP-09): the call goes through the host's invocation point, so the
    /// guardian screens its arguments and the result reaches the model tagged as data. A
    /// guardian block reads <c>DENIED: …</c>, like a permission-gate refusal; a tool failure
    /// keeps the <c>ERROR: …</c> shape.
    /// </summary>
    private async Task<string> InvokeThroughPipelineAsync(
        Orkeon.Application.Interfaces.Security.IToolInvocationPipeline pipeline, IBaseTool tool, Dictionary<string, object?> arguments, string permissionMode, bool requireApproval)
    {
        var caller = new Orkeon.Application.Interfaces.Security.ToolInvocationCaller(_agentName, _agentName)
        {
            PermissionMode = permissionMode,
            RequireApproval = requireApproval,
            WaitScope = PauseClocks,
            Admitted = _budget is null ? null : _budget.RecordToolCall,
        };
        var outcome = await pipeline.InvokeAsync(
            new Orkeon.Application.Interfaces.Security.ToolInvocation(tool, arguments, caller), _ct).ConfigureAwait(false);
        if (outcome.Blocked)
            return $"DENIED: {outcome.ConversationText["Error: ".Length..]}";
        if (!outcome.Success)
            return $"ERROR: {outcome.Response?.Error ?? "tool failed"}";
        return outcome.ConversationText;
    }

    private static readonly Orkeon.Infrastructure.LLMs.ToolCalling.AnthropicToolCallParser AnthropicToolCalls = new();

    private static readonly Orkeon.Infrastructure.LLMs.ToolCalling.OpenAIToolCallParser OpenAIToolCalls =
        new(Microsoft.Extensions.Logging.Abstractions.NullLogger<Orkeon.Infrastructure.LLMs.ToolCalling.OpenAIToolCallParser>.Instance);

    /// <summary>
    /// Reads every tool call of a response with the framework's parsers, chosen from the body's
    /// shape — the Anthropic Messages body (<c>content[]</c> with <c>tool_use</c> blocks) or the
    /// OpenAI chat body (<c>choices[0].message.tool_calls</c>), which every other provider returns
    /// or synthesizes (Ollama), buffered or rebuilt after a stream. The provider reaches the facade
    /// wrapped (metering, limits), so its shape is read rather than its type. Returns no call and
    /// no assistant turn when the model answered, or when the body cannot be read: an unreadable
    /// call is the final answer, never an exception.
    /// </summary>
    private static (IReadOnlyList<Orkeon.Application.Interfaces.LLM.ParsedToolCall> Calls, LlmMessage? AssistantTurn) ReadToolCalls(LlmResponse response)
    {
        if (string.IsNullOrEmpty(response.RawResponseBody))
            return ([], null);
        try
        {
            using var doc = JsonDocument.Parse(response.RawResponseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ([], null);

            var parser = ToolCallParserFor(root);
            if (parser is null)
                return ([], null);

            var calls = parser.ParseToolCalls(root).Where(c => !string.IsNullOrEmpty(c.ToolName)).ToList();
            return calls.Count == 0
                ? ([], null)
                : (calls, Orkeon.Application.Crew.Execution.NativeToolCallTranscript.AssistantTurn(response, root));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return ([], null);
        }
    }

    /// <summary>The parser of a body's shape: Anthropic's <c>content[]</c>, OpenAI's non-empty <c>choices[]</c>, else none.</summary>
    private static Orkeon.Application.Interfaces.LLM.IToolCallParser? ToolCallParserFor(JsonElement root)
    {
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            return AnthropicToolCalls;
        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            return OpenAIToolCalls;
        return null;
    }

    /// <summary>
    /// Consumes the streamed chat completion: every content delta feeds the host's native
    /// delta sink (when registered) and the session's channel (when the script asked for
    /// deltas), and the terminal event's response replaces the buffered <c>ChatAsync</c>
    /// result. Nothing here enters the engine — this is a thread-pool continuation, and the
    /// script's callback is driven from JS by the pump that reads the channel. The sink must
    /// stay cheap (rendering, logging). Its turn terminator is only emitted when at least one
    /// delta was rendered, so tool-call-only turns leave the console untouched.
    /// </summary>
    private async Task<LlmResponse> ChatViaStreamAsync(
        Orkeon.Application.Interfaces.Ports.IStreamingLlmProvider provider,
        LlmMessage[] messages,
        LlmConfig cfg,
        ActSession session)
    {
        LlmResponse? final = null;
        var sankDeltas = false;
        // The turn's own sink (#211): two acts streaming at once each hold one, so the host keeps their
        // output apart. The act knows no label; the host's sink reads the command it runs under, when any.
        var turn = _deltaSink?.BeginTurn(null);
        // A host with DLP hands it to the engine, or wraps its sink with it: the arguments of each call are then
        // held until the stream ends, for the sink and for the script's callback alike.
        var dlp = _toolCallDlp ?? (_deltaSink as Orkeon.Application.Crew.ToolCallDlpDeltaSink)?.Dlp;
        var held = dlp is null ? null : new Orkeon.Application.Crew.ToolCallDeltaHold();
        await foreach (var ev in provider.ChatStreamingAsync(messages, cfg, _ct).ConfigureAwait(false))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
            else
                sankDeltas |= HandleStreamDelta(ev, session, turn, held);
        }
        if (held is not null)
        {
            foreach (var redacted in await held.RedactAsync(dlp!, _logger, _ct).ConfigureAwait(false))
                SendToolCall(redacted, turn, session);
        }

        if (sankDeltas)
            turn!.OnTurnCompleted();
        return final ?? new LlmResponse { Content = "" };
    }

    private static void SendToolCall(ToolCallDelta fragment, Orkeon.Application.Interfaces.Ports.ILlmDeltaSink? turn, ActSession session)
    {
        turn?.OnToolCallDelta(fragment);
        session.OfferToolCallDelta(fragment);
    }

    /// <summary>
    /// Routes one streamed delta event to the turn sink and the session. Returns true when a content
    /// delta was rendered, so the turn terminator is emitted.
    /// </summary>
    private static bool HandleStreamDelta(
        LlmStreamEvent ev,
        ActSession session,
        Orkeon.Application.Interfaces.Ports.ILlmDeltaSink? turn,
        Orkeon.Application.Crew.ToolCallDeltaHold? held)
    {
        if (ev.Kind == LlmStreamEventKind.ToolCallDelta && ev.ToolCall is { } fragment)
        {
            session.ThrowIfAborted();
            if (held is null)
                SendToolCall(fragment, turn, session);
            else
                held.Add(fragment);
            return false;
        }

        if (ev.Kind != LlmStreamEventKind.ContentDelta || string.IsNullOrEmpty(ev.Delta))
            return false;

        // An abandoned run stops mid-stream: leaving the enumeration disposes it, and
        // with it the provider's HTTP read.
        session.ThrowIfAborted();
        turn?.OnDelta(ev.Delta);
        session.OfferDelta(ev.Delta);
        return turn is not null;
    }

    /// <summary>
    /// Reads the <c>permissionMode</c> act option (posed by the script, e.g. threaded from a
    /// crew input). Defaults to <c>"default"</c> — the most restrictive interactive policy.
    /// </summary>
    /// <summary>
    /// The stricter of <paramref name="own"/> and <paramref name="floor"/> (SEC-7). A name the gate does not
    /// know counts as <c>default</c>, as the gate reads it.
    /// </summary>
    internal static string Floored(string own, string? floor)
    {
        if (floor is null || !Orkeon.Domain.Security.PermissionModes.TryParse(floor, out var outer))
            return own;
        var mode = Orkeon.Domain.Security.PermissionModes.TryParse(own, out var parsed) ? parsed : Orkeon.Domain.Security.PermissionMode.Default;
        var stricter = mode.Stricter(outer);
        return stricter == mode ? own : stricter.ToWireName();
    }

    private static string ResolvePermissionMode(JsValue? options)
    {
        if (options is null || options.IsUndefined() || options.IsNull()) return "default";
        var raw = options.Get("permissionMode");
        return raw.IsString() && !string.IsNullOrWhiteSpace(raw.AsString()) ? raw.AsString() : "default";
    }

    private static bool DeclaresPermissionMode(JsValue? options) =>
        options is not null && !options.IsUndefined() && !options.IsNull()
        && options.Get("permissionMode") is { } raw && raw.IsString() && !string.IsNullOrWhiteSpace(raw.AsString());

    [Microsoft.Extensions.Logging.LoggerMessage(
        EventId = 2, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "act: permissionMode '{Mode}' was declared (agent '{Agent}') but the host registered no permission gate - every tool call runs unchecked; set Orkeon:Security:PermissionGate:Enabled = true to check them")]
    static partial void LogUngatedPermissionMode(Microsoft.Extensions.Logging.ILogger logger, string mode, string agent);

    /// <summary>
    /// Reads the <c>system</c> act option: the system prompt seeded as the first message of
    /// the tool-call conversation. <c>null</c> (the default) keeps the historical single
    /// user-message shape byte for byte.
    /// </summary>
    private static string? ResolveSystem(JsValue? options)
    {
        if (options is null || options.IsUndefined() || options.IsNull()) return null;
        var raw = options.Get("system");
        return raw.IsString() && !string.IsNullOrWhiteSpace(raw.AsString()) ? raw.AsString() : null;
    }

    /// <summary>
    /// Reads the <c>context</c> act option: the text seeded as a user message of its own before the
    /// prompt. <c>null</c> when absent or blank.
    /// </summary>
    private static string? ResolveContext(JsValue? options)
    {
        if (options is null || options.IsUndefined() || options.IsNull()) return null;
        var raw = options.Get("context");
        return raw.IsString() && !string.IsNullOrWhiteSpace(raw.AsString()) ? raw.AsString() : null;
    }

    /// <summary>Reads the <c>tools</c> act option: the names of the agent's tools to offer; false to offer all of them.</summary>
    private static bool TryResolveToolSubset(JsValue? options, out List<string> subset)
    {
        subset = [];
        if (options is null || options.IsUndefined() || options.IsNull()) return false;
        var raw = options.Get("tools");
        if (!raw.IsArray()) return false;
        subset = raw.AsArray().Select(v => v.ToString()).ToList();
        return true;
    }

    private static int ResolveMaxIterations(JsValue? options)
    {
        if (options is null || options.IsUndefined() || options.IsNull()) return DefaultActMaxIterations;
        var raw = options.Get("maxIterations");
        if (raw.IsUndefined() || raw.IsNull()) return DefaultActMaxIterations;
        if (raw.IsNumber())
        {
            var v = raw.AsNumber();
            if (v <= 0 || double.IsInfinity(v)) return int.MaxValue;
            return (int)v;
        }
        return DefaultActMaxIterations;
    }

    /// <summary>The thinking a single call gets from the agent's: an <c>auto</c> marker settles on the standing effort, anything else stands.</summary>
    private static Orkeon.Domain.SharedKernel.ValueObjects.LlmThinkingConfig? AgentThinkingWithoutPick(
        Orkeon.Domain.SharedKernel.ValueObjects.LlmThinkingConfig? agent,
        Orkeon.Domain.SharedKernel.ValueObjects.LlmThinkingConfig? standing)
    {
        if (agent is null)
            return standing;
        return agent.HasAuto ? agent.Settle(null, standing) : agent;
    }

    /// <summary>
    /// Builds the per-call <see cref="LlmConfig"/> from a script options bag, or <c>null</c>
    /// when the bag carries no LLM setting (the provider then uses its own configuration).
    /// </summary>
    /// <remarks>
    /// Call-time settings PATCH the provider's <see cref="ILlmProvider.BaseConfig"/>; they do not
    /// start from a blank one. A provider completes a call's configuration with its own key,
    /// base URL, timeout, temperature and <c>top_p</c> (GAP-29, GAP-36), but the settings that have
    /// no unset value — the penalties and the tool mode — are the call's: built on a blank
    /// configuration, a script asking for `{ responseFormat: 'json_object' }` would also reset
    /// penalties the host's provider was built with. Only a provider that declares no
    /// configuration gets one built from <see cref="LlmConfig.OnProfile"/>, which names no model
    /// (GAP-18) and no sampling.
    /// </remarks>
    private LlmConfig? ConfigFromOptions(JsValue? options, ILlmProvider? provider)
        => ConfigFrom(options, provider, LlmOf(options));

    private LlmConfig? ConfigFrom(JsValue? options, ILlmProvider? provider, JsValue llm)
    {
        // The agent's own effort and cache apply to every call; a call's options win over them (#254). A single call
        // is no task: an agent on effort("auto") gets no pick there, and the call runs with the thinking the agent
        // would have had without auto - the profile's effort kept, the marker never sent (#439).
        LlmConfig? config = AgentSettings is { Thinking: null, Cache: null } or null
            ? null
            : Inherited() with
            {
                Thinking = AgentThinkingWithoutPick(AgentSettings.Thinking, Inherited().Thinking),
                Cache = AgentSettings.Cache ?? Inherited().Cache,
            };

        if (options is null || options.IsUndefined() || options.IsNull()) return config;

        // Top-level overrides (e.g. `{ responseFormat: "json_object" }`) — the most common
        // call-time shape, matching the LLM Response Format quickstart.
        var topRf = options.Get("responseFormat");
        if (topRf.IsString())
        {
            var rfType = topRf.AsString();
            config = (config ?? Inherited()) with
            {
                ResponseFormat = string.Equals(rfType, "text", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : new LlmResponseFormat { Type = rfType },
            };
        }

        var effort = options.Get("effort");
        if (effort.IsString())
            config = (config ?? Inherited()) with { Thinking = JsLlmConfig.CallThinkingAt(effort.AsString()) };

        var cache = options.Get("cache");
        if (!cache.IsUndefined())
            config = (config ?? Inherited()) with { Cache = JsLlmConfig.CacheFrom(cache, "ctx.llm { cache }") };

        // Nested `{ llm: { model: "..." } }` — the per-call model override: the call's provider
        // (the agent's, or the profile `{ llm: { profile } }` names) keeps its credentials and
        // endpoint, only the model name changes.
        if (llm.IsObject())
        {
            var model = llm.Get("model");
            if (model.IsString())
            {
                config = (config ?? Inherited()) with
                {
                    Model = model.AsString(),
                };
            }
        }

        return config;

        // A provider that declares no configuration: the call names no model (GAP-18).
        LlmConfig Inherited() => provider?.BaseConfig ?? LlmConfig.OnProfile();
    }

    /// <summary>
    /// The provider and the configuration of one call: <c>{ llm: { profile } }</c> picks the host
    /// profile the call runs on (#331), as <c>llm.profile(name)</c> does for an agent, and every other
    /// setting of the bag (<c>model</c> included) patches that provider's own configuration. Without a
    /// profile the call runs on the agent's provider.
    /// </summary>
    /// <exception cref="Orkeon.Scripting.Exceptions.InvalidScriptException">
    /// The profile is not a name, or the host offers no such profile; the message lists the known ones.
    /// </exception>
    private (ILlmProvider? Provider, LlmConfig? Config) CallFrom(JsValue? options)
    {
        var llm = LlmOf(options);
        var provider = ProfileNamed(llm) is { } profile
            ? Orkeon.Scripting.Bindings.JsLlmNamespace.ProviderFor(_engine, profile, $"ctx.llm {{ llm: {{ profile: \"{profile}\" }} }}", _provider)
            : _provider;
        return (provider, ConfigFrom(options, provider, llm));
    }

    /// <summary>
    /// The bag's <c>llm</c> value, read once. An <c>LlmConfig</c> (<c>llm.profile(...)</c>,
    /// <c>.with(...)</c>) is refused: the call would read its profile and model and drop its temperature
    /// and token cap, and a setting never vanishes.
    /// </summary>
    private static JsValue LlmOf(JsValue? options)
    {
        if (options is null || !options.IsObject()) return JsValue.Undefined;
        var llm = options.Get("llm");
        if (llm is Jint.Runtime.Interop.ObjectWrapper { Target: JsLlmConfig })
            throw new Orkeon.Scripting.Exceptions.InvalidScriptException(
                "ctx.llm { llm } takes { profile?, model? }, not an LlmConfig: name the profile and the model " +
                "({ llm: { profile: cfg.profile, model: cfg.model } }), or configure the agent with .llm(cfg).");
        return llm;
    }

    /// <summary>The profile <c>{ llm: { profile } }</c> names, or null when the bag names none.</summary>
    private static string? ProfileNamed(JsValue llm)
    {
        if (!llm.IsObject()) return null;
        var profile = llm.Get("profile");
        if (profile.IsUndefined() || profile.IsNull()) return null;
        if (!profile.IsString())
            throw new Orkeon.Scripting.Exceptions.InvalidScriptException(
                "ctx.llm { llm: { profile } } takes the profile name as a string.");
        if (string.IsNullOrWhiteSpace(profile.AsString()))
            throw new Orkeon.Scripting.Exceptions.InvalidScriptException(
                "ctx.llm { llm: { profile } } takes a non-empty profile name.");
        return profile.AsString().Trim();
    }

    /// <summary>
    /// The message list of a <c>chat</c> or <c>extract</c> call: a bare array, or an object
    /// carrying a <c>messages</c> array (<c>{ messages: [...] }</c> used to yield zero messages).
    /// </summary>
    private static LlmMessage[] ToMessages(JsValue messages)
    {
        if (messages is not Jint.Native.Array.ArrayInstance && messages.IsObject())
            messages = messages.Get("messages");
        if (messages is not Jint.Native.Array.ArrayInstance arr)
            return Array.Empty<LlmMessage>();
        var len = (int)Jint.Runtime.TypeConverter.ToInteger(arr.Get("length"));
        var result = new LlmMessage[len];
        for (var i = 0; i < len; i++)
        {
            var m = arr.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            result[i] = new LlmMessage
            {
                Role = m.Get("role").IsString() ? m.Get("role").AsString() : "user",
                Content = m.Get("content").IsString() ? m.Get("content").AsString() : string.Empty,
            };
        }
        return result;
    }

    private static string[] ToStringArray(JsValue choices)
    {
        if (choices is not Jint.Native.Array.ArrayInstance arr) return Array.Empty<string>();
        var len = (int)Jint.Runtime.TypeConverter.ToInteger(arr.Get("length"));
        var result = new string[len];
        for (var i = 0; i < len; i++)
            result[i] = arr.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToString();
        return result;
    }

    private static double[] StubEmbedding(string text)
    {
        var v = new double[8];
        if (string.IsNullOrEmpty(text)) return v;
        for (var i = 0; i < text.Length; i++)
            v[i % 8] += (text[i] % 32) / 32d;
        var norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    private static string Truncate(string s, int n)
    {
        if (s.Length <= n) return s;
        // Never cut between the two halves of a surrogate pair.
        var cut = n > 0 && char.IsHighSurrogate(s[n - 1]) ? n - 1 : n;
        return s[..cut] + "...";
    }

    /// <summary>The last <paramref name="n"/> characters of <paramref name="s"/>, marked when cut.</summary>
    private static string Tail(string s, int n)
    {
        if (s.Length <= n) return s;
        var start = s.Length - n;
        if (char.IsLowSurrogate(s[start])) start++;
        return "..." + s[start..];
    }

    /// <summary>True for a finish reason that says the output budget ran out: <c>length</c>, <c>max_tokens</c>, <c>MAX_TOKENS</c>.</summary>
    private static bool IsBudgetStop(string? finish)
        => string.Equals(finish, "length", StringComparison.OrdinalIgnoreCase)
           || string.Equals(finish, "max_tokens", StringComparison.OrdinalIgnoreCase);

    private static object? JsonElementToObject(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToObject(p.Value)),
        JsonValueKind.Array => el.EnumerateArray().Select(JsonElementToObject).ToArray(),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var i) ? (object)i : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => el.GetRawText(),
    };
}
#pragma warning restore CS1591
#pragma warning restore IDE1006
