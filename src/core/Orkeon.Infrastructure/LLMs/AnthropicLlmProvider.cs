using Orkeon.Constants.Llm;
using Microsoft.Extensions.Logging;
using Polly;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Orkeon.Application.Interfaces.LLM;
using Orkeon.Domain.Constants.Llm;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Infrastructure.Constants.Llm;
using Orkeon.Infrastructure.LLMs.Base;
using Orkeon.Infrastructure.LLMs.Capabilities;
using Orkeon.Infrastructure.LLMs.Converters;
using Orkeon.Infrastructure.LLMs.ToolCalling;

namespace Orkeon.Infrastructure.LLMs;

/// <summary>
/// Anthropic Claude LLM provider implementation using the Messages API.
/// </summary>
public partial class AnthropicLlmProvider : HttpLlmProviderBase
{
    internal const string DefaultBaseUrl = LlmEndpoints.Anthropic;

    /// <summary>
    /// Anthropic Messages API version sent via the "anthropic-version" header.
    /// See https://docs.anthropic.com/en/api/versioning for available versions.
    /// </summary>
    private const string ApiVersion = HttpDefaults.AnthropicApiVersion;

    private readonly IToolCallingStrategy? _toolCallingStrategy;

    /// <inheritdoc />
    public override string Name => "anthropic";

    /// <inheritdoc />
    protected override string DefaultModel => LlmProviderDefaultModels.Anthropic;

    /// <summary>
    /// Claude constrains output through <c>output_config.format</c> (schema included), takes
    /// an adaptive thinking block with an effort level, sees images, and is the one provider
    /// whose prompt cache must be requested explicitly with <c>cache_control</c> breakpoints.
    /// </summary>
    protected override LlmProviderCapabilities DeclaredCapabilities { get; } = new()
    {
        ResponseFormat = ResponseFormatSupport.JsonSchema,
        Thinking = ThinkingSupport.Toggle,
        EffortLevels = LlmThinkingConfig.Levels,
        Vision = true,
        ExplicitPromptCaching = true,
    };

    /// <summary>
    /// The Messages API is Anthropic's own wire format: no llama.cpp server stands in for it,
    /// so <c>Llm:Grammar</c> cannot give it a <c>grammar</c> field.
    /// </summary>
    protected override bool CanCarryGrammar => false;

    /// <summary>Initializes a new instance of <see cref="AnthropicLlmProvider"/>.</summary>
    /// <param name="config">The LLM configuration.</param>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">Optional logger.</param>
    public AnthropicLlmProvider(
        LlmConfig config,
        IHttpClientFactory httpClientFactory,
        ILogger<AnthropicLlmProvider>? logger = null)
        : base(config, httpClientFactory, logger)
    {
        _toolCallingStrategy = AnthropicToolCallingStrategy.Default;
    }

    /// <summary>
    /// Constructor overload that accepts an optional resilience policy for testing.
    /// </summary>
    public AnthropicLlmProvider(
        LlmConfig config,
        IHttpClientFactory httpClientFactory,
        IAsyncPolicy<HttpResponseMessage>? resiliencePolicy,
        ILogger<AnthropicLlmProvider>? logger = null)
        : base(config, httpClientFactory, resiliencePolicy, logger)
    {
        _toolCallingStrategy = AnthropicToolCallingStrategy.Default;
    }

    /// <summary>
    /// Constructor overload that accepts an optional tool calling strategy. When provided
    /// and the effective config carries <see cref="LlmConfig.Tools"/>, the strategy's
    /// formatter injects the Anthropic-shaped <c>tools</c>/<c>tool_choice</c> keys into the
    /// request payload, and the raw response body is preserved for downstream tool-call
    /// parsing.
    /// </summary>
    public AnthropicLlmProvider(
        LlmConfig config,
        IHttpClientFactory httpClientFactory,
        IToolCallingStrategy? toolCallingStrategy,
        ILogger<AnthropicLlmProvider>? logger = null)
        : base(config, httpClientFactory, logger)
    {
        _toolCallingStrategy = toolCallingStrategy;
    }

    /// <summary>
    /// Constructor overload that accepts both a resilience policy and a tool calling strategy;
    /// <see langword="null"/> for the strategy sends no <c>tools</c>, leaving the text protocol in charge.
    /// </summary>
    public AnthropicLlmProvider(
        LlmConfig config,
        IHttpClientFactory httpClientFactory,
        IAsyncPolicy<HttpResponseMessage>? resiliencePolicy,
        IToolCallingStrategy? toolCallingStrategy,
        ILogger<AnthropicLlmProvider>? logger = null)
        : base(config, httpClientFactory, resiliencePolicy, logger)
    {
        _toolCallingStrategy = toolCallingStrategy;
    }

    /// <inheritdoc />
    protected override void ConfigureHttpClient(HttpClient client, LlmConfig config)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(config);
        // Anthropic uses x-api-key header instead of Bearer token
        client.DefaultRequestHeaders.Authorization = null;

        if (!string.IsNullOrEmpty(config.ApiKey))
        {
            client.DefaultRequestHeaders.Add(HttpDefaults.AnthropicApiKeyHeader, config.ApiKey);
        }

        client.DefaultRequestHeaders.Add(HttpDefaults.AnthropicVersionHeader, ApiVersion);

        // Identity-linked API keys are workspace-scoped: the API refuses every request that
        // does not name the workspace it acts in (measured live, 2026-08-30). Classic keys
        // carry no workspace, so the header only travels when the configuration names one.
        if (!string.IsNullOrWhiteSpace(config.WorkspaceId))
        {
            client.DefaultRequestHeaders.Add(HttpDefaults.AnthropicWorkspaceIdHeader, config.WorkspaceId);
        }
    }

    /// <inheritdoc />
    public override async Task<LlmResponse> GenerateAsync(
        string prompt,
        LlmConfig? config = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveConfig = EffectiveConfig(config);

        if (string.IsNullOrEmpty(effectiveConfig.ApiKey))
        {
            return new LlmResponse
            {
                Content = "",
                Metadata = LlmResponseMetadata.CreateBuilder()
                    .AddProvider(Name)
                    .AddError("Anthropic API key is required")
                    .Build()
                    .ToDictionary()
            };
        }

        try
        {
            var baseUrl = (effectiveConfig.BaseUrl is null
                    ? DefaultBaseUrl
                    : effectiveConfig.BaseUrl.ToString()).TrimEnd('/');
            var endpoint = new Uri($"{baseUrl}/v1/messages");

            // Build messages array - extract system message if present
            // Prefer typed SystemMessage property, fall back to CustomParameters
            string? systemMessage = effectiveConfig.SystemMessage;
            var messages = new List<object>();

            if (string.IsNullOrWhiteSpace(systemMessage) &&
                effectiveConfig.CustomParameters != null &&
                effectiveConfig.CustomParameters.TryGetValue("system_message", out var systemObj) &&
                systemObj is string sysMsg &&
                !string.IsNullOrWhiteSpace(sysMsg))
            {
                systemMessage = sysMsg;
            }

            messages.Add(Message(LlmRoles.User, prompt));

            var requestPayload = BuildRequestPayload(effectiveConfig, messages, systemMessage, out var refusal);
            if (refusal is not null)
                return RefuseRequest(refusal);
            var json = JsonSerializer.Serialize(requestPayload, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, HttpDefaults.JsonContentType);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            using var response = await ExecuteHttpRequestAsync(request, effectiveConfig, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = Security.LogSanitizer.SanitizeVendorError(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                LogApiError(response.StatusCode, error);
                return new LlmResponse
                {
                    Content = "",
                    Metadata = LlmResponseMetadata.CreateBuilder()
                        .AddProvider(Name)
                        .AddError($"Anthropic API error: {response.StatusCode} - {error}{Orkeon.Infrastructure.LLMs.Profiles.LlmFailureClassifier.BalanceExhaustedHint(response.StatusCode, error)}")
                        .AddErrorType("APIError")
                        .Build()
                        .ToDictionary()
                };
            }

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseResponse(responseJson, effectiveConfig);
        }
        catch (OperationCanceledException ex)
        {
            LogApiCallFailed(ex);
            return BuildErrorResponse(DescribeCallFailure("Anthropic", ex, effectiveConfig), ex.GetType().Name);
        }
        catch (HttpRequestException ex)
        {
            LogApiCallFailed(ex);
            return new LlmResponse
            {
                Content = "",
                Metadata = LlmResponseMetadata.CreateBuilder()
                    .AddProvider(Name)
                    .AddError($"Anthropic API call failed: {ex.Message}")
                    .AddErrorType(nameof(HttpRequestException))
                    .Build()
                    .ToDictionary()
            };
        }
        catch (KeyNotFoundException ex)
        {
            LogApiCallFailed(ex);
            return new LlmResponse
            {
                Content = "",
                Metadata = LlmResponseMetadata.CreateBuilder()
                    .AddProvider(Name)
                    .AddError($"Anthropic response parsing failed: {ex.Message}")
                    .AddErrorType(nameof(KeyNotFoundException))
                    .Build()
                    .ToDictionary()
            };
        }
        catch (JsonException ex)
        {
            LogApiCallFailed(ex);
            return new LlmResponse
            {
                Content = "",
                Metadata = LlmResponseMetadata.CreateBuilder()
                    .AddProvider(Name)
                    .AddError($"Anthropic response parsing failed: {ex.Message}")
                    .AddErrorType(nameof(JsonException))
                    .Build()
                    .ToDictionary()
            };
        }
    }

    /// <inheritdoc />
    public override async Task<LlmResponse> ChatAsync(
        LlmMessage[] messages,
        LlmConfig? config = null,
        CancellationToken cancellationToken = default)
    {
        if (messages == null || messages.Length == 0)
        {
            return await GenerateAsync(string.Empty, config, cancellationToken).ConfigureAwait(false);
        }

        var effectiveConfig = EffectiveConfig(config);

        if (string.IsNullOrEmpty(effectiveConfig.ApiKey))
        {
            return BuildApiKeyMissingResponse();
        }

        try
        {
            return await SendChatRequestAsync(messages, effectiveConfig, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            LogApiCallFailed(ex);
            return BuildErrorResponse(DescribeCallFailure("Anthropic", ex, effectiveConfig), ex.GetType().Name);
        }
        catch (HttpRequestException ex)
        {
            LogApiCallFailed(ex);
            return BuildErrorResponse($"Anthropic API call failed: {ex.Message}", nameof(HttpRequestException));
        }
        catch (KeyNotFoundException ex)
        {
            LogApiCallFailed(ex);
            return BuildErrorResponse($"Anthropic response parsing failed: {ex.Message}", nameof(KeyNotFoundException));
        }
        catch (JsonException ex)
        {
            LogApiCallFailed(ex);
            return BuildErrorResponse($"Anthropic response parsing failed: {ex.Message}", nameof(JsonException));
        }
    }

    private async Task<LlmResponse> SendChatRequestAsync(
        LlmMessage[] messages, LlmConfig effectiveConfig, CancellationToken cancellationToken)
    {
        var baseUrl = (effectiveConfig.BaseUrl is null
                ? DefaultBaseUrl
                : effectiveConfig.BaseUrl.ToString()).TrimEnd('/');
        var endpoint = new Uri($"{baseUrl}/v1/messages");

        // At most two sends: the second only after the API refused the thinking replayed (#498).
        var thinkingDropped = false;
        while (true)
        {
            var (conversationMessages, systemMessage) = SeparateSystemMessages(messages, effectiveConfig);

            var requestPayload = BuildRequestPayload(effectiveConfig, conversationMessages, systemMessage, out var refusal);
            if (refusal is not null)
                return RefuseRequest(refusal);
            var json = JsonSerializer.Serialize(requestPayload, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, HttpDefaults.JsonContentType);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            using var response = await ExecuteHttpRequestAsync(request, effectiveConfig, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!thinkingDropped && ShouldResendWithoutThinking(response.StatusCode, raw, messages))
                {
                    thinkingDropped = true;
                    messages = LlmThinkingBinding.WithoutThinking(messages);
                    continue;
                }
                var error = Security.LogSanitizer.SanitizeVendorError(raw);
                LogApiError(response.StatusCode, error);
                return BuildErrorResponse($"Anthropic API error: {response.StatusCode} - {error}{Orkeon.Infrastructure.LLMs.Profiles.LlmFailureClassifier.BalanceExhaustedHint(response.StatusCode, error)}", "APIError");
            }

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = ParseResponse(responseJson, effectiveConfig);
            return thinkingDropped ? WithThinkingDropped(parsed) : parsed;
        }
    }

    /// <summary>
    /// <paramref name="response"/> marked with <see cref="LlmResponseMetadataKeys.ThinkingDropped"/>: it was obtained
    /// without the thinking the caller's history holds, so the caller drops that thinking too (#498).
    /// </summary>
    private static LlmResponse WithThinkingDropped(LlmResponse response)
    {
        var metadata = new Dictionary<string, object>(response.Metadata, StringComparer.Ordinal)
        {
            [LlmResponseMetadataKeys.ThinkingDropped] = true,
        };
        return response with { Metadata = metadata };
    }

    /// <summary>
    /// The words by which the Messages API says a replayed thinking block failed its prefix check: the documented
    /// way to recognise that 400, which carries no error code of its own.
    /// </summary>
    internal const string ThinkingBoundElsewhereMarker = "bound to a different conversation";

    /// <summary>
    /// True when <paramref name="status"/> and <paramref name="body"/> are the API's refusal of a thinking block
    /// whose prefix changed (#498) and <paramref name="messages"/> sent some: the request is sent once more without
    /// any thinking block, since sending it again unchanged cannot pass. Logs the structured warning.
    /// </summary>
    private bool ShouldResendWithoutThinking(System.Net.HttpStatusCode status, string body, LlmMessage[] messages)
    {
        if (status != System.Net.HttpStatusCode.BadRequest
            || !IsThinkingBoundElsewhere(body)
            || !LlmThinkingBinding.HasThinking(messages))
            return false;
        LogThinkingBoundElsewhere(messages.Count(m => !string.IsNullOrEmpty(m.RawThinkingBlocks)));
        return true;
    }

    /// <summary>
    /// True when <paramref name="body"/> is the Messages API error <c>{"type":"error","error":{"type":
    /// "invalid_request_error","message":"... bound to a different conversation ..."}}</c>: the documented error type
    /// of every 400, and the one phrase of its message the documentation says to match.
    /// </summary>
    internal static bool IsThinkingBoundElsewhere(string body)
    {
        if (string.IsNullOrEmpty(body) || !body.Contains(ThinkingBoundElsewhereMarker, StringComparison.Ordinal))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "invalid_request_error"
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && message.GetString()!.Contains(ThinkingBoundElsewhereMarker, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static (List<object> ConversationMessages, string? SystemMessage) SeparateSystemMessages(
        LlmMessage[] messages, LlmConfig effectiveConfig)
    {
        string? systemMessage = null;
        var conversationMessages = new List<object>();
        var knownToolUseIds = CollectKnownToolUseIds(messages);

        for (int i = 0; i < messages.Length; i++)
        {
            var msg = messages[i];

            if (LlmRoles.IsSystem(msg.Role))
                AddSystemOrUserMessage(msg, ref systemMessage, conversationMessages);
            else if (LlmRoles.IsAssistant(msg.Role) && !string.IsNullOrEmpty(msg.RawToolCalls))
                AddAssistantWithToolCalls(msg, conversationMessages);
            else if (LlmRoles.IsTool(msg.Role) && !string.IsNullOrEmpty(msg.ToolCallId))
                AddToolResultMessages(messages, ref i, knownToolUseIds, conversationMessages);
            else
                conversationMessages.Add(BuildSimpleMessage(msg));
        }

        systemMessage = ResolveSystemMessageFallback(systemMessage, effectiveConfig);

        if (conversationMessages.Count == 0)
            conversationMessages.Add(Message(LlmRoles.User, ""));

        return (conversationMessages, systemMessage);
    }

    private static HashSet<string> CollectKnownToolUseIds(LlmMessage[] messages)
    {
        var knownIds = new HashSet<string>();
        foreach (var m in messages)
        {
            if (!LlmRoles.IsAssistant(m.Role) || string.IsNullOrEmpty(m.RawToolCalls))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(m.RawToolCalls);
                foreach (var tc in doc.RootElement.EnumerateArray())
                {
                    if (tc.TryGetProperty("id", out var idProp))
                        knownIds.Add(idProp.GetString() ?? "");
                }
            }
            catch (JsonException) { /* malformed — skip */ }
        }
        return knownIds;
    }

    private static void AddSystemOrUserMessage(
        LlmMessage msg, ref string? systemMessage, List<object> conversationMessages)
    {
        if (systemMessage == null)
            systemMessage = msg.Content;
        else
            conversationMessages.Add(Message(LlmRoles.User, msg.Content));
    }

    /// <summary>
    /// Builds a plain user/assistant message. When the message carries multi-modal content
    /// with non-text parts (vision, R3.9), the content becomes an array of Anthropic content
    /// blocks (<c>text</c> + <c>image</c> with base64/url source) composed by
    /// <see cref="ContentConverter.ToAnthropicContentBlocks"/>; otherwise the historical
    /// plain-string content is emitted.
    /// </summary>
    private static Dictionary<string, object?> BuildSimpleMessage(LlmMessage msg) =>
        msg.MultiModalContent is { } content && content.Parts.Count > 0 && !content.IsTextOnly
            ? Message(msg.Role, ContentConverter.ToAnthropicContentBlocks(content).Select(AsBlock).ToList<object>())
            : Message(msg.Role, msg.Content);

    /// <summary>
    /// One Messages API message as a mutable dictionary, so <see cref="MarkConversationAsCacheable"/>
    /// can give its content a <c>cache_control</c> breakpoint (#490).
    /// </summary>
    private static Dictionary<string, object?> Message(string role, object? content) =>
        new() { ["role"] = role, ["content"] = content };

    /// <summary>A <c>text</c> content block, as a dictionary that can carry a breakpoint.</summary>
    private static Dictionary<string, object?> TextBlock(string text) =>
        new() { ["type"] = "text", ["text"] = text };

    /// <summary>
    /// A content block the converter composed, copied into a dictionary of its top-level members so
    /// it can carry a breakpoint; its nested values are kept as they are.
    /// </summary>
    private static object AsBlock(object block)
    {
        if (block is IDictionary<string, object?> or JsonElement)
            return block;
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in block.GetType().GetProperties())
            dictionary[property.Name] = property.GetValue(block);
        return dictionary;
    }

    private static void AddAssistantWithToolCalls(LlmMessage msg, List<object> conversationMessages)
    {
        var toolUses = new List<Dictionary<string, object?>>();
        using (var toolCallsDoc = JsonDocument.Parse(msg.RawToolCalls!))
        {
            var index = 0;
            foreach (var tc in toolCallsDoc.RootElement.EnumerateArray())
                toolUses.Add(ToToolUseBlock(tc, index++));
        }

        // Signed thinking blocks go back unchanged, in received order, before tool_use. When the turn came in another
        // order, the array holds every block as received (NativeToolCallTranscript): its text blocks are the turn's
        // text and each tool_use placeholder takes the call of its id, since a block moved before or after a thinking
        // block changes that block's prefix and fails the prefix check (#498).
        var blocks = new List<object>();
        var textReplayed = false;
        int? firstToolUse = null;
        if (!string.IsNullOrEmpty(msg.RawThinkingBlocks))
            firstToolUse = ReplayThinkingBlocks(msg.RawThinkingBlocks, toolUses, blocks, out textReplayed);

        if (!textReplayed && !string.IsNullOrEmpty(msg.Content))
            blocks.Insert(firstToolUse ?? blocks.Count, TextBlock(msg.Content));

        blocks.AddRange(toolUses);
        conversationMessages.Add(Message(LlmRoles.Assistant, blocks));
    }

    /// <summary>
    /// Replays the received thinking blocks into <paramref name="blocks"/>, in order: a <c>tool_use</c> placeholder
    /// takes the call of its id out of <paramref name="toolUses"/>, any other block is cloned. Returns the index of
    /// the first <c>tool_use</c> placed, if any; <paramref name="textReplayed"/> tells whether a text block came back.
    /// </summary>
    private static int? ReplayThinkingBlocks(
        string rawThinkingBlocks, List<Dictionary<string, object?>> toolUses, List<object> blocks, out bool textReplayed)
    {
        textReplayed = false;
        int? firstToolUse = null;
        using var thinkingDoc = JsonDocument.Parse(rawThinkingBlocks);
        foreach (var block in thinkingDoc.RootElement.EnumerateArray())
        {
            var type = StringProperty(block, "type");
            if (type == "tool_use")
            {
                var id = StringProperty(block, "id");
                var call = toolUses.Find(t => (string?)t["id"] == id);
                if (call is null)
                    continue;
                toolUses.Remove(call);
                firstToolUse ??= blocks.Count;
                blocks.Add(call);
                continue;
            }

            blocks.Add(block.Clone());
            textReplayed |= type == "text";
        }

        return firstToolUse;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Replays one raw tool call as an Anthropic <c>tool_use</c> block. <see cref="LlmMessage.RawToolCalls"/>
    /// holds either Anthropic <c>tool_use</c> blocks as received (<c>NativeToolCallTranscript</c>: the crew
    /// loop, <c>ctx.llm.act</c>) or the OpenAI shape <c>{id, function: {name, arguments}}</c>
    /// (<c>LlmProviderToChatClientAdapter</c>); both are accepted.
    /// </summary>
    private static Dictionary<string, object?> ToToolUseBlock(JsonElement tc, int index)
    {
        var hasFunction = tc.TryGetProperty("function", out var function);
        var name = ReadToolCallName(hasFunction ? function : tc);

        if (!tc.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
            throw MalformedToolCall(index, name, "id", "is missing or not a string");
        var id = idProp.GetString() ?? "";

        if (name.Length == 0)
            throw MalformedToolCall(index, name, "name", "is missing or not a string");

        if (hasFunction)
            return ToolUseBlock(id, name, ParseFunctionArguments(function, index, name));

        var blockInput = tc.TryGetProperty("input", out var inputProp) && inputProp.ValueKind == JsonValueKind.Object
            ? inputProp.Clone()
            : JsonSerializer.SerializeToElement(new Dictionary<string, object>());
        return ToolUseBlock(id, name, blockInput);
    }

    private static Dictionary<string, object?> ToolUseBlock(string id, string name, object input) =>
        new() { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = input };

    private static Dictionary<string, object?> ToolResultBlock(string toolUseId, string content) =>
        new() { ["type"] = "tool_result", ["tool_use_id"] = toolUseId, ["content"] = content };

    private static string ReadToolCallName(JsonElement holder)
    {
        if (holder.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            return nameProp.GetString() ?? "";
        return "";
    }

    private static Dictionary<string, object> ParseFunctionArguments(JsonElement function, int index, string name)
    {
        var argumentsJson = function.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String
            ? args.GetString()
            : null;
        var input = new Dictionary<string, object>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return input;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object>>(argumentsJson) ?? input;
        }
        catch (JsonException)
        {
            throw MalformedToolCall(index, name, "arguments", "is not a JSON object");
        }
    }

    private static InvalidOperationException MalformedToolCall(int index, string name, string field, string problem) =>
        new($"Cannot replay tool call #{index} ('{name}') to Anthropic: field '{field}' {problem}.");

    private static void AddToolResultMessages(
        LlmMessage[] messages, ref int i, HashSet<string> knownToolUseIds, List<object> conversationMessages)
    {
        var toolResults = new List<object>();
        var firstMsg = messages[i];

        if (knownToolUseIds.Contains(firstMsg.ToolCallId!))
            toolResults.Add(ToolResultBlock(firstMsg.ToolCallId!, firstMsg.Content));

        while (i + 1 < messages.Length
               && LlmRoles.IsTool(messages[i + 1].Role)
               && !string.IsNullOrEmpty(messages[i + 1].ToolCallId))
        {
            i++;
            if (messages[i].ToolCallId is { } peekId && knownToolUseIds.Contains(peekId))
                toolResults.Add(ToolResultBlock(peekId, messages[i].Content));
        }

        if (toolResults.Count > 0)
            conversationMessages.Add(Message(LlmRoles.User, toolResults));
    }

    private static string? ResolveSystemMessageFallback(string? systemMessage, LlmConfig effectiveConfig)
    {
        if (!string.IsNullOrWhiteSpace(systemMessage))
            return systemMessage;

        if (!string.IsNullOrWhiteSpace(effectiveConfig.SystemMessage))
            return effectiveConfig.SystemMessage;

        if (effectiveConfig.CustomParameters != null &&
            effectiveConfig.CustomParameters.TryGetValue("system_message", out var systemObj) &&
            systemObj is string sysMsg &&
            !string.IsNullOrWhiteSpace(sysMsg))
        {
            return sysMsg;
        }

        return null;
    }

    private LlmResponse BuildApiKeyMissingResponse() =>
        new()
        {
            Content = "",
            Metadata = LlmResponseMetadata.CreateBuilder()
                .AddProvider(Name)
                .AddError("Anthropic API key is required")
                .Build()
                .ToDictionary()
        };

    private LlmResponse BuildErrorResponse(string error, string errorType) =>
        new()
        {
            Content = "",
            Metadata = LlmResponseMetadata.CreateBuilder()
                .AddProvider(Name)
                .AddError(error)
                .AddErrorType(errorType)
                .Build()
                .ToDictionary()
        };

    /// <summary>
    /// The answer to a request the provider refuses before any HTTP call (issue #459): an error
    /// response of its own type, which <c>LlmFailureClassifier</c> classes as refused, so neither the
    /// retry policy nor a fallback chain tries it again.
    /// </summary>
    private LlmResponse RefuseRequest(string refusal)
    {
        LogRequestRefused(refusal);
        return BuildErrorResponse(refusal, AnthropicSchemaDialect.RefusedErrorType);
    }

    /// <summary>
    /// Builds the Messages API payload; <paramref name="refusal"/> is set, and the payload must not be
    /// sent, when the response format cannot be expressed in Anthropic's dialect.
    /// </summary>
    private Dictionary<string, object> BuildRequestPayload(
        LlmConfig config, List<object> messages, string? systemMessage, out string? refusal)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = ResolveModel(config),
            ["messages"] = messages,
            // Required by the Messages API: the pinned value, else the model's documented
            // maximum (128K on the 5 generation), else the engine fallback (LLM-10).
            ["max_tokens"] = config.ResolveMaxTokens(Name, ResolveModel(config))
                ?? Orkeon.Domain.Constants.Llm.LlmDefaults.FallbackMaxOutputTokens,
        };

        // What the configuration sets, whatever its value, and nothing else (GAP-36): an unset
        // temperature is the model's own — claude-sonnet-5 refuses any value but 1, and passes
        // the omission (measured 2026-08-30) — where the engine used to send 0.7.
        if (config.Temperature is { } temperature)
        {
            payload["temperature"] = temperature;
        }

        if (!string.IsNullOrWhiteSpace(systemMessage))
        {
            payload["system"] = systemMessage;
        }

        if (config.TopP is { } topP)
        {
            payload["top_p"] = topP;
        }

        if (config.StopSequences != null && config.StopSequences.Count > 0)
        {
            payload["stop_sequences"] = config.StopSequences;
        }

        WarnAboutUnsentSampling(config);

        // Inject tools if the configured strategy supports native tool calling
        if (config.Tools is { Count: > 0 } && _toolCallingStrategy?.SupportsNativeToolCalling == true)
        {
            var toolPayload = _toolCallingStrategy.Formatter.FormatToolsForPayload(
                config.Tools, config.ToolMode);
            foreach (var kvp in toolPayload)
                payload[kvp.Key] = kvp.Value;
        }

        ApplyThinking(payload, config.Thinking, ResolveModel(config));
        refusal = ApplyResponseFormat(payload, config.ResponseFormat, messages);
        // The Messages API has no grammar field, whatever Llm:Grammar says (CanCarryGrammar).
        if (!string.IsNullOrWhiteSpace(config.GrammarGbnf))
            LogUnsupportedOption("grammar", GrammarRemedy);
        ApplyCacheBreakpoints(payload, config.Cache);

        return payload;
    }

    /// <summary>
    /// The Messages API has no repetition penalty and no seed: a configuration that sets one is
    /// told, never dropped in silence (GAP-36, decision 8).
    /// </summary>
    private void WarnAboutUnsentSampling(LlmConfig config)
    {
        const string noPenalty = "The Messages API has no repetition penalty; remove the setting";
        if (config.FrequencyPenalty != 0.0)
            LogUnsupportedOption("frequency_penalty", noPenalty);
        if (config.PresencePenalty != 0.0)
            LogUnsupportedOption("presence_penalty", noPenalty);
        if (config.Seed is not null)
            LogUnsupportedOption("seed", "The Messages API takes no seed; remove the setting, and pin the temperature for steadier answers");
    }

    /// <summary>
    /// Places <c>cache_control</c> breakpoints on the stable prefix of the request.
    /// </summary>
    /// <remarks>
    /// Anthropic's prompt cache is explicit: without a breakpoint nothing is cached and a long
    /// system prompt is re-billed at full price on every turn (audit gap G-17). Marking is
    /// opt-in — a breakpoint changes what the vendor stores and how the call is billed.
    /// The API caps a request at <see cref="LlmCacheConfig.MaxBreakpoints"/> breakpoints and
    /// rejects the call beyond that: the system prompt and the tools take one each, the
    /// conversation the ones they leave (#490). Every breakpoint of a request carries the same
    /// lifetime, so the API's rule that <c>1h</c> entries come before <c>5m</c> ones always holds.
    /// </remarks>
    private void ApplyCacheBreakpoints(Dictionary<string, object> payload, LlmCacheConfig? cache)
    {
        if (cache is null || !cache.RequestsAnyBreakpoint)
            return;

        var placed = 0;

        if (cache.CacheSystemPrompt && payload.TryGetValue("system", out var system) && system is string systemText)
        {
            // A breakpoint can only be attached to a content block, so the plain string form
            // is promoted to the single-block array form the API also accepts.
            payload["system"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = systemText,
                    ["cache_control"] = BuildCacheControl(cache),
                },
            };
            placed++;
        }

        if (cache.CacheTools && placed < LlmCacheConfig.MaxBreakpoints)
            placed += MarkLastToolAsCacheable(payload, cache) ? 1 : 0;

        if (cache.CacheConversation)
            placed += MarkConversationAsCacheable(payload, cache, LlmCacheConfig.MaxBreakpoints - placed);

        if (placed == 0)
            LogCacheRequestedButNothingToMark();
    }

    /// <summary>
    /// Attaches the breakpoint to the <em>last</em> tool: the marker caches everything up to
    /// and including the block it sits on, so one breakpoint covers the whole catalogue.
    /// </summary>
    private static bool MarkLastToolAsCacheable(Dictionary<string, object> payload, LlmCacheConfig cache)
    {
        if (!payload.TryGetValue("tools", out var toolsObj) || toolsObj is not IEnumerable<object> tools)
            return false;

        var toolList = tools.ToList();
        if (toolList.Count == 0)
            return false;

        // The formatter emits plain dictionaries; anything else is left untouched rather than
        // reshaped blindly.
        if (toolList[^1] is not IDictionary<string, object?> lastTool)
            return false;

        lastTool["cache_control"] = BuildCacheControl(cache);
        payload["tools"] = toolList;
        return true;
    }

    /// <summary>
    /// How many content blocks the API walks back from a breakpoint to find an earlier cache entry:
    /// a write further back than this is missed.
    /// </summary>
    internal const int CacheLookbackBlocks = 20;

    /// <summary>
    /// Marks the conversation (#490), when set explicitly or once the messages hold an assistant turn:
    /// a breakpoint on the last cacheable block of the last message,
    /// so the next call of a tool loop reads what this one writes; and, when the turns added since
    /// the previous call hold <see cref="CacheLookbackBlocks"/> blocks or more (many parallel tool
    /// results), a second one on the block the previous call marked, the last cacheable block
    /// before the latest assistant turn, which the lookback would otherwise miss.
    /// </summary>
    /// <remarks>
    /// A thinking or redacted-thinking block never carries a breakpoint, nor does an empty text.
    /// A plain string content is promoted to the single text block the API also accepts.
    /// </remarks>
    /// <returns>The number of breakpoints placed, at most <paramref name="budget"/>.</returns>
    private static int MarkConversationAsCacheable(Dictionary<string, object> payload, LlmCacheConfig cache, int budget)
    {
        if (budget <= 0 || !payload.TryGetValue("messages", out var messagesObj) || messagesObj is not List<object> messages)
            return 0;

        var slots = ConversationSlots(messages, out var latestAssistant);

        // Left unset, the conversation is marked only once it holds an assistant turn: a single call
        // would pay a write no later call reads.
        if (!cache.IsConversationExplicit && latestAssistant < 0)
            return 0;

        var last = slots.FindLastIndex(slot => slot.Cacheable);
        if (last < 0)
            return 0;

        MarkSlot(messages, slots[last], cache);
        var placed = 1;

        if (placed < budget && latestAssistant >= 0)
        {
            var previous = slots.FindLastIndex(slot => slot.Cacheable && slot.Message < latestAssistant);
            if (previous >= 0 && last - previous >= CacheLookbackBlocks)
            {
                MarkSlot(messages, slots[previous], cache);
                placed++;
            }
        }

        return placed;
    }

    private static List<(int Message, int Block, bool Cacheable)> ConversationSlots(List<object> messages, out int latestAssistant)
    {
        // Every block in wire order, cacheable or not: the lookback counts them all.
        var slots = new List<(int Message, int Block, bool Cacheable)>();
        latestAssistant = -1;
        for (var m = 0; m < messages.Count; m++)
        {
            if (messages[m] is not Dictionary<string, object?> message)
            {
                slots.Add((m, -1, false));
                continue;
            }

            if (message.TryGetValue("role", out var role) && role is string roleText && LlmRoles.IsAssistant(roleText))
                latestAssistant = m;

            switch (message.GetValueOrDefault("content"))
            {
                case string text:
                    slots.Add((m, -1, !string.IsNullOrWhiteSpace(text)));
                    break;
                case List<object> blocks:
                    for (var b = 0; b < blocks.Count; b++)
                        slots.Add((m, b, IsCacheableBlock(blocks[b])));
                    break;
                default:
                    slots.Add((m, -1, false));
                    break;
            }
        }

        return slots;
    }

    private static bool IsCacheableBlock(object block) =>
        block is Dictionary<string, object?> dictionary
        && dictionary.GetValueOrDefault("type") is string type
        && type is not ("thinking" or "redacted_thinking")
        && !(type == "text" && string.IsNullOrWhiteSpace(dictionary.GetValueOrDefault("text") as string));

    private static void MarkSlot(List<object> messages, (int Message, int Block, bool Cacheable) slot, LlmCacheConfig cache)
    {
        var message = (Dictionary<string, object?>)messages[slot.Message];
        if (slot.Block < 0)
        {
            var text = TextBlock((string)message["content"]!);
            text["cache_control"] = BuildCacheControl(cache);
            message["content"] = new List<object> { text };
            return;
        }

        var block = (Dictionary<string, object?>)((List<object>)message["content"]!)[slot.Block];
        block["cache_control"] = BuildCacheControl(cache);
    }

    private static Dictionary<string, object?> BuildCacheControl(LlmCacheConfig cache)
    {
        var control = new Dictionary<string, object?> { ["type"] = "ephemeral" };
        if (!string.IsNullOrWhiteSpace(cache.Ttl))
            control["ttl"] = cache.Ttl;
        return control;
    }

    /// <summary>
    /// How each Claude model turns thinking off, and the highest effort it accepts the off value with, matched like
    /// the table (the longest id at a boundary). Measured by campaign M18 (2026-11-13) and Anthropic's documentation:
    /// <c>claude-sonnet-5-5</c> takes <c>between_tools</c> at <c>high</c> only, <c>claude-sonnet-5</c> takes
    /// <c>disabled</c> up to <c>xhigh</c>, the others <c>disabled</c> up to <c>high</c>. The models that refuse every
    /// off value are <see cref="ThinkingSupport.EffortOnly"/> entries of the table instead. A payload detail of one
    /// vendor, not a capability: it stays out of <see cref="Capabilities.ModelCapabilities"/>.
    /// </summary>
    private static readonly (string Id, string Value, string HighestEffort)[] s_offSwitches =
    [
        ("claude-sonnet-5-5", "between_tools", "high"),
        ("claude-sonnet-5", "disabled", "xhigh"),
    ];

    private static (string Value, string HighestEffort) OffSwitchFor(string model)
    {
        (string Value, string HighestEffort) best = ("disabled", "high");
        var bestLength = 0;
        foreach (var (id, value, highest) in s_offSwitches)
        {
            if (id.Length > bestLength && ModelCapabilityRegistry.MatchesAtBoundary(model, id))
            {
                best = (value, highest);
                bestLength = id.Length;
            }
        }

        return best;
    }

    private static int LevelRank(string effort)
    {
        for (var i = 0; i < LlmThinkingConfig.Levels.Count; i++)
        {
            if (string.Equals(LlmThinkingConfig.Levels[i], effort, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Translates <see cref="LlmThinkingConfig"/>, judged against the provider and the model (#356), into the
    /// Messages API dialect: a <c>thinking</c> block plus the effort level carried by <c>output_config</c>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>On: <c>adaptive</c> with <c>display: "summarized"</c>, without which every Claude 5 model returns its
    /// thinking blocks empty (M18). Sent on a model that always reasons too: <c>adaptive</c> is the value it takes.</item>
    /// <item>Off: the model's own value (<see cref="OffSwitchFor"/>), never with <c>display</c>, which
    /// <c>between_tools</c> refuses. Above the highest effort the model takes it with, it is omitted with a warning
    /// and the effort is sent alone.</item>
    /// <item>The <c>budget_tokens</c> shape found in many older sources is <em>rejected with an HTTP 400</em> by the
    /// current Claude generation, which decides its own budget from the effort level: a budget is reported, never
    /// sent.</item>
    /// </list>
    /// </remarks>
    private void ApplyThinking(Dictionary<string, object> payload, LlmThinkingConfig? thinking, string model)
    {
        if (thinking is null)
            return;

        var verdict = JudgeReasoning(thinking, model, "Anthropic",
            "the current Claude generation rejects budget_tokens with a 400 - set the effort level instead");

        if (verdict.AskedOn)
        {
            payload["thinking"] = new Dictionary<string, object?> { ["type"] = "adaptive", ["display"] = "summarized" };
        }
        else if (verdict.Toggle is false)
        {
            var (value, highest) = OffSwitchFor(model);
            if (verdict.Effort is { } effort && LevelRank(effort) > LevelRank(highest))
            {
                LogUnsupportedOption("thinking.enabled",
                    $"the model '{model}' cannot switch thinking off at effort '{effort}'; ask for '{highest}' or below, or leave thinking on");
            }
            else
            {
                payload["thinking"] = new Dictionary<string, object?> { ["type"] = value };
            }
        }

        if (verdict.Effort is { } sent)
            MergeOutputConfig(payload, "effort", sent);
    }

    /// <summary>
    /// Translates <see cref="LlmResponseFormat"/> into <c>output_config.format</c>, Anthropic's
    /// equivalent of <c>response_format</c>.
    /// </summary>
    /// <remarks>
    /// The object takes exactly two keys — <c>type</c>, which must be <c>"json_schema"</c>, and
    /// <c>schema</c>. There is **no schema-less JSON mode**: unlike the OpenAI dialect, Anthropic
    /// has no equivalent of <c>json_object</c>, so a bare "give me JSON" request cannot be
    /// expressed at the API level and is reported instead of being sent in a shape the API
    /// would reject. (<c>strict</c> exists on Anthropic, but on individual tools, not here.)
    /// The schema leaves as a copy adapted to Anthropic's dialect (<see cref="AnthropicSchemaDialect"/>);
    /// the caller's own schema is left as it is, and stays the one an answer is validated against.
    /// </remarks>
    /// <returns>The refusal when the request cannot be sent, else <see langword="null"/>.</returns>
    private string? ApplyResponseFormat(
        Dictionary<string, object> payload, LlmResponseFormat? responseFormat, List<object> messages)
    {
        if (responseFormat is null
            || string.IsNullOrWhiteSpace(responseFormat.Type)
            || string.Equals(responseFormat.Type, "text", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (responseFormat.Schema is not { } schema)
        {
            LogUnsupportedOption("response_format without a schema",
                "Anthropic constrains output only through a JSON Schema — supply one, or state the shape in the prompt");
            return null;
        }

        if (EndsOnAssistantTurn(messages))
            return AnthropicSchemaDialect.PrefillRefusal(schema.Name);

        var adaptation = AnthropicSchemaDialect.Adapt(schema.Name, schema.Schema);
        if (adaptation.Refusal is not null)
            return adaptation.Refusal;

        MergeOutputConfig(payload, "format", new Dictionary<string, object?>
        {
            ["type"] = "json_schema",
            ["schema"] = adaptation.Schema,
        });
        return null;
    }

    /// <summary>
    /// True when the last message is an assistant turn: a prefill, which the API refuses with a JSON
    /// output. An assistant turn carrying tool calls is followed by its results, so it is never last.
    /// </summary>
    private static bool EndsOnAssistantTurn(List<object> messages) =>
        messages.Count > 0
        && JsonSerializer.SerializeToElement(messages[^1]) is { ValueKind: JsonValueKind.Object } last
        && last.TryGetProperty("role", out var role)
        && role.ValueKind == JsonValueKind.String
        && LlmRoles.IsAssistant(role.GetString());

    /// <summary>
    /// Adds one key to the shared <c>output_config</c> object without clobbering the keys the
    /// other translators put there.
    /// </summary>
    private static void MergeOutputConfig(Dictionary<string, object> payload, string key, object? value)
    {
        if (payload.TryGetValue("output_config", out var existing)
            && existing is Dictionary<string, object?> outputConfig)
        {
            outputConfig[key] = value;
            return;
        }

        payload["output_config"] = new Dictionary<string, object?> { [key] = value };
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<string> GenerateStreamingAsync(
        string prompt,
        LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var effectiveConfig = EffectiveConfig(config);

        // Same reason as the OpenAI-compatible path: an empty sequence must mean the model had
        // nothing to say, never that this provider was never able to ask.
        if (string.IsNullOrEmpty(effectiveConfig.ApiKey))
            throw NotConfiguredForStreaming("Anthropic");

        // Do NOT use 'using' — factory-managed clients must not be disposed.
        var client = CreateHttpClient(effectiveConfig);

        var baseUrl = (effectiveConfig.BaseUrl is null
                ? DefaultBaseUrl
                : effectiveConfig.BaseUrl.ToString()).TrimEnd('/');
        var endpoint = new Uri($"{baseUrl}/v1/messages");

        var messages = new List<object> { Message(LlmRoles.User, prompt) };
        var payload = BuildRequestPayload(effectiveConfig, messages, null, out var refusal);
        if (refusal is not null)
            throw Orkeon.Infrastructure.LLMs.Profiles.LlmFailureClassifier.ToException(RefuseRequest(refusal));

        // Add stream flag
        payload["stream"] = true;

        var json = JsonSerializer.Serialize(payload, JsonOptions);

        // The call runs under Llm:TimeoutSeconds whole, and Llm:StreamIdleSeconds between two
        // lines (LLM-12); an elapsed bound or a stream cut before any text fails the sequence.
        using var budget = StreamReadBudget.Start(effectiveConfig, cancellationToken);
        var finished = false;
        var yieldedAnything = false;
        HttpResponseMessage? response = null;
        try
        {
            response = await TrySendStreamingRequestAsync(client, endpoint, json, budget).ConfigureAwait(false);
            // Null exactly when a bound elapsed before the headers (CA1508 cannot see the catch
            // that returns it, so the budget is the condition).
            if (budget.Elapsed is not null)
                throw new HttpRequestException(StreamFailureMessage(budget, finished: false, hasAnswer: false, 0, "Anthropic"));

            if (!response!.IsSuccessStatusCode)
            {
                LogStreamingError(response.StatusCode);
                throw await StreamingRejectionAsync(response, "Anthropic", cancellationToken)
                    .ConfigureAwait(false);
            }

            // Anthropic SSE uses event types: content_block_delta with delta.text
            await foreach (var data in ReadSseStreamAsync(response, budget, cancellationToken).ConfigureAwait(false))
            {
                var (token, stop) = ReadStreamEvent(data);
                finished |= stop;
                if (token is not null)
                {
                    yieldedAnything |= token.Length > 0;
                    yield return token;
                }
            }
        }
        finally
        {
            response?.Dispose();
        }

        if (StreamFailureMessage(budget, finished, yieldedAnything, 0, "Anthropic") is { } failure)
            throw new HttpRequestException(failure);
    }

    // One Anthropic SSE event: the text of a content_block_delta, and whether it is the message_stop.
    private static (string? Token, bool Stop) ReadStreamEvent(string data)
    {
        using var doc = JsonDocument.Parse(data);
        if (!doc.RootElement.TryGetProperty("type", out var typeEl))
            return (null, false);

        var eventType = typeEl.GetString();
        if (eventType == "content_block_delta" &&
            doc.RootElement.TryGetProperty("delta", out var delta) &&
            delta.TryGetProperty("text", out var textEl))
        {
            return (textEl.GetString(), false);
        }

        return (null, eventType == "message_stop");
    }

    /// <summary>The JSON of a streamed chat request over <paramref name="messages"/>; null with the refusal when it is refused.</summary>
    private string? StreamingPayload(LlmMessage[] messages, LlmConfig effectiveConfig, out string? refusal)
    {
        var (conversationMessages, systemMessage) = SeparateSystemMessages(messages, effectiveConfig);
        var payload = BuildRequestPayload(effectiveConfig, conversationMessages, systemMessage, out refusal);
        if (refusal is not null)
            return null;
        payload["stream"] = true;
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    /// <inheritdoc />
    public override bool StreamsNatively => true;

    /// <summary>
    /// Streams a multi-message chat completion over the Messages API's native SSE feed
    /// (G-20): visible text as <see cref="LlmStreamEventKind.ContentDelta"/>, the extended
    /// thinking trace as <see cref="LlmStreamEventKind.ReasoningDelta"/>, and a terminal
    /// <see cref="LlmStreamEventKind.Completed"/> whose response carries the assembled content
    /// and the final usage — cache counters included.
    /// </summary>
    /// <remarks>
    /// Anthropic previously fell back to the buffered emulation in
    /// <c>HttpLlmProviderBase.ChatStreamingAsync</c>, which waits for the whole answer before
    /// emitting anything: no token ever arrived early. The SSE parsing already existed for the
    /// text-only path; this extends it to typed events.
    /// </remarks>
    public override async IAsyncEnumerable<LlmStreamEvent> ChatStreamingAsync(
        LlmMessage[] messages,
        LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var effectiveConfig = EffectiveConfig(config);

        if (string.IsNullOrEmpty(effectiveConfig.ApiKey))
        {
            yield return LlmStreamEvent.Complete(BuildApiKeyMissingResponse());
            yield break;
        }

        // Do NOT use 'using' — factory-managed clients must not be disposed.
        var client = CreateHttpClient(effectiveConfig);
        var baseUrl = (effectiveConfig.BaseUrl is null
                ? DefaultBaseUrl
                : effectiveConfig.BaseUrl.ToString()).TrimEnd('/');
        var endpoint = new Uri($"{baseUrl}/v1/messages");

        if (StreamingPayload(messages, effectiveConfig, out var refusal) is not { } json)
        {
            yield return LlmStreamEvent.Complete(RefuseRequest(refusal!));
            yield break;
        }

        var state = new AnthropicStreamState();
        // The call runs under Llm:TimeoutSeconds whole, and Llm:StreamIdleSeconds between two
        // lines (LLM-12); the Completed event then carries the failure, never an empty answer.
        using var budget = StreamReadBudget.Start(effectiveConfig, cancellationToken);
        HttpResponseMessage? response = null;
        LlmResponse final;
        try
        {
            response = await TrySendStreamingRequestAsync(client, endpoint, json, budget).ConfigureAwait(false);
            // Null exactly when a bound elapsed before the headers (CA1508 cannot see the catch
            // that returns it, so the budget is the condition).
            if (budget.Elapsed is not null)
            {
                yield return LlmStreamEvent.Complete(BuildStreamedResponse(state, effectiveConfig, budget));
                yield break;
            }

            if (!response!.IsSuccessStatusCode)
            {
                var exchange = new StreamingExchange(client, endpoint, messages, effectiveConfig, state, budget);
                (response, var terminal) = await CheckStreamingStatusAsync(exchange, response!, cancellationToken).ConfigureAwait(false);
                if (terminal is not null)
                {
                    yield return LlmStreamEvent.Complete(terminal);
                    yield break;
                }
            }

            await foreach (var data in ReadSseStreamAsync(response!, budget, cancellationToken).ConfigureAwait(false))
            {
                foreach (var ev in ParseStreamEvent(data, state))
                    yield return ev;

                // The vendor said the stream failed: nothing after that frame is an answer.
                if (state.Error is not null)
                    break;
            }

            // Folded while the response is still open: disposing it is what logs the exchange.
            final = BuildStreamedResponse(state, effectiveConfig, budget);
            RecordRebuiltExchange(response, final);
        }
        finally
        {
            response?.Dispose();
        }

        yield return LlmStreamEvent.Complete(final);
    }

    /// <summary>What a streamed request needs to be sent again and its failure read, bundled for the status check.</summary>
    private readonly record struct StreamingExchange(
        HttpClient Client, Uri Endpoint, LlmMessage[] Messages, LlmConfig Config, AnthropicStreamState State, StreamReadBudget Budget);

    /// <summary>
    /// Reads the failure of a streamed request whose status is not a success. Nothing was streamed yet, so the
    /// request goes once more without its thinking when the vendor refused it (#498). Returns the response to read
    /// the stream from (the resent one, or null when a bound elapsed) and the terminal response when the call is over.
    /// </summary>
    private async System.Threading.Tasks.Task<(HttpResponseMessage? Response, LlmResponse? Terminal)> CheckStreamingStatusAsync(
        StreamingExchange exchange, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        HttpResponseMessage? current = response;
        if (ShouldResendWithoutThinking(response.StatusCode, raw, exchange.Messages)
            && StreamingPayload(LlmThinkingBinding.WithoutThinking(exchange.Messages), exchange.Config, out _) is { } resent)
        {
            response.Dispose();
            exchange.State.ThinkingDropped = true;
            current = await TrySendStreamingRequestAsync(exchange.Client, exchange.Endpoint, resent, exchange.Budget).ConfigureAwait(false);
            if (exchange.Budget.Elapsed is not null)
                return (current, BuildStreamedResponse(exchange.State, exchange.Config, exchange.Budget));
            try
            {
                raw = current!.IsSuccessStatusCode
                    ? null
                    : await current.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                current?.Dispose();
                throw;
            }
        }

        if (raw is null)
            return (current, null);

        var error = Security.LogSanitizer.SanitizeVendorError(raw);
        LogStreamingError(current!.StatusCode);
        return (current, BuildErrorResponse($"Anthropic API error: {current.StatusCode} - {error}{Orkeon.Infrastructure.LLMs.Profiles.LlmFailureClassifier.BalanceExhaustedHint(current.StatusCode, error)}", "APIError"));
    }

    /// <summary>Accumulation state of one streamed Messages API response.</summary>
    private sealed class AnthropicStreamState
    {
        public StringBuilder Content { get; } = new();
        public StringBuilder Reasoning { get; } = new();
        public AnthropicUsage Usage { get; set; }

        /// <summary>The <c>tool_use</c> blocks streamed so far, by block index: id, name, input JSON.</summary>
        public SortedDictionary<int, StreamedToolUse> ToolUses { get; } = new();

        /// <summary>The <c>thinking</c> and <c>redacted_thinking</c> blocks streamed so far, by block index.</summary>
        public SortedDictionary<int, StreamedThinkingBlock> ThinkingBlocks { get; } = new();

        /// <summary>
        /// The <c>text</c> blocks streamed so far, by block index, so the synthesized body keeps the order of the
        /// content array: a thinking block after a text block is replayed after it (#498).
        /// </summary>
        public SortedDictionary<int, StringBuilder> TextBlocks { get; } = new();

        /// <summary>Whether the answer came from a resend without thinking (#498): the response says so to the caller.</summary>
        public bool ThinkingDropped { get; set; }

        /// <summary>Whether the <c>message_stop</c> event — the end of a complete answer — was read.</summary>
        public bool Finished { get; set; }

        /// <summary>The <c>stop_reason</c> the <c>message_delta</c> event carried; null before one.</summary>
        public string? StopReason { get; set; }

        /// <summary>
        /// The <c>error</c> event the vendor sent after the HTTP 200
        /// (<c>{"type":"error","error":{"type","message"}}</c>), when the stream failed mid-way:
        /// the vendor's error type and its sanitized message.
        /// </summary>
        public (string Label, string SanitizedMessage)? Error { get; set; }
    }

    /// <summary>One streamed thinking block: its text and signature, or the data of a redacted one.</summary>
    private sealed class StreamedThinkingBlock
    {
        public StreamedThinkingBlock(string type, string data)
        {
            Type = type;
            Data = data;
        }

        public string Type { get; }
        public string Data { get; }
        public StringBuilder Thinking { get; } = new();
        public StringBuilder Signature { get; } = new();
    }

    /// <summary>One streamed <c>tool_use</c> block: its id and name, then its input as JSON fragments.</summary>
    private sealed class StreamedToolUse
    {
        public StreamedToolUse(string id, string name)
        {
            Id = id;
            Name = name;
            InputJson = new StringBuilder();
        }

        public string Id { get; }
        public string Name { get; }
        public StringBuilder InputJson { get; }
    }

    /// <summary>
    /// Parses one SSE frame into the delta events to emit, mutating <paramref name="state"/>.
    /// A malformed frame is skipped: one bad frame must not kill the stream.
    /// </summary>
    private static List<LlmStreamEvent> ParseStreamEvent(string data, AnthropicStreamState state)
    {
        var events = new List<LlmStreamEvent>(1);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return events;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl))
                return events;

            switch (typeEl.GetString())
            {
                // Input usage (and the cache counters) arrive up front, output usage at the end.
                case "message_start" when root.TryGetProperty("message", out var message):
                    state.Usage = ReadUsage(message);
                    break;

                case "message_delta":
                    if (root.TryGetProperty("delta", out var deltaBody)
                        && deltaBody.ValueKind == JsonValueKind.Object
                        && deltaBody.TryGetProperty("stop_reason", out var stopReason)
                        && stopReason.ValueKind == JsonValueKind.String
                        && stopReason.GetString() is { Length: > 0 } stop)
                        state.StopReason = stop;
                    var delta = ReadUsage(root);
                    state.Usage = state.Usage with
                    {
                        OutputTokens = delta.OutputTokens != 0 ? delta.OutputTokens : state.Usage.OutputTokens,
                    };
                    break;

                case "content_block_start":
                    HandleBlockStart(root, state, events);
                    break;

                case "content_block_delta" when root.TryGetProperty("delta", out var blockDelta):
                    HandleBlockDelta(root, blockDelta, state, events);
                    break;

                // The end of a complete answer. A stream that closes without it was cut short (LLM-12).
                case "message_stop":
                    state.Finished = true;
                    break;

                // A failure after the HTTP 200, in the vendor's documented shape. It used to fall
                // into the default case and the stream completed cleanly, truncated.
                case "error":
                    state.Error = ReadStreamError(root);
                    break;

                default:
                    break;
            }
        }

        return events;
    }

    private static void HandleBlockStart(JsonElement root, AnthropicStreamState state, List<LlmStreamEvent> events)
    {
        if (!root.TryGetProperty("content_block", out var block)
            || !block.TryGetProperty("type", out var blockType))
            return;

        // A tool call opens its own block (GAP-32): its id and name come first, its input
        // after, as input_json_delta fragments of the same block index.
        var type = blockType.GetString();
        if (type == "tool_use")
        {
            var opened = new StreamedToolUse(StringOrEmpty(block, "id"), StringOrEmpty(block, "name"));
            state.ToolUses[BlockIndex(root)] = opened;
            events.Add(LlmStreamEvent.ToolCallFragment(new ToolCallDelta(
                BlockIndex(root),
                NullIfEmpty(opened.Id),
                NullIfEmpty(opened.Name),
                string.Empty)));
        }
        else if (type is "thinking" or "redacted_thinking")
        {
            state.ThinkingBlocks[BlockIndex(root)] = new StreamedThinkingBlock(type, StringOrEmpty(block, "data"));
        }
        else if (type == "text")
        {
            var initial = block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : string.Empty;
            state.TextBlocks[BlockIndex(root)] = new StringBuilder(initial);
        }
    }

    private static string StringOrEmpty(JsonElement block, string name) =>
        block.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static void HandleBlockDelta(
        JsonElement root, JsonElement blockDelta, AnthropicStreamState state, List<LlmStreamEvent> events)
    {
        AccumulateBlockDelta(blockDelta, state, events);
        if (state.TextBlocks.TryGetValue(BlockIndex(root), out var textBlock)
            && blockDelta.TryGetProperty("text", out var textPart))
            textBlock.Append(textPart.GetString());
        if (state.ThinkingBlocks.TryGetValue(BlockIndex(root), out var thinkingBlock))
        {
            if (blockDelta.TryGetProperty("thinking", out var thinkingPart))
                thinkingBlock.Thinking.Append(thinkingPart.GetString());
            if (blockDelta.TryGetProperty("signature", out var signaturePart))
                thinkingBlock.Signature.Append(signaturePart.GetString());
        }
        if (blockDelta.TryGetProperty("partial_json", out var partialJson)
            && state.ToolUses.TryGetValue(BlockIndex(root), out var toolUse))
        {
            var piece = partialJson.GetString();
            toolUse.InputJson.Append(piece);
            if (!string.IsNullOrEmpty(piece))
                events.Add(LlmStreamEvent.ToolCallFragment(new ToolCallDelta(BlockIndex(root), null, null, piece)));
        }
    }

    /// <summary>The vendor's <c>error.type</c> and sanitized <c>error.message</c> of a mid-stream <c>error</c> event.</summary>
    private static (string Label, string SanitizedMessage) ReadStreamError(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            return ("mid-stream", "the stream failed without a message");

        var label = error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() ?? "mid-stream"
            : "mid-stream";
        var message = error.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
            ? msg.GetString() ?? string.Empty
            : string.Empty;
        return (label, Security.LogSanitizer.SanitizeVendorError(message));
    }

    private static int BlockIndex(JsonElement root) =>
        root.TryGetProperty("index", out var index) && index.TryGetInt32(out var value) ? value : 0;

    private static void AccumulateBlockDelta(
        JsonElement delta, AnthropicStreamState state, List<LlmStreamEvent> events)
    {
        if (delta.TryGetProperty("text", out var textEl)
            && textEl.GetString() is { Length: > 0 } text)
        {
            state.Content.Append(text);
            events.Add(LlmStreamEvent.Content(text));
        }

        if (delta.TryGetProperty("thinking", out var thinkingEl)
            && thinkingEl.GetString() is { Length: > 0 } thinking)
        {
            state.Reasoning.Append(thinking);
            events.Add(LlmStreamEvent.Reasoning(thinking));
        }
    }

    /// <summary>
    /// Builds the terminal response of a streamed completion — same shape as the buffered
    /// <see cref="ParseResponse"/> result, so callers cannot tell the two paths apart.
    /// </summary>
    private LlmResponse BuildStreamedResponse(AnthropicStreamState state, LlmConfig config, StreamReadBudget budget)
    {
        var metadata = LlmResponseMetadata.CreateBuilder()
            .AddProvider(Name)
            .Add("input_tokens", state.Usage.InputTokens)
            .Add("output_tokens", state.Usage.OutputTokens);

        if (state.Reasoning.Length > 0)
            metadata.Add("reasoning_content", state.Reasoning.ToString());
        if (state.ThinkingDropped)
            metadata.Add(LlmResponseMetadataKeys.ThinkingDropped, true);
        if (state.StopReason is { Length: > 0 } stopReason)
            metadata.Add(LlmResponseMetadataKeys.FinishReason, stopReason);
        if (state.Usage.CacheCreationTokens is { } created)
            metadata.Add("cache_creation_input_tokens", created);
        if (state.Usage.CacheReadTokens is { } read)
            metadata.Add("cache_read_input_tokens", read);

        // A vendor error after the 200, else an elapsed bound or a stream cut before any answer:
        // the response carries `error` + `error_type` over the partial content, and nothing of a
        // failed stream is served as an instruction (LLM-12).
        bool failed;
        if (state.Error is { } error)
        {
            metadata
                .AddError($"Anthropic API error: {error.Label} - {error.SanitizedMessage}")
                .AddErrorType("APIError");
            failed = true;
        }
        else
        {
            failed = ApplyStreamOutcome(
                metadata, budget, state.Finished,
                hasAnswer: state.Content.Length > 0 || state.ToolUses.Count > 0,
                state.Reasoning.Length, "Anthropic");
        }

        return new LlmResponse
        {
            Content = state.Content.ToString(),
            TokensUsed = state.Usage.TotalTokens,
            PromptTokens = state.Usage.PromptTokens,
            CompletionTokens = state.Usage.OutputTokens,
            CacheHitTokens = state.Usage.CacheReadTokens,
            CacheWriteTokens = state.Usage.CacheCreationTokens,
            CacheWrite1hTokens = state.Usage.CacheCreation1hTokens,
            CacheMissTokens = state.Usage.CacheMissTokens,
            Model = ResolveModel(config),
            Metadata = metadata.Build().ToDictionary(),
            // The body the buffered path returns, rebuilt — the Messages API shape the tool-call
            // parsers read: the tool calls the model streamed, and the text in which the
            // text-protocol fallback reads a call written as text —, so a streamed turn calls its
            // tools (GAP-32). Like the buffered body, only when tools travel natively.
            RawResponseBody = !failed && (state.ToolUses.Count > 0 || _toolCallingStrategy?.SupportsNativeToolCalling == true)
                ? SynthesizeMessageBody(state)
                : null,
        };
    }

    /// <summary>The <c>tool_use</c> blocks (id, name, input) of a synthesized Messages body, or null when it carries none.</summary>
    protected override JsonElement? ToolCallsOf(string? rawResponseBody)
    {
        if (string.IsNullOrEmpty(rawResponseBody))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(rawResponseBody);
            if (!doc.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return null;
            var calls = content.EnumerateArray()
                .Where(b => b.TryGetProperty("type", out var t) && t.GetString() == "tool_use")
                .Select(b => b.Clone())
                .ToList();
            return calls.Count > 0 ? JsonSerializer.SerializeToElement(calls) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The Messages API body of a streamed response: its thinking, text and <c>tool_use</c> blocks in the order
    /// the stream gave them, each call with its input parsed — an input that is not a JSON object (an empty one, a
    /// cut stream) is an empty object.
    /// </summary>
    private static string SynthesizeMessageBody(AnthropicStreamState state)
    {
        // Every block in the order the stream gave them, by block index: the content array is replayed in that
        // order, and a block moved before or after a thinking block fails the prefix check (#498).
        var ordered = new SortedDictionary<int, object>();
        foreach (var (index, thinking) in state.ThinkingBlocks)
        {
            ordered[index] = thinking.Type == "thinking"
                ? new Dictionary<string, object?>
                {
                    ["type"] = "thinking",
                    ["thinking"] = thinking.Thinking.ToString(),
                    ["signature"] = thinking.Signature.ToString(),
                }
                : new Dictionary<string, object?> { ["type"] = "redacted_thinking", ["data"] = thinking.Data };
        }
        // Every text block the stream opened, an empty one included, as the buffered body holds it (#498).
        foreach (var (index, text) in state.TextBlocks)
            ordered[index] = new Dictionary<string, object?> { ["type"] = "text", ["text"] = text.ToString() };
        foreach (var (index, toolUse) in state.ToolUses)
        {
            ordered[index] = new Dictionary<string, object?>
            {
                ["type"] = "tool_use",
                ["id"] = toolUse.Id,
                ["name"] = toolUse.Name,
                ["input"] = ParseToolInput(toolUse.InputJson.ToString()),
            };
        }

        var blocks = new List<object>(ordered.Values);
        // Text streamed with no block of its own opened (a proxy that sends deltas alone) goes before the tool calls.
        if (state.TextBlocks.Count == 0 && state.Content.Length > 0)
        {
            var firstToolUse = blocks.FindIndex(b => b is Dictionary<string, object?> d && (string?)d["type"] == "tool_use");
            blocks.Insert(firstToolUse < 0 ? blocks.Count : firstToolUse,
                new Dictionary<string, object?> { ["type"] = "text", ["text"] = state.Content.ToString() });
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "message",
            ["role"] = "assistant",
            ["content"] = blocks,
            ["stop_reason"] = SynthesizedStopReason(state),
        });
    }

    private static string SynthesizedStopReason(AnthropicStreamState state)
    {
        if (state.StopReason is { Length: > 0 } streamedStop)
            return streamedStop;
        return state.ToolUses.Count > 0 ? "tool_use" : "end_turn";
    }

    private static JsonElement ParseToolInput(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : EmptyObject();
        }
        catch (JsonException)
        {
            return EmptyObject();
        }
    }

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    private LlmResponse ParseResponse(string responseJson, LlmConfig config)
    {
        using var doc = JsonDocument.Parse(responseJson);

        // The text blocks, joined, are the answer, and the thinking blocks are the trace (#356), as on the streaming
        // path, which joins every text delta (#498).
        var contentArray = doc.RootElement.GetProperty("content");
        StringBuilder? textContent = null;
        var reasoning = new StringBuilder();

        foreach (var item in contentArray.EnumerateArray())
        {
            if (!item.TryGetProperty("type", out var typeElement))
                continue;

            if (typeElement.GetString() == "text"
                && item.TryGetProperty("text", out var textElement))
            {
                textContent ??= new StringBuilder();
                textContent.Append(textElement.GetString());
            }
            else if (typeElement.GetString() == "thinking"
                && item.TryGetProperty("thinking", out var thinkingElement)
                && thinkingElement.ValueKind == JsonValueKind.String
                && thinkingElement.GetString() is { Length: > 0 } thought)
            {
                reasoning.Append(thought);
            }
        }

        var usage = ReadUsage(doc.RootElement);

        var metadata = LlmResponseMetadata.CreateBuilder()
            .AddProvider(Name)
            .Add("input_tokens", usage.InputTokens)
            .Add("output_tokens", usage.OutputTokens);

        // Why the answer ended: "max_tokens" says the output budget ran out (#353).
        if (doc.RootElement.TryGetProperty("stop_reason", out var stopReason)
            && stopReason.ValueKind == JsonValueKind.String
            && stopReason.GetString() is { Length: > 0 } stop)
            metadata.Add(LlmResponseMetadataKeys.FinishReason, stop);

        if (usage.CacheCreationTokens is { } created)
            metadata.Add("cache_creation_input_tokens", created);
        if (usage.CacheReadTokens is { } read)
            metadata.Add("cache_read_input_tokens", read);
        if (reasoning.Length > 0)
            metadata.Add("reasoning_content", reasoning.ToString());

        return new LlmResponse
        {
            Content = textContent?.ToString() ?? "",
            TokensUsed = usage.TotalTokens,
            PromptTokens = usage.PromptTokens,
            CompletionTokens = usage.OutputTokens,
            CacheHitTokens = usage.CacheReadTokens,
            CacheWriteTokens = usage.CacheCreationTokens,
            CacheWrite1hTokens = usage.CacheCreation1hTokens,
            CacheMissTokens = usage.CacheMissTokens,
            Model = ResolveModel(config),
            Metadata = metadata.Build().ToDictionary(),
            RawResponseBody = _toolCallingStrategy?.SupportsNativeToolCalling == true
                ? responseJson
                : null
        };
    }

    /// <summary>The Messages API usage block, including the two cache counters (G-21).</summary>
    /// <remarks>
    /// Anthropic reports three input figures that do not overlap: <c>input_tokens</c> counts
    /// only what was processed fresh and uncached, <c>cache_creation_input_tokens</c> what was
    /// written to the cache, and <c>cache_read_input_tokens</c> what was served from it. The
    /// prompt total is therefore their sum, and the "miss" side of Orkeon's typed ratio is
    /// everything that was not a read.
    /// </remarks>
    private readonly record struct AnthropicUsage(
        int InputTokens, int OutputTokens, int? CacheCreationTokens, int? CacheReadTokens, int? CacheCreation1hTokens = null)
    {
        public int PromptTokens => InputTokens + (CacheCreationTokens ?? 0) + (CacheReadTokens ?? 0);

        public int TotalTokens => PromptTokens + OutputTokens;

        /// <summary>Null when the response carried no cache counters at all — unmeasured, not zero.</summary>
        public int? CacheMissTokens =>
            CacheCreationTokens is null && CacheReadTokens is null
                ? null
                : InputTokens + (CacheCreationTokens ?? 0);
    }

    private static AnthropicUsage ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage))
            return default;

        return new AnthropicUsage(
            InputTokens: ReadInt(usage, "input_tokens") ?? 0,
            OutputTokens: ReadInt(usage, "output_tokens") ?? 0,
            CacheCreationTokens: ReadInt(usage, "cache_creation_input_tokens"),
            CacheReadTokens: ReadInt(usage, "cache_read_input_tokens"),
            CacheCreation1hTokens: usage.TryGetProperty("cache_creation", out var creation) && creation.ValueKind == JsonValueKind.Object
                ? ReadInt(creation, "ephemeral_1h_input_tokens")
                : null);
    }

    private static int? ReadInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out var value)
            ? value
            : null;

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Anthropic API Error ({StatusCode}): {Error}")]
    private partial void LogApiError(System.Net.HttpStatusCode statusCode, string error);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Anthropic API call failed")]
    private partial void LogApiCallFailed(Exception ex);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Anthropic streaming error: {StatusCode}")]
    private partial void LogStreamingError(System.Net.HttpStatusCode statusCode);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Anthropic request refused before the call: {Refusal}")]
    private partial void LogRequestRefused(string refusal);

    [LoggerMessage(EventId = 110, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Option '{Option}' was declared but Anthropic does not support it — it was not sent. {Remedy}.")]
    private partial void LogUnsupportedOption(string option, string remedy);

    [LoggerMessage(EventId = 111, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Prompt caching was requested but there was nothing to mark: the request carries no system prompt, no tools and no conversation block to mark (a conversation left unset is marked only once it holds an assistant turn). No cache_control breakpoint was placed, so nothing will be cached.")]
    private partial void LogCacheRequestedButNothingToMark();

    [LoggerMessage(EventId = 112, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Anthropic refused the thinking replayed in {Messages} assistant message(s): a block is bound to a different conversation, since something before it was rewritten. The request is sent once more without any thinking block (#498).")]
    private partial void LogThinkingBoundElsewhere(int messages);
}
