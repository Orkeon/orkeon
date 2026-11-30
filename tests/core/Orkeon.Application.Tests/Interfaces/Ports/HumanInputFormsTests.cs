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
        Assert.Equal(("choice", 3), (call.Kind, call.Context.Options.Count));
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
        var provider = new FakeHumanInputProvider { InputReply = "none", ChoiceReply = "none" };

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
}
