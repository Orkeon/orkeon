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

    private static HumanInputContext Choice(string? defaultValue = null) => new()
    {
        Prompt = "Which database?",
        InputType = "choice",
        Options = ["sqlite", "postgres", "mysql"],
        Recommended = 1,
        DefaultValue = defaultValue,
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

    public static TheoryData<string> Panels => ["choice", "multi", "form"];

    private static Task Ask(ReplHumanInputProvider provider, string kind, CancellationToken cancellationToken) => kind switch
    {
        "choice" => provider.GetChoiceAsync(Choice(), cancellationToken),
        "multi" => provider.GetMultiChoiceAsync(Choice(), cancellationToken),
        _ => provider.GetFormAsync(Form(Db()), cancellationToken),
    };

    [Theory]
    [MemberData(nameof(Panels))]
    public async Task A_panel_withdrawn_by_its_token_throws_instead_of_answering(string kind)
    {
        // Arrange
        var console = new FakeChoiceConsole { WaitsForCancellation = true };
        var provider = new ReplHumanInputProvider(() => console);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var asked = Ask(provider, kind, cts.Token);
        await console.FormOpened.Task.WaitAsync(Polling.DefaultTimeout, Ct);

        // Act
        await cts.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Empty(console.Lines);
    }

    [Fact]
    public async Task A_panel_withdrawn_for_a_background_task_says_so()
    {
        // Arrange
        var console = new FakeChoiceConsole { WaitsForCancellation = true };
        var provider = new ReplHumanInputProvider(() => console, () => ("t1", "job"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var asked = provider.GetChoiceAsync(Choice(), cts.Token);
        await console.FormOpened.Task.WaitAsync(Polling.DefaultTimeout, Ct);

        // Act
        await cts.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Equal(["[t1] question withdrawn"], console.Lines);
    }

    [Fact]
    public async Task A_multiple_choice_left_in_the_panel_answers_the_recommended_option()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var answer = await provider.GetMultiChoiceAsync(Choice(), Ct);

        // Assert
        Assert.Equal(["postgres"], answer);
    }

    [Fact]
    public async Task A_choice_left_in_the_panel_answers_the_default_value_over_the_recommended_option()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var answer = await provider.GetChoiceAsync(Choice("__none__"), Ct);

        // Assert
        Assert.Equal("__none__", answer);
    }

    [Fact]
    public async Task A_multiple_choice_left_in_the_panel_with_a_default_value_answers_nothing()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        var answer = await provider.GetMultiChoiceAsync(Choice("__none__"), Ct);

        // Assert
        Assert.Empty(answer);
    }

    [Fact]
    public async Task An_empty_typed_line_answers_the_default_value_over_the_recommended_option()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var choice = provider.GetChoiceAsync(Choice("__none__"), Ct);
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));
        var multi = provider.GetMultiChoiceAsync(Choice("__none__"), Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));

        // Assert
        Assert.Equal("__none__", await choice.WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Empty(await multi.WaitAsync(Polling.DefaultTimeout, Ct));
    }

    [Fact]
    public async Task A_console_with_choices_but_no_forms_asks_a_choice_a_multi_and_a_form_as_lines()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = true, CanAskForms = false };
        var provider = new ReplHumanInputProvider(() => console);
        var choice = provider.GetChoiceAsync(Choice(), Ct);
        await Polling.WaitUntilAsync(() => provider.TryConsume("3"));
        var multi = provider.GetMultiChoiceAsync(Choice(), Ct);
        await Polling.WaitUntilAsync(() => provider.TryConsume("1, mysql"));
        var form = provider.GetFormAsync(Form(Db()), Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume("postgres"));

        // Assert
        Assert.Equal("mysql", await choice.WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Equal(["sqlite", "mysql"], await multi.WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Equal(["postgres"], (await form.WaitAsync(Polling.DefaultTimeout, Ct)).Answers[0].Values);
        Assert.Null(console.FormRequest);
    }

    [Fact]
    public async Task An_empty_typed_line_takes_the_recommended_option_of_a_form_question()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var form = provider.GetFormAsync(Form(Db() with { Recommended = 2 }, Db(multi: true) with { Id = "dbs", Recommended = 0 }), Ct);
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));

        // Assert
        var result = await form.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.Equal(["mysql"], result.Answers[0].Values);
        Assert.Equal(["sqlite"], result.Answers[1].Values);
    }

    [Theory]
    [InlineData(false, "2", new[] { "postgres" }, null)]
    [InlineData(false, "MySQL", new[] { "mysql" }, null)]
    [InlineData(false, "Paris, France", new string[0], "Paris, France")]
    [InlineData(false, "9", new string[0], "9")]
    [InlineData(true, "Paris, France", new string[0], "Paris, France")]
    [InlineData(true, "1, other text", new[] { "sqlite" }, "other text")]
    [InlineData(true, "mysql, 1, 1", new[] { "sqlite", "mysql" }, null)]
    public void A_typed_line_picks_options_and_keeps_the_rest_as_the_free_answer(bool multi, string line, string[] values, string? other)
    {
        // Arrange
        var question = Db(multi);
        var context = new HumanInputContext { Prompt = "p", Options = [.. question.Options.Select(o => o.Label)] };

        // Act
        var (answer, problem) = ReplForms.Parse(question, context, line);

        // Assert
        Assert.Null(problem);
        Assert.Equal(values, answer.Values);
        Assert.Equal(other, answer.Other);
    }

    [Theory]
    [InlineData(false, "oracle")]
    [InlineData(true, "1, oracle")]
    public void A_typed_line_without_a_free_answer_must_name_options(bool multi, string line)
    {
        // Arrange
        var question = Db(multi) with { AllowOther = false };
        var context = new HumanInputContext { Prompt = "p", Options = [.. question.Options.Select(o => o.Label)] };

        // Act
        var (answer, problem) = ReplForms.Parse(question, context, line);

        // Assert
        Assert.NotNull(problem);
        Assert.False(answer.Answered);
    }

    [Fact]
    public void Panel_answers_keep_only_the_options_of_the_question()
    {
        // Arrange
        HumanInputQuestion[] questions = [Db() with { AllowOther = false }, Db(multi: true) with { Id = "dbs" }];
        ConsoleFormAnswer[] answers =
        [
            new("db", ["oracle", "mysql", "sqlite"], "free"),
            new("dbs", ["mysql", "oracle", "sqlite", "mysql"], " free "),
        ];

        // Act
        var result = ReplForms.Answers(questions, answers);

        // Assert
        Assert.Equal(["mysql"], result[0].Values);
        Assert.Null(result[0].Other);
        Assert.Equal(["sqlite", "mysql"], result[1].Values);
        Assert.Equal("free", result[1].Other);
    }
    [Fact]
    public async Task A_form_with_a_default_value_marks_its_recommended_option_in_the_panel_without_preselecting_it()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };
        var provider = new ReplHumanInputProvider(() => console);
        var context = new HumanInputContext { Prompt = "A few questions", InputType = "form", Questions = [Db() with { Recommended = 1 }], DefaultValue = "__none__" };

        // Act
        await provider.GetFormAsync(context, Ct);

        // Assert
        var question = console.FormRequest!.Questions[0];
        Assert.Equal((1, false), (question.Recommended, question.PreselectRecommended));
    }

    [Fact]
    public async Task A_form_without_a_default_value_preselects_its_recommended_option_in_the_panel()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        await provider.GetFormAsync(Form(Db() with { Recommended = 1 }), Ct);

        // Assert
        var question = console.FormRequest!.Questions[0];
        Assert.Equal((1, true), (question.Recommended, question.PreselectRecommended));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_choice_with_a_default_value_marks_its_recommended_option_in_the_panel_without_preselecting_it(bool multi)
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };
        var provider = new ReplHumanInputProvider(() => console);

        // Act
        if (multi)
            await provider.GetMultiChoiceAsync(Choice("__none__"), Ct);
        else
            await provider.GetChoiceAsync(Choice("__none__"), Ct);

        // Assert
        var question = console.FormRequest!.Questions[0];
        Assert.Equal((1, false), (question.Recommended, question.PreselectRecommended));
    }

    [Fact]
    public async Task A_typed_form_question_with_a_default_value_marks_its_recommended_option()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var context = new HumanInputContext { Prompt = "A few questions", InputType = "form", Questions = [Db() with { Recommended = 2 }], DefaultValue = "__none__" };
        var form = provider.GetFormAsync(context, Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));

        // Assert
        await form.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.Contains("  3. mysql (recommended)", console.Lines);
    }

    [Fact]
    public async Task An_empty_typed_line_of_a_form_with_a_default_value_leaves_the_question_unanswered()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanChoose = false };
        var provider = new ReplHumanInputProvider(() => console);
        var context = new HumanInputContext { Prompt = "A few questions", InputType = "form", Questions = [Db() with { Recommended = 2 }], DefaultValue = "__none__" };
        var form = provider.GetFormAsync(context, Ct);

        // Act
        await Polling.WaitUntilAsync(() => provider.TryConsume(""));

        // Assert
        var result = await form.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.False(result.Answers[0].Answered);
    }

    [Fact]
    public void A_typed_multi_line_naming_a_label_that_holds_a_comma_picks_it_whole()
    {
        // Arrange
        var question = new HumanInputQuestion
        {
            Id = "c",
            Prompt = "Where?",
            Options = [new("Paris, France"), new("Lyon")],
            Multi = true,
        };
        var context = new HumanInputContext { Prompt = "p", Options = ["Paris, France", "Lyon"] };

        // Act
        var (answer, problem) = ReplForms.Parse(question, context, "paris, france");

        // Assert
        Assert.Null(problem);
        Assert.Equal(["Paris, France"], answer.Values);
        Assert.Null(answer.Other);
    }
}
