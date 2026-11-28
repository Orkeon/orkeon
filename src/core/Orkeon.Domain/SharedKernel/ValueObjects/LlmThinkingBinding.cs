namespace Orkeon.Domain.SharedKernel.ValueObjects;

/// <summary>
/// The one rule that keeps the signed thinking of a conversation valid when the conversation is rewritten (#498).
/// </summary>
/// <remarks>
/// On the Anthropic models with preserved thinking, each <c>thinking</c> and <c>redacted_thinking</c> block
/// (<see cref="LlmMessage.RawThinkingBlocks"/>) records in its signature what came before it: the system prompt,
/// the tools and every earlier message. A block sent back after one of these changed fails the API's prefix check
/// ("bound to a different conversation"). The thinking sent must also stay an unbroken run: a block may not be left
/// out between two that are kept. So a rewrite of the message at index <c>i</c> drops the thinking of every message
/// from <c>i</c> on, and the thinking before it, still valid, is kept.
/// <para>
/// That can drop the thinking of the open tool turn, the last assistant message whose results the next request
/// carries. The API asks for that turn's thinking back so that Claude ends the round with its reasoning, but sent
/// without it the request is not refused: in manual mode (<c>budget_tokens</c>, which the models with preserved
/// thinking refuse) the API disables thinking for that request, in adaptive mode no assistant turn has to start with
/// a thinking block. The models without preserved thinking run no prefix check, so the drop costs them that turn's
/// reasoning and nothing else; keeping a block whose prefix changed would cost the models that run it a 400.
/// </para>
/// </remarks>
internal static class LlmThinkingBinding
{
    /// <summary>
    /// Drops the thinking of every message of <paramref name="messages"/> from <paramref name="index"/> on, after the
    /// message at <paramref name="index"/> was rewritten, removed or inserted.
    /// </summary>
    /// <param name="messages">The conversation, rewritten in place.</param>
    /// <param name="index">The first message that changed; 0 or less drops every block.</param>
    /// <returns>How many messages lost their thinking.</returns>
    internal static int DropFrom(IList<LlmMessage> messages, int index)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var dropped = 0;
        for (var i = Math.Max(index, 0); i < messages.Count; i++)
        {
            if (string.IsNullOrEmpty(messages[i].RawThinkingBlocks))
                continue;
            messages[i] = messages[i] with { RawThinkingBlocks = null };
            dropped++;
        }
        return dropped;
    }

    /// <summary>
    /// Carries a provider's recovery over to the caller's history: when <paramref name="response"/> says the
    /// provider had to send its request again without any thinking block
    /// (<see cref="LlmResponseMetadataKeys.ThinkingDropped"/>), every thinking block of <paramref name="messages"/>
    /// is dropped, once, so the loop's next calls send none of the refused blocks and are not refused again. The
    /// thinking the answer itself carries, produced after the drop, is valid and is appended by the caller as usual.
    /// </summary>
    /// <param name="response">The provider's answer.</param>
    /// <param name="messages">The loop's own conversation, rewritten in place.</param>
    /// <returns>True when the response carried the recovery.</returns>
    internal static bool ApplyRecovery(LlmResponse response, IList<LlmMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(messages);
        if (!response.Metadata.TryGetValue(LlmResponseMetadataKeys.ThinkingDropped, out var flag) || flag is not true)
            return false;
        DropFrom(messages, 0);
        return true;
    }

    /// <summary>
    /// True when <paramref name="rawThinkingBlocks"/> holds the turn's whole content in the order received
    /// (<c>NativeToolCallTranscript</c>): its text blocks are then replayed from the array, not from
    /// <see cref="LlmMessage.Content"/>.
    /// </summary>
    /// <param name="rawThinkingBlocks">A message's <see cref="LlmMessage.RawThinkingBlocks"/>.</param>
    internal static bool CarriesText(string? rawThinkingBlocks)
    {
        if (string.IsNullOrEmpty(rawThinkingBlocks))
            return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(rawThinkingBlocks);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                && document.RootElement.EnumerateArray().Any(block =>
                    block.ValueKind == System.Text.Json.JsonValueKind.Object
                    && block.TryGetProperty("type", out var type)
                    && type.ValueKind == System.Text.Json.JsonValueKind.String
                    && type.GetString() == "text");
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>True when a message of <paramref name="messages"/> carries thinking blocks.</summary>
    /// <param name="messages">The conversation.</param>
    internal static bool HasThinking(IEnumerable<LlmMessage> messages) =>
        messages.Any(m => !string.IsNullOrEmpty(m.RawThinkingBlocks));

    /// <summary>A copy of <paramref name="messages"/> with no thinking block, the caller's array left as it is.</summary>
    /// <param name="messages">The conversation.</param>
    internal static LlmMessage[] WithoutThinking(LlmMessage[] messages)
    {
        var copy = (LlmMessage[])messages.Clone();
        DropFrom(copy, 0);
        return copy;
    }
}
