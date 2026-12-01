using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.TerminalGui.Layout;
using Xunit;

namespace Orkeon.Cli.TerminalGui.Tests.Layout;

public sealed class QuestionFormModelTests
{
    private static ConsoleFormQuestion Single(string id = "db", int? recommended = null) => new(id, id.ToUpperInvariant(), $"Which {id}?")
    {
        Options = [new("sqlite"), new("postgres"), new("mysql")],
        Recommended = recommended,
    };

    private static ConsoleFormQuestion Multi(string id = "mods") => new(id, id.ToUpperInvariant(), $"Which {id}?")
    {
        Options = [new("core"), new("cli"), new("docs")],
        Multi = true,
    };

    private static QuestionFormModel Model(params ConsoleFormQuestion[] questions)
        => new(new ConsoleFormRequest { Questions = questions }, GlyphSet.Ascii);

    private static List<string> Texts(QuestionFormModel model, int width = 80, int maxRows = 60)
        => [.. model.Rows(width, maxRows).Select(RowSegment.Concat)];

    [Fact]
    public void A_form_without_questions_is_refused()
    {
        // Arrange
        var request = new ConsoleFormRequest { Questions = [] };

        // Act
        var error = Record.Exception(() => new QuestionFormModel(request, GlyphSet.Ascii));

        // Assert
        Assert.IsType<ArgumentException>(error);
    }

    [Fact]
    public void Moving_left_from_the_first_tab_stays_on_it()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.MoveTab(-1);

        // Assert
        Assert.Equal(0, model.Tab);
    }

    [Fact]
    public void Moving_right_past_the_review_stops_on_the_review()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.MoveTab(5);

        // Assert
        Assert.Equal((2, true), (model.Tab, model.OnReview));
    }

    [Fact]
    public void Enter_on_a_single_choice_picks_the_row_and_shows_the_next_tab()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Move(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Stay, step);
        Assert.Equal(1, model.Tab);
        Assert.Equal(["postgres"], model.Answers[0].Values);
    }

    [Fact]
    public void Space_checks_several_options_of_a_multi_question()
    {
        // Arrange
        var model = Model(Multi(), Single());
        model.Toggle();
        model.Move(2);

        // Act
        model.Toggle();

        // Assert
        Assert.Equal(["core", "docs"], model.Answers[0].Values);
    }

    [Fact]
    public void Enter_on_a_multi_question_keeps_the_checks_without_adding_the_row_under_the_cursor()
    {
        // Arrange
        var model = Model(Multi(), Single());
        model.Toggle();
        model.Move(2);

        // Act
        model.Enter();

        // Assert
        Assert.Equal(["core"], model.Answers[0].Values);
    }

    [Fact]
    public void Enter_on_a_multi_question_without_a_check_checks_the_row_under_the_cursor()
    {
        // Arrange
        var model = Model(Multi(), Single());
        model.Move(1);

        // Act
        model.Enter();

        // Assert
        Assert.Equal(["cli"], model.Answers[0].Values);
    }

    [Fact]
    public void Text_typed_goes_to_the_free_answer()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.Type("oracle");

        // Assert
        Assert.True(model.OnOther);
        Assert.Contains(Texts(model), r => r.Contains("oracle", StringComparison.Ordinal));
    }

    [Fact]
    public void Enter_on_a_typed_free_answer_makes_it_the_answer()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Type("oracle");

        // Act
        model.Enter();

        // Assert
        Assert.Equal(("oracle", 0), (model.Answers[0].Other, model.Answers[0].Values.Count));
    }

    [Fact]
    public void Enter_on_an_empty_free_answer_stays_on_the_tab()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Move(-1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal((FormStep.Stay, 0), (step, model.Tab));
    }

    [Fact]
    public void Backspace_removes_the_last_character_of_the_free_answer()
    {
        // Arrange
        var model = Model(Single());
        model.Type("oraclex");

        // Act
        model.Backspace();

        // Assert
        var rows = Texts(model);
        Assert.Contains(rows, r => r.Contains("oracle", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Contains("oraclex", StringComparison.Ordinal));
    }

    [Fact]
    public void A_digit_moves_the_cursor_without_answering()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.Type("3");

        // Assert
        Assert.Equal((2, false), (model.Cursor, model.Answers[0].Answered));
    }

    [Fact]
    public void The_review_lists_the_questions_left_unanswered_and_warns()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Enter();

        // Act
        model.MoveTab(1);

        // Assert
        var rows = Texts(model);
        Assert.Contains(rows, r => r.Contains("MODS: (no answer)", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Contains("Some questions are unanswered", StringComparison.Ordinal));
        Assert.Equal("mods", Assert.Single(model.Unanswered).Id);
    }

    [Fact]
    public void Enter_on_submit_gives_the_answers_in_the_order_of_the_questions()
    {
        // Arrange
        var model = Model(Single("db"), Multi("mods"), Single("os"));
        model.Enter();
        model.MoveTab(1);
        model.Enter();

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Submitted, step);
        Assert.Equal(["db", "mods", "os"], model.Answers.Select(a => a.Id));
        Assert.Equal(["sqlite"], model.Answers[0].Values);
        Assert.Empty(model.Answers[1].Values);
        Assert.Equal(["sqlite"], model.Answers[2].Values);
    }

    [Fact]
    public void A_question_left_aside_answers_nothing_on_submit()
    {
        // Arrange
        var model = Model(Single("db"), Multi("mods"));
        model.MoveTab(2);

        // Act
        model.Enter();

        // Assert
        Assert.All(model.Answers, a => Assert.False(a.Answered));
    }

    [Fact]
    public void Enter_on_cancel_leaves_the_form()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.MoveTab(2);
        model.Move(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Cancelled, step);
    }

    [Fact]
    public void A_form_of_one_question_has_no_row_of_tabs()
    {
        // Arrange
        var model = Model(Single());

        // Act
        var rows = Texts(model);

        // Assert
        Assert.False(model.Tabbed);
        Assert.DoesNotContain(rows, r => r.Contains("Submit", StringComparison.Ordinal));
    }

    [Fact]
    public void Enter_on_a_form_of_one_question_submits_it()
    {
        // Arrange
        var model = Model(Single());
        model.Move(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Submitted, step);
        Assert.Equal(["postgres"], model.Answers[0].Values);
    }

    [Fact]
    public void The_recommended_option_is_selected_on_opening()
    {
        // Arrange
        var question = Single(recommended: 2);

        // Act
        var model = Model(question, Multi());

        // Assert
        Assert.Equal(2, model.Cursor);
    }

    [Fact]
    public void The_recommended_option_is_marked()
    {
        // Arrange
        var model = Model(Single(recommended: 1), Multi());

        // Act
        var rows = Texts(model);

        // Assert
        Assert.Contains(rows, r => r.Contains("postgres (Recommended)", StringComparison.Ordinal));
    }

    [Fact]
    public void The_descriptions_are_dropped_first_when_the_rows_do_not_fit()
    {
        // Arrange
        var question = new ConsoleFormQuestion("db", "DB", "Which db?")
        {
            Options = [new("sqlite") { Description = "a file" }, new("postgres") { Description = "a server" }],
        };
        var model = Model(question, Multi());
        var full = model.Rows(80, 60).Count;

        // Act
        var rows = Texts(model, maxRows: full - 1);

        // Assert
        Assert.True(rows.Count <= full - 1);
        Assert.Contains(rows, r => r.Contains("postgres", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Contains("a server", StringComparison.Ordinal));
    }

    [Fact]
    public void The_rows_never_pass_the_rows_given()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        var rows = model.Rows(80, 5);

        // Assert
        Assert.Equal(5, rows.Count);
    }

    [Fact]
    public void The_recommended_option_is_picked_on_opening()
    {
        // Arrange
        var multi = Multi() with { Recommended = 2 };

        // Act
        var model = Model(Single(recommended: 1), multi);

        // Assert
        Assert.Equal(["postgres"], model.Answers[0].Values);
        Assert.Equal(["docs"], model.Answers[1].Values);
    }

    [Fact]
    public void A_tab_never_shown_submits_its_recommended_answer()
    {
        // Arrange
        var model = Model(Single("db"), Single("os", recommended: 2));
        model.Enter();
        model.MoveTab(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Submitted, step);
        Assert.Equal(["mysql"], model.Answers[1].Values);
        Assert.Empty(model.Unanswered);
    }

    [Fact]
    public void A_recommended_option_not_preselected_is_still_marked()
    {
        // Arrange
        var model = Model(Single(recommended: 1) with { PreselectRecommended = false }, Multi());

        // Act
        var rows = Texts(model);

        // Assert
        Assert.Contains(rows, r => r.Contains("postgres (Recommended)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_recommended_option_not_preselected_is_neither_picked_nor_under_the_cursor_on_opening()
    {
        // Arrange
        var multi = Multi() with { Recommended = 2, PreselectRecommended = false };

        // Act
        var model = Model(Single(recommended: 1) with { PreselectRecommended = false }, multi);

        // Assert
        Assert.Equal(0, model.Cursor);
        Assert.All(model.Answers, a => Assert.False(a.Answered));
    }

    [Fact]
    public void A_tab_never_shown_with_a_recommended_option_not_preselected_submits_nothing()
    {
        // Arrange
        var model = Model(Single("db"), Single("os", recommended: 2) with { PreselectRecommended = false });
        model.Enter();
        model.MoveTab(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Submitted, step);
        Assert.False(model.Answers[1].Answered);
        Assert.Equal("os", Assert.Single(model.Unanswered).Id);
    }

    [Fact]
    public void Space_on_a_single_choice_picks_the_row_under_the_cursor_and_stays_on_the_tab()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Move(1);

        // Act
        var handled = model.Toggle();

        // Assert
        Assert.True(handled);
        Assert.Equal(["postgres"], model.Answers[0].Values);
        Assert.Equal(0, model.Tab);
    }

    [Fact]
    public void Space_on_the_free_answer_is_left_to_the_text()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Move(-1);

        // Act
        var handled = model.Toggle();

        // Assert
        Assert.False(handled);
    }

    [Fact]
    public void A_free_answer_typed_answers_a_single_choice_without_enter()
    {
        // Arrange
        var model = Model(Single(recommended: 0), Multi());

        // Act
        model.Type("oracle");

        // Assert
        Assert.Equal(("oracle", 0), (model.Answers[0].Other, model.Answers[0].Values.Count));
    }

    [Fact]
    public void A_free_answer_typed_answers_a_multi_question_without_enter()
    {
        // Arrange
        var model = Model(Multi(), Single());

        // Act
        model.Type("oracle");

        // Assert
        Assert.Equal("oracle", model.Answers[0].Other);
        Assert.True(model.Answers[0].Answered);
    }

    [Fact]
    public void A_free_answer_erased_answers_nothing()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Type("x");

        // Act
        model.Backspace();

        // Assert
        Assert.False(model.Answers[0].Answered);
    }

    [Fact]
    public void A_digit_out_of_range_is_written_in_the_free_answer()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.Type("9");

        // Assert
        Assert.True(model.OnOther);
        Assert.Equal("9", model.Answers[0].Other);
    }

    [Fact]
    public void A_digit_out_of_range_is_dropped_by_a_question_without_a_free_answer()
    {
        // Arrange
        var model = Model(Single() with { AllowOther = false }, Multi());

        // Act
        model.Type("9");

        // Assert
        Assert.Equal((0, false), (model.Cursor, model.Answers[0].Answered));
    }

    [Fact]
    public void Digits_typed_in_the_free_answer_are_text()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Move(-1);

        // Act
        foreach (var c in "3 weeks") model.Type(c.ToString());

        // Assert
        Assert.Equal("3 weeks", model.Answers[0].Other);
    }

    [Fact]
    public void A_text_starting_with_a_digit_goes_to_the_free_answer_whole()
    {
        // Arrange
        var model = Model(Single(), Multi());

        // Act
        model.Type("3 weeks");

        // Assert
        Assert.Equal("3 weeks", model.Answers[0].Other);
    }

    [Fact]
    public void A_digit_on_the_review_moves_its_cursor()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.MoveTab(2);

        // Act
        model.Type("2");

        // Assert
        Assert.Equal(1, model.Cursor);
        Assert.Equal(FormStep.Cancelled, model.Enter());
    }

    [Theory]
    [InlineData(40)]
    [InlineData(80)]
    public void The_row_of_tabs_fits_the_width_and_keeps_the_tab_shown_and_submit(int width)
    {
        // Arrange
        var questions = Enumerable.Range(1, 12)
            .Select(i => new ConsoleFormQuestion($"q{i}", $"Header number {i} with a long label", $"Question {i}?") { Options = [new("yes"), new("no")] })
            .ToArray();
        var model = new QuestionFormModel(new ConsoleFormRequest { Questions = questions }, GlyphSet.Unicode);
        model.MoveTab(6);

        // Act
        var tabRow = model.Rows(width, 60)[1];

        // Assert
        var text = RowSegment.Concat(tabRow);
        Assert.True(TerminalText.Columns(text) <= width, text);
        Assert.Contains(tabRow, s => s.Role == PaletteRole.UserBar && s.Text.Contains("Header", StringComparison.Ordinal));
        Assert.Contains("Submit", text, StringComparison.Ordinal);
        Assert.Contains(GlyphSet.Unicode.MoreBefore, text, StringComparison.Ordinal);
        Assert.Contains(GlyphSet.Unicode.MoreAfter, text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_row_of_tabs_on_the_review_keeps_submit_shown()
    {
        // Arrange
        var questions = Enumerable.Range(1, 12)
            .Select(i => new ConsoleFormQuestion($"q{i}", $"Header number {i} with a long label", $"Question {i}?") { Options = [new("yes")] })
            .ToArray();
        var model = new QuestionFormModel(new ConsoleFormRequest { Questions = questions }, GlyphSet.Unicode);
        model.MoveTab(12);

        // Act
        var tabRow = model.Rows(40, 60)[1];

        // Assert
        Assert.True(TerminalText.Columns(RowSegment.Concat(tabRow)) <= 40);
        Assert.Contains(tabRow, s => s.Role == PaletteRole.UserBar && s.Text.Contains("Submit", StringComparison.Ordinal));
    }

    [Fact]
    public void Long_labels_and_descriptions_are_cut_to_the_width()
    {
        // Arrange
        var question = new ConsoleFormQuestion("db", "DB", "Which db?")
        {
            Options = [new(new string('a', 120)) { Description = new string('d', 300) }, new("short")],
            Recommended = 0,
        };
        var model = Model(question, Multi());

        // Act
        var rows = Texts(model, width: 40);

        // Assert
        Assert.All(rows, r => Assert.True(TerminalText.Columns(r) <= 40, r));
        Assert.Contains(rows, r => r.Contains("(Recommended)", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.EndsWith("d...", StringComparison.Ordinal));
    }

    [Fact]
    public void A_long_free_answer_shows_its_end_and_the_caret()
    {
        // Arrange
        var model = Model(Single(), Multi());
        model.Type(new string('x', 100) + "END");

        // Act
        var rows = Texts(model, width: 40);

        // Assert
        var other = Assert.Single(rows, r => r.Contains("END", StringComparison.Ordinal));
        Assert.Contains("END|", other, StringComparison.Ordinal);
        Assert.True(TerminalText.Columns(other) <= 40, other);
    }

    [Fact]
    public void The_ascii_glyphs_paint_no_character_outside_ascii()
    {
        // Arrange
        var question = new ConsoleFormQuestion("db", "DB", "Which db?")
        {
            Detail = "Something to know.",
            Options = [new("sqlite") { Description = "a file" }, new("postgres")],
            Recommended = 0,
        };
        var model = new QuestionFormModel(
            new ConsoleFormRequest { Title = "Asked by main", Questions = [question, Multi() with { Recommended = 1 }, Single("os")] },
            GlyphSet.Ascii);
        model.Type("free");
        var painted = new List<string>();

        // Act
        for (var tab = 0; tab <= 3; tab++)
        {
            painted.AddRange(Texts(model, width: 40));
            painted.AddRange(Texts(model, width: 40, maxRows: 6));
            model.MoveTab(1);
        }

        // Assert
        Assert.All(painted, r => Assert.True(r.All(c => c < 128), r));
    }

    [Fact]
    public void A_window_with_a_title_shows_the_row_of_tabs_once_and_the_keys_last()
    {
        // Arrange
        var model = new QuestionFormModel(new ConsoleFormRequest { Title = "Asked by main", Questions = [Single(), Multi()] }, GlyphSet.Ascii);
        var full = model.Rows(80, 60).Count;
        var tabRow = RowSegment.Concat(model.Rows(80, 60)[2]);

        // Act
        var rows = Texts(model, maxRows: full - 2);

        // Assert
        Assert.Equal(full - 2, rows.Count);
        Assert.Single(rows, r => r == tabRow);
        Assert.Contains("Esc to cancel", rows[^1], StringComparison.Ordinal);
    }
    [Fact]
    public void Enter_on_a_multi_row_moved_to_takes_that_row_instead_of_the_recommended_one()
    {
        // Arrange
        var model = Model(Multi() with { Recommended = 0 });
        model.Move(1);

        // Act
        var step = model.Enter();

        // Assert
        Assert.Equal(FormStep.Submitted, step);
        Assert.Equal(["cli"], model.Answers[0].Values);
    }

    [Fact]
    public void Enter_on_a_multi_tab_moved_to_another_row_takes_that_row()
    {
        // Arrange
        var model = Model(Multi() with { Recommended = 0 }, Single());
        model.Move(2);

        // Act
        model.Enter();

        // Assert
        Assert.Equal(1, model.Tab);
        Assert.Equal(["docs"], model.Answers[0].Values);
    }

    [Fact]
    public void Enter_on_a_multi_row_keeps_the_options_the_person_checked()
    {
        // Arrange
        var model = Model(Multi() with { Recommended = 0 });
        model.Move(1);
        model.Toggle();
        model.Move(1);

        // Act
        model.Enter();

        // Assert
        Assert.Equal(["core", "cli"], model.Answers[0].Values);
    }

    [Fact]
    public void Enter_on_the_recommended_multi_row_keeps_it()
    {
        // Arrange
        var model = Model(Multi() with { Recommended = 1 });

        // Act
        model.Enter();

        // Assert
        Assert.Equal(["cli"], model.Answers[0].Values);
    }

    [Fact]
    public void A_free_answer_erased_gives_back_the_option_picked_before()
    {
        // Arrange
        var model = Model(Single(recommended: 1), Multi());
        model.Type("x");

        // Act
        model.Backspace();

        // Assert
        Assert.Equal(["postgres"], model.Answers[0].Values);
        Assert.Null(model.Answers[0].Other);
    }
}
