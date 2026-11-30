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
}
