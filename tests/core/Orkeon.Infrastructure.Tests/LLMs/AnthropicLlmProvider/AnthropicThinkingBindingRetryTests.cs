using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Infrastructure.LLMs;
using Orkeon.Infrastructure.LLMs.ToolCalling;
using Orkeon.Infrastructure.Tests.TestDoubles;

namespace Orkeon.Infrastructure.Tests.LLMs;

/// <summary>
/// #498: a 400 that says a replayed thinking block is bound to a different conversation is sent once more with every
/// thinking block dropped, buffered or streamed; any other 400 is returned as it came, and the second send is the last.
/// </summary>
public sealed class AnthropicThinkingBindingRetryTests
{
    private const string BoundElsewhere =
        "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"messages.2.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation. Remove the block, or set `thinking.block_binding.prefix_mismatch_behavior` to \\\"drop_block\\\".\"}}";

    private const string OtherBadRequest =
        "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"max_tokens: field required\"}}";

    private const string Success =
        "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}";

    private const string StreamedSuccess = """
        data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

        data: {"type":"message_stop"}


        """;

    private static LlmConfig Config() => LlmConfig.Create("claude-opus-5-5", "test-key") with
    {
        BaseUrl = new Uri("https://api.anthropic.com"),
        TimeoutSeconds = 10,
    };

    private static LlmMessage[] Conversation() =>
    [
        LlmMessage.User("List /workspace"),
        new LlmMessage
        {
            Role = "assistant",
            RawToolCalls = "[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"dir_read\",\"input\":{\"path\":\"/workspace\"}}]",
            RawThinkingBlocks = "[{\"type\":\"thinking\",\"thinking\":\"look\",\"signature\":\"sig-1\"},{\"type\":\"redacted_thinking\",\"data\":\"opaque\"}]",
        },
        new LlmMessage { Role = "tool", Content = "[pruned]", ToolCallId = "toolu_1" },
    ];

    // Answers the first request with a 400 of firstError, every later one with secondStatus and secondBody.
    private static TestHttpMessageHandler Answering(string firstError, HttpStatusCode secondStatus, string secondBody, string successMediaType = "application/json")
    {
        var count = 0;
        return new TestHttpMessageHandler(_ =>
        {
            var n = Interlocked.Increment(ref count);
            return n == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(firstError, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(secondStatus) { Content = new StringContent(secondBody, Encoding.UTF8, secondStatus == HttpStatusCode.OK ? successMediaType : "application/json") };
        });
    }

    private static AnthropicLlmProvider NewProvider(TestHttpMessageHandler handler, TestLogger<AnthropicLlmProvider> logger)
    {
        var factory = new TestHttpClientFactory();
        factory.RegisterClient("AnthropicLlmProvider", new HttpClient(handler));
        return new AnthropicLlmProvider(Config(), factory, new AnthropicToolCallingStrategy(), logger);
    }

    private static async Task<string[]> BlockTypesSent(TestHttpMessageHandler handler, int request)
    {
        var body = await handler.CapturedRequests[request].Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Select(b => b.GetProperty("type").GetString()!)
            .ToArray();
    }

    private static async Task<LlmResponse> StreamAsync(AnthropicLlmProvider provider, LlmMessage[] messages)
    {
        LlmResponse? final = null;
        await foreach (var ev in provider.ChatStreamingAsync(messages, Config(), TestContext.Current.CancellationToken))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
        }
        Assert.NotNull(final);
        return final;
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldSendOnceMoreWithoutThinking_WhenTheBufferedCallIsRefusedAsBoundToAnotherConversation()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.OK, Success);
        using var provider = NewProvider(handler, logger);
        var messages = Conversation();

        // Act
        var response = await provider.ChatAsync(messages, Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(response.Error);
        Assert.Equal("ok", response.Content);
        Assert.Equal(2, handler.CapturedRequests.Count);
        Assert.Contains("thinking", await BlockTypesSent(handler, 0));
        Assert.Contains("redacted_thinking", await BlockTypesSent(handler, 0));
        var resent = await BlockTypesSent(handler, 1);
        Assert.DoesNotContain("thinking", resent);
        Assert.DoesNotContain("redacted_thinking", resent);
        Assert.Contains("tool_use", resent);
        Assert.NotNull(messages[1].RawThinkingBlocks);
        Assert.Single(logger.LogEntries, e => e.LogLevel == LogLevel.Warning && e.EventId.Id == 112);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldSendOnlyOnceMore_WhenTheSecondCallIsRefusedTheSameWay()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.BadRequest, BoundElsewhere);
        using var provider = NewProvider(handler, logger);

        // Act
        var response = await provider.ChatAsync(Conversation(), Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, handler.CapturedRequests.Count);
        Assert.Contains("bound to a different conversation", response.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldNotSendAgain_WhenAnotherBadRequestComes()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(OtherBadRequest, HttpStatusCode.OK, Success);
        using var provider = NewProvider(handler, logger);

        // Act
        var response = await provider.ChatAsync(Conversation(), Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(handler.CapturedRequests);
        Assert.Contains("max_tokens: field required", response.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.LogEntries, e => e.EventId.Id == 112);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldNotSendAgain_WhenTheRequestCarriedNoThinking()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.OK, Success);
        using var provider = NewProvider(handler, logger);
        var messages = LlmThinkingBinding.WithoutThinking(Conversation());

        // Act
        var response = await provider.ChatAsync(messages, Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(handler.CapturedRequests);
        Assert.NotNull(response.Error);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldStreamTheSecondAnswerWithoutThinking_WhenTheStreamedCallIsRefusedAsBoundToAnotherConversation()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.OK, StreamedSuccess, "text/event-stream");
        using var provider = NewProvider(handler, logger);

        // Act
        var final = await StreamAsync(provider, Conversation());

        // Assert
        Assert.Null(final.Error);
        Assert.Equal("ok", final.Content);
        Assert.Equal(2, handler.CapturedRequests.Count);
        Assert.DoesNotContain("thinking", await BlockTypesSent(handler, 1));
        Assert.DoesNotContain("redacted_thinking", await BlockTypesSent(handler, 1));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldCompleteWithTheError_WhenTheStreamedCallIsRefusedTwice()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.BadRequest, BoundElsewhere);
        using var provider = NewProvider(handler, logger);

        // Act
        var final = await StreamAsync(provider, Conversation());

        // Assert
        Assert.Equal(2, handler.CapturedRequests.Count);
        Assert.Contains("bound to a different conversation", final.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldNotStreamAgain_WhenAnotherBadRequestComes()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(OtherBadRequest, HttpStatusCode.OK, StreamedSuccess, "text/event-stream");
        using var provider = NewProvider(handler, logger);

        // Act
        var final = await StreamAsync(provider, Conversation());

        // Assert
        Assert.Single(handler.CapturedRequests);
        Assert.NotNull(final.Error);
    }

    private static bool SaysThinkingDropped(LlmResponse response) =>
        response.Metadata.TryGetValue(LlmResponseMetadataKeys.ThinkingDropped, out var flag) && flag is true;

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldTellTheCallerItDroppedTheThinking_WhenTheBufferedOrStreamedResendSucceeds()
    {
        // Arrange
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var buffered = Answering(BoundElsewhere, HttpStatusCode.OK, Success);
        using var streamed = Answering(BoundElsewhere, HttpStatusCode.OK, StreamedSuccess, "text/event-stream");
        using var plain = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(Success, Encoding.UTF8, "application/json") });
        using var bufferedProvider = NewProvider(buffered, logger);
        using var streamedProvider = NewProvider(streamed, logger);
        using var plainProvider = NewProvider(plain, logger);

        // Act
        var resent = await bufferedProvider.ChatAsync(Conversation(), Config(), TestContext.Current.CancellationToken);
        var streamedResent = await StreamAsync(streamedProvider, Conversation());
        var firstTime = await plainProvider.ChatAsync(Conversation(), Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(SaysThinkingDropped(resent));
        Assert.True(SaysThinkingDropped(streamedResent));
        Assert.False(SaysThinkingDropped(firstTime));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldSendNoStaleThinkingAndNoResend_WhenTheCallerAppliesTheRecoveryBeforeItsNextCall()
    {
        // Arrange: the first request is refused, every later one answers.
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere, HttpStatusCode.OK, Success);
        using var provider = NewProvider(handler, logger);
        var history = Conversation().ToList();

        // Act: the loop's two calls, the recovery applied to its history between them.
        var first = await provider.ChatAsync([.. history], Config(), TestContext.Current.CancellationToken);
        Assert.True(LlmThinkingBinding.ApplyRecovery(first, history));
        history.Add(new LlmMessage { Role = "assistant", Content = first.Content });
        history.Add(LlmMessage.User("next"));
        var second = await provider.ChatAsync([.. history], Config(), TestContext.Current.CancellationToken);

        // Assert: three requests in all, the third with no stale block and answered first time.
        Assert.Equal(3, handler.CapturedRequests.Count);
        Assert.DoesNotContain("thinking", await BlockTypesSent(handler, 2));
        Assert.DoesNotContain("redacted_thinking", await BlockTypesSent(handler, 2));
        Assert.False(SaysThinkingDropped(second));
        Assert.Single(logger.LogEntries, e => e.EventId.Id == 112);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldNotSendAgain_WhenTheErrorIsNotAnInvalidRequest()
    {
        // Arrange: the same words under another error type are not the prefix check's refusal.
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var handler = Answering(BoundElsewhere.Replace("invalid_request_error", "api_error", StringComparison.Ordinal),
            HttpStatusCode.OK, Success);
        using var provider = NewProvider(handler, logger);

        // Act
        var response = await provider.ChatAsync(Conversation(), Config(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(handler.CapturedRequests);
        Assert.NotNull(response.Error);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldStopAtTheCancellation_WhenTheCallIsCancelledDuringTheResend()
    {
        // Arrange: the caller cancels while the resend is in flight.
        var logger = new TestLogger<AnthropicLlmProvider>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var count = 0;
        using var handler = new TestHttpMessageHandler(_ =>
        {
            if (Interlocked.Increment(ref count) == 1)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(BoundElsewhere, Encoding.UTF8, "application/json") };
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        using var provider = NewProvider(handler, logger);

        // Act
        var response = await provider.ChatAsync(Conversation(), Config(), cts.Token);

        // Assert: two sends, never a third; the call fails as any cancelled call does, with no recovery to carry over.
        Assert.Equal(2, handler.CapturedRequests.Count);
        Assert.NotNull(response.Error);
        Assert.Equal(nameof(OperationCanceledException), response.ErrorType);
        Assert.False(SaysThinkingDropped(response));
    }
}
