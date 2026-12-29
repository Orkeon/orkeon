using System.Text;
using System.Text.RegularExpressions;

namespace Orkeon.Host.Gateway;

/// <summary>
/// The Markdown of an answer as Telegram's HTML subset (<c>parse_mode: HTML</c>), cut into messages Telegram takes.
/// <para>
/// Telegram knows bold, italic, underline, strike, code, <c>pre</c>, links and quotes, and no heading, list or table:
/// a heading becomes bold text, a list keeps its marks, and a table, whose columns only a fixed font keeps, a
/// <c>pre</c> block. Everything else is escaped: HTML a model wrote shows as it was written. A link goes to http or
/// https only, and Telegram shows no preview of it (the channel turns them off).
/// </para>
/// <para>
/// A message holds 4,096 characters at most once its entities are parsed; the HTML is held to that length, which is
/// never shorter. A block cut between two messages is closed in the first and opened again in the second.
/// </para>
/// </summary>
internal static partial class TelegramMarkdown
{
    /// <summary>The longest text of one message.</summary>
    public const int MessageLimit = 4096;

    private const char Hold = '\u0001';

    private enum Kind
    {
        Text,
        Pre,
        Quote,
    }

    /// <summary>The text as messages of Telegram's HTML, each <paramref name="limit"/> characters at most.</summary>
    public static IReadOnlyList<string> ToMessages(string markdown, int limit = MessageLimit)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 64);
        var chunks = new Chunker(limit);
        foreach (var (kind, language, lines) in Blocks(markdown.Replace("\r\n", "\n", StringComparison.Ordinal)))
        {
            var (open, close) = kind switch
            {
                Kind.Pre when language is { Length: > 0 } => ($"<pre><code class=\"language-{language}\">", "</code></pre>"),
                Kind.Pre => ("<pre>", "</pre>"),
                Kind.Quote => ("<blockquote>", "</blockquote>"),
                _ => (string.Empty, string.Empty),
            };
            chunks.Block(open, close, lines.Select(line => kind == Kind.Pre ? Escape(line) : Inline(line)), lines);
        }

        return chunks.Done();
    }

    /// <summary>What a message of HTML shows, as plain text: what is sent when Telegram refuses the HTML.</summary>
    public static string ToPlain(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var plain = System.Net.WebUtility.HtmlDecode(Tag().Replace(html, string.Empty));
        return string.IsNullOrWhiteSpace(plain) ? "(no output)" : plain;
    }

    /// <summary>Text as HTML shows it as it is: <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c> and <c>"</c> escaped.</summary>
    public static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>The blocks of the text: prose line by line, fenced code, tables and quotes.</summary>
    private static IEnumerable<(Kind Kind, string? Language, List<string> Lines)> Blocks(string text)
    {
        var lines = text.Split('\n');
        var prose = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart(' ');
            if (FenceOf(trimmed) is { } fence && line.Length - trimmed.Length <= 3)
            {
                if (prose.Count > 0)
                {
                    yield return (Kind.Text, null, prose);
                    prose = [];
                }

                var language = trimmed[fence.Length..].Trim();
                var code = new List<string>();
                for (i++; i < lines.Length; i++)
                {
                    var closing = lines[i].Trim();
                    if (closing.Length >= fence.Length && closing.All(c => c == fence[0]))
                        break;
                    code.Add(lines[i]);
                }

                yield return (Kind.Pre, LanguageName().IsMatch(language) ? language : null, code);
                continue;
            }

            var kind = trimmed.StartsWith('|') ? Kind.Pre : trimmed.StartsWith('>') ? Kind.Quote : Kind.Text;
            if (kind == Kind.Text)
            {
                prose.Add(Heading(line));
                continue;
            }

            if (prose.Count > 0)
            {
                yield return (Kind.Text, null, prose);
                prose = [];
            }

            var block = new List<string>();
            for (; i < lines.Length; i++)
            {
                var inside = lines[i].TrimStart(' ');
                if (kind == Kind.Pre ? !inside.StartsWith('|') : !inside.StartsWith('>'))
                    break;
                block.Add(kind == Kind.Pre ? lines[i].Trim() : inside[1..].TrimStart(' '));
            }

            i--;
            yield return (kind, null, block);
        }

        if (prose.Count > 0)
            yield return (Kind.Text, null, prose);
    }

    private static string? FenceOf(string trimmed)
    {
        if (trimmed.Length < 3 || trimmed[0] is not ('`' or '~'))
            return null;
        var length = 0;
        while (length < trimmed.Length && trimmed[length] == trimmed[0])
            length++;
        return length >= 3 && !(trimmed[0] == '`' && trimmed[length..].Contains('`', StringComparison.Ordinal)) ? trimmed[..length] : null;
    }

    /// <summary>A heading as bold text: Telegram has no heading.</summary>
    private static string Heading(string line)
    {
        var match = HeadingLine().Match(line);
        return match.Success ? $"**{match.Groups[1].Value.Trim()}**" : line;
    }

    /// <summary>One line of prose: its code spans and links held aside, the rest escaped, then its emphasis.</summary>
    internal static string Inline(string line)
    {
        var held = new List<string>();
        string Keep(string html)
        {
            held.Add(html);
            return $"{Hold}{held.Count - 1}{Hold}";
        }

        line = line.Replace(Hold, ' ');
        line = CodeSpan().Replace(line, m => Keep($"<code>{Escape(m.Groups[2].Value)}</code>"));
        line = Link().Replace(line, m => Keep($"<a href=\"{Escape(m.Groups[2].Value)}\">{Emphasis(Escape(m.Groups[1].Value))}</a>"));
        line = Emphasis(Escape(line));

        // A link may hold a code span: what is put back may hold a mark in its turn, which is put back on the next pass.
        for (var pass = 0; pass < 2 && line.Contains(Hold, StringComparison.Ordinal); pass++)
            line = HeldMark().Replace(line, m => held[int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
        return line;
    }

    private static string Emphasis(string escaped)
    {
        escaped = Bold().Replace(escaped, "<b>$1</b>");
        escaped = Strike().Replace(escaped, "<s>$1</s>");
        escaped = StarItalic().Replace(escaped, "<i>$1</i>");
        return UnderscoreItalic().Replace(escaped, "<i>$1</i>");
    }

    /// <summary>Fills messages block by block, closing a block cut between two of them and opening it again.</summary>
    private sealed class Chunker(int limit)
    {
        private readonly List<string> _messages = [];
        private readonly StringBuilder _current = new();

        public void Block(string open, string close, IEnumerable<string> rendered, List<string> source)
        {
            var wrapped = open.Length > 0;
            var opened = false;
            var index = 0;
            foreach (var line in rendered)
            {
                var plain = source[index++];
                var separator = _current.Length == 0 ? string.Empty : "\n";
                var head = wrapped && !opened ? open : string.Empty;
                if (_current.Length + separator.Length + head.Length + line.Length + close.Length <= limit)
                {
                    _current.Append(separator).Append(head).Append(line);
                    opened |= wrapped;
                    continue;
                }

                if (opened)
                    _current.Append(close);
                Flush();
                opened = false;

                // A line longer than a message alone is sent as plain text, cut where it must be.
                if (open.Length + line.Length + close.Length <= limit)
                {
                    _current.Append(open).Append(line);
                    opened = wrapped;
                    continue;
                }

                foreach (var piece in Pieces(plain, limit - open.Length - close.Length))
                {
                    _current.Append(open).Append(piece).Append(close);
                    Flush();
                }
            }

            if (opened)
                _current.Append(close);
        }

        public List<string> Done()
        {
            Flush();
            return _messages.Count == 0 ? ["(no output)"] : _messages;
        }

        private void Flush()
        {
            var text = _current.ToString();
            _current.Clear();
            if (!string.IsNullOrWhiteSpace(StripTags(text)))
                _messages.Add(text.Trim('\n'));
        }

        private static string StripTags(string html) => Tag().Replace(html, string.Empty);

        /// <summary>Escaped pieces of a plain line, each <paramref name="room"/> characters at most, never cutting a pair.</summary>
        private static IEnumerable<string> Pieces(string plain, int room)
        {
            var piece = new StringBuilder();
            foreach (var rune in plain.EnumerateRunes())
            {
                var escaped = Escape(rune.ToString());
                if (piece.Length + escaped.Length > room)
                {
                    yield return piece.ToString();
                    piece.Clear();
                }

                piece.Append(escaped);
            }

            if (piece.Length > 0)
                yield return piece.ToString();
        }
    }

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.*?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"\A[A-Za-z0-9_+#.-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageName();

    [GeneratedRegex(@"(?<!\\)(`+)(.+?)(?<!`)\1(?!`)", RegexOptions.CultureInvariant)]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"(?<!!)\[([^\[\]\n]{1,512})\]\((https?://[^\s()<>""]{1,2048})\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"\*\*(?=\S)([^<>]+?)(?<=\S)\*\*", RegexOptions.CultureInvariant)]
    private static partial Regex Bold();

    [GeneratedRegex(@"~~(?=\S)([^<>]+?)(?<=\S)~~", RegexOptions.CultureInvariant)]
    private static partial Regex Strike();

    [GeneratedRegex(@"(?<![\w*])\*(?=[^\s*])([^*<>]+?)(?<=[^\s*])\*(?![\w*])", RegexOptions.CultureInvariant)]
    private static partial Regex StarItalic();

    [GeneratedRegex(@"(?<![\w_])_(?=[^\s_])([^_<>]+?)(?<=[^\s_])_(?![\w_])", RegexOptions.CultureInvariant)]
    private static partial Regex UnderscoreItalic();

    [GeneratedRegex("\u0001(\\d+)\u0001", RegexOptions.CultureInvariant)]
    private static partial Regex HeldMark();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
