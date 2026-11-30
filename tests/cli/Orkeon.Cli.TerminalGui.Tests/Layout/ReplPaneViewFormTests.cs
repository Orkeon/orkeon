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
}
