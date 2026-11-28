namespace Orkeon.Domain.SharedKernel.ValueObjects;

/// <summary>
/// The keys every provider writes under <see cref="LlmResponse.Metadata"/> when a call fails
/// before it produces an answer. Declared once here so the code that writes them (the
/// providers' metadata builder) and the code that reads them (the agent loops, the chat client
/// adapter) name the same strings without a layering dependency between them (LLM-11).
/// </summary>
public static class LlmResponseMetadataKeys
{
    /// <summary>
    /// The provider's own account of the failure — the HTTP error, the elapsed timeout, the
    /// rejected request. Absent from every answer, including an empty one.
    /// </summary>
    public const string Error = "error";

    /// <summary>
    /// The CLR type name of the exception behind <see cref="Error"/>
    /// (<c>TaskCanceledException</c> for an HTTP timeout, <c>HttpRequestException</c> for a
    /// refused request).
    /// </summary>
    public const string ErrorType = "error_type";

    /// <summary>
    /// Set to <see langword="true"/> on a streamed answer whose provider closed the stream
    /// without its finish marker (<c>finish_reason</c> or <c>[DONE]</c>, <c>message_stop</c>,
    /// <c>done: true</c>) after some content had arrived: the answer is served as it came, and
    /// this flag says it may be cut short. A stream closed before any answer is not an answer
    /// at all — it carries <see cref="Error"/> instead (LLM-12).
    /// </summary>
    public const string StreamTruncated = "stream_truncated";

    /// <summary>
    /// The vendor's own reason for ending the answer (<c>stop</c>, <c>length</c>, <c>tool_calls</c>,
    /// <c>content_filter</c>), as the response named it; absent when it named none. <c>length</c> on an
    /// empty or cut answer says the output budget ran out, reasoning included (#353).
    /// </summary>
    public const string FinishReason = "finish_reason";

    /// <summary>
    /// Set to <see langword="true"/> on an answer the provider obtained only by sending the request again without the
    /// signed thinking it replayed, after the vendor refused that thinking as bound to a different conversation
    /// (Anthropic, #498). The caller's history still holds the refused blocks: a caller that keeps its own
    /// conversation sets <see cref="LlmMessage.RawThinkingBlocks"/> to <see langword="null"/> on every message of it,
    /// once, so its next calls send no stale thinking and are not refused again (the native loop and
    /// <c>ctx.llm.act</c> do so themselves).
    /// </summary>
    public const string ThinkingDropped = "thinking_dropped";
}
