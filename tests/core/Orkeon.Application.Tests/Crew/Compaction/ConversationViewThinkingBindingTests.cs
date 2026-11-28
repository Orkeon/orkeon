using Orkeon.Application.Crew.Compaction;
using Orkeon.Application.Crew.Execution;
using Orkeon.Domain.SharedKernel.ValueObjects;

namespace Orkeon.Application.Tests.Crew.Compaction;

/// <summary>
/// #498: every rewrite of a loop's conversation - the pruning of a result (crew loop and act), the compaction that keeps
/// recent turns, the trim - drops the signed thinking after the change and keeps the thinking before it.
/// </summary>
public sealed class ConversationViewThinkingBindingTests
{
    private static LlmMessage Thinking(string signature) =>
        new() { Role = "assistant", RawToolCalls = "[]", RawThinkingBlocks = "[{\"type\":\"thinking\",\"thinking\":\"t\",\"signature\":\"" + signature + "\"}]" };

    private static LlmMessage Result(string id) => new() { Role = "tool", Content = "result " + id, ToolCallId = id };

    // 0 system, 1 task, 2 thinking s1, 3 result c1, 4 thinking s2, 5 result c2, 6 thinking s3, 7 result c3.
    private static List<LlmMessage> Conversation() =>
        [LlmMessage.System("sys"), LlmMessage.User("task"), Thinking("s1"), Result("c1"), Thinking("s2"), Result("c2"), Thinking("s3"), Result("c3")];

    private static string?[] Signatures(List<LlmMessage> messages) =>
        messages.Where(m => m.Role == "assistant").Select(m => m.RawThinkingBlocks is null ? null : m.RawThinkingBlocks[^5..^3]).ToArray();

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropTheLaterThinking_WhenTheCrewLoopsPruningReplacesAnOlderResult()
    {
        // Arrange
        var messages = Conversation();
        var view = new LlmConversationView(messages);

        // Act
        var replaced = view.ReplaceToolResult(5, "[pruned]");

        // Assert
        Assert.True(replaced);
        Assert.Equal(["s1", "s2", null], Signatures(messages));
        Assert.Equal("[pruned]", messages[5].Content);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropTheLaterThinking_WhenAnActsPruningReplacesAnOlderResult()
    {
        // Arrange
        var messages = Conversation();
        var view = new ActConversationView(messages);

        // Act
        view.ReplaceToolResult(3, "[pruned]");

        // Assert
        Assert.Equal(["s1", null, null], Signatures(messages));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldKeepEveryBlock_WhenTheReplacedMessageIsNoToolResult()
    {
        // Arrange
        var messages = Conversation();
        var view = new LlmConversationView(messages);

        // Act
        var replaced = view.ReplaceToolResult(4, "[pruned]");

        // Assert
        Assert.False(replaced);
        Assert.Equal(["s1", "s2", "s3"], Signatures(messages));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropTheKeptTurnsThinking_WhenTheCompactionReplacesARangeWithItsSummary()
    {
        // Arrange
        var messages = Conversation();
        var view = new LlmConversationView(messages);

        // Act: the summary replaces messages 4 and 5; 0 to 3 stay as they were.
        view.ReplaceRange(4, 2, "summary");

        // Assert
        Assert.Equal(["s1", null], Signatures(messages));
        Assert.Equal("summary", messages[4].Content);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropTheKeptMessagesThinking_WhenTheTrimRemovesEarlierMessages()
    {
        // Arrange
        var messages = Conversation();

        // Act
        var trimmed = ConversationPolicy.TrimConversationHistory(messages, 6);

        // Assert
        Assert.True(trimmed);
        Assert.False(LlmThinkingBinding.HasThinking(messages));
    }
}
