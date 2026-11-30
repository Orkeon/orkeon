using Orkeon.Cli.Abstractions.Console;

namespace Orkeon.Cli.TerminalGui.Layout;

/// <summary>What a key did to a <see cref="QuestionFormModel"/>.</summary>
internal enum FormStep
{
    /// <summary>The form stays open.</summary>
    Stay,

    /// <summary>The answers are given: the form closes with them.</summary>
    Submitted,

    /// <summary>The form is left without an answer.</summary>
    Cancelled,
}

/// <summary>
/// The question form, without a terminal: one tab per question, each a list of options (one picked, or several
/// checked) with a free answer under them, and a last tab that reviews the answers before they are given. A form of
/// one question has neither the row of tabs nor the review: Enter answers it. The pane translates keys into its
/// methods and paints its rows.
/// </summary>
internal sealed class QuestionFormModel : IPanelRows
{
    private const int MaxDetailRows = 4;
    private const string OtherPlaceholder = "Type something.";

    private readonly ConsoleFormRequest _request;
    private readonly GlyphSet _glyphs;
    private readonly TabState[] _tabs;

    public QuestionFormModel(ConsoleFormRequest request, GlyphSet glyphs)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(glyphs);
        if (request.Questions.Count == 0)
            throw new ArgumentException("A form needs at least one question.", nameof(request));
        foreach (var q in request.Questions)
        {
            if (q.Options.Count == 0 && !q.AllowOther)
                throw new ArgumentException($"Question '{q.Id}' has neither options nor a free answer.", nameof(request));
        }
        _request = request;
        _glyphs = glyphs;
        _tabs = [.. request.Questions.Select(q => new TabState(q))];
    }

    /// <summary>Whether the form has a row of tabs and a review: more than one question.</summary>
    public bool Tabbed => _tabs.Length > 1;

    /// <summary>The tab shown: a question's index, or the number of questions for the review.</summary>
    public int Tab { get; private set; }

    /// <summary>Whether the review is shown.</summary>
    public bool OnReview => Tabbed && Tab == _tabs.Length;

    /// <summary>The row the cursor stands on in the tab shown.</summary>
    public int Cursor => OnReview ? _reviewCursor : _tabs[Tab].Cursor;

    /// <summary>Whether Esc leaves the form.</summary>
    public bool Cancellable => _request.Cancellable;

    /// <summary>Whether the cursor stands on the free answer, where typed text goes.</summary>
    public bool OnOther => !OnReview && _tabs[Tab].OnOther;

    private int _reviewCursor;

    /// <summary>The answers, one per question in their order.</summary>
    public IReadOnlyList<ConsoleFormAnswer> Answers => [.. _tabs.Select(t => t.Answer)];

    /// <summary>The questions left without an answer.</summary>
    public IReadOnlyList<ConsoleFormQuestion> Unanswered => [.. _tabs.Where(t => !t.Answer.Answered).Select(t => t.Question)];

    /// <summary>Shows the tab <paramref name="delta"/> tabs away, the review included; stops at both ends.</summary>
    public void MoveTab(int delta)
    {
        if (!Tabbed) return;
        Tab = Math.Clamp(Tab + delta, 0, _tabs.Length);
        _reviewCursor = 0;
    }

    /// <summary>Moves the cursor by <paramref name="delta"/> rows in the tab shown, wrapping at both ends.</summary>
    public void Move(int delta)
    {
        if (OnReview)
        {
            var count = Cancellable ? 2 : 1;
            _reviewCursor = (((_reviewCursor + delta) % count) + count) % count;
            return;
        }
        _tabs[Tab].Move(delta);
    }

    /// <summary>
    /// Puts the cursor on the option numbered <paramref name="number"/> (from 1) without answering: text typed
    /// ahead of a form that just opened never answers it. A number no row carries changes nothing.
    /// </summary>
    /// <returns>True when a row carries that number.</returns>
    public bool SelectNumber(int number)
    {
        if (OnReview)
        {
            if (number < 1 || number > (Cancellable ? 2 : 1)) return false;
            _reviewCursor = number - 1;
            return true;
        }
        return _tabs[Tab].SelectNumber(number);
    }

    /// <summary>Space: checks or unchecks the option under the cursor of a question that takes several.</summary>
    /// <returns>True when it checked or unchecked an option; false leaves the key to the free answer.</returns>
    public bool Toggle()
    {
        if (OnReview || !_tabs[Tab].Question.Multi || _tabs[Tab].OnOther) return false;
        _tabs[Tab].Toggle();
        return true;
    }

    /// <summary>
    /// Text typed: on the free answer it is written there; elsewhere a digit moves the cursor, and other text moves
    /// to the free answer when the question takes one and is written there.
    /// </summary>
    public void Type(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (OnReview || text.Length == 0) return;
        var tab = _tabs[Tab];
        if (!tab.OnOther)
        {
            if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            {
                tab.SelectNumber(n);
                return;
            }
            if (!tab.Question.AllowOther) return;
            tab.Cursor = tab.OtherRow;
        }
        tab.Other += text;
    }

    /// <summary>Backspace: removes the last character of the free answer under the cursor.</summary>
    public void Backspace()
    {
        if (!OnOther) return;
        var tab = _tabs[Tab];
        if (tab.Other.Length > 0) tab.Other = tab.Other[..^1];
    }

    /// <summary>
    /// Enter. On a question, a single choice picks the row under the cursor, several choices check it when none is
    /// checked yet, and the next tab is shown (a form of one question is then answered). On the review, the row
    /// under the cursor gives the answers or leaves the form.
    /// </summary>
    public FormStep Enter()
    {
        if (OnReview)
            return _reviewCursor == 0 ? FormStep.Submitted : FormStep.Cancelled;

        var tab = _tabs[Tab];
        if (!tab.Confirm()) return FormStep.Stay;
        if (!Tabbed) return FormStep.Submitted;
        Tab++;
        _reviewCursor = 0;
        return FormStep.Stay;
    }

    /// <inheritdoc />
    public IReadOnlyList<IReadOnlyList<RowSegment>> Rows(int width, int maxRows)
    {
        if (width <= 0 || maxRows <= 0) return [];
        var rows = Build(width, descriptions: true);
        if (rows.Count > maxRows) rows = Build(width, descriptions: false);
        if (rows.Count <= maxRows) return rows;
        // Too short even without the descriptions: the rows around the cursor, the row of tabs first when it fits.
        var head = Tabbed && maxRows > 2 ? 1 : 0;
        var tabRow = string.IsNullOrEmpty(_request.Title) ? 1 : 2;
        var keep = maxRows - head;
        var top = Math.Clamp(_cursorRow - (keep / 2), 0, rows.Count - keep);
        var window = rows.Skip(top).Take(keep);
        return head == 1 ? [rows[tabRow], .. window] : [.. window];
    }

    // The index of the row the cursor stands on, set by the last Build.
    private int _cursorRow;

    private List<IReadOnlyList<RowSegment>> Build(int width, bool descriptions)
    {
        var rows = new List<IReadOnlyList<RowSegment>>
        {
            new[] { new RowSegment(Repeat(_glyphs.RuleCell, width), PaletteRole.PanelRule) },
        };
        if (!string.IsNullOrEmpty(_request.Title))
            rows.Add([new RowSegment(TerminalText.Truncate(_request.Title, width, _glyphs.Ellipsis), PaletteRole.Accent, Bold: true)]);
        if (Tabbed)
        {
            rows.Add(TabRow());
            AddBlank(rows);
        }
        if (OnReview) AddReview(rows, width);
        else AddQuestion(rows, width, _tabs[Tab], descriptions);
        AddBlank(rows);
        rows.Add([new RowSegment(Keys(), PaletteRole.Dim)]);
        return rows;
    }

    private RowSegment[] TabRow()
    {
        var row = new List<RowSegment> { new($"{_glyphs.Left}  ", PaletteRole.Dim) };
        for (var i = 0; i < _tabs.Length; i++)
        {
            var mark = _tabs[i].Answer.Answered ? _glyphs.Check : _glyphs.BoxEmpty;
            AddTab(row, $"{mark} {_tabs[i].Question.Header}", i == Tab);
        }
        AddTab(row, $"{_glyphs.Check} Submit", OnReview);
        row.Add(new RowSegment(_glyphs.Right, PaletteRole.Dim));
        return [.. row];
    }

    private static void AddTab(List<RowSegment> row, string text, bool shown)
    {
        row.Add(shown ? new RowSegment($" {text} ", PaletteRole.UserBar, Bold: true) : new RowSegment($" {text} ", PaletteRole.Normal));
        row.Add(new RowSegment(" ", PaletteRole.Normal));
    }

    private void AddQuestion(List<IReadOnlyList<RowSegment>> rows, int width, TabState tab, bool descriptions)
    {
        var bar = $"{_glyphs.SideBar} ";
        foreach (var line in Wrap(tab.Question.Question, Math.Max(1, width - TerminalText.Columns(bar))))
            rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment(line, PaletteRole.Normal, Bold: true)]);
        if (!string.IsNullOrEmpty(tab.Question.Detail))
        {
            var lines = Wrap(tab.Question.Detail, Math.Max(1, width - TerminalText.Columns(bar)));
            foreach (var line in lines.Take(MaxDetailRows))
                rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment(line, PaletteRole.Dim)]);
            if (lines.Count > MaxDetailRows)
                rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment($"{_glyphs.Ellipsis} +{lines.Count - MaxDetailRows}", PaletteRole.Dim)]);
        }
        AddBlank(rows);

        var options = tab.Question.Options;
        var numberColumns = (options.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        var indent = new string(' ', TerminalText.Columns(_glyphs.Prompt) + numberColumns + 3);
        for (var i = 0; i < options.Count; i++)
        {
            var under = tab.Cursor == i;
            if (under) _cursorRow = rows.Count;
            rows.Add(OptionRow(tab, i, numberColumns, under));
            if (descriptions && !string.IsNullOrEmpty(options[i].Description))
            {
                foreach (var line in Wrap(options[i].Description!, Math.Max(1, width - indent.Length)).Take(2))
                    rows.Add([new RowSegment(indent + line, PaletteRole.Dim)]);
            }
        }
        if (!tab.Question.AllowOther) return;
        if (tab.OnOther) _cursorRow = rows.Count;
        rows.Add(OtherRow(tab, numberColumns));
    }

    private RowSegment[] OptionRow(TabState tab, int index, int numberColumns, bool under)
    {
        var option = tab.Question.Options[index];
        var number = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numberColumns);
        var row = new List<RowSegment>
        {
            new($"{(under ? _glyphs.Prompt : " ")} {number}. ", under ? PaletteRole.Accent : PaletteRole.Dim),
        };
        if (tab.Question.Multi)
            row.Add(new RowSegment($"{(tab.Checked[index] ? _glyphs.BoxChecked : _glyphs.BoxEmpty)} ", tab.Checked[index] ? PaletteRole.Ok : PaletteRole.Dim));
        var recommended = tab.Question.Recommended == index ? " (Recommended)" : string.Empty;
        row.Add(new RowSegment(option.Label + recommended, under ? PaletteRole.Accent : PaletteRole.Normal, Bold: under));
        if (!tab.Question.Multi && tab.Picked == index)
            row.Add(new RowSegment($" {_glyphs.Check}", PaletteRole.Ok));
        return [.. row];
    }

    private RowSegment[] OtherRow(TabState tab, int numberColumns)
    {
        var under = tab.OnOther;
        var number = (tab.OtherRow + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numberColumns);
        var row = new List<RowSegment>
        {
            new($"{(under ? _glyphs.Prompt : " ")} {number}. ", under ? PaletteRole.Accent : PaletteRole.Dim),
        };
        if (tab.Other.Length == 0)
            row.Add(new RowSegment(OtherPlaceholder, PaletteRole.Dim, Italic: true));
        else
            row.Add(new RowSegment(tab.Other, under ? PaletteRole.Accent : PaletteRole.Normal, Bold: under));
        if (under) row.Add(new RowSegment("▏", PaletteRole.Accent));
        if (!tab.Question.Multi && tab.Picked == TabState.PickedOther)
            row.Add(new RowSegment($" {_glyphs.Check}", PaletteRole.Ok));
        return [.. row];
    }

    private void AddReview(List<IReadOnlyList<RowSegment>> rows, int width)
    {
        rows.Add([new RowSegment("Review your answers", PaletteRole.Normal, Bold: true)]);
        AddBlank(rows);
        foreach (var tab in _tabs)
        {
            var answer = tab.Answer;
            var text = answer.Answered
                ? string.Join(", ", answer.Values.Concat(string.IsNullOrWhiteSpace(answer.Other) ? [] : [answer.Other!]))
                : "(no answer)";
            var head = $"{_glyphs.Bullet} {tab.Question.Header}: ";
            rows.Add(
            [
                new RowSegment(head, PaletteRole.Dim),
                new RowSegment(TerminalText.Truncate(text, Math.Max(1, width - TerminalText.Columns(head)), _glyphs.Ellipsis), answer.Answered ? PaletteRole.Normal : PaletteRole.Dim),
            ]);
        }
        if (_tabs.Any(t => !t.Answer.Answered))
        {
            AddBlank(rows);
            rows.Add([new RowSegment($"{_glyphs.Warning} Some questions are unanswered", PaletteRole.Alert)]);
        }
        AddBlank(rows);
        string[] choices = Cancellable ? ["Submit answers", "Cancel"] : ["Submit answers"];
        for (var i = 0; i < choices.Length; i++)
        {
            var under = _reviewCursor == i;
            if (under) _cursorRow = rows.Count;
            rows.Add(
            [
                new RowSegment($"{(under ? _glyphs.Prompt : " ")} {i + 1}. ", under ? PaletteRole.Accent : PaletteRole.Dim),
                new RowSegment(choices[i], under ? PaletteRole.Accent : PaletteRole.Normal, Bold: under),
            ]);
        }
    }

    private string Keys()
    {
        var parts = new List<string>();
        if (OnReview) parts.Add("Enter to select");
        else if (_tabs[Tab].Question.Multi) parts.Add("Space to check");
        if (!OnReview) parts.Add(Tabbed ? "Enter to confirm" : "Enter to answer");
        parts.Add(Tabbed ? $"Tab/Arrow keys to navigate" : "Arrow keys to navigate");
        if (Cancellable) parts.Add("Esc to cancel");
        return string.Join($" {_glyphs.Dot} ", parts);
    }

    private static void AddBlank(List<IReadOnlyList<RowSegment>> rows) => rows.Add([]);

    private static string Repeat(string cell, int width)
    {
        var columns = Math.Max(1, TerminalText.Columns(cell));
        return string.Concat(Enumerable.Repeat(cell, width / columns));
    }

    private static List<string> Wrap(string text, int width)
    {
        var rows = new List<string>();
        foreach (var logical in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var rest = logical;
            if (rest.Length == 0) rows.Add(string.Empty);
            while (rest.Length > 0)
            {
                var piece = TerminalText.TakeColumns(rest, width);
                if (piece.Length == 0) return rows;
                rows.Add(piece);
                rest = rest[piece.Length..];
            }
        }
        return rows;
    }

    /// <summary>One question's tab: where its cursor stands and what it holds.</summary>
    private sealed class TabState
    {
        public const int PickedOther = -2;
        private const int PickedNone = -1;

        public TabState(ConsoleFormQuestion question)
        {
            Question = question;
            Checked = new bool[question.Options.Count];
            Cursor = question.Recommended is { } r && r >= 0 && r < question.Options.Count ? r : 0;
        }

        public ConsoleFormQuestion Question { get; }

        public bool[] Checked { get; }

        public int Cursor { get; set; }

        public string Other { get; set; } = string.Empty;

        /// <summary>The option picked by a single choice, <see cref="PickedOther"/> for the free answer.</summary>
        public int Picked { get; private set; } = PickedNone;

        public int OtherRow => Question.Options.Count;

        private int RowCount => Question.Options.Count + (Question.AllowOther ? 1 : 0);

        public bool OnOther => Question.AllowOther && Cursor == OtherRow;

        public ConsoleFormAnswer Answer
        {
            get
            {
                var other = Other.Trim();
                if (Question.Multi)
                {
                    var values = Question.Options.Where((_, i) => Checked[i]).Select(o => o.Label).ToList();
                    return new ConsoleFormAnswer(Question.Id, values, other.Length > 0 ? other : null);
                }
                return Picked switch
                {
                    >= 0 => new ConsoleFormAnswer(Question.Id, [Question.Options[Picked].Label], null),
                    PickedOther when other.Length > 0 => new ConsoleFormAnswer(Question.Id, [], other),
                    _ => new ConsoleFormAnswer(Question.Id, [], null),
                };
            }
        }

        public void Move(int delta)
        {
            var count = RowCount;
            Cursor = (((Cursor + delta) % count) + count) % count;
        }

        public bool SelectNumber(int number)
        {
            if (number < 1 || number > RowCount) return false;
            Cursor = number - 1;
            return true;
        }

        public void Toggle() => Checked[Cursor] = !Checked[Cursor];

        /// <summary>Enter on this tab; false when there is nothing to confirm (an empty free answer).</summary>
        public bool Confirm()
        {
            if (OnOther)
            {
                if (Other.Trim().Length == 0) return false;
                if (!Question.Multi) Picked = PickedOther;
                return true;
            }
            if (Question.Multi)
            {
                if (!Checked.Any(c => c)) Checked[Cursor] = true;
                return true;
            }
            Picked = Cursor;
            return true;
        }
    }
}
