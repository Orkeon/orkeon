using Orkeon.Tools.Chat.Providers.Telegram;
using Orkeon.Tools.Chat.Text;

namespace Orkeon.Tools.Chat.Tests.Providers;

/// <summary>The rendered HTML of a message, in the tags Telegram takes.</summary>
public sealed class TelegramHtmlTests
{
    [Theory]
    [InlineData("**bold** _it_ ~~gone~~ `code`", "<b>bold</b> <i>it</i> <s>gone</s> <code>code</code>")]
    [InlineData("# Title\n\nfirst\n\nsecond", "<b>Title</b>\n\nfirst\n\nsecond")]
    [InlineData("- a\n- b", "• a\n• b")]
    [InlineData("3. a\n4. b", "3. a\n4. b")]
    [InlineData("- a\n  - b", "• a\n  • b")]
    [InlineData("```csharp\nvar x = 1 < 2;\n```", "<pre><code class=\"language-csharp\">var x = 1 &lt; 2;\n</code></pre>")]
    [InlineData("> quoted\n\nafter", "<blockquote>quoted</blockquote>\nafter")]
    [InlineData("[site](https://example.org/a?b=1&c=2)", "<a href=\"https://example.org/a?b=1&amp;c=2\">site</a>")]
    [InlineData("[bad](javascript:alert(1))", "bad")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |", "a | b\n1 | 2")]
    [InlineData("<script>x</script>", "&lt;script&gt;x&lt;/script&gt;")]
    [InlineData("[x](< https://example.org>) after", "x after")]
    [InlineData("```\na\n\n\n\nb\n```", "<pre><code>a\n\n\n\nb\n</code></pre>")]
    public void ShouldKeepOnlyTheTagsTelegramTakes_WhenMarkdownIsRendered(string markdown, string expected) =>
        Assert.Equal(expected, TelegramHtml.FromHtml(MarkdownRenderer.FromMarkdown(markdown)));

    [Fact]
    public void ShouldRefuseTheMessage_WhenTelegramWouldShowMoreThanItTakes()
    {
        var refusal = Assert.Throws<ChatToolException>(() => TelegramHtml.FromHtml(MarkdownRenderer.FromText(new string('a', TelegramChatProvider.MaxMessageChars + 1))));

        Assert.Equal(ChatErrorCode.InvalidRequest, refusal.Code);
        Assert.Contains("4096", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldCountTheCharactersShown_WhenTheTextHoldsEntities() =>
        Assert.Equal(TelegramChatProvider.MaxMessageChars, System.Net.WebUtility.HtmlDecode(TelegramHtml.FromHtml(MarkdownRenderer.FromText(new string('<', TelegramChatProvider.MaxMessageChars)))).Length);
}
