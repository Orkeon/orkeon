namespace Orkeon.Cli.TerminalGui.Layout;

/// <summary>How the TUI decides between Unicode glyphs and their ASCII fallbacks.</summary>
public enum GlyphMode
{
    /// <summary>Unicode when the output encoding is UTF-8, ASCII otherwise (default).</summary>
    Auto,

    /// <summary>Always Unicode — for terminals whose encoding report is wrong but capable.</summary>
    Always,

    /// <summary>Always ASCII — for logs scraped by tools that choke on wide glyphs.</summary>
    Never,
}

/// <summary>
/// The fixed set of marker glyphs the fidelity layout uses, with an ASCII fallback per
/// glyph. Pure — resolution takes the encoding as an input instead of probing the console,
/// so tests cover both variants deterministically.
/// </summary>
/// <remarks>
/// The container image (`ghcr.io/orkeon/orkeon`) does not guarantee a UTF-8 locale — the session
/// logs themselves show `setlocale: LC_ALL: cannot change locale`. A `●` printed through a
/// non-UTF-8 console arrives as mojibake in the exact pane an operator reads to debug, so
/// the fallback is not cosmetic.
/// </remarks>
public sealed record GlyphSet
{
    /// <summary>Prompt marker (`❯`).</summary>
    public required string Prompt { get; init; }

    /// <summary>Turn bullet — assistant paragraphs and notices (`●`).</summary>
    public required string Bullet { get; init; }

    /// <summary>Hollow bullet — tasks other than the prompt's recipient (`◯`).</summary>
    public required string BulletHollow { get; init; }

    /// <summary>Status-line spinner head (`✱`).</summary>
    public required string Asterisk { get; init; }

    /// <summary>Recap marker (`※`).</summary>
    public required string Recap { get; init; }

    /// <summary>Permission-mode chevrons in the status bar (`⏵⏵`).</summary>
    public required string Chevrons { get; init; }

    /// <summary>Horizontal-rule cell (`─`).</summary>
    public required string RuleCell { get; init; }

    /// <summary>Down arrow used in token readouts (`↓`).</summary>
    public required string Down { get; init; }

    /// <summary>Interpunct separating hint-bar and metric segments (`·`).</summary>
    public required string Dot { get; init; }

    /// <summary>Filled cell of the status-line progress bar (`▰`).</summary>
    public required string BarFilled { get; init; }

    /// <summary>Empty cell of the status-line progress bar (`▱`).</summary>
    public required string BarEmpty { get; init; }

    /// <summary>Spinner animation frames, cycled while a turn or operation runs.</summary>
    public required IReadOnlyList<string> SpinnerFrames { get; init; }

    /// <summary>Completion check (`✔`).</summary>
    public required string Check { get; init; }

    /// <summary>Failure cross for terminal agent rows (`✗`).</summary>
    public required string Cross { get; init; }

    /// <summary>Cancellation marker for terminal agent rows (`⊘`).</summary>
    public required string Slashed { get; init; }

    /// <summary>Result elbow under a transcript line (`⎿`).</summary>
    public required string Elbow { get; init; }

    /// <summary>Up arrow of the tasks list's <c>↑/↓ select</c> hint (`↑`).</summary>
    public required string Up { get; init; }

    /// <summary>Ellipsis ending a cut name, phrase or metric block (`…`).</summary>
    public required string Ellipsis { get; init; }

    /// <summary>Side bar setting a verbatim text apart in a panel (`│`).</summary>
    public required string SideBar { get; init; }

    /// <summary>The keys of a value a panel adjusts sideways (`←/→`).</summary>
    public required string Sideways { get; init; }

    /// <summary>The cells of a table's box: corners and crossings by row, then the horizontal and the vertical.</summary>
    public required string Box { get; init; }

    /// <summary>An empty box: a question not answered yet, an option not checked (`☐`).</summary>
    public string BoxEmpty { get; init; } = "☐";

    /// <summary>A checked box: an option checked in a list that takes several (`☒`).</summary>
    public string BoxChecked { get; init; } = "☒";

    /// <summary>The arrows on both sides of a row of tabs (`←`, `→`).</summary>
    public string Left { get; init; } = "←";

    /// <summary>The arrow after a row of tabs (`→`).</summary>
    public string Right { get; init; } = "→";

    /// <summary>The mark before a warning (`⚠`).</summary>
    public string Warning { get; init; } = "⚠";

    /// <summary>The caret after a text being typed in a panel (`▏`).</summary>
    public string Caret { get; init; } = "▏";

    /// <summary>The mark of tabs hidden before those a row of tabs shows (`«`).</summary>
    public string MoreBefore { get; init; } = "«";

    /// <summary>The mark of tabs hidden after those a row of tabs shows (`»`).</summary>
    public string MoreAfter { get; init; } = "»";

    /// <summary>The Unicode variant — what the reference captures show.</summary>
    public static GlyphSet Unicode { get; } = new()
    {
        Prompt = "❯",
        Bullet = "●",
        BulletHollow = "◯",
        Asterisk = "✱",
        Recap = "※",
        Chevrons = "⏵⏵",
        RuleCell = "─",
        Down = "↓",
        Dot = "·",
        BarFilled = "▰",
        BarEmpty = "▱",
        SpinnerFrames = ["✢", "✳", "✶", "✻"],
        Check = "✔",
        Cross = "✗",
        Slashed = "⊘",
        Elbow = "⎿",
        Up = "↑",
        Ellipsis = "…",
        SideBar = "│",
        Sideways = "←/→",
        Box = "┌┬┐├┼┤└┴┘─│",
    };

    /// <summary>The ASCII fallback — every marker stays one column wide and 7-bit.</summary>
    public static GlyphSet Ascii { get; } = new()
    {
        Prompt = ">",
        Bullet = "*",
        BulletHollow = "o",
        Asterisk = "*",
        Recap = "*",
        Chevrons = ">>",
        RuleCell = "-",
        Down = "v",
        Dot = "-",
        BarFilled = "=",
        BarEmpty = "-",
        SpinnerFrames = ["|", "/", "-", "\\"],
        Check = "v",
        Cross = "x",
        Slashed = "-",
        Elbow = "|",
        Up = "^",
        Ellipsis = "...",
        SideBar = "|",
        Sideways = "</>",
        Box = "+++++++++-|",
        BoxEmpty = "[ ]",
        BoxChecked = "[x]",
        Left = "<",
        Right = ">",
        Warning = "!",
        Caret = "|",
        MoreBefore = "<<",
        MoreAfter = ">>",
    };

    /// <summary>Resolves the set for a mode and an observed UTF-8 capability.</summary>
    public static GlyphSet Resolve(GlyphMode mode, bool outputIsUtf8) => mode switch
    {
        GlyphMode.Always => Unicode,
        GlyphMode.Never => Ascii,
        _ => outputIsUtf8 ? Unicode : Ascii,
    };
}
