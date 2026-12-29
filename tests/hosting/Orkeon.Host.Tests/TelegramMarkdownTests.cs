using Orkeon.Host.Gateway;

namespace Orkeon.Host.Tests;

/// <summary>An answer's Markdown as Telegram's HTML subset, cut into messages Telegram takes (#554).</summary>
public sealed class TelegramMarkdownTests
{
    [Theory]
    [InlineData("**bold**", "<b>bold</b>")]
    [InlineData("*italic* and _also_", "<i>italic</i> and <i>also</i>")]
    [InlineData("~~gone~~", "<s>gone</s>")]
    [InlineData("call `a < b && c`", "call <code>a &lt; b &amp;&amp; c</code>")]
    [InlineData("see [the docs](https://example.org/a_b_c)", "see <a href=\"https://example.org/a_b_c\">the docs</a>")]
    [InlineData("**bold with _italic_ inside**", "<b>bold with <i>italic</i> inside</b>")]
    [InlineData("[`README`](https://x.org)", "<a href=\"https://x.org\"><code>README</code></a>")]
    public void ShouldRenderEmphasis_WhenProseUsesWhatTelegramKnows(string markdown, string html) =>
        Assert.Equal(html, Assert.Single(TelegramMarkdown.ToMessages(markdown)));

    [Theory]
    [InlineData("snake_case_name stays", "snake_case_name stays")]
    [InlineData("2 * 3 * 4", "2 * 3 * 4")]
    [InlineData("<script>alert(1)</script>", "&lt;script&gt;alert(1)&lt;/script&gt;")]
    [InlineData("[click](javascript:alert(1))", "[click](javascript:alert(1))")]
    [InlineData("a \"quoted\" word", "a &quot;quoted&quot; word")]
    public void ShouldShowTextAsWritten_WhenItIsNoEmphasis(string markdown, string html) =>
        Assert.Equal(html, Assert.Single(TelegramMarkdown.ToMessages(markdown)));

    [Fact]
    public void ShouldRenderBoldText_WhenLineIsAHeading()
    {
        Assert.Equal("<b>Results</b>\nAll good.", Assert.Single(TelegramMarkdown.ToMessages("## Results\nAll good.")));
    }

    [Fact]
    public void ShouldRenderPreBlockWithLanguage_WhenTextHasAFence()
    {
        var html = Assert.Single(TelegramMarkdown.ToMessages("Code:\n```csharp\nvar x = a < b && **c**;\n```\nDone."));

        Assert.Equal(
            "Code:\n<pre><code class=\"language-csharp\">var x = a &lt; b &amp;&amp; **c**;</code></pre>\nDone.",
            html);
    }

    [Fact]
    public void ShouldRenderPreBlock_WhenTextHasATable()
    {
        var html = Assert.Single(TelegramMarkdown.ToMessages("| a | b |\n|---|---|\n| 1 | 2 |"));

        Assert.Equal("<pre>| a | b |\n|---|---|\n| 1 | 2 |</pre>", html);
    }

    [Fact]
    public void ShouldRenderBlockquote_WhenTextHasAQuote()
    {
        Assert.Equal("<blockquote>said\n<b>this</b></blockquote>", Assert.Single(TelegramMarkdown.ToMessages("> said\n> **this**")));
    }

    [Fact]
    public void ShouldCutIntoMessages_WhenAnswerIsLongerThanOne()
    {
        var markdown = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"Line {i} of the answer, with **some** words."));

        var messages = TelegramMarkdown.ToMessages(markdown);

        Assert.True(messages.Count > 1);
        Assert.All(messages, m => Assert.InRange(m.Length, 1, TelegramMarkdown.MessageLimit));
        Assert.Contains("Line 0 of", messages[0], StringComparison.Ordinal);
        Assert.Contains("Line 499 of", messages[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldCloseAndReopenBlock_WhenItIsCutBetweenMessages()
    {
        var markdown = "```\n" + string.Join("\n", Enumerable.Range(0, 400).Select(i => $"code line {i} <x>")) + "\n```";

        var messages = TelegramMarkdown.ToMessages(markdown);

        Assert.True(messages.Count > 1);
        Assert.All(messages, m =>
        {
            Assert.StartsWith("<pre>", m, StringComparison.Ordinal);
            Assert.EndsWith("</pre>", m, StringComparison.Ordinal);
            Assert.InRange(m.Length, 1, TelegramMarkdown.MessageLimit);
        });
    }

    [Fact]
    public void ShouldCutAsPlainText_WhenOneLineIsLongerThanAMessage()
    {
        var messages = TelegramMarkdown.ToMessages(new string('&', 3000));

        Assert.True(messages.Count > 1);
        Assert.All(messages, m => Assert.InRange(m.Length, 1, TelegramMarkdown.MessageLimit));
        Assert.Equal(3000, messages.Sum(m => m.Split("&amp;").Length - 1));
    }

    [Fact]
    public void ShouldSaySomething_WhenAnswerIsEmpty()
    {
        Assert.Equal("(no output)", Assert.Single(TelegramMarkdown.ToMessages("  \n ")));
    }

    [Fact]
    public void ShouldGiveWhatItShows_WhenAskedForThePlainForm()
    {
        Assert.Equal("a < b and bold", TelegramMarkdown.ToPlain("a &lt; b and <b>bold</b>"));
    }
}
