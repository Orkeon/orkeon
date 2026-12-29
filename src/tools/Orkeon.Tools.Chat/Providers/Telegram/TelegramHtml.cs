using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Orkeon.Tools.Chat.Providers.Telegram;

/// <summary>
/// The HTML a message was rendered to, in the few tags Telegram takes: bold, italic, strikethrough, code, a
/// preformatted block, a quote and a web link. Paragraphs, headings, lists, rules and tables become lines of text;
/// any other tag is dropped and its text kept. The rendered HTML holds no tag of the model's own: the renderer
/// encodes them.
/// </summary>
internal static partial class TelegramHtml
{
    private static readonly Dictionary<string, string> Kept = new(StringComparer.OrdinalIgnoreCase)
    {
        ["b"] = "b",
        ["strong"] = "b",
        ["i"] = "i",
        ["em"] = "i",
        ["s"] = "s",
        ["del"] = "s",
        ["code"] = "code",
        ["pre"] = "pre",
        ["blockquote"] = "blockquote",
    };

    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "p", "br", "hr", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "blockquote", "table", "thead", "tbody", "tr", "th", "td",
    };

    /// <summary>
    /// The Telegram HTML of <paramref name="html"/>, refused when Telegram would show more than
    /// <see cref="TelegramChatProvider.MaxMessageChars"/> characters.
    /// </summary>
    public static string FromHtml(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var output = new StringBuilder(html.Length);
        var lists = new Stack<int>();
        var links = new Stack<bool>();
        var cell = 0;
        var at = 0;
        foreach (Match tag in Tag().Matches(html))
        {
            output.Append(html, at, tag.Index - at);
            at = tag.Index + tag.Length;
            var closing = tag.Groups["close"].Success;
            // The renderer writes its tags in lower case: another is none of its own, and loses its tag.
            var name = tag.Groups["name"].Value;
            output.Append(Rewrite(name, closing, tag.Groups["attributes"].Value, lists, links, ref cell));
            // The renderer ends the line after a block's tag: the rewritten tag says where lines go.
            if (Blocks.Contains(name) && at < html.Length && html[at] == '\n')
                at++;
        }

        output.Append(html, at, html.Length - at);
        // Blank lines are gathered outside a preformatted block alone: inside, they are the code's.
        var text = QuoteEnd().Replace(Blank().Replace(output.ToString(), match => match.Value.StartsWith('<') ? match.Value : "\n\n"), "</blockquote>").Trim();
        var shown = WebUtility.HtmlDecode(Tag().Replace(text, string.Empty)).Length;
        if (shown == 0)
            throw new ChatToolException(ChatErrorCode.InvalidRequest, "`text` renders to an empty message; nothing was posted.");
        return shown <= TelegramChatProvider.MaxMessageChars
            ? text
            : throw new ChatToolException(
                ChatErrorCode.InvalidRequest,
                string.Create(CultureInfo.InvariantCulture, $"The message shows {shown} characters, and Telegram takes {TelegramChatProvider.MaxMessageChars} at most; nothing was posted. Shorten it, or split it."));
    }

    private static string Rewrite(string name, bool closing, string attributes, Stack<int> lists, Stack<bool> links, ref int cell)
    {
        if (Kept.TryGetValue(name, out var kept))
        {
            // A fenced block's language rides on its code tag, which Telegram reads inside pre alone.
            var language = !closing && kept == "code" && Language().Match(attributes) is { Success: true } match
                ? $" class=\"language-{match.Groups[1].Value}\""
                : string.Empty;
            return closing ? $"</{kept}>{(kept is "pre" or "blockquote" ? "\n" : string.Empty)}" : $"<{kept}{language}>";
        }

        switch (name)
        {
            case "a":
                // A link whose address is not a plain web one keeps its text and loses its tag, the closing one too:
                // Telegram refuses a whole message over one unbalanced tag.
                if (closing)
                    return links.TryPop(out var opened) && opened ? "</a>" : string.Empty;
                var href = Href().Match(attributes);
                links.Push(href.Success);
                return href.Success ? $"<a href=\"{href.Groups[1].Value}\">" : string.Empty;
            case "p":
                return closing ? "\n\n" : string.Empty;
            case "br":
                return "\n";
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                return closing ? "</b>\n\n" : "<b>";
            case "ul":
                if (closing && lists.Count > 0)
                    lists.Pop();
                else if (!closing)
                    lists.Push(-1);
                return closing ? "\n" : string.Empty;
            case "ol":
                if (closing && lists.Count > 0)
                    lists.Pop();
                else if (!closing)
                    lists.Push(Start(attributes));
                return closing ? "\n" : string.Empty;
            case "li":
                return closing ? "\n" : Bullet(lists);
            case "hr":
                return "\n——————\n\n";
            case "tr":
                cell = 0;
                return closing ? "\n" : string.Empty;
            case "td" or "th":
                return closing || cell++ == 0 ? string.Empty : " | ";
            default:
                return string.Empty;
        }
    }

    private static string Bullet(Stack<int> lists)
    {
        if (lists.Count == 0)
            return "• ";
        var indent = new string(' ', 2 * (lists.Count - 1));
        var number = lists.Pop();
        if (number < 0)
        {
            lists.Push(number);
            return $"{indent}• ";
        }

        lists.Push(number + 1);
        return string.Create(CultureInfo.InvariantCulture, $"{indent}{number}. ");
    }

    private static int Start(string attributes) =>
        StartAttribute().Match(attributes) is { Success: true } start && int.TryParse(start.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            ? first
            : 1;

    [GeneratedRegex("<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9]*)(?<attributes>[^>]*)>")]
    private static partial Regex Tag();

    [GeneratedRegex("<pre>[\\s\\S]*?</pre>|\\n{3,}")]
    private static partial Regex Blank();

    [GeneratedRegex("\\s+</blockquote>")]
    private static partial Regex QuoteEnd();

    [GeneratedRegex("href=\"(https?://[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex Href();

    [GeneratedRegex("class=\"language-([A-Za-z0-9_+#.-]{1,32})\"")]
    private static partial Regex Language();

    [GeneratedRegex("start=\"([0-9]{1,6})\"")]
    private static partial Regex StartAttribute();
}
