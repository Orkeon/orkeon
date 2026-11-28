using System.Net;
using System.Text;
using System.Text.Json;
using Orkeon.Application.Crew.Execution;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Infrastructure.LLMs;
using Orkeon.Infrastructure.LLMs.ToolCalling;
using Orkeon.Infrastructure.Tests.TestDoubles;

namespace Orkeon.Infrastructure.Tests.LLMs;

/// <summary>
/// R-08 / R-46 - an assistant tool-call turn replayed to Anthropic keeps its signed thinking
/// blocks unchanged and first, and a malformed tool call in a replayed turn is refused by name.
/// </summary>
public class AnthropicThinkingReplayTests
{
    private const string ThinkingText = "Let me look at the directory first.";
    private const string Signature = "EuYBCkQYAiJA-signature-opaque==";
    private const string RedactedData = "EmwKAhgBEgy3va3pzix/LafPsn4aDFIT2Xlxh0L5L8rLVyIwxtE3rAFBa8cr3qpP";

    private static readonly LlmConfig DefaultConfig = LlmConfig.Create("claude-haiku-5-5", "test-key");

    private static LlmConfig HttpConfig() => LlmConfig.Create("claude-haiku-5-5", "test-key") with
    {
        BaseUrl = new Uri("https://api.anthropic.com"),
        TimeoutSeconds = 10
    };

    private static AnthropicLlmProvider NewProvider(TestHttpMessageHandler handler, LlmConfig config)
    {
        var factory = new TestHttpClientFactory();
        factory.RegisterClient("AnthropicLlmProvider", new HttpClient(handler));
        return new AnthropicLlmProvider(config, factory, new AnthropicToolCallingStrategy());
    }

    private static TestHttpMessageHandler Respond(string body, string mediaType) =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        });

    private static LlmMessage[] ReplayConversation(LlmResponse response)
    {
        Assert.NotNull(response.RawResponseBody);
        using var bodyDoc = JsonDocument.Parse(response.RawResponseBody);
        var turn = NativeToolCallTranscript.AssistantTurn(response, bodyDoc.RootElement);
        return
        [
            LlmMessage.User("List /workspace"),
            turn,
            new LlmMessage { Role = "tool", Content = "a.cs", ToolCallId = "toolu_1" },
        ];
    }

    private static JsonElement ReplayedAssistantContent(LlmMessage[] messages)
    {
        var (conversation, _) = AnthropicLlmProvider.SeparateSystemMessages(messages, DefaultConfig);
        var json = JsonSerializer.Serialize(conversation[1]);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("assistant", doc.RootElement.GetProperty("role").GetString());
        return doc.RootElement.GetProperty("content").Clone();
    }

    [Fact]
    [Trait("BR", "R-08")]
    public async Task ShouldReplaySignedThinkingFirst_WhenBufferedTurnHadThinkingAndToolUse()
    {
        // Arrange
        var body = $$$"""
            {"content":[{"type":"thinking","thinking":"{{{ThinkingText}}}","signature":"{{{Signature}}}"},
            {"type":"text","text":"Reading."},
            {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}}],
            "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
            """;
        using var handler = Respond(body, "application/json");
        using var provider = NewProvider(handler, HttpConfig());
        var response = await provider.ChatAsync([LlmMessage.User("List /workspace")], HttpConfig(),
            TestContext.Current.CancellationToken);

        // Act
        var content = ReplayedAssistantContent(ReplayConversation(response));

        // Assert
        var blocks = content.EnumerateArray().ToArray();
        Assert.Equal("thinking", blocks[0].GetProperty("type").GetString());
        Assert.Equal(ThinkingText, blocks[0].GetProperty("thinking").GetString());
        Assert.Equal(Signature, blocks[0].GetProperty("signature").GetString());
        Assert.Equal("tool_use", blocks[^1].GetProperty("type").GetString());
        Assert.Equal("toolu_1", blocks[^1].GetProperty("id").GetString());
    }

    [Fact]
    [Trait("BR", "R-08")]
    public async Task ShouldReplaySignedThinkingFirst_WhenStreamedTurnHadSignatureDelta()
    {
        // Arrange
        const string sse = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Let me look at "}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"the directory first."}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"EuYBCkQYAiJA-signature-opaque=="}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/workspace\"}"}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}

            data: {"type":"message_stop"}


            """;
        using var handler = Respond(sse, "text/event-stream");
        using var provider = NewProvider(handler, HttpConfig());
        LlmResponse? final = null;
        await foreach (var ev in provider.ChatStreamingAsync([LlmMessage.User("List /workspace")], HttpConfig(),
                           TestContext.Current.CancellationToken))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
        }

        // Act
        Assert.NotNull(final);
        var content = ReplayedAssistantContent(ReplayConversation(final));

        // Assert
        var blocks = content.EnumerateArray().ToArray();
        Assert.Equal("thinking", blocks[0].GetProperty("type").GetString());
        Assert.Equal(ThinkingText, blocks[0].GetProperty("thinking").GetString());
        Assert.Equal(Signature, blocks[0].GetProperty("signature").GetString());
        Assert.Equal("tool_use", blocks[^1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShouldKeepStreamedStopReason_WhenRawBodyIsRebuilt()
    {
        // Arrange - a tool call cut by the output budget: the stream says max_tokens, not tool_use
        const string sse = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/workspace\"}"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":7}}

            data: {"type":"message_stop"}


            """;
        using var handler = Respond(sse, "text/event-stream");
        using var provider = NewProvider(handler, HttpConfig());
        LlmResponse? final = null;

        // Act
        await foreach (var ev in provider.ChatStreamingAsync([LlmMessage.User("List /workspace")], HttpConfig(),
                           TestContext.Current.CancellationToken))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
        }

        // Assert
        Assert.NotNull(final);
        Assert.NotNull(final.RawResponseBody);
        using var body = JsonDocument.Parse(final.RawResponseBody);
        Assert.Equal("max_tokens", body.RootElement.GetProperty("stop_reason").GetString());
    }

    [Fact]
    [Trait("BR", "R-08")]
    public async Task ShouldReplayRedactedThinkingUnchanged_WhenTurnHadRedactedBlock()
    {
        // Arrange - received order: signed thinking, redacted, then tool_use
        var body = $$$"""
            {"content":[{"type":"thinking","thinking":"{{{ThinkingText}}}","signature":"{{{Signature}}}"},
            {"type":"redacted_thinking","data":"{{{RedactedData}}}"},
            {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}}],
            "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
            """;
        using var handler = Respond(body, "application/json");
        using var provider = NewProvider(handler, HttpConfig());
        var response = await provider.ChatAsync([LlmMessage.User("List /workspace")], HttpConfig(),
            TestContext.Current.CancellationToken);

        // Act
        var content = ReplayedAssistantContent(ReplayConversation(response));

        // Assert
        var blocks = content.EnumerateArray().ToArray();
        Assert.Equal(3, blocks.Length);
        Assert.Equal("thinking", blocks[0].GetProperty("type").GetString());
        Assert.Equal(Signature, blocks[0].GetProperty("signature").GetString());
        Assert.Equal("redacted_thinking", blocks[1].GetProperty("type").GetString());
        Assert.Equal(RedactedData, blocks[1].GetProperty("data").GetString());
        Assert.Equal("tool_use", blocks[2].GetProperty("type").GetString());
    }

    [Fact]
    [Trait("BR", "R-08")]
    [Trait("Category", "Integration")]
    public async Task ShouldReplayThinkingAgainstRealApi_WhenKeyIsSet()
    {
        // Arrange
        var envValue = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        Assert.SkipWhen(string.IsNullOrEmpty(envValue), "ANTHROPIC_API_KEY is not set");
        var tool = new ToolSchema(
            Name: "dir_read",
            Description: "Lists the files of a directory",
            Parameters: new Dictionary<string, ParameterSchema>
            {
                ["path"] = new ParameterSchema(Type: "string", Description: "The directory path", Required: true)
            });
        var config = LlmConfig.Create("claude-haiku-5-5", envValue!) with
        {
            BaseUrl = new Uri("https://api.anthropic.com"),
            Tools = new List<ToolSchema> { tool },
            ToolMode = ToolCallMode.Auto,
            TimeoutSeconds = 120,
            Thinking = new LlmThinkingConfig { Enabled = true }
        };
        using var provider = new AnthropicLlmProvider(config, new TestHttpClientFactory(), new AnthropicToolCallingStrategy());
        var ct = TestContext.Current.CancellationToken;
        const string prompt = "Use the dir_read tool on /workspace, then tell me what you found.";
        var first = await provider.ChatAsync([LlmMessage.User(prompt)], config, ct);
        Assert.False(first.Metadata?.ContainsKey("error") ?? false);
        Assert.NotNull(first.RawResponseBody);
        using var doc = JsonDocument.Parse(first.RawResponseBody);
        var id = doc.RootElement.GetProperty("content").EnumerateArray()
            .First(b => b.GetProperty("type").GetString() == "tool_use").GetProperty("id").GetString();

        // Act
        var second = await provider.ChatAsync(
        [
            LlmMessage.User(prompt),
            NativeToolCallTranscript.AssistantTurn(first, doc.RootElement),
            new LlmMessage { Role = "tool", Content = "a.cs b.cs", ToolCallId = id },
        ], config, ct);

        // Assert
        Assert.False(second.Metadata?.ContainsKey("error") ?? false);
        Assert.False(string.IsNullOrEmpty(second.Content));
    }

    [Fact]
    [Trait("BR", "R-46")]
    public void ShouldRefuseReplay_WhenToolCallHasNoId()
    {
        // Arrange - the second call (index 1) has no id
        var messages = new[]
        {
            LlmMessage.User("Task"),
            new LlmMessage
            {
                Role = "assistant",
                Content = "",
                RawToolCalls = """[{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}},{"type":"tool_use","name":"grep","input":{}}]"""
            },
            new LlmMessage { Role = "tool", Content = "x", ToolCallId = "toolu_1" },
        };

        // Act
        var ex = Assert.ThrowsAny<Exception>(() => AnthropicLlmProvider.SeparateSystemMessages(messages, DefaultConfig));

        // Assert - structured, not a bare KeyNotFoundException, naming index, name and field
        Assert.IsNotType<KeyNotFoundException>(ex);
        Assert.Contains("1", ex.Message);
        Assert.Contains("grep", ex.Message);
        Assert.Contains("'id'", ex.Message);
    }

    [Fact]
    [Trait("BR", "R-46")]
    public void ShouldRefuseReplay_WhenToolCallArgumentsAreNotAnObject()
    {
        // Arrange - OpenAI shape whose arguments string parses to an array
        var messages = new[]
        {
            LlmMessage.User("Task"),
            new LlmMessage
            {
                Role = "assistant",
                Content = "",
                RawToolCalls = """[{"id":"call_1","function":{"name":"grep","arguments":"[1]"}}]"""
            },
            new LlmMessage { Role = "tool", Content = "x", ToolCallId = "call_1" },
        };

        // Act
        var ex = Assert.ThrowsAny<Exception>(() => AnthropicLlmProvider.SeparateSystemMessages(messages, DefaultConfig));

        // Assert
        Assert.Contains("0", ex.Message);
        Assert.Contains("grep", ex.Message);
        Assert.Contains("'arguments'", ex.Message);
    }

    /// <summary>
    /// An Anthropic provider built by hand without a strategy sends the agent's tools natively,
    /// as the one <c>LlmProviderFactory</c> builds does (#367).
    /// </summary>
    [Fact]
    [Trait("BR", "CH-367")]
    public async Task ShouldSendTheTools_WhenBuiltWithoutAStrategy()
    {
        using var handler = TestHttpMessageHandler.CreateWithResponse(HttpStatusCode.OK, """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5",
             "content":[{"type":"text","text":"hi"}],"stop_reason":"end_turn",
             "usage":{"input_tokens":1,"output_tokens":1}}
            """);
        var factory = new TestHttpClientFactory();
        factory.RegisterClient("AnthropicLlmProvider", new HttpClient(handler));
        var config = HttpConfig() with { Tools = [new ToolSchema("get_weather", "Get the weather", [])] };
        using var provider = new AnthropicLlmProvider(config, factory);

        await provider.ChatAsync([LlmMessage.User("weather?")], config, TestContext.Current.CancellationToken);

        var raw = await handler.CapturedRequests.Single().Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("get_weather", doc.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());
    }

    /// <summary>
    /// The constructor taking a resilience policy and a strategy together: a <see langword="null"/>
    /// strategy sends no <c>tools</c>, the native one sends them (#367).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("BR", "CH-367")]
    public async Task ShouldHonourTheStrategy_WhenBuiltWithAPolicyAndAStrategy(bool withStrategy)
    {
        using var handler = TestHttpMessageHandler.CreateWithResponse(HttpStatusCode.OK, """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5",
             "content":[{"type":"text","text":"hi"}],"stop_reason":"end_turn",
             "usage":{"input_tokens":1,"output_tokens":1}}
            """);
        var factory = new TestHttpClientFactory();
        factory.RegisterClient("AnthropicLlmProvider", new HttpClient(handler));
        var config = HttpConfig() with { Tools = [new ToolSchema("get_weather", "Get the weather", [])] };
        using var provider = new AnthropicLlmProvider(
            config, factory, Polly.Policy.NoOpAsync<HttpResponseMessage>(),
            withStrategy ? AnthropicToolCallingStrategy.Default : null);

        await provider.ChatAsync([LlmMessage.User("weather?")], config, TestContext.Current.CancellationToken);

        var raw = await handler.CapturedRequests.Single().Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(raw);
        if (withStrategy)
            Assert.Equal("get_weather", doc.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());
        else
            Assert.False(doc.RootElement.TryGetProperty("tools", out _), "Payload should NOT contain 'tools' when the strategy is null");
    }

    private static string[] Shape(JsonElement content) =>
        [.. content.EnumerateArray().Select(b => b.GetProperty("type").GetString() + ":"
            + (b.TryGetProperty("signature", out var sig) ? sig.GetString() : b.TryGetProperty("text", out var text) ? text.GetString() : b.TryGetProperty("id", out var id) ? id.GetString() : ""))];

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayTheContentInTheOrderReceived_WhenABufferedTurnHasThinkingAfterText()
    {
        // Arrange
        const string body = """
            {"content":[{"type":"thinking","thinking":"","signature":"sig-a"},
            {"type":"text","text":"First."},
            {"type":"thinking","thinking":"","signature":"sig-b"},
            {"type":"text","text":"Then."},
            {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}}],
            "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
            """;
        using var handler = Respond(body, "application/json");
        using var provider = NewProvider(handler, HttpConfig());
        var response = await provider.ChatAsync([LlmMessage.User("List /workspace")], HttpConfig(),
            TestContext.Current.CancellationToken);

        // Act
        var content = ReplayedAssistantContent(ReplayConversation(response));

        // Assert
        Assert.Equal(["thinking:sig-a", "text:First.", "thinking:sig-b", "text:Then.", "tool_use:toolu_1"], Shape(content));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayTheContentInTheOrderStreamed_WhenAStreamedTurnHasThinkingAfterText()
    {
        // Arrange
        const string sse = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-a"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"First."}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"content_block_start","index":2,"content_block":{"type":"thinking","thinking":""}}

            data: {"type":"content_block_delta","index":2,"delta":{"type":"signature_delta","signature":"sig-b"}}

            data: {"type":"content_block_stop","index":2}

            data: {"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}}}

            data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/workspace\"}"}}

            data: {"type":"content_block_stop","index":3}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}

            data: {"type":"message_stop"}


            """;
        using var handler = Respond(sse, "text/event-stream");
        using var provider = NewProvider(handler, HttpConfig());
        LlmResponse? final = null;
        await foreach (var ev in provider.ChatStreamingAsync([LlmMessage.User("List /workspace")], HttpConfig(),
                           TestContext.Current.CancellationToken))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
        }

        // Act
        Assert.NotNull(final);
        var content = ReplayedAssistantContent(ReplayConversation(final));

        // Assert
        Assert.Equal("First.", final.Content);
        Assert.Equal(["thinking:sig-a", "text:First.", "thinking:sig-b", "tool_use:toolu_1"], Shape(content));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldKeepTheThinkingFirstThenTheText_WhenNoTextComesBeforeAThinkingBlock()
    {
        // Arrange
        const string body = """
            {"content":[{"type":"thinking","thinking":"","signature":"sig-a"},
            {"type":"text","text":"Reading."},
            {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}}],
            "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
            """;
        using var handler = Respond(body, "application/json");
        using var provider = NewProvider(handler, HttpConfig());
        var response = await provider.ChatAsync([LlmMessage.User("List /workspace")], HttpConfig(),
            TestContext.Current.CancellationToken);

        // Act
        var turn = ReplayConversation(response)[1];
        var content = ReplayedAssistantContent(ReplayConversation(response));

        // Assert: the thinking array holds the thinking alone, the text is the message's content.
        Assert.DoesNotContain("\"text\"", turn.RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Equal(["thinking:sig-a", "text:Reading.", "tool_use:toolu_1"], Shape(content));
    }

    private static async Task<LlmResponse> StreamAsync(string sse)
    {
        using var handler = Respond(sse, "text/event-stream");
        using var provider = NewProvider(handler, HttpConfig());
        LlmResponse? final = null;
        await foreach (var ev in provider.ChatStreamingAsync([LlmMessage.User("List /workspace")], HttpConfig(),
                           TestContext.Current.CancellationToken))
        {
            if (ev.Kind == LlmStreamEventKind.Completed)
                final = ev.FinalResponse;
        }
        Assert.NotNull(final);
        return final;
    }

    private static async Task<LlmResponse> BufferAsync(string body)
    {
        using var handler = Respond(body, "application/json");
        using var provider = NewProvider(handler, HttpConfig());
        return await provider.ChatAsync([LlmMessage.User("List /workspace")], HttpConfig(),
            TestContext.Current.CancellationToken);
    }

    private static LlmMessage[] ReplayTwoCalls(LlmResponse response)
    {
        var messages = ReplayConversation(response);
        return [.. messages, new LlmMessage { Role = "tool", Content = "b.cs", ToolCallId = "toolu_2" }];
    }

    private const string ThinkingBetweenToolCallsBody = """
        {"content":[{"type":"thinking","thinking":"","signature":"sig-a"},
        {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}},
        {"type":"thinking","thinking":"","signature":"sig-b"},
        {"type":"tool_use","id":"toolu_2","name":"dir_read","input":{"path":"/output"}}],
        "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
        """;

    private const string ThinkingBetweenToolCallsStream = """
        data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-a"}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}}}

        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/workspace\"}"}}

        data: {"type":"content_block_stop","index":1}

        data: {"type":"content_block_start","index":2,"content_block":{"type":"thinking","thinking":""}}

        data: {"type":"content_block_delta","index":2,"delta":{"type":"signature_delta","signature":"sig-b"}}

        data: {"type":"content_block_stop","index":2}

        data: {"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_2","name":"dir_read","input":{}}}

        data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/output\"}"}}

        data: {"type":"content_block_stop","index":3}

        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}

        data: {"type":"message_stop"}


        """;

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayEachToolCallInPlace_WhenABufferedTurnHasThinkingBetweenToolCalls()
    {
        // Arrange
        var response = await BufferAsync(ThinkingBetweenToolCallsBody);

        // Act
        var content = ReplayedAssistantContent(ReplayTwoCalls(response));

        // Assert
        Assert.Equal(["thinking:sig-a", "tool_use:toolu_1", "thinking:sig-b", "tool_use:toolu_2"], Shape(content));
        Assert.Equal("/output", content[3].GetProperty("input").GetProperty("path").GetString());
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayEachToolCallInPlace_WhenAStreamedTurnHasThinkingBetweenToolCalls()
    {
        // Arrange
        var response = await StreamAsync(ThinkingBetweenToolCallsStream);

        // Act
        var content = ReplayedAssistantContent(ReplayTwoCalls(response));

        // Assert
        Assert.Equal(["thinking:sig-a", "tool_use:toolu_1", "thinking:sig-b", "tool_use:toolu_2"], Shape(content));
        Assert.Equal("/output", content[3].GetProperty("input").GetProperty("path").GetString());
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayTheSameBlocksAndContent_WhenTheTurnCameBufferedOrStreamed()
    {
        // Arrange: an empty text block, then two text blocks around a thinking block.
        const string body = """
            {"content":[{"type":"thinking","thinking":"","signature":"sig-a"},
            {"type":"text","text":""},
            {"type":"text","text":"First."},
            {"type":"thinking","thinking":"","signature":"sig-b"},
            {"type":"text","text":"Then."},
            {"type":"tool_use","id":"toolu_1","name":"dir_read","input":{"path":"/workspace"}}],
            "stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":7}}
            """;
        const string sse = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-a"}}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"First."}}

            data: {"type":"content_block_start","index":3,"content_block":{"type":"thinking","thinking":""}}

            data: {"type":"content_block_delta","index":3,"delta":{"type":"signature_delta","signature":"sig-b"}}

            data: {"type":"content_block_start","index":4,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_delta","index":4,"delta":{"type":"text_delta","text":"Then."}}

            data: {"type":"content_block_start","index":5,"content_block":{"type":"tool_use","id":"toolu_1","name":"dir_read","input":{}}}

            data: {"type":"content_block_delta","index":5,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"/workspace\"}"}}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}

            data: {"type":"message_stop"}


            """;

        // Act
        var buffered = await BufferAsync(body);
        var streamed = await StreamAsync(sse);
        var bufferedContent = ReplayedAssistantContent(ReplayConversation(buffered));
        var streamedContent = ReplayedAssistantContent(ReplayConversation(streamed));

        // Assert: every block as received, the empty text block too, and the text of every block as the content.
        string[] expected = ["thinking:sig-a", "text:", "text:First.", "thinking:sig-b", "text:Then.", "tool_use:toolu_1"];
        Assert.Equal(expected, Shape(bufferedContent));
        Assert.Equal(expected, Shape(streamedContent));
        Assert.Equal("First.Then.", buffered.Content);
        Assert.Equal("First.Then.", streamed.Content);
    }
}
