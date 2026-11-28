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
