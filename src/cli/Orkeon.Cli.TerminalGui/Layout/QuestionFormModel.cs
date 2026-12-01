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

    /// <summary>
    /// Space: checks or unchecks the option under the cursor of a question that takes several, picks the option
    /// under the cursor of a single choice (without showing the next tab, as Enter does).
    /// </summary>
    /// <returns>True when it checked, unchecked or picked an option; false leaves the key to the free answer.</returns>
    public bool Toggle()
    {
        if (OnReview || _tabs[Tab].OnOther) return false;
        var tab = _tabs[Tab];
        if (tab.Question.Multi) tab.Toggle();
        else tab.Pick();
        return true;
    }

    /// <summary>
    /// Text typed. On the review a number moves the cursor. On the free answer every text is written there, digits
    /// included. Elsewhere a number some row carries moves the cursor to it; any other text (a number out of range,
    /// a word) moves to the free answer when the question takes one and is written there, and is dropped otherwise.
    /// </summary>
    public void Type(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return;
        int? number = int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
        if (OnReview)
        {
            if (number is { } choice) SelectNumber(choice);
            return;
        }
        var tab = _tabs[Tab];
        if (!tab.OnOther)
        {
            if (number is { } row && tab.SelectNumber(row)) return;
            if (!tab.Question.AllowOther) return;
            tab.Cursor = tab.OtherRow;
        }
        tab.SetOther(tab.Other + text);
    }

    /// <summary>Backspace: removes the last character of the free answer under the cursor.</summary>
    public void Backspace()
    {
        if (!OnOther) return;
        var tab = _tabs[Tab];
        if (tab.Other.Length > 0) tab.SetOther(tab.Other[..^1]);
    }

    /// <summary>
    /// Enter. On a question, a single choice picks the row under the cursor, several choices check it when none is
    /// checked yet, or when only the recommended option the tab opened with is (the row under the cursor then
    /// replaces it), and the next tab is shown (a form of one question is then answered). On the review, the row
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
        return Window(rows, maxRows);
    }

    // Too short even without the descriptions: the rows around the cursor, between the row of tabs (when three
    // rows fit) and the keys (when two do). Both leave the rows the window walks, so neither shows twice.
    private List<IReadOnlyList<RowSegment>> Window(List<IReadOnlyList<RowSegment>> rows, int maxRows)
    {
        var tabRow = -1;
        if (Tabbed && maxRows > 2) tabRow = string.IsNullOrEmpty(_request.Title) ? 1 : 2;
        var keysRow = maxRows > 1 ? rows.Count - 1 : -1;
        var body = new List<IReadOnlyList<RowSegment>>(rows.Count);
        var cursor = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == tabRow || i == keysRow) continue;
            if (i == _cursorRow) cursor = body.Count;
            body.Add(rows[i]);
        }
        var keep = maxRows - (tabRow >= 0 ? 1 : 0) - (keysRow >= 0 ? 1 : 0);
        var top = Math.Clamp(cursor - (keep / 2), 0, Math.Max(0, body.Count - keep));
        var window = new List<IReadOnlyList<RowSegment>>(maxRows);
        if (tabRow >= 0) window.Add(rows[tabRow]);
        window.AddRange(body.Skip(top).Take(keep));
        if (keysRow >= 0) window.Add(rows[keysRow]);
        return window;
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
            rows.Add(TabRow(width));
            AddBlank(rows);
        }
        if (OnReview) AddReview(rows, width);
        else AddQuestion(rows, width, _tabs[Tab], descriptions);
        AddBlank(rows);
        rows.Add([new RowSegment(TerminalText.Truncate(Keys(), width, _glyphs.Ellipsis), PaletteRole.Dim)]);
        return rows;
    }

    // The row of tabs fitted to the width: the tab shown and Submit always, as many neighbours as fit around the tab
    // shown, and a mark counting the tabs hidden on each side.
    private RowSegment[] TabRow(int width)
    {
        var lead = $"{_glyphs.Left}  ";
        var room = width - TerminalText.Columns(lead) - TerminalText.Columns(_glyphs.Right);
        var submit = $"{_glyphs.Check} Submit";
        var cap = Math.Max(4, (room / 3) - 3);
        var labels = _tabs
            .Select(t => TerminalText.Truncate($"{(t.Answer.Answered ? _glyphs.Check : _glyphs.BoxEmpty)} {t.Question.Header}", cap, _glyphs.Ellipsis))
            .ToArray();
        var count = labels.Length;
        var (first, last) = OnReview ? (count, count - 1) : (Tab, Tab);
        var grown = true;
        while (grown)
        {
            grown = false;
            if (last < count - 1 && TabsColumns(labels, submit, first, last + 1) <= room)
            {
                last++;
                grown = true;
            }
            if (first > 0 && TabsColumns(labels, submit, first - 1, last) <= room)
            {
                first--;
                grown = true;
            }
        }

        var row = new List<RowSegment> { new(lead, PaletteRole.Dim) };
        if (first > 0) row.Add(new RowSegment(MoreBefore(first), PaletteRole.Dim));
        for (var i = first; i <= last; i++) AddTab(row, labels[i], i == Tab);
        if (last < count - 1) row.Add(new RowSegment(MoreAfter(count - 1 - last), PaletteRole.Dim));
        AddTab(row, submit, OnReview);
        row.Add(new RowSegment(_glyphs.Right, PaletteRole.Dim));
        return [.. row];
    }

    private string MoreBefore(int hidden) => $"{_glyphs.MoreBefore}{hidden.ToString(System.Globalization.CultureInfo.InvariantCulture)} ";

    private string MoreAfter(int hidden) => $"{hidden.ToString(System.Globalization.CultureInfo.InvariantCulture)}{_glyphs.MoreAfter} ";

    // The columns the tabs first..last take with Submit and the marks of the tabs left out.
    private int TabsColumns(string[] labels, string submit, int first, int last)
    {
        var columns = TerminalText.Columns(submit) + 3;
        for (var i = first; i <= last; i++) columns += TerminalText.Columns(labels[i]) + 3;
        if (first > 0) columns += TerminalText.Columns(MoreBefore(first));
        if (last < labels.Length - 1) columns += TerminalText.Columns(MoreAfter(labels.Length - 1 - last));
        return columns;
    }

    private static void AddTab(List<RowSegment> row, string text, bool shown)
    {
        row.Add(shown ? new RowSegment($" {text} ", PaletteRole.UserBar, Bold: true) : new RowSegment($" {text} ", PaletteRole.Normal));
        row.Add(new RowSegment(" ", PaletteRole.Normal));
    }

    private void AddQuestion(List<IReadOnlyList<RowSegment>> rows, int width, TabState tab, bool descriptions)
    {
        AddQuestionHeading(rows, width, tab);
        AddBlank(rows);

        var options = tab.Question.Options;
        var numberColumns = (options.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        var indent = new string(' ', TerminalText.Columns(_glyphs.Prompt) + numberColumns + 3);
        for (var i = 0; i < options.Count; i++)
        {
            var under = tab.Cursor == i;
            if (under) _cursorRow = rows.Count;
            rows.Add(OptionRow(tab, i, numberColumns, under, width));
            if (descriptions && !string.IsNullOrEmpty(options[i].Description))
                AddOptionDescription(rows, options[i].Description!, indent, width);
        }
        if (!tab.Question.AllowOther) return;
        if (tab.OnOther) _cursorRow = rows.Count;
        rows.Add(OtherRow(tab, numberColumns, width));
    }

    private void AddQuestionHeading(List<IReadOnlyList<RowSegment>> rows, int width, TabState tab)
    {
        var bar = $"{_glyphs.SideBar} ";
        foreach (var line in Wrap(tab.Question.Question, Math.Max(1, width - TerminalText.Columns(bar))))
            rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment(line, PaletteRole.Normal, Bold: true)]);
        if (string.IsNullOrEmpty(tab.Question.Detail)) return;
        var lines = Wrap(tab.Question.Detail, Math.Max(1, width - TerminalText.Columns(bar)));
        foreach (var line in lines.Take(MaxDetailRows))
            rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment(line, PaletteRole.Dim)]);
        if (lines.Count > MaxDetailRows)
            rows.Add([new RowSegment(bar, PaletteRole.Accent), new RowSegment($"{_glyphs.Ellipsis} +{lines.Count - MaxDetailRows}", PaletteRole.Dim)]);
    }

    private void AddOptionDescription(List<IReadOnlyList<RowSegment>> rows, string description, string indent, int width)
    {
        var room = Math.Max(1, width - indent.Length);
        var lines = Wrap(description, room);
        if (lines.Count > 2) lines = [lines[0], TerminalText.Truncate(string.Concat(lines.Skip(1)), room, _glyphs.Ellipsis)];
        foreach (var line in lines)
            rows.Add([new RowSegment(indent + line, PaletteRole.Dim)]);
    }

    private RowSegment[] OptionRow(TabState tab, int index, int numberColumns, bool under, int width)
    {
        var option = tab.Question.Options[index];
        var number = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numberColumns);
        var lead = $"{(under ? _glyphs.Prompt : " ")} {number}. ";
        var box = string.Empty;
        if (tab.Question.Multi)
            box = $"{(tab.Checked[index] ? _glyphs.BoxChecked : _glyphs.BoxEmpty)} ";
        var check = !tab.Question.Multi && tab.Picked == index ? $" {_glyphs.Check}" : string.Empty;
        var recommended = tab.Question.Recommended == index ? " (Recommended)" : string.Empty;
        var room = width - TerminalText.Columns(lead) - TerminalText.Columns(box) - TerminalText.Columns(check);
        var label = TerminalText.Truncate(option.Label, Math.Max(1, room - TerminalText.Columns(recommended)), _glyphs.Ellipsis) + recommended;

        var row = new List<RowSegment> { new(lead, under ? PaletteRole.Accent : PaletteRole.Dim) };
        if (box.Length > 0)
            row.Add(new RowSegment(box, tab.Checked[index] ? PaletteRole.Ok : PaletteRole.Dim));
        row.Add(new RowSegment(label, under ? PaletteRole.Accent : PaletteRole.Normal, Bold: under));
        if (check.Length > 0) row.Add(new RowSegment(check, PaletteRole.Ok));
        return [.. row];
    }

    private RowSegment[] OtherRow(TabState tab, int numberColumns, int width)
    {
        var under = tab.OnOther;
        var number = (tab.OtherRow + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numberColumns);
        var lead = $"{(under ? _glyphs.Prompt : " ")} {number}. ";
        var caret = under ? _glyphs.Caret : string.Empty;
        var check = !tab.Question.Multi && tab.Picked == TabState.PickedOther ? $" {_glyphs.Check}" : string.Empty;
        var room = Math.Max(1, width - TerminalText.Columns(lead) - TerminalText.Columns(caret) - TerminalText.Columns(check));

        var row = new List<RowSegment> { new(lead, under ? PaletteRole.Accent : PaletteRole.Dim) };
        if (tab.Other.Length == 0)
            row.Add(new RowSegment(TerminalText.Truncate(OtherPlaceholder, room, _glyphs.Ellipsis), PaletteRole.Dim, Italic: true));
        else
            row.Add(new RowSegment(Tail(tab.Other, room), under ? PaletteRole.Accent : PaletteRole.Normal, Bold: under));
        if (caret.Length > 0) row.Add(new RowSegment(caret, PaletteRole.Accent));
        if (check.Length > 0) row.Add(new RowSegment(check, PaletteRole.Ok));
        return [.. row];
    }

    // The end of a text being typed that fits in max columns, an ellipsis before it when its start is cut: the
    // caret after it stays in sight.
    private string Tail(string text, int max)
    {
        if (TerminalText.Columns(text) <= max) return text;
        var keep = max - TerminalText.Columns(_glyphs.Ellipsis);
        return keep <= 0 ? TakeLastColumns(text, max) : _glyphs.Ellipsis + TakeLastColumns(text, keep);
    }

    private static string TakeLastColumns(string text, int max)
    {
        var graphemes = TerminalText.Graphemes(text);
        var columns = 0;
        var start = graphemes.Count;
        while (start > 0)
        {
            var width = TerminalText.Columns(graphemes[start - 1]);
            if (columns + width > max) break;
            columns += width;
            start--;
        }
        return string.Concat(graphemes.Skip(start));
    }

    private void AddReview(List<IReadOnlyList<RowSegment>> rows, int width)
    {
        rows.Add([new RowSegment("Review your answers", PaletteRole.Normal, Bold: true)]);
        AddBlank(rows);
        foreach (var tab in _tabs)
        {
            var answer = tab.Answer;
            var text = AnswerText(answer);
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
        AddReviewChoices(rows);
    }

    private static string AnswerText(ConsoleFormAnswer answer)
    {
        if (!answer.Answered) return "(no answer)";
        var parts = answer.Values.ToList();
        if (!string.IsNullOrWhiteSpace(answer.Other)) parts.Add(answer.Other);
        return string.Join(", ", parts);
    }

    private void AddReviewChoices(List<IReadOnlyList<RowSegment>> rows)
    {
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
            // The recommended option is selected on opening, unless the caller has its own answer for a question left
            // open: a tab never shown then answers nothing, and the option is only marked.
            if (question.PreselectRecommended && question.Recommended is { } r && r >= 0 && r < question.Options.Count)
            {
                Cursor = r;
                if (question.Multi)
                {
                    Checked[r] = true;
                    _preselected = r;
                }
                else
                {
                    Picked = r;
                }
            }
        }

        // The recommended option a multiple choice opened checked, while the person has checked or unchecked nothing:
        // Enter on another row then takes that row instead of it.
        private int? _preselected;

        // What a single choice had picked before its free answer took over: an emptied free answer gives it back.
        private int _pickedBeforeOther = PickedNone;

        public ConsoleFormQuestion Question { get; }

        public bool[] Checked { get; }

        public int Cursor { get; set; }

        public string Other { get; private set; } = string.Empty;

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

        public void Toggle()
        {
            Checked[Cursor] = !Checked[Cursor];
            _preselected = null;
        }

        public void Pick() => Picked = Cursor;

        /// <summary>
        /// Writes the free answer: a single choice takes it as its answer as soon as it holds a text, and gets back
        /// what it had picked before once the text is emptied.
        /// </summary>
        public void SetOther(string value)
        {
            Other = value;
            if (Question.Multi) return;
            if (value.Trim().Length > 0)
            {
                if (Picked != PickedOther) _pickedBeforeOther = Picked;
                Picked = PickedOther;
            }
            else if (Picked == PickedOther)
            {
                Picked = _pickedBeforeOther;
            }
        }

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
                if (_preselected is { } r && r != Cursor) Checked[r] = false;
                if (!Checked.Any(c => c)) Checked[Cursor] = true;
                _preselected = null;
                return true;
            }
            Picked = Cursor;
            return true;
        }
    }
}
