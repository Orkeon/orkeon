using DomainAgent = Orkeon.Domain.Agent.Agent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orkeon.Application.Constants.Orchestration;
using Orkeon.Application.Interfaces.Security;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Domain.Constants.Agent;
using Orkeon.Domain.Tools;

namespace Orkeon.Application.Crew.Execution;

/// <summary>
/// Multi-turn execution loop using native structured tool calling via
/// <see cref="Domain.SharedKernel.ILlmProvider"/> and <see cref="Interfaces.LLM.IToolCallingStrategy"/>.
/// Extracted verbatim from <see cref="ExecutionOrchestrator"/> (R4.1). Falls back to
/// returning plain text when the LLM response contains no tool calls.
/// </summary>
internal sealed class NativeToolCallingAgentLoop
{
    /// <summary>The optional diagnostics and limits of the loop.</summary>
    /// <param name="VerboseLogger">The logger of the verbose trace, or <c>null</c>.</param>
    /// <param name="Limits">The tool result limits, or <c>null</c> for the defaults.</param>
    /// <param name="Compaction">The loop's conversation compaction (#432), or <c>null</c> for the 40-message trim alone.</param>
    internal sealed record NativeToolCallingLoopOptions(
        ILogger? VerboseLogger = null,
        IOptions<ToolResultLimitsOptions>? Limits = null,
        Compaction.ContextCompaction? Compaction = null);

    private readonly ILogger _logger;
    private readonly ILogger? _verboseLogger;
    private readonly Domain.SharedKernel.ILlmProvider _fullProvider;
    private readonly Interfaces.LLM.IToolCallingStrategy _toolCallingStrategy;
    private readonly IEnumerable<Domain.Tools.IBaseTool>? _registeredTools;
    private readonly LlmCallGate _llmGate;
    private readonly IToolInvocationPipeline _toolInvocation;
    private readonly int _maxParallelToolCalls;
    private readonly Compaction.ContextCompaction? _compaction;

    internal NativeToolCallingAgentLoop(
        ILogger logger,
        Domain.SharedKernel.ILlmProvider fullProvider,
        Interfaces.LLM.IToolCallingStrategy toolCallingStrategy,
        IEnumerable<Domain.Tools.IBaseTool>? registeredTools,
        LlmCallGate llmGate,
        IToolInvocationPipeline toolInvocation,
        NativeToolCallingLoopOptions? options = null)
    {
        _maxParallelToolCalls = (options?.Limits?.Value ?? new ToolResultLimitsOptions()).MaxParallelToolCalls;
        _logger = logger;
        _verboseLogger = options?.VerboseLogger;
        _fullProvider = fullProvider;
        _toolCallingStrategy = toolCallingStrategy;
        _registeredTools = registeredTools;
        _llmGate = llmGate;
        _toolInvocation = toolInvocation;
        _compaction = options?.Compaction;
    }

    /// <summary>
    /// Multi-turn execution loop using native structured tool calling.
    /// Returns an <see cref="AgentLoopResult"/> with structured exit reason.
    /// </summary>
    internal async System.Threading.Tasks.Task<AgentLoopResult> ExecuteAsync(
        ExecutionInvocationContext invocation,
        CancellationToken cancellationToken)
    {
        var agent = invocation.Agent;
        var task = invocation.Task;
        var toolsUsed = invocation.ToolsUsed;
        var sw = invocation.Stopwatch;
        // The number of turns is the agent's, set nowhere else (GAP-38): Agent.Create refuses zero.
        var maxIter = agent.MaxIterations;
        var parser = _toolCallingStrategy.Parser;

        var availableTools = ResolveNativeTools(agent, task);
        // An agent without a config names no model: the provider runs the call on its own (GAP-18).
        var baseConfigForCascade = agent.LlmConfig ?? Domain.SharedKernel.ValueObjects.LlmConfig.OnProfile();
        var nativeConfig = BuildNativeLlmConfig(invocation.SystemPrompt, availableTools, baseConfigForCascade);
        var config = TaskThinkingScope.Resolve(
            baseConfig: nativeConfig,
            taskOverride: task.LlmOverride);
        var messages = new List<Domain.SharedKernel.ValueObjects.LlmMessage>
        {
            Domain.SharedKernel.ValueObjects.LlmMessage.System(invocation.SystemPrompt),
            Domain.SharedKernel.ValueObjects.LlmMessage.User(invocation.UserPrompt)
        };

        // Circuit breaker state
        string? lastErrorMessage = null;
        int consecutiveIdenticalErrors = 0;

        // The conversation's compaction (#432): null when it is off, and the loop trims as it always has.
        var compactor = _compaction?.Begin(agent, task.Id, config, maxOutputTokens: null,
            Compaction.ContextCompaction.OverProvider(_fullProvider, config, _llmGate, agent), _llmGate);
        var view = compactor is null ? null : new Compaction.LlmConversationView(messages, Compaction.ReadToolChecks.Over(availableTools.Values));
        // The native loop reports no token of its turns; a summary's are the task's (#432).
        int Spent() => compactor?.SpentTokens ?? 0;

        for (int iteration = 0; iteration < maxIter; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await BeforeCallAsync(compactor, view, cancellationToken).ConfigureAwait(false);

            var response = await ChatTurnAsync(agent, messages, config, cancellationToken).ConfigureAwait(false);

            compactor?.Observe(response.PromptTokens, view!);

            sw.Stop();
            var turnLogger = ExecutionLog.TurnLogger(_logger, _verboseLogger, agent);
            ExecutionLog.LogLlmResponse(turnLogger, agent.Role, sw.ElapsedMilliseconds, response.Content);

            // A failed call — the provider's refusal, an elapsed timeout — is not an answer to
            // judge: the task fails with the provider's own reason, and nothing is retried (LLM-11).
            if (response.Error is { } callFailure)
            {
                ExecutionLog.LogLlmCallFailed(_logger, agent.Role, iteration + 1, task.Id, callFailure);
                return new AgentLoopResult(string.Empty, Spent(), AgentExitReason.LlmCallFailed,
                    IterationsUsed: iteration + 1, LastError: callFailure);
            }

            // The provider got this answer only by sending no thinking: the history drops its own too (#498).
            Domain.SharedKernel.ValueObjects.LlmThinkingBinding.ApplyRecovery(response, messages);

            // Check for tool calls in the response
            if (string.IsNullOrEmpty(response.RawResponseBody))
            {
                // No raw body means no native tool calling support — return text
                return FinalAnswer(agent, task, response.Content, iteration, Spent());
            }

            using var doc = System.Text.Json.JsonDocument.Parse(response.RawResponseBody);
            var parsedCalls = parser.ParseToolCalls(doc.RootElement);

            if (parsedCalls.Count == 0)
            {
                // No tool calls — this is the final text answer
                return FinalAnswer(agent, task, response.Content, iteration, Spent());
            }

            AppendAssistantToolCallMessage(messages, response, doc.RootElement);
            // The pruning stage reads each result's call from the view (#434).
            NoteToolCalls(view, parsedCalls);

            // Execute each tool call
            ExecutionLog.LogLegacyToolCallsDetected(turnLogger, agent.Role, iteration + 1, parsedCalls.Count);
            await RunToolCallsAsync(parsedCalls, availableTools, agent, task, messages, toolsUsed, cancellationToken).ConfigureAwait(false);

            // Circuit breaker check after tool execution
            var newError = ConversationPolicy.ExtractLastToolError((IReadOnlyList<Domain.SharedKernel.ValueObjects.LlmMessage>)messages);
            if (ConversationPolicy.EvaluateCircuitBreaker(newError, ref lastErrorMessage, ref consecutiveIdenticalErrors))
            {
                ExecutionLog.LogCircuitBreakerTripped(_logger, agent.Role, consecutiveIdenticalErrors, newError!);
                return ConversationPolicy.BuildCircuitBreakerResult(
                    consecutiveIdenticalErrors, newError!, totalTokensUsed: Spent(), iteration,
                    ConversationPolicy.ExtractLastAssistantText(messages));
            }
            // With compaction on, the token measure replaces the message count; the trim is its fallback (#432).
            // A trim rewrites the conversation: the next estimate counts it again.
            TrimHistory(compactor, messages);
            sw.Restart();
        }

        ExecutionLog.LogMaxIterationsReached(_logger, maxIter, task.Id);
        return new AgentLoopResult(
            PromptDefaults.MaxIterationsMessage,
            Spent(),
            AgentExitReason.MaxIterationsReached,
            IterationsUsed: maxIter,
            LastError: "Agent did not produce a final answer within the allowed iterations");
    }

    /// <summary>
    /// One chat call, after its turn in the agent's and the crew's windows (GAP-38), nothing held past it; the run's
    /// images of the turn are marked answered when the call did not fail.
    /// </summary>
    private static async System.Threading.Tasks.Task BeforeCallAsync(
        Compaction.ContextCompactor? compactor,
        Compaction.LlmConversationView? view,
        CancellationToken cancellationToken)
    {
        if (compactor is not null)
            await compactor.BeforeCallAsync(view!, cancellationToken).ConfigureAwait(false);
    }

    private static void NoteToolCalls(
        Compaction.LlmConversationView? view,
        IReadOnlyList<Orkeon.Application.Interfaces.LLM.ParsedToolCall> parsedCalls)
    {
        if (view is null)
            return;
        foreach (var call in parsedCalls)
            view.NoteToolCall(call.Id, call.ToolName, call.Arguments);
    }

    private static void TrimHistory(
        Compaction.ContextCompactor? compactor,
        List<Domain.SharedKernel.ValueObjects.LlmMessage> messages)
    {
        if (compactor is not { ReplacesTrim: true }
            && ConversationPolicy.TrimConversationHistory(messages, AgentDefaults.MaxContextMessages))
            compactor?.Rewritten();
    }

    private async System.Threading.Tasks.Task<Domain.SharedKernel.ValueObjects.LlmResponse> ChatTurnAsync(
        DomainAgent agent,
        List<Domain.SharedKernel.ValueObjects.LlmMessage> messages,
        Domain.SharedKernel.ValueObjects.LlmConfig config,
        CancellationToken cancellationToken)
    {
        await _llmGate.WaitTurnAsync(agent, cancellationToken).ConfigureAwait(false);
        using var images = RunImages.OpenTurn(agent.Role.Value);
        var response = await _fullProvider.ChatAsync(messages.ToArray(), config, cancellationToken).ConfigureAwait(false);
        if (response.Error is null)
            images?.Answered();
        return response;
    }

    /// <summary>
    /// Runs the calls of one turn (the parallel-safe reads together, the rest in order) and appends each result
    /// message and tool usage in call order.
    /// </summary>
    private async System.Threading.Tasks.Task RunToolCallsAsync(
        IReadOnlyList<Interfaces.LLM.ParsedToolCall> parsedCalls,
        Dictionary<string, Domain.Tools.IBaseTool> availableTools,
        DomainAgent agent,
        Domain.Task.CrewTask task,
        List<Domain.SharedKernel.ValueObjects.LlmMessage> messages,
        List<Domain.Tools.ToolUsage> toolsUsed,
        CancellationToken cancellationToken)
    {
        var outcomes = await ToolCallScheduler.RunAsync(
            parsedCalls,
            call => IsParallelRead(availableTools, call),
            (call, ct) => ExecuteNativeToolCallAsync(call, availableTools, agent, task, ct),
            _maxParallelToolCalls,
            cancellationToken).ConfigureAwait(false);
        foreach (var outcome in outcomes)
        {
            messages.Add(outcome.Message);
            if (outcome.Usage is not null) toolsUsed.Add(outcome.Usage);
        }
    }

    private static bool IsParallelRead(Dictionary<string, Domain.Tools.IBaseTool> availableTools, Interfaces.LLM.ParsedToolCall call) =>
        availableTools.TryGetValue(call.ToolName, out var tool) && ToolCallScheduler.IsParallelRead(tool.Name, tool.Access);

    /// <summary>
    /// The loop's final answer — or, when the model answered with nothing, the
    /// <see cref="AgentExitReason.EmptyFinalAnswer"/> failure: an empty text used to exit
    /// Completed here and the task went green with no deliverable.
    /// </summary>
    private AgentLoopResult FinalAnswer(DomainAgent agent, Domain.Task.CrewTask task, string text, int iteration, int tokensUsed)
    {
        if (!string.IsNullOrWhiteSpace(text))
            return new AgentLoopResult(text, tokensUsed, AgentExitReason.Completed, IterationsUsed: iteration + 1);

        ExecutionLog.LogEmptyFinalAnswer(_logger, agent.Role, task.Id);
        return new AgentLoopResult(string.Empty, tokensUsed,
            AgentExitReason.EmptyFinalAnswer, IterationsUsed: iteration + 1,
            LastError: FinalAnswerPolicy.EmptyFinalAnswerReason);
    }

    /// <summary>
    /// The task's toolbelt (<see cref="TaskToolbelt"/>: agent + task tools + <c>human_input</c>),
    /// keyed by tool name for native tool calling.
    /// </summary>
    private Dictionary<string, Domain.Tools.IBaseTool> ResolveNativeTools(DomainAgent agent, Domain.Task.CrewTask task)
        => TaskToolbelt.Compose(agent, task, _registeredTools)
            .ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds an <see cref="Domain.SharedKernel.ValueObjects.LlmConfig"/> seeded from the agent's
    /// base config (preserving its model, ResponseFormat, Thinking, etc.) and populated with
    /// the available tool schemas for the current turn.
    /// </summary>
    private static Domain.SharedKernel.ValueObjects.LlmConfig BuildNativeLlmConfig(
        string systemPrompt,
        Dictionary<string, Domain.Tools.IBaseTool> availableTools,
        Domain.SharedKernel.ValueObjects.LlmConfig agentBaseConfig)
    {
        var toolSchemas = availableTools.Values.Select(t => t.Schema).ToList();
        return agentBaseConfig with
        {
            SystemMessage = systemPrompt,
            Tools = toolSchemas.Count > 0 ? toolSchemas : null,
            ToolMode = Domain.Tools.Protocol.ToolCallMode.Auto
        };
    }

    /// <summary>
    /// Appends the assistant message carrying the response's raw tool calls
    /// (<see cref="NativeToolCallTranscript.AssistantTurn"/>) so the conversation history can be
    /// replayed to the provider.
    /// </summary>
    private static void AppendAssistantToolCallMessage(
        List<Domain.SharedKernel.ValueObjects.LlmMessage> messages,
        Domain.SharedKernel.ValueObjects.LlmResponse response,
        System.Text.Json.JsonElement root)
        => messages.Add(NativeToolCallTranscript.AssistantTurn(response, root));

    /// <summary>
    /// Executes a single native tool call (parsed by <see cref="Interfaces.LLM.IToolCallParser"/>)
    /// and returns the tool result (or error) message with its usage, for the caller to append in call order.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Tool-execution fault barrier: any tool failure is recorded as a failed ToolUsage and returned to the LLM as a tool error message so one tool cannot crash the native tool-calling loop.")]
    private async System.Threading.Tasks.Task<ToolCallOutcome<Domain.SharedKernel.ValueObjects.LlmMessage>> ExecuteNativeToolCallAsync(
        Interfaces.LLM.ParsedToolCall call,
        Dictionary<string, Domain.Tools.IBaseTool> availableTools,
        DomainAgent agent,
        Domain.Task.CrewTask task,
        CancellationToken cancellationToken)
    {
        if (!availableTools.TryGetValue(call.ToolName, out var tool))
        {
            ExecutionLog.LogUnknownToolRequested(_logger, call.ToolName);
            return new(new Domain.SharedKernel.ValueObjects.LlmMessage
            {
                Role = "tool",
                Content = $"Error: Unknown tool: {call.ToolName}",
                ToolCallId = call.Id
            }, null);
        }

        var toolStartTime = DateTime.UtcNow;
        try
        {
            var outcome = await _toolInvocation.InvokeAsync(
                new ToolInvocation(tool, call.Arguments, ChatToolDispatcher.CallerOf(agent, task)), cancellationToken).ConfigureAwait(false);
            var toolDuration = DateTime.UtcNow - toolStartTime;
            if (outcome.Blocked)
            {
                return new(new Domain.SharedKernel.ValueObjects.LlmMessage
                {
                    Role = "tool",
                    Content = outcome.ConversationText,
                    ToolCallId = call.Id
                }, Domain.Tools.ToolUsage.CreateFailure(
                    new ToolCallIdentity(call.Id, call.ToolName, agent.Id.ToString(), task.Id.ToString()),
                    toolDuration, outcome.ConversationText));
            }

            var toolResponse = outcome.Response!;
            var resultText = outcome.RawText;
            var contextResultText = outcome.ConversationText;

            var turnLogger = ExecutionLog.TurnLogger(_logger, _verboseLogger, agent);
            if (turnLogger.IsEnabled(LogLevel.Information))
            {
                var truncatedResult = ToolCallFormatting.Truncate(resultText, LoggingDefaults.MaxToolResultLogLength);
                ExecutionLog.LogLegacyToolResult(turnLogger, call.ToolName, toolDuration.TotalMilliseconds,
                    toolResponse.Success ? "OK" : "FAIL",
                    truncatedResult);
            }

            return new(new Domain.SharedKernel.ValueObjects.LlmMessage
            {
                Role = "tool",
                Content = contextResultText,
                ToolCallId = call.Id
            }, Domain.Tools.ToolUsage.CreateSuccess(
                new ToolCallIdentity(call.Id, call.ToolName, agent.Id.ToString(), task.Id.ToString()),
                toolDuration,
                Domain.Memory.ValueObjects.ToolUsageMetadata.CreateBuilder()
                    .AddInput(System.Text.Json.JsonSerializer.Serialize(call.Arguments))
                    .AddOutput(resultText)
                    .Build()));
        }
        catch (Exception ex)
        {
            var toolDuration = DateTime.UtcNow - toolStartTime;
            ExecutionLog.LogNativeToolExecutionFailed(_logger, ex, call.ToolName);

            return new(new Domain.SharedKernel.ValueObjects.LlmMessage
            {
                Role = "tool",
                Content = $"Error: {ex.Message}",
                ToolCallId = call.Id
            }, Domain.Tools.ToolUsage.CreateFailure(
                new ToolCallIdentity(call.Id, call.ToolName, agent.Id.ToString(), task.Id.ToString()),
                toolDuration, ex.Message));
        }
    }
}
