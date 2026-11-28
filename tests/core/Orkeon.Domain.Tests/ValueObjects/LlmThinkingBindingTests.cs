using Orkeon.Domain.SharedKernel.ValueObjects;

namespace Orkeon.Domain.Tests.ValueObjects;

/// <summary>#498: a rewrite at an index drops the signed thinking from that index on, and keeps the thinking before it.</summary>
public sealed class LlmThinkingBindingTests
{
    private static LlmMessage Thinking(string signature) =>
        new() { Role = "assistant", RawToolCalls = "[]", RawThinkingBlocks = "[{\"type\":\"thinking\",\"thinking\":\"t\",\"signature\":\"" + signature + "\"}]" };

    private static List<LlmMessage> Conversation() =>
    [
        LlmMessage.System("sys"),
        LlmMessage.User("task"),
        Thinking("s1"),
        new() { Role = "tool", Content = "r1", ToolCallId = "c1" },
        Thinking("s2"),
        new() { Role = "tool", Content = "r2", ToolCallId = "c2" },
        Thinking("s3"),
    ];

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropEveryLaterBlockAndKeepTheEarlier_WhenAMessageInTheMiddleChanged()
    {
        // Arrange
        var messages = Conversation();

        // Act
        var dropped = LlmThinkingBinding.DropFrom(messages, 3);

        // Assert
        Assert.Equal(2, dropped);
        Assert.Contains("s1", messages[2].RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Null(messages[4].RawThinkingBlocks);
        Assert.Null(messages[6].RawThinkingBlocks);
        Assert.Equal("[]", messages[4].RawToolCalls);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldDropEveryBlock_WhenTheSystemPromptOrTheToolsChanged()
    {
        // Arrange
        var messages = Conversation();

        // Act
        LlmThinkingBinding.DropFrom(messages, 0);

        // Assert
        Assert.False(LlmThinkingBinding.HasThinking(messages));
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldLeaveTheCallersArrayWhole_WhenACopyWithoutThinkingIsTaken()
    {
        // Arrange
        var messages = Conversation().ToArray();

        // Act
        var copy = LlmThinkingBinding.WithoutThinking(messages);

        // Assert
        Assert.False(LlmThinkingBinding.HasThinking(copy));
        Assert.True(LlmThinkingBinding.HasThinking(messages));
        Assert.Equal(messages.Length, copy.Length);
    }
}
