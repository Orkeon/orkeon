using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Tests.Doubles;
using Orkeon.Domain.HumanInput;

namespace Orkeon.Application.Tests.Interfaces.Ports;

/// <summary>A form asked through a provider without one: each question through the provider's own methods.</summary>
public sealed class HumanInputFormsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HumanInputQuestion Text(string id = "why") => new() { Id = id, Prompt = "Why?" };

    private static HumanInputQuestion Choice(string id = "db", bool multi = false, bool allowOther = true) => new()
    {
        Id = id,
        Prompt = "Which?",
        Options = [new("sqlite"), new("postgres"), new("mysql")],
        Multi = multi,
        AllowOther = allowOther,
    };

    private static HumanInputContext Form(string? defaultValue, params HumanInputQuestion[] questions)
        => new() { Prompt = "Form", InputType = "form", Questions = questions, DefaultValue = defaultValue };

    [Fact]
    public async System.Threading.Tasks.Task A_question_without_options_is_asked_as_a_text()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = " because " };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Text()), Ct);

        // Assert
        Assert.Equal("input", Assert.Single(provider.Calls).Kind);
        Assert.Equal("because", Assert.Single(result.Answers).Other);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_question_with_options_is_asked_as_a_choice()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice()), Ct);

        // Assert
        var call = Assert.Single(provider.Calls);
        Assert.Equal(("choice", 4), (call.Kind, call.Context.Options.Count));
        Assert.Equal("Other...", call.Context.Options[^1]);
        Assert.Equal(["postgres"], Assert.Single(result.Answers).Values);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_multi_question_is_asked_as_a_multiple_choice_and_answers_in_the_order_of_the_options()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { MultiChoiceReply = ["mysql", "sqlite"] };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(multi: true)), Ct);

        // Assert
        Assert.Equal("multi", Assert.Single(provider.Calls).Kind);
        Assert.Equal(["sqlite", "mysql"], Assert.Single(result.Answers).Values);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_choice_answered_with_free_text_is_the_free_answer()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "oracle" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice()), Ct);

        // Assert
        Assert.Equal("oracle", Assert.Single(result.Answers).Other);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_free_text_is_dropped_by_a_question_that_takes_none()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "oracle" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(allowOther: false)), Ct);

        // Assert
        Assert.False(Assert.Single(result.Answers).Answered);
        Assert.False(result.WasDefault);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_default_value_answers_nothing()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = "none", ChoiceReply = "postgres" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form("none", Text(), Choice()), Ct);

        // Assert
        Assert.False(result.Answers[0].Answered);
        Assert.True(result.Answers[1].Answered);
        Assert.False(result.WasDefault);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_form_where_every_answer_is_the_default_was_answered_by_nobody()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = "none", ChoiceReply = "none", AsksAPerson = false };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form("none", Text(), Choice()), Ct);

        // Assert
        Assert.True(result.WasDefault);
        Assert.All(result.Answers, a => Assert.False(a.Answered));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_form_without_a_default_value_is_never_answered_by_nobody()
    {
        // Arrange
        var provider = new FakeHumanInputProvider();

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Text()), Ct);

        // Assert
        Assert.False(result.WasDefault);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_default_method_of_the_port_asks_one_by_one()
    {
        // Arrange
        IHumanInputProvider provider = new FakeHumanInputProvider { InputReply = "a", ChoiceReply = "mysql" };

        // Act
        var result = await provider.GetFormAsync(Form(null, Text("one"), Choice("two")), Ct);

        // Assert
        Assert.Equal(["one", "two"], result.Answers.Select(a => a.Id));
        Assert.Equal(2, ((FakeHumanInputProvider)provider).Calls.Count);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_question_that_takes_no_free_answer_offers_no_other_option()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres" };

        // Act
        await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(allowOther: false)), Ct);

        // Assert
        Assert.Equal(["sqlite", "postgres", "mysql"], Assert.Single(provider.Calls).Context.Options);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_free_answer_through_a_provider_that_keeps_to_its_options_is_the_free_answer_not_the_first_option()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceKeepsToOptions = true, ChoiceReply = "Other...", InputReply = "oracle" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice()), Ct);

        // Assert
        var answer = Assert.Single(result.Answers);
        Assert.Equal("oracle", answer.Other);
        Assert.Empty(answer.Values);
        Assert.Equal(["choice", "input"], provider.Calls.Select(c => c.Kind));
        Assert.Empty(provider.Calls[1].Context.Options);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_free_text_typed_in_a_choice_never_becomes_an_option()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceKeepsToOptions = true, ChoiceReply = "oracle" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice()), Ct);

        // Assert: the provider replaced the free text by its first option, which is what was picked
        Assert.Equal(["sqlite"], Assert.Single(result.Answers).Values);
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_other_option_checked_in_a_multi_asks_the_free_answer_and_is_not_a_value()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { MultiChoiceReply = ["Other...", "postgres"], InputReply = "oracle" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(multi: true)), Ct);

        // Assert
        var answer = Assert.Single(result.Answers);
        Assert.Equal(["postgres"], answer.Values);
        Assert.Equal("oracle", answer.Other);
        Assert.Equal(["multi", "input"], provider.Calls.Select(c => c.Kind));
        Assert.Equal("Other...", provider.Calls[0].Context.Options[^1]);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_multi_with_nothing_checked_answers_nothing_but_is_not_the_default()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { MultiChoiceReply = [] };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form("none", Choice(multi: true)), Ct);

        // Assert
        Assert.False(Assert.Single(result.Answers).Answered);
        Assert.False(result.WasDefault);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_other_option_never_takes_the_label_of_a_real_option()
    {
        // Arrange
        var question = new HumanInputQuestion { Id = "q", Prompt = "Which?", Options = [new("Other..."), new("b")] };
        var provider = new FakeHumanInputProvider { ChoiceReply = "Other..." };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, question), Ct);

        // Assert
        var options = Assert.Single(provider.Calls).Context.Options;
        Assert.Equal(3, options.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(["Other..."], Assert.Single(result.Answers).Values);
    }

    [Fact]
    public async System.Threading.Tasks.Task Each_question_asked_alone_carries_the_form_title_and_its_header()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = "a" };
        var question = new HumanInputQuestion { Id = "q", Header = "Scope", Prompt = "Why?" };

        // Act
        await HumanInputForms.AskOneByOneAsync(provider, Form(null, question, Text("bare")), Ct);

        // Assert
        Assert.Equal("Form - Scope: Why?", provider.Calls[0].Context.Prompt);
        Assert.Equal("Form - Why?", provider.Calls[1].Context.Prompt);
    }

    [Fact]
    public async System.Threading.Tasks.Task An_empty_default_value_is_no_default()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = string.Empty };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(string.Empty, Text()), Ct);

        // Assert
        Assert.False(result.WasDefault);
        Assert.Null(Assert.Single(provider.Calls).Context.DefaultValue);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_person_who_leaves_every_question_open_answered_the_form_with_nothing()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { InputReply = "none", ChoiceReply = "none", MultiChoiceReply = ["none"] };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form("none", Text(), Choice(), Choice("m", multi: true)), Ct);

        // Assert
        Assert.False(result.Cancelled);
        Assert.False(result.WasDefault);
        Assert.Equal(3, result.Answers.Count);
        Assert.All(result.Answers, a => Assert.False(a.Answered));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_form_with_a_default_value_carries_the_recommended_option_to_a_person_for_the_mark()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "none", MultiChoiceReply = [] };
        var choice = Choice() with { Recommended = 1 };
        var multi = Choice("m", multi: true) with { Recommended = 1 };

        // Act
        await HumanInputForms.AskOneByOneAsync(provider, Form("none", choice, multi), Ct);

        // Assert
        Assert.Equal(2, provider.Calls.Count);
        Assert.All(provider.Calls, c => Assert.Equal((1, "none"), (c.Context.Recommended, c.Context.DefaultValue)));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_form_with_a_default_value_carries_no_recommended_option_to_a_provider_that_asks_no_person()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "none", MultiChoiceReply = [], AsksAPerson = false };
        var choice = Choice() with { Recommended = 1 };
        var multi = Choice("m", multi: true) with { Recommended = 1 };

        // Act
        await HumanInputForms.AskOneByOneAsync(provider, Form("none", choice, multi), Ct);

        // Assert
        Assert.Equal(2, provider.Calls.Count);
        Assert.All(provider.Calls, c => Assert.Null(c.Context.Recommended));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_form_without_a_default_value_carries_the_recommended_option()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres" };

        // Act
        await HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice() with { Recommended = 1 }), Ct);

        // Assert
        Assert.Equal(1, Assert.Single(provider.Calls).Context.Recommended);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_label_typed_in_another_case_picks_the_option_as_it_is_spelled()
    {
        // Arrange
        var question = new HumanInputQuestion { Id = "q", Prompt = "Which?", Options = [new("Postgres"), new("Sqlite")] };
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres" };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, question), Ct);

        // Assert
        Assert.Equal(["Postgres"], Assert.Single(result.Answers).Values);
        Assert.Null(result.Answers[0].Other);
    }

    [Fact]
    public async System.Threading.Tasks.Task Labels_checked_in_another_case_pick_the_options_as_they_are_spelled()
    {
        // Arrange
        var question = new HumanInputQuestion { Id = "q", Prompt = "Which?", Options = [new("Postgres"), new("Sqlite")], Multi = true };
        var provider = new FakeHumanInputProvider { MultiChoiceReply = ["sqlite", "POSTGRES"] };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, question), Ct);

        // Assert
        Assert.Equal(["Postgres", "Sqlite"], Assert.Single(result.Answers).Values);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_other_option_never_takes_the_label_of_a_real_option_in_another_case()
    {
        // Arrange
        var question = new HumanInputQuestion { Id = "q", Prompt = "Which?", Options = [new("OTHER..."), new("b")] };
        var provider = new FakeHumanInputProvider { ChoiceReply = "OTHER..." };

        // Act
        var result = await HumanInputForms.AskOneByOneAsync(provider, Form(null, question), Ct);

        // Assert
        var options = Assert.Single(provider.Calls).Context.Options;
        Assert.Equal("Other... (2)", options[^1]);
        Assert.Equal(["OTHER..."], Assert.Single(result.Answers).Values);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_cancelled_token_asks_nothing()
    {
        // Arrange
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres" };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var error = await Record.ExceptionAsync(() => HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(), Text()), cts.Token));

        // Assert
        Assert.IsType<OperationCanceledException>(error, exactMatch: false);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_token_cancelled_between_questions_asks_no_further_question()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var provider = new FakeHumanInputProvider { ChoiceReply = "postgres", OnCall = cts.Cancel };

        // Act
        var error = await Record.ExceptionAsync(() => HumanInputForms.AskOneByOneAsync(provider, Form(null, Choice(), Text()), cts.Token));

        // Assert
        Assert.IsType<OperationCanceledException>(error, exactMatch: false);
        Assert.Equal("choice", Assert.Single(provider.Calls).Kind);
    }
}
