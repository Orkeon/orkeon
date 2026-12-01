using DomainAgent = Orkeon.Domain.Agent.Agent;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Orkeon.Constants.Llm;
using Orkeon.Constants.Protocol;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Common.DTOs;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Domain.Constants.Agent;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Task;

namespace Orkeon.Application.Crew.Execution;

/// <summary>
/// Multi-turn execution loop using IChatClient with native function calling.
/// Extracted verbatim from <see cref="ExecutionOrchestrator"/> (R4.1): iteration loop,
/// tool-call dispatch routing, circuit breaker wiring, soft-budget steering, cache-usage
/// accounting, empty-final-message retry and max-iteration exhaustion handling.
/// </summary>
/// <remarks>
/// <para>
/// It reports no usage of its own: the provider under the chat client is metered, so every
/// call made here — each turn and each retry — reaches the token meter once, attributed to
/// the scope <see cref="ExecutionOrchestrator"/> opens for the task. The loop
/// used to report its turns itself and missed its retries.
/// </para>
/// <para>
/// A turn is streamed when someone reads it (GAP-32): the run is streamed
/// (<see cref="CrewStreamScope"/>, <c>KickoffStreamingAsync</c>) or the host registered an
/// <see cref="ILlmDeltaSink"/> (<c>orkeon run --stream</c>, the REPL's console). The call then goes
/// through <see cref="IChatClient.GetStreamingResponseAsync"/>: each text fragment goes to the stream
/// as an <c>llm.delta</c> — with the task and the agent of the call, those of the token meter — and
/// to the sink, then the updates fold into the turn's <see cref="ChatResponse"/> and the loop goes on
/// unchanged. Otherwise the call stays buffered, byte for byte.
/// </para>
/// </remarks>
internal sealed class ChatClientAgentLoop
{
    private readonly ILogger _logger;
    private readonly ILogger? _verboseLogger;
    private readonly IChatClient _chatClient;
    private readonly LlmCallGate _llmGate;
    private readonly ChatOptionsComposer _optionsComposer;
    private readonly ChatToolDispatcher _toolDispatcher;
    private readonly ILlmDeltaSink? _deltaSink;
    private readonly ToolCallDeltaDlp? _toolCallDlp;
    private readonly Compaction.ContextCompaction? _compaction;

    internal ChatClientAgentLoop(
        ILogger logger,
        IChatClient chatClient,
        LlmCallGate llmGate,
        ChatOptionsComposer optionsComposer,
        ChatToolDispatcher toolDispatcher,
        ChatClientAgentLoopOptions? options = null)
    {
        _toolCallDlp = options?.ToolCallDlp;
        _logger = logger;
        _verboseLogger = options?.VerboseLogger;
        _chatClient = chatClient;
        _llmGate = llmGate;
        _optionsComposer = optionsComposer;
        _toolDispatcher = toolDispatcher;
        _deltaSink = options?.DeltaSink;
        _compaction = options?.Compaction;
    }

    /// <summary>
    /// The optional collaborators of the loop: the host's delta sink, the verbose logger and the tool call DLP.
    /// Tames the constructor's argument list (S107).
    /// </summary>
    /// <param name="DeltaSink">Where streamed deltas go besides the run's stream; null for none.</param>
    /// <param name="VerboseLogger">The verbose logger; null for none.</param>
    /// <param name="ToolCallDlp">The DLP applied to streamed tool call arguments; null for none.</param>
    /// <param name="Compaction">The loop's conversation compaction (#432); null for the 40-message trim alone.</param>
    internal sealed record ChatClientAgentLoopOptions(
        ILlmDeltaSink? DeltaSink = null,
        ILogger? VerboseLogger = null,
        ToolCallDeltaDlp? ToolCallDlp = null,
        Compaction.ContextCompaction? Compaction = null);

    /// <summary>
    /// Tracks circuit breaker state between iterations without requiring ref parameters in async methods.
    /// </summary>
    private sealed class CircuitBreakerState
    {
        public string? LastErrorMessage { get; set; }
        public int ConsecutiveIdenticalErrors { get; set; }
    }

    /// <summary>
    /// Bundles the stable per-task chat-loop state (agent, conversation, options, budget, task id)
    /// reused across retry/exhaustion helpers. Tames long argument lists (S107).
    /// </summary>
    private sealed record RetryLoopContext(
        DomainAgent Agent,
        List<ChatMessage> Messages,
        ChatOptions Options,
        int MaxIter,
        object TaskId);

    /// <summary>
    /// Multi-turn execution loop using IChatClient with native function calling.
    /// Returns an <see cref="AgentLoopResult"/> with the final output, token count, and exit reason.
    /// </summary>
    internal async System.Threading.Tasks.Task<AgentLoopResult> ExecuteAsync(
        DomainAgent agent,
        CrewTask task,
        string systemPrompt,
        string userPrompt,
        List<Domain.Tools.ToolUsage> toolsUsed,
        CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, systemPrompt),
            new(ChatRole.User, userPrompt)
        };

        var (options, availableTools) = await _optionsComposer.BuildChatOptionsAsync(agent, task, cancellationToken).ConfigureAwait(false);
        // The number of turns is the agent's, set nowhere else (GAP-38): Agent.Create refuses zero.
        var maxIter = agent.MaxIterations;

        // One invoke_agent span per task an agent works on; every chat and execute_tool
        // span below is its child. gen_ai.* names, so the run reads in any backend that
        // knows the convention (Orkeon.Constants.Llm.GenAiAttributes).
        using var agentActivity = Telemetry.OrkeonActivitySources.Agent.StartActivity(
            GenAiAttributes.SpanName(GenAiAttributes.OperationInvokeAgent, agent.Role), ActivityKind.Internal);
        agentActivity?.SetTag(GenAiAttributes.OperationName, GenAiAttributes.OperationInvokeAgent);
        agentActivity?.SetTag(GenAiAttributes.AgentName, agent.Role.ToString());
        agentActivity?.SetTag(GenAiAttributes.AgentId, agent.Id.ToString());
        agentActivity?.SetTag(GenAiAttributes.ProviderName, Telemetry.OrkeonActivitySources.ProviderName(_llmGate.ProviderName));
        agentActivity?.SetTag(GenAiAttributes.RequestModel, options.ModelId);
        agentActivity?.SetTag(Telemetry.OrkeonRunSpans.TaskId, TaskIdOf(agentActivity, task));
        var totalTokensUsed = 0;
        var toolCallShapedAnswers = 0;
        // Prompt/completion split accumulated from UsageDetails when the provider reports
        // it (R10.8). Tool-free retry turns only feed the total, so split <= total.
        var promptTokensTotal = 0;
        var completionTokensTotal = 0;
        long? cacheHitTotal = null;
        long? cacheMissTotal = null;
        var softBudgetSteeringInjected = false;

        // Circuit breaker state: detect repeated identical tool call errors
        var cbState = new CircuitBreakerState();

        // The conversation's compaction (#432): null when it is off, and the loop trims as it always has.
        var compactor = _compaction?.Begin(agent, task.Id,
            Domain.SharedKernel.ValueObjects.LlmConfig.OnProfile() with
            {
                Model = options.ModelId ?? string.Empty,
                ContextWindowTokens = agent.LlmConfig?.ContextWindowTokens,
            },
            options.MaxOutputTokens, SummaryOverOwnClient(agent, options), _llmGate);
        var view = compactor is null ? null : new Compaction.ChatConversationView(messages, Compaction.ReadToolChecks.Over(availableTools));

        // Every exit carries the prompt/completion and cache split accumulated so far.
        // The summary calls of a compaction count on both sides too (#432).
        AgentLoopResult WithTokenSplit(AgentLoopResult result) => result with
        {
            PromptTokens = promptTokensTotal + (compactor?.SpentPromptTokens ?? 0),
            CompletionTokens = completionTokensTotal + (compactor?.SpentCompletionTokens ?? 0),
            CacheHitTokens = cacheHitTotal,
            CacheMissTokens = cacheMissTotal,
        };

        for (int iteration = 0; iteration < maxIter; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            softBudgetSteeringInjected = softBudgetSteeringInjected
                || TryInjectSoftBudgetSteering(agent, task, messages, totalTokensUsed);

            AddLastIterationsNote(messages, iteration, maxIter);

            ExecutionLog.LogChatClientIteration(_logger, agent.Role, iteration + 1, maxIter, messages.Count);

            totalTokensUsed += await BeforeCallTokensAsync(compactor, view, cancellationToken).ConfigureAwait(false);

            var iterSw = System.Diagnostics.Stopwatch.StartNew();
            var (chatResponse, failedCall) = await CallChatClientAsync(
                agent, task.Id, messages, options, iteration, totalTokensUsed, cancellationToken).ConfigureAwait(false);
            if (failedCall is not null)
                return WithTokenSplit(failedCall);
            iterSw.Stop();
            compactor?.Observe((int?)chatResponse!.Usage?.InputTokenCount, view!);

            totalTokensUsed += (int)(chatResponse!.Usage?.TotalTokenCount ?? 0);
            promptTokensTotal += (int)(chatResponse.Usage?.InputTokenCount ?? 0);
            completionTokensTotal += (int)(chatResponse.Usage?.OutputTokenCount ?? 0);
            AccumulateCacheUsage(chatResponse, ref cacheHitTotal, ref cacheMissTotal, agent.Role);

            var dispatch = await TryDispatchToolCallsAsync(
                chatResponse,
                new ToolCallDispatchContext(chatResponse, messages, availableTools, toolsUsed, agent, task, iteration, compactor),
                iterSw.ElapsedMilliseconds, totalTokensUsed, cbState, cancellationToken).ConfigureAwait(false);
            cbState = dispatch.CircuitBreaker;

            if (dispatch.Handled)
            {
                if (dispatch.Terminal is not null)
                    return WithTokenSplit(dispatch.Terminal);
                continue;
            }

            var responseText = chatResponse.Text ?? string.Empty;

            if (IsToolCallShapedAnswer(responseText, availableTools, toolCallShapedAnswers))
            {
                toolCallShapedAnswers++;
                ExecutionLog.LogToolCallShapedAnswerRetrying(_logger, agent.Role, iteration + 1);
                messages.AddRange(chatResponse.Messages);
                messages.Add(new ChatMessage(ChatRole.User, ToolCallShapedAnswerCorrection));
                continue;
            }

            // Empty-final-message retry: MiniMax (and some other providers) occasionally emit
            // tool_calls across several iterations and then terminate with no assistant text,
            // and a reasoning model whose budget went into thinking answers empty on its very
            // first turn. Force one retry with tool_choice disabled so the model must produce
            // text; an answer that stays empty is a failed task, never a green one (the first-turn case
            // used to exit Completed with an empty deliverable).
            if (string.IsNullOrWhiteSpace(responseText))
            {
                var (result, _) = await HandleEmptyResponseAsync(
                    new RetryLoopContext(agent, messages, options, maxIter, task.Id),
                    iteration, iterSw.ElapsedMilliseconds,
                    totalTokensUsed, cancellationToken).ConfigureAwait(false);
                return WithTokenSplit(result);
            }

            ExecutionLog.LogChatClientFinalResponse(_logger, agent.Role, iteration + 1, iterSw.ElapsedMilliseconds);
            return WithTokenSplit(new AgentLoopResult(responseText, totalTokensUsed,
                AgentExitReason.Completed, IterationsUsed: iteration + 1));
        }

        // The synthesis call at the cap goes through the same measure as every call: the last iteration's results
        // were added after the last one, and with compaction on no trim bounds them (#432).
        totalTokensUsed += await BeforeCallTokensAsync(compactor, view, cancellationToken).ConfigureAwait(false);

        var maxIterResult = await HandleMaxIterExhaustedAsync(
            agent, messages, options, maxIter, task.Id, totalTokensUsed, cancellationToken).ConfigureAwait(false);
        return WithTokenSplit(maxIterResult);
    }

    /// <summary>The task id a span carries: the owning task-run span's when the agent runs under one, else the task's.</summary>
    private static object? TaskIdOf(Activity agentActivity, CrewTask task) =>
        agentActivity.Parent is { OperationName: Telemetry.OrkeonRunSpans.TaskRun } owner
            ? owner.GetTagItem(Telemetry.OrkeonRunSpans.TaskId)
            : task.Id.ToString();

    /// <summary>
    /// The note that tells the agent two iterations remain, added at the one iteration where exactly two remain
    /// (never with fewer than three iterations in all).
    /// </summary>
    private static void AddLastIterationsNote(List<ChatMessage> messages, int iteration, int maxIter)
    {
        if (maxIter > 2 && maxIter - iteration == 2)
            messages.Add(new ChatMessage(ChatRole.User,
                "2 iterations left on this task. If its deliverable needs a tool (writing a file, sending a message), " +
                "call it now; after that, tools are no longer available."));
    }

    /// <summary>The tokens a compaction spent before a call: none when compaction is off.</summary>
    private static async System.Threading.Tasks.Task<int> BeforeCallTokensAsync(
        Compaction.ContextCompactor? compactor, Compaction.ConversationView? view, CancellationToken cancellationToken) =>
        compactor is null ? 0 : await compactor.BeforeCallAsync(view!, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The summary call of a compaction on the loop's own client (#432): the task's model and output
    /// cap, no tool, after a turn in the agent's and the crew's windows. A failure is the breaker's
    /// to count, never the task's; the caller's cancellation still propagates.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A summary call that fails is a compaction failure the breaker counts, never the task's: the caller's cancellation still propagates.")]
    private Compaction.SummaryCall SummaryOverOwnClient(DomainAgent agent, ChatOptions taskOptions) =>
        async (instructions, transcript, cancellationToken) =>
        {
            try
            {
                await _llmGate.WaitTurnAsync(agent, cancellationToken).ConfigureAwait(false);
                var response = await _chatClient.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, instructions), new ChatMessage(ChatRole.User, transcript)],
                    new ChatOptions { ModelId = taskOptions.ModelId, MaxOutputTokens = taskOptions.MaxOutputTokens },
                    cancellationToken).ConfigureAwait(false);
                return new Compaction.CompactionSummary(response.Text, (int)(response.Usage?.TotalTokenCount ?? 0), null,
                    (int)(response.Usage?.InputTokenCount ?? 0), (int)(response.Usage?.OutputTokenCount ?? 0));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new Compaction.CompactionSummary(null, 0, ex.Message);
            }
        };

    /// <summary>
    /// One iteration's chat call, after its turn in the agent's and the crew's windows (GAP-38), under
    /// its chat span. Nothing is held past the call: a tool that starts a nested agent
    /// (delegate_work) waits in that agent's window, never on this one. A failed call — the host's
    /// limiter refusing it at the provider's entrance included — comes back as the
    /// <see cref="AgentExitReason.LlmCallFailed"/> exit instead of a response.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "LLM-11 call fault barrier: whatever the chat client fails with (a timeout, a refused request, a transport fault) is the task's failure reason; a caller's cancellation is filtered out and still propagates.")]
    private async System.Threading.Tasks.Task<(ChatResponse? Response, AgentLoopResult? FailedCall)> CallChatClientAsync(
        DomainAgent agent,
        object taskId,
        List<ChatMessage> messages,
        ChatOptions options,
        int iteration,
        int totalTokensUsed,
        CancellationToken cancellationToken)
    {
        await _llmGate.WaitTurnAsync(agent, cancellationToken).ConfigureAwait(false);
        using var chatActivity = StartChatActivity(agent, options);
        try
        {
            var chatResponse = await RespondAsync(agent, messages, options, cancellationToken).ConfigureAwait(false);
            CompleteChatActivity(chatActivity, chatResponse);
            return (chatResponse, null);
        }
        catch (Exception ex) when (IsCallFailure(ex, cancellationToken))
        {
            // The call failed — a timeout, a refused request — and nothing was answered.
            // Not an empty answer: no tool-free retry, the task fails with the provider's
            // own reason (LLM-11). A caller's cancellation still propagates below.
            chatActivity?.SetTag(GenAiAttributes.ErrorType, ex.GetType().FullName);
            chatActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            return (null, FailedCall(agent, taskId, iteration + 1, totalTokensUsed, ex));
        }
        catch (Exception ex)
        {
            chatActivity?.SetTag(GenAiAttributes.ErrorType, ex.GetType().FullName);
            chatActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// An answer shaped like a tool call that nothing could execute -- a JSON envelope with a
    /// defect, a call the server's parser dropped -- is not a final answer: taken as one, the
    /// run "succeeds" with the envelope as its deliverable and the tool never runs (llama3.2:1b
    /// under Ollama 0.34.0, 2026-09-11). It is handed back with the fix the model needs, twice
    /// at most (<see cref="MaxToolCallShapedAnswers"/>), then let stand.
    /// </summary>
    private static bool IsToolCallShapedAnswer(string responseText, List<Domain.Tools.IBaseTool> availableTools, int handedBackSoFar) =>
        availableTools.Count > 0
        && handedBackSoFar < MaxToolCallShapedAnswers
        && ToolCallTextParser.LooksLikeToolCallAttempt(responseText, availableTools.Select(t => t.Name));

    /// <summary>
    /// One-shot soft-budget steering: when cumulative tokens cross the configured threshold,
    /// inject a system message so the agent pivots toward summary tools and stops over-fetching
    /// context. Injected once per task. Returns whether the steering message was injected.
    /// </summary>
    private bool TryInjectSoftBudgetSteering(
        DomainAgent agent, CrewTask task, List<ChatMessage> messages, int totalTokensUsed)
    {
        if (AgentDefaults.SoftTokenBudget <= 0 || totalTokensUsed < AgentDefaults.SoftTokenBudget)
            return false;

        messages.Add(new ChatMessage(ChatRole.System, AgentDefaults.SoftTokenBudgetSteeringMessage));
        var turnLogger = ExecutionLog.TurnLogger(_logger, _verboseLogger, agent);
        if (turnLogger.IsEnabled(LogLevel.Information))
        {
            var taskId = task.Id.ToString();
            ExecutionLog.LogSoftBudgetSteering(turnLogger, agent.Role, taskId, totalTokensUsed, AgentDefaults.SoftTokenBudget);
        }
        return true;
    }

    /// <summary>How many tool-call-shaped answers are handed back before one is accepted as final.</summary>
    private const int MaxToolCallShapedAnswers = 2;

    private const string ToolCallShapedAnswerCorrection =
        "Your previous answer described a tool call instead of making one, and it could not be executed. " +
        "Call the tool through the tool-calling interface. If you must write it as text, write exactly one " +
        "valid JSON object -- {\"name\": \"<tool>\", \"parameters\": {...}} -- with every string properly " +
        "escaped and nothing else around it. Then answer the task.";

    private Activity? StartChatActivity(DomainAgent agent, ChatOptions options)
    {
        var activity = Telemetry.OrkeonActivitySources.Llm.StartActivity(
            GenAiAttributes.SpanName(GenAiAttributes.OperationChat, options.ModelId), ActivityKind.Client);
        if (activity is null)
            return null;

        activity.SetTag(GenAiAttributes.OperationName, GenAiAttributes.OperationChat);
        activity.SetTag(GenAiAttributes.ProviderName, Telemetry.OrkeonActivitySources.ProviderName(_llmGate.ProviderName));
        activity.SetTag(GenAiAttributes.RequestModel, options.ModelId);
        activity.SetTag(GenAiAttributes.AgentName, agent.Role.ToString());
        if (LlmChatOptionsValues.AsWritten(options.Temperature) is { } temperature)
            activity.SetTag(GenAiAttributes.RequestTemperature, temperature);
        if (options.MaxOutputTokens is { } maxTokens)
            activity.SetTag(GenAiAttributes.RequestMaxTokens, maxTokens);
        return activity;
    }

    private static void CompleteChatActivity(Activity? activity, ChatResponse response)
    {
        if (activity is null)
            return;

        activity.SetTag(GenAiAttributes.ResponseModel, response.ModelId);
        activity.SetTag(GenAiAttributes.ResponseId, response.ResponseId);
        if (response.FinishReason is { } finishReason)
            activity.SetTag(GenAiAttributes.ResponseFinishReasons, new[] { finishReason.Value });
        if (response.Usage is { } usage)
        {
            activity.SetTag(GenAiAttributes.UsageInputTokens, usage.InputTokenCount);
            activity.SetTag(GenAiAttributes.UsageOutputTokens, usage.OutputTokenCount);
        }
    }

    /// <summary>
    /// Outcome of dispatching a chat response's tool calls. <see cref="Handled"/> is true
    /// when the response contained native function calls or text-fallback tool calls; in
    /// that case a non-null <see cref="Terminal"/> ends the loop and a null one means
    /// "continue to the next iteration". When <see cref="Handled"/> is false the caller
    /// treats the response as a final assistant message.
    /// </summary>
    private readonly record struct ToolCallDispatchOutcome(
        bool Handled, AgentLoopResult? Terminal, CircuitBreakerState CircuitBreaker);

    /// <summary>
    /// Routes a chat response to the native-function-call or text-fallback tool handler,
    /// extracting the branching that previously inflated <see cref="ExecuteAsync"/>'s
    /// cognitive complexity. Behavior is unchanged: native function calls take precedence,
    /// then text tool-call blocks (only when tools are available).
    /// </summary>
    private async System.Threading.Tasks.Task<ToolCallDispatchOutcome> TryDispatchToolCallsAsync(
        ChatResponse chatResponse,
        ToolCallDispatchContext context,
        long elapsedMs,
        int totalTokensUsed,
        CircuitBreakerState cbState,
        CancellationToken cancellationToken)
    {
        var functionCalls = chatResponse.Messages
            .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .ToList();

        if (functionCalls.Count > 0)
        {
            var (terminal, nextCb) = await TryHandleNativeFunctionCallsAsync(
                functionCalls, context, elapsedMs, totalTokensUsed, cbState, cancellationToken)
                .ConfigureAwait(false);
            return new ToolCallDispatchOutcome(true, terminal, nextCb);
        }

        var responseText = chatResponse.Text ?? string.Empty;
        var textToolCalls = ToolCallTextParser.ParseToolCallBlocks(responseText);

        if (textToolCalls.Count > 0 && context.AvailableTools.Count > 0)
        {
            var (terminal, nextCb) = await TryHandleTextFallbackCallsAsync(
                textToolCalls, context, totalTokensUsed, cbState, cancellationToken)
                .ConfigureAwait(false);
            return new ToolCallDispatchOutcome(true, terminal, nextCb);
        }

        return new ToolCallDispatchOutcome(false, null, cbState);
    }

    /// <summary>
    /// Reads DeepSeek-style prompt cache hit/miss counts from <see cref="ChatResponse.Usage"/>'s
    /// <see cref="UsageDetails.AdditionalCounts"/> bag (populated by <c>LlmProviderToChatClientAdapter</c>),
    /// accumulates them into the loop-scoped totals, and logs a warning when the invariant
    /// <c>hit + miss == prompt_tokens</c> is violated. Friction #5 lets operators pilot the cache
    /// instead of running blind.
    /// </summary>
    private void AccumulateCacheUsage(
        ChatResponse chatResponse,
        ref long? cacheHitTotal,
        ref long? cacheMissTotal,
        string agentRole)
    {
        var counts = chatResponse.Usage?.AdditionalCounts;
        if (counts is null) return;

        // A count the turn did not report stays out of the total: null until one turn reports it.
        long iterHit = 0, iterMiss = 0;
        if (counts.TryGetValue(Application.Common.DTOs.LlmUsageMetadataKeys.CacheHitTokens, out var hit))
        {
            iterHit = hit;
            cacheHitTotal = (cacheHitTotal ?? 0) + hit;
        }
        if (counts.TryGetValue(Application.Common.DTOs.LlmUsageMetadataKeys.CacheMissTokens, out var miss))
        {
            iterMiss = miss;
            cacheMissTotal = (cacheMissTotal ?? 0) + miss;
        }

        var inputTokens = chatResponse.Usage?.InputTokenCount ?? 0;
        if (inputTokens > 0 && (iterHit + iterMiss) > 0 && iterHit + iterMiss != inputTokens)
        {
            ExecutionLog.LogCacheTokenInvariantViolated(_logger, agentRole, iterHit, iterMiss, inputTokens);
        }
    }

    /// <summary>
    /// Dispatches native function calls, checks the circuit breaker, and trims history.
    /// Returns (terminal result, updated circuit breaker state).
    /// Terminal result is non-null when the circuit breaker trips.
    /// </summary>
    private async System.Threading.Tasks.Task<(AgentLoopResult? Terminal, CircuitBreakerState NextState)> TryHandleNativeFunctionCallsAsync(
        List<FunctionCallContent> functionCalls,
        ToolCallDispatchContext dispatch,
        long elapsedMs,
        int totalTokensUsed,
        CircuitBreakerState cbState,
        CancellationToken cancellationToken)
    {
        await _toolDispatcher.HandleNativeFunctionCallsAsync(
            functionCalls, dispatch, elapsedMs, cancellationToken).ConfigureAwait(false);

        var messages = dispatch.Messages;
        var newError = ConversationPolicy.ExtractLastToolError((IReadOnlyList<ChatMessage>)messages);
        var lastError = cbState.LastErrorMessage;
        var count = cbState.ConsecutiveIdenticalErrors;
        if (ConversationPolicy.EvaluateCircuitBreaker(newError, ref lastError, ref count))
        {
            ExecutionLog.LogCircuitBreakerTripped(_logger, dispatch.Agent.Role, count, newError!);
            var partial = ConversationPolicy.ExtractLastAssistantText(messages);
            return (ConversationPolicy.BuildCircuitBreakerResult(count, newError!, totalTokensUsed, dispatch.Iteration, partial), cbState);
        }

        cbState.LastErrorMessage = lastError;
        cbState.ConsecutiveIdenticalErrors = count;
        // With compaction on, the token measure replaces the message count; the trim is its fallback (#432).
        // A trim rewrites the conversation: the next estimate counts it again.
        if (dispatch.Compactor is not { ReplacesTrim: true }
            && ConversationPolicy.TrimConversationHistory(messages, AgentDefaults.MaxContextMessages))
            dispatch.Compactor?.Rewritten();
        return (null, cbState);
    }

    /// <summary>
    /// Dispatches text-fallback [TOOL_CALL] blocks, checks the circuit breaker, and trims history.
    /// Returns (terminal result, updated circuit breaker state).
    /// Terminal result is non-null when the circuit breaker trips.
    /// </summary>
    private async System.Threading.Tasks.Task<(AgentLoopResult? Terminal, CircuitBreakerState NextState)> TryHandleTextFallbackCallsAsync(
        List<ParsedToolCall> textToolCalls,
        ToolCallDispatchContext dispatch,
        int totalTokensUsed,
        CircuitBreakerState cbState,
        CancellationToken cancellationToken)
    {
        await _toolDispatcher.HandleTextFallbackToolCallsAsync(
            textToolCalls, dispatch, cancellationToken).ConfigureAwait(false);

        var messages = dispatch.Messages;
        var newError = ConversationPolicy.ExtractLastToolError((IReadOnlyList<ChatMessage>)messages);
        var lastError = cbState.LastErrorMessage;
        var count = cbState.ConsecutiveIdenticalErrors;
        if (ConversationPolicy.EvaluateCircuitBreaker(newError, ref lastError, ref count))
        {
            ExecutionLog.LogCircuitBreakerTripped(_logger, dispatch.Agent.Role, count, newError!);
            var partial = ConversationPolicy.ExtractLastAssistantText(messages);
            return (ConversationPolicy.BuildCircuitBreakerResult(count, newError!, totalTokensUsed, dispatch.Iteration, partial), cbState);
        }

        cbState.LastErrorMessage = lastError;
        cbState.ConsecutiveIdenticalErrors = count;
        // With compaction on, the token measure replaces the message count; the trim is its fallback (#432).
        // A trim rewrites the conversation: the next estimate counts it again.
        if (dispatch.Compactor is not { ReplacesTrim: true }
            && ConversationPolicy.TrimConversationHistory(messages, AgentDefaults.MaxContextMessages))
            dispatch.Compactor?.Rewritten();
        return (null, cbState);
    }

    /// <summary>
    /// Handles an empty assistant response by retrying once with tool_choice disabled.
    /// Returns (result, extra tokens consumed by the retry). A retry that stays empty exits
    /// <see cref="AgentExitReason.EmptyFinalAnswer"/> — a failed task with its reason, never
    /// a completed one with an empty output.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "LLM-11 call fault barrier on the tool-free retry: a failed call is the task's failure reason; a caller's cancellation is filtered out and still propagates.")]
    private async System.Threading.Tasks.Task<(AgentLoopResult Result, int ExtraTokens)> HandleEmptyResponseAsync(
        RetryLoopContext loop,
        int iteration,
        long elapsedMs,
        int totalTokensUsed,
        CancellationToken cancellationToken)
    {
        ExecutionLog.LogEmptyFinalMessageRetrying(_logger, loop.Agent.Role, iteration + 1, DescribeMaxTokens(loop.Options));
        var onCap = iteration == loop.MaxIter - 1;

        (string Text, int Tokens) retryText;
        try
        {
            retryText = await RetryWithoutToolsAsync(loop.Agent, loop.Messages, loop.Options, cancellationToken, afterIterationCap: onCap).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex, cancellationToken))
        {
            return (FailedCall(loop.Agent, loop.TaskId, iteration + 2, totalTokensUsed, ex), 0);
        }

        if (!string.IsNullOrWhiteSpace(retryText.Text))
        {
            ExecutionLog.LogChatClientFinalResponse(_logger, loop.Agent.Role, iteration + 1, elapsedMs);
            return (new AgentLoopResult(retryText.Text, totalTokensUsed + retryText.Tokens,
                AgentExitReason.Completed, IterationsUsed: iteration + 2)
            {
                EndedOnIterationCap = onCap,
            }, retryText.Tokens);
        }

        ExecutionLog.LogEmptyFinalAnswer(_logger, loop.Agent.Role, loop.TaskId);
        return (new AgentLoopResult(string.Empty, totalTokensUsed + retryText.Tokens,
            AgentExitReason.EmptyFinalAnswer, IterationsUsed: iteration + 2,
            LastError: FinalAnswerPolicy.EmptyFinalAnswerReason), retryText.Tokens);
    }

    /// <summary>
    /// True for every failure of the chat call except the caller's own cancellation, which
    /// must keep propagating as <see cref="AgentExitReason.Cancelled"/>. An
    /// <see cref="OperationCanceledException"/> whose token is not the caller's (an HTTP
    /// timeout surfaced by a client that does not wrap it) is a failed call like any other.
    /// A spent budget is no failed call either: it propagates, so the task ends
    /// <see cref="AgentExitReason.BudgetExhausted"/> and no retry asks again.
    /// </summary>
    private static bool IsCallFailure(Exception exception, CancellationToken cancellationToken) =>
        (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        && BudgetRefusal.Find(exception) is null;

    /// <summary>
    /// The <see cref="AgentExitReason.LlmCallFailed"/> exit: the provider's own reason is the
    /// task's error, the run's summary line and the runner's last stderr line (LLM-11).
    /// </summary>
    private AgentLoopResult FailedCall(DomainAgent agent, object taskId, int iterationsUsed, int totalTokensUsed, Exception exception)
    {
        ExecutionLog.LogLlmCallFailed(_logger, agent.Role, iterationsUsed, taskId, exception.Message);
        return new AgentLoopResult(string.Empty, totalTokensUsed,
            AgentExitReason.LlmCallFailed, IterationsUsed: iterationsUsed, LastError: exception.Message);
    }

    /// <summary>
    /// The output cap the request carried, for the empty-answer warning. A null means nothing
    /// pinned one at this level: the provider then sends the settings' <c>Llm:MaxTokens</c>
    /// when set, else the model's documented maximum, else 4096 for a model the catalogue
    /// does not know (LLM-10) — the loop cannot see which, so it says where the value comes
    /// from rather than guessing it.
    /// </summary>
    private static string DescribeMaxTokens(ChatOptions options) =>
        options.MaxOutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        ?? "the settings value or the model's documented maximum";

    /// <summary>
    /// Handles the post-loop path when all iterations were consumed by tool calls with no final text.
    /// Gives the model one last chance with tool_choice=none.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "LLM-11 call fault barrier on the synthesis retry: a failed call is the task's failure reason; a caller's cancellation is filtered out and still propagates.")]
    private async System.Threading.Tasks.Task<AgentLoopResult> HandleMaxIterExhaustedAsync(
        DomainAgent agent,
        List<ChatMessage> messages,
        ChatOptions options,
        int maxIter,
        object taskId,
        int totalTokensUsed,
        CancellationToken cancellationToken)
    {
        // MaxIter path: the loop exhausted its budget entirely on tool calls and never produced
        // a final text turn. Give the model one last chance with tool_choice=none so it can
        // synthesize the deliverable from the context it has already gathered. The text of the
        // last assistant turn is never taken as the answer: it is the preamble of a tool call
        // ("Mail sent. Now the log:") or a tool-call-shaped answer, not a deliverable.
        ExecutionLog.LogMaxIterationsSynthesizing(_logger, agent.Role, maxIter);

        (string Text, int Tokens) retry;
        try
        {
            retry = await RetryWithoutToolsAsync(agent, messages, options, cancellationToken, afterIterationCap: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex, cancellationToken))
        {
            return FailedCall(agent, taskId, maxIter, totalTokensUsed, ex);
        }
        totalTokensUsed += retry.Tokens;

        if (!string.IsNullOrWhiteSpace(retry.Text))
        {
            return new AgentLoopResult(retry.Text, totalTokensUsed,
                AgentExitReason.Completed, IterationsUsed: maxIter)
            {
                EndedOnIterationCap = true,
            };
        }

        // Every iteration went to tool calls and the synthesis retry came back empty: the
        // iteration budget is the cause, the empty answer its symptom. The reason is a sentence
        // the summary and the runner's last stderr line can carry.
        ExecutionLog.LogMaxIterationsReached(_logger, maxIter, taskId);
        return new AgentLoopResult(string.Empty, totalTokensUsed,
            AgentExitReason.MaxIterationsReached, IterationsUsed: maxIter,
            LastError: FinalAnswerPolicy.MaxIterationsWithoutAnswerReason);
    }

    /// <summary>
    /// Issues one follow-up LLM request with tool_choice disabled after a turn produced no
    /// assistant text. Returns the produced text (possibly empty) and the tokens consumed.
    ///
    /// When the first retry produces a response that is obviously not a final deliverable —
    /// e.g. DeepSeek thinking-mode models that mimic tool calls in their native DSML markup
    /// (<c>&lt;｜｜DSML｜｜tool_calls&gt;…</c>) instead of plain text — a second, more
    /// emphatic retry is issued. The escalation is bounded (max 2 wire requests) so the
    /// fallback always terminates.
    /// </summary>
    private async System.Threading.Tasks.Task<(string Text, int Tokens)> RetryWithoutToolsAsync(
        DomainAgent agent,
        List<ChatMessage> messages,
        ChatOptions options,
        CancellationToken cancellationToken,
        bool afterIterationCap = false)
    {
        string Nudge(bool escalated) => afterIterationCap
            ? FinalAnswerPolicy.BuildIterationCapNudge(escalated)
            : FinalAnswerPolicy.BuildFinalAnswerNudge(escalated);

        messages.Add(new ChatMessage(ChatRole.User, Nudge(escalated: false)));

        var retryOptions = FinalAnswerPolicy.CloneForToolFreeRetry(options);

        var (text, tokens) = await SendToolFreeRetryAsync(
            agent, messages, retryOptions, cancellationToken).ConfigureAwait(false);

        if (!FinalAnswerPolicy.IsToolCallMimicry(text)) return (text, tokens);

        // First retry was rejected (likely DeepSeek emitting DSML tool-call markup as text).
        // Append a second, stricter prompt and re-issue exactly once.
        ExecutionLog.LogToolCallMimicryDetected(_logger, agent.Role);
        messages.Add(new ChatMessage(ChatRole.User, Nudge(escalated: true)));

        var (text2, tokens2) = await SendToolFreeRetryAsync(
            agent, messages, retryOptions, cancellationToken).ConfigureAwait(false);

        // If the model still mimics tool calls, drop the garbage and ship empty so the
        // validation gate fails loudly instead of writing DSML markup to disk as a deliverable.
        if (FinalAnswerPolicy.IsToolCallMimicry(text2))
        {
            ExecutionLog.LogToolCallMimicryPersisted(_logger, agent.Role);
            return (string.Empty, tokens + tokens2);
        }

        return (text2, tokens + tokens2);
    }

    /// <summary>
    /// Single tool-free request — extracted so the retry path can reuse the turn/options
    /// dance without duplication.
    /// </summary>
    private async System.Threading.Tasks.Task<(string Text, int Tokens)> SendToolFreeRetryAsync(
        DomainAgent agent,
        List<ChatMessage> messages,
        ChatOptions retryOptions,
        CancellationToken cancellationToken)
    {
        await _llmGate.WaitTurnAsync(agent, cancellationToken).ConfigureAwait(false);
        var response = await RespondAsync(agent, messages, retryOptions, cancellationToken).ConfigureAwait(false);

        var text = response.Text ?? string.Empty;
        var tokens = (int)(response.Usage?.TotalTokenCount ?? 0);
        messages.AddRange(response.Messages);
        return (text, tokens);
    }

    /// <summary>
    /// One call to the chat client, after the caller's turn: buffered, unless someone reads the
    /// turn as it comes — a streamed run (<see cref="CrewStreamScope"/>) or a host's
    /// <see cref="ILlmDeltaSink"/>. Streamed, each text fragment is written to the run's stream as an
    /// <c>llm.delta</c> and handed to the sink as it arrives, and the updates fold into the same
    /// <see cref="ChatResponse"/> a buffered call returns: the turn's text, its tool calls, usage and
    /// cost, read by the rest of the loop unchanged. The text is the model's as it arrived — a turn
    /// the loop then retries or that ends in a tool call was streamed all the same.
    /// </summary>
    private async System.Threading.Tasks.Task<ChatResponse> RespondAsync(
        DomainAgent agent, List<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        // The run's images ride on this call alone, and not on the tools the turn may call after it.
        using var images = RunImages.OpenTurn(agent.Role.Value);
        if (!CrewStreamScope.IsOpen && _deltaSink is null)
        {
            var buffered = await _chatClient.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            NoteAnswered(images, buffered);
            return buffered;
        }

        // Read before the first update: the call's task and agent, as the token meter knows them.
        var call = LlmUsageScope.Current;
        var turn = new StreamedTurn(
            _deltaSink,
            string.IsNullOrEmpty(call.TaskId) ? null : call.TaskId,
            string.IsNullOrEmpty(call.AgentId) ? null : call.AgentId,
            OutputHold.Current);
        var updates = new List<ChatResponseUpdate>();

        // With a DLP interceptor the arguments of a call are held by index until the stream ends: a secret cut
        // between two fragments would escape a scan of each piece.
        var held = _toolCallDlp is null ? null : new ToolCallDeltaHold();

        await foreach (var update in _chatClient.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            // A fragment of a tool call the provider streams is not part of the turn: the call itself arrives whole
            // in the final update, so the fold below is the one a buffered call returns.
            if (update.RawRepresentation is ToolCallDelta fragment)
            {
                if (held is null)
                    turn.ReleaseToolCall(fragment);
                else
                    held.Add(fragment);
                continue;
            }

            updates.Add(update);
            turn.ReleaseText(update.Text);
        }

        if (held is not null)
        {
            foreach (var redacted in await held.RedactAsync(_toolCallDlp!, _logger, cancellationToken).ConfigureAwait(false))
                turn.ReleaseToolCall(redacted);
        }

        var streamed = updates.ToChatResponse();
        NoteAnswered(images, streamed);
        turn.Complete();
        return streamed;
    }

    /// <summary>An answer that is an error was not given without the images: nobody is told they were left out of it.</summary>
    private static void NoteAnswered(RunImageTurn? images, ChatResponse response)
    {
        if (images is not null && !response.Messages.Any(m => m.Contents.Any(c => c is ErrorContent)))
            images.Answered();
    }

    /// <summary>
    /// The state of one streamed turn: the turn's own sink, labelled with the task (#211) since the tasks of a parallel
    /// wave stream at once and the host keeps their output apart. While the task's output phase is guarded the deltas are
    /// held until the guardian has judged the output (<see cref="OutputHold"/>): a blocked output is never streamed nor
    /// rendered.
    /// </summary>
    private sealed class StreamedTurn(ILlmDeltaSink? deltaSink, string? taskId, string? agentRole, OutputHold? hold)
    {
        private ILlmDeltaSink? _turn;
        private bool _turnOpened;
        private bool _sank;

        public void ReleaseToolCall(ToolCallDelta fragment)
        {
            if (hold is null)
                EmitToolCall(fragment);
            else
                hold.Hold(() => EmitToolCall(fragment));
        }

        public void ReleaseText(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            if (hold is null)
                EmitText(text);
            else
                hold.Hold(() => EmitText(text));
            if (deltaSink is not null)
                _sank = true;
        }

        // The sink's turn boundary, only after a turn that rendered something: a turn that only
        // called tools leaves the console as it was.
        public void Complete()
        {
            if (!_sank)
                return;

            if (hold is null)
                Turn()!.OnTurnCompleted();
            else
                hold.Hold(() => Turn()!.OnTurnCompleted());
        }

        private ILlmDeltaSink? Turn()
        {
            if (!_turnOpened)
            {
                _turn = deltaSink?.BeginTurn(taskId);
                _turnOpened = true;
            }

            return _turn;
        }

        private void EmitToolCall(ToolCallDelta fragment)
        {
            CrewStreamScope.Write(new CrewExecutionEvent
            {
                Kind = RunEventKinds.LlmDelta,
                TaskId = taskId,
                AgentRole = agentRole,
                ToolCall = fragment,
            });
            Turn()?.OnToolCallDelta(fragment);
        }

        private void EmitText(string text)
        {
            CrewStreamScope.Write(new CrewExecutionEvent
            {
                Kind = RunEventKinds.LlmDelta,
                TaskId = taskId,
                AgentRole = agentRole,
                Text = text,
            });
            Turn()?.OnDelta(text);
        }
    }
}
