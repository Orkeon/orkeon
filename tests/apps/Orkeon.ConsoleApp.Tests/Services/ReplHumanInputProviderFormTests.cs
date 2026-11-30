using Orkeon.Cli.Abstractions.Console;
using Orkeon.ConsoleApp.Services;
using Orkeon.ConsoleApp.Tests.Fakes;
using Orkeon.Domain.HumanInput;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.ConsoleApp.Tests.Services;

/// <summary>The REPL's forms: through the panel when the console shows one, as numbered lines otherwise.</summary>
public sealed class ReplHumanInputProviderFormTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HumanInputQuestion Db(bool multi = false) => new()
    {
        Id = "db",
        Prompt = "Which database?",
        Options = [new("sqlite"), new("postgres"), new("mysql")],
        Multi = multi,
    };

    private static HumanInputQuestion Why() => new() { Id = "why", Prompt = "Why?" };

    private static HumanInputContext Form(params HumanInputQuestion[] questions)
        => new() { Prompt = "A few questions", InputType = "form", Questions = questions };

    private static HumanInputContext Choice() => new()
    {
        Prompt = "Which database?",
        InputType = "choice",
        Options = ["sqlite", "postgres", "mysql"],
        Recommended = 1,
    };

    [Fact]
    public async Task A_form_goes_through_the_panel_with_its_questions()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        await provider.GetFormAsync(Form(Db(), Why()), Ct);

        // Assert
        var request = console.FormRequest!;
        Assert.Equal("A few questions", request.Title);
        Assert.Equal(["Question 1", "Question 2"], request.Questions.Select(q => q.Header));
        Assert.Equal(["sqlite", "postgres", "mysql"], request.Questions[0].Options.Select(o => o.Label));
    }

    [Fact]
    public async Task The_panel_answers_become_the_answers_of_the_form_in_the_order_of_the_questions()
    {
        // Arrange
        var console = new FakeChoiceConsole
        {
            FormAnswers = [new ConsoleFormAnswer("why", [], " speed "), new ConsoleFormAnswer("db", ["postgres"], null)],
        };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var result = await provider.GetFormAsync(Form(Db(), Why()), Ct);

        // Assert
        Assert.Equal(["db", "why"], result.Answers.Select(a => a.Id));
        Assert.Equal(["postgres"], result.Answers[0].Values);
        Assert.Equal("speed", result.Answers[1].Other);
        Assert.False(result.Cancelled);
    }

    [Fact]
    public async Task The_panel_answers_are_echoed_in_the_scrollback()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [new ConsoleFormAnswer("db", ["postgres"], null)] };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        await provider.GetFormAsync(Form(Db(), Why()), Ct);

        // Assert
        Assert.Equal(["Which database? → postgres", "Why? → (no answer)"], console.Lines);
    }

    [Fact]
    public async Task A_form_left_in_the_panel_is_cancelled()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var result = await provider.GetFormAsync(Form(Db()), Ct);

        // Assert
        Assert.True(result.Cancelled);
        Assert.Empty(result.Answers);
    }

    [Fact]
    public async Task A_choice_goes_through_the_panel_on_a_console_that_shows_one()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [new ConsoleFormAnswer("answer", ["mysql"], null)] };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var answer = await provider.GetChoiceAsync(Choice(), Ct);

        // Assert
        Assert.Equal("mysql", answer);
        var question = Assert.Single(console.FormRequest!.Questions);
        Assert.Equal((1, false), (question.Recommended, question.AllowOther));
    }

    [Fact]
    public async Task A_choice_left_in_the_panel_answers_the_recommended_option()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var answer = await provider.GetChoiceAsync(Choice(), Ct);

        // Assert
        Assert.Equal("postgres", answer);
    }

    [Fact]
    public async Task A_form_on_a_console_without_panels_is_asked_as_numbered_lines()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var form = provider.GetFormAsync(Form(Db(multi: true), Db(), Why()), Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume("1, mysql"));
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));
        await Polling.WaitUntilAsync(() => provider.TryConsume("because"));

        // Assert
        var result = await form.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.Equal(["sqlite", "mysql"], result.Answers[0].Values);
        Assert.False(result.Answers[1].Answered);
        Assert.Equal("because", result.Answers[2].Other);
        Assert.Null(console.FormRequest);
    }

    [Fact]
    public async Task A_typed_text_that_names_no_option_is_the_free_answer()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var form = provider.GetFormAsync(Form(Db()), Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume("oracle"));

        // Assert
        var result = await form.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.Equal("oracle", Assert.Single(result.Answers).Other);
    }
}
