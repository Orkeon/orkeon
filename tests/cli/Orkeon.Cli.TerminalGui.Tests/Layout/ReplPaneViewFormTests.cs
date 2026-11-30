using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.TerminalGui.Hosting;
using Orkeon.Cli.TerminalGui.Layout;
using Orkeon.Cli.TerminalGui.Tests.Fixtures;
using Terminal.Gui.Input;
using Xunit;

namespace Orkeon.Cli.TerminalGui.Tests.Layout;

/// <summary>The question form in the pane: it opens in place of the prompt, the keys drive it, Enter on Submit answers.</summary>
public sealed class ReplPaneViewFormTests
{
    private static ReplPaneView CreatePane() => new(new TerminalGuiOptions(), InlineDispatcher.Instance);

    private static ConsoleFormRequest TwoQuestions() => new()
    {
        Questions =
        [
            new ConsoleFormQuestion("db", "DB", "Which database?") { Options = [new("sqlite"), new("postgres")] },
            new ConsoleFormQuestion("mods", "Mods", "Which modules?") { Options = [new("core"), new("cli")], Multi = true },
        ],
    };

    [Fact]
    public void Asking_a_form_opens_it_in_place_of_the_prompt()
    {
        // Arrange
        using var pane = CreatePane();

        // Act
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);

        // Assert
        Assert.NotNull(pane.OpenFormModel);
        Assert.False(pane.Input.Visible);
    }

    [Fact]
    public void Tab_shows_the_next_question()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);

        // Act
        pane.RaiseKeyDown(Key.Tab);

        // Assert
        Assert.Equal(1, pane.OpenFormModel!.Tab);
    }

    [Fact]
    public void A_digit_moves_the_cursor_of_the_form()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);

        // Act
        pane.RaiseKeyDown(Key.D2);

        // Assert
        Assert.Equal(1, pane.OpenFormModel!.Cursor);
    }

    [Fact]
    public void Space_checks_an_option_of_a_multi_question()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.CursorRight);
        pane.RaiseKeyDown(Key.CursorDown);

        // Act
        pane.RaiseKeyDown(Key.Space);

        // Assert
        Assert.Equal(["cli"], pane.OpenFormModel!.Answers[1].Values);
    }

    [Fact]
    public async Task Enter_on_submit_answers_the_form()
    {
        // Arrange
        using var pane = CreatePane();
        var answer = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.CursorDown);
        pane.RaiseKeyDown(Key.Enter);
        pane.RaiseKeyDown(Key.Space);
        pane.RaiseKeyDown(Key.Enter);

        // Act
        pane.RaiseKeyDown(Key.Enter);

        // Assert
        var answers = (await answer)!;
        Assert.Equal(["postgres"], answers[0].Values);
        Assert.Equal(["core"], answers[1].Values);
        Assert.Null(pane.OpenFormModel);
    }

    [Fact]
    public async Task Esc_leaves_the_form_without_an_answer()
    {
        // Arrange
        using var pane = CreatePane();
        var answer = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);

        // Act
        pane.RaiseKeyDown(Key.Esc);

        // Assert
        Assert.Null(await answer);
        Assert.True(pane.Input.Visible);
    }

    [Fact]
    public async Task A_cancelled_request_closes_its_form()
    {
        // Arrange
        using var pane = CreatePane();
        using var cts = new CancellationTokenSource();
        var answer = pane.AskFormAsync(TwoQuestions(), cts.Token);

        // Act
        await cts.CancelAsync();

        // Assert
        Assert.Null(await answer);
        Assert.Null(pane.OpenFormModel);
    }

    [Fact]
    public void Space_picks_the_option_under_the_cursor_of_a_single_choice()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.CursorDown);

        // Act
        pane.RaiseKeyDown(Key.Space);

        // Assert
        var form = pane.OpenFormModel!;
        Assert.Equal(["postgres"], form.Answers[0].Values);
        Assert.Null(form.Answers[0].Other);
        Assert.Equal(0, form.Tab);
    }

    [Fact]
    public void Shift_tab_shows_the_previous_question()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.Tab);

        // Act
        pane.RaiseKeyDown(Key.Tab.WithShift);

        // Assert
        Assert.Equal(0, pane.OpenFormModel!.Tab);
    }

    [Fact]
    public void Typing_and_backspace_write_the_free_answer()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.O);
        pane.RaiseKeyDown(Key.K);
        pane.RaiseKeyDown(Key.X);

        // Act
        pane.RaiseKeyDown(Key.Backspace);

        // Assert
        Assert.Equal("ok", pane.OpenFormModel!.Answers[0].Other);
    }

    [Fact]
    public void A_digit_out_of_range_is_written_in_the_free_answer()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);

        // Act
        pane.RaiseKeyDown(Key.D7);

        // Assert
        Assert.Equal("7", pane.OpenFormModel!.Answers[0].Other);
    }

    [Fact]
    public void A_free_answer_starting_with_a_digit_keeps_it()
    {
        // Arrange
        using var pane = CreatePane();
        _ = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.CursorUp);

        // Act
        foreach (var key in new[] { Key.D3, Key.Space, Key.W, Key.E, Key.E, Key.K, Key.S })
            pane.RaiseKeyDown(key);

        // Assert
        Assert.Equal("3 weeks", pane.OpenFormModel!.Answers[0].Other);
    }

    [Fact]
    public async Task A_digit_on_the_review_selects_its_row()
    {
        // Arrange
        using var pane = CreatePane();
        var answer = pane.AskFormAsync(TwoQuestions(), CancellationToken.None);
        pane.RaiseKeyDown(Key.Tab);
        pane.RaiseKeyDown(Key.Tab);

        // Act
        pane.RaiseKeyDown(Key.D2);
        pane.RaiseKeyDown(Key.Enter);

        // Assert
        Assert.Null(await answer);
        Assert.Null(pane.OpenFormModel);
    }

    [Fact]
    public async Task A_recommended_answer_of_a_tab_never_shown_is_submitted()
    {
        // Arrange
        using var pane = CreatePane();
        var request = TwoQuestions() with
        {
            Questions =
            [
                new ConsoleFormQuestion("db", "DB", "Which database?") { Options = [new("sqlite"), new("postgres")], Recommended = 1 },
                new ConsoleFormQuestion("mods", "Mods", "Which modules?") { Options = [new("core"), new("cli")], Multi = true, Recommended = 0 },
            ],
        };
        var answer = pane.AskFormAsync(request, CancellationToken.None);
        pane.RaiseKeyDown(Key.Tab);
        pane.RaiseKeyDown(Key.Tab);

        // Act
        pane.RaiseKeyDown(Key.Enter);

        // Assert
        var answers = (await answer)!;
        Assert.Equal(["postgres"], answers[0].Values);
        Assert.Equal(["core"], answers[1].Values);
    }

    [Fact]
    public async Task A_form_without_questions_faults_the_task_returned()
    {
        // Arrange
        using var pane = CreatePane();

        // Act
        var answer = pane.AskFormAsync(new ConsoleFormRequest { Questions = [] }, CancellationToken.None);

        // Assert
        Assert.True(answer.IsFaulted);
        await Assert.ThrowsAsync<ArgumentException>(() => answer);
        Assert.Null(pane.OpenFormModel);
    }

    [Fact]
    public async Task A_choice_without_options_faults_the_task_returned()
    {
        // Arrange
        using var pane = CreatePane();

        // Act
        var answer = pane.ChooseAsync(new ConsoleChoiceRequest { Choices = [] }, CancellationToken.None);

        // Assert
        Assert.True(answer.IsFaulted);
        await Assert.ThrowsAsync<ArgumentException>(() => answer);
    }

    [Fact]
    public async Task A_null_form_faults_the_task_returned()
    {
        // Arrange
        using var pane = CreatePane();

        // Act
        var answer = pane.AskFormAsync(null!, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => answer);
    }
}
