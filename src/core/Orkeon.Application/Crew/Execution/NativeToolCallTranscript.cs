using System.Text.Json;
using Orkeon.Domain.Constants.Agent;
using Orkeon.Domain.SharedKernel.ValueObjects;

namespace Orkeon.Application.Crew.Execution;

/// <summary>
/// The conversation turns of native tool calling, shared by the C# agent loop and the scripting
/// <c>ctx.llm.act</c> loop: the assistant turn that carries a response's tool calls, which the
/// provider replays in its own protocol.
/// </summary>
public static class NativeToolCallTranscript
{
    /// <summary>
    /// The assistant turn of a response whose body holds tool calls: its text, the raw calls
    /// (the Anthropic <c>tool_use</c> blocks, or the OpenAI <c>choices[0].message.tool_calls</c>
    /// array) and the reasoning trace a thinking provider needs replayed on the next turn.
    /// </summary>
    /// <param name="response">The provider's response.</param>
    /// <param name="responseBody">The parsed <see cref="LlmResponse.RawResponseBody"/>.</param>
    /// <returns>The message to append before the tool turns that answer the calls.</returns>
    public static LlmMessage AssistantTurn(LlmResponse response, JsonElement responseBody)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new LlmMessage
        {
            Role = "assistant",
            Content = response.Content ?? "",
            RawToolCalls = RawToolCalls(responseBody),
            RawThinkingBlocks = RawThinkingBlocks(responseBody),
            ReasoningContent = ReasoningContent(response),
        };
    }

    /// <summary>
    /// The Anthropic <c>thinking</c> and <c>redacted_thinking</c> blocks as received, in order, as a JSON
    /// array: signed, so replayed unchanged. Null when the body holds none.
    /// </summary>
    /// <remarks>
    /// The provider replays an assistant turn as its thinking, then its text, then its tool calls. When the body
    /// came in another order (<c>[thinking, text, thinking, tool_use]</c>, <c>[thinking, tool_use, thinking,
    /// tool_use]</c>, two text blocks, an empty text block), that rebuild would change what came before a thinking
    /// block and fail the API's prefix check (#498). The array then holds every block in the order received: the
    /// thinking and text blocks as they came, and each <c>tool_use</c> block as a placeholder
    /// <c>{"type":"tool_use","id":…}</c> the provider resolves against <see cref="LlmMessage.RawToolCalls"/>.
    /// </remarks>
    private static string? RawThinkingBlocks(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("content", out var contentArray) ||
            contentArray.ValueKind != JsonValueKind.Array)
            return null;

        var log = new ThinkingBlockLog();
        foreach (var block in contentArray.EnumerateArray())
            log.Add(block);
        return log.ToJsonArray();
    }

    /// <summary>
    /// The blocks of one Anthropic response, kept two ways: the thinking blocks alone, and every block in the order
    /// received. The first is replayed while the provider's rebuild order (thinking, one text, tool calls) holds.
    /// </summary>
    private sealed class ThinkingBlockLog
    {
        private readonly List<string> _thinking = [];
        private readonly List<string> _ordered = [];
        // 0: thinking blocks, 1: the one text block, 2: tool calls. The rebuild order holds while it never goes back.
        private int _phase;
        private int _texts;
        private bool _rebuildable = true;

        public void Add(JsonElement block)
        {
            switch (TypeOf(block))
            {
                case "thinking" or "redacted_thinking":
                    _thinking.Add(block.GetRawText());
                    _ordered.Add(block.GetRawText());
                    _rebuildable &= _phase == 0;
                    break;
                case "text":
                    _ordered.Add(block.GetRawText());
                    _texts++;
                    _rebuildable &= _phase <= 1 && _texts == 1 && HasText(block);
                    _phase = Math.Max(_phase, 1);
                    break;
                case "tool_use":
                    _ordered.Add(JsonSerializer.Serialize(new Dictionary<string, string?>
                    {
                        ["type"] = "tool_use",
                        ["id"] = block.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                            ? id.GetString()
                            : null,
                    }));
                    _phase = 2;
                    break;
                default:
                    break;
            }
        }

        public string? ToJsonArray()
        {
            if (_thinking.Count == 0)
                return null;

            var blocks = _rebuildable ? _thinking : _ordered;
            return "[" + string.Join(",", blocks) + "]";
        }

        private static string? TypeOf(JsonElement block) =>
            block.ValueKind == JsonValueKind.Object &&
            block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;

        private static bool HasText(JsonElement block) =>
            block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            && text.GetString() is { Length: > 0 };
    }

    private static string RawToolCalls(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return "";

        // Anthropic format: content[].type == "tool_use"
        if (root.TryGetProperty("content", out var contentArray) &&
            contentArray.ValueKind == JsonValueKind.Array)
        {
            var toolUseBlocks = new List<string>();
            foreach (var block in contentArray.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String &&
                    t.GetString() == "tool_use")
                    toolUseBlocks.Add(block.GetRawText());
            }
            if (toolUseBlocks.Count > 0)
                return "[" + string.Join(",", toolUseBlocks) + "]";
        }

        // OpenAI format: choices[0].message.tool_calls
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].ValueKind == JsonValueKind.Object &&
            choices[0].TryGetProperty("message", out var msg) &&
            msg.ValueKind == JsonValueKind.Object &&
            msg.TryGetProperty("tool_calls", out var tc))
        {
            return tc.GetRawText();
        }

        return "";
    }

    /// <summary>
    /// The optional <c>reasoning_content</c> trace of the response. Thinking-mode providers
    /// (DeepSeek) require it to be replayed on the next turn — dropping it triggers an HTTP 400
    /// on the very next request.
    /// </summary>
    private static string? ReasoningContent(LlmResponse response)
    {
        if (response.Metadata is null) return null;
        if (!response.Metadata.TryGetValue("reasoning_content", out var raw)) return null;
        return raw as string;
    }
}
