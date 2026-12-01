using Orkeon.Domain.HumanInput;
using Orkeon.Infrastructure.Tests.Doubles;
using ProtocolToolCallRequest = Orkeon.Domain.Tools.Protocol.ToolCallRequest;

namespace Orkeon.Infrastructure.Tests.Tools.HumanInputTool;

/// <summary>The human_input tool with input_type=form: the questions checked, asked together, answered one entry each.</summary>
public sealed class HumanInputToolFormTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Question(string id, string prompt = "Which?", object? recommended = null, bool? allowOther = null, bool options = true)
    {
        var question = new Dictionary<string, object?> { ["id"] = id, ["prompt"] = prompt };
        if (options)
        {
            question["options"] = new List<Dictionary<string, object?>>
            {
                new() { ["label"] = "sqlite" },
                new() { ["label"] = "postgres", ["description"] = "a server" },
            };
        }
        if (recommended is not null) question["recommended"] = recommended;
        if (allowOther is not null) question["allow_other"] = allowOther;
        return question;
    }

    private static Dictionary<string, object?> Multi(Dictionary<string, object?> question)
    {
        question["multi"] = true;
        return question;
    }

    private static Dictionary<string, object?> Twice(Dictionary<string, object?> question, string second = "sqlite")
    {
        question["options"] = new List<Dictionary<string, object?>> { new() { ["label"] = "sqlite" }, new() { ["label"] = second } };
        return question;
    }

    private static ProtocolToolCallRequest Form(params Dictionary<string, object?>[] questions) => new("human_input", new Dictionary<string, object?>
    {
        ["prompt"] = "A few questions",
        ["input_type"] = "form",
        ["questions"] = questions.ToList(),
    });

    public static TheoryData<string, Dictionary<string, object?>[], string> Invalid => new()
    {
        { "no questions", [], "questions[]" },
        { "a repeated id", [Question("a"), Question("a")], "repeats the id" },
        { "a question without a prompt", [Question("a", prompt: "")], "needs a prompt" },
        { "a recommended index outside the options", [Question("a", recommended: 2)], "recommended" },
        { "no options and no free answer", [Question("a", allowOther: false, options: false)], "no options" },
        { "a multi question without options", [Multi(Question("a", options: false))], "is multi but has no options" },
        { "a repeated option label", [Twice(Question("a"))], "repeats the option label 'sqlite'" },
        { "an option label repeated in another case", [Twice(Question("a"), "SQLite")], "repeats the option label" },
        { "an option label repeated with spaces around it", [Twice(Question("a"), " sqlite ")], "repeats the option label" },
    };

    [Theory]
    [MemberData(nameof(Invalid), DisableDiscoveryEnumeration = true)]
    public async Task ShouldRefuseTheForm_WhenItHasAnInvalidSpec(string _, Dictionary<string, object?>[] questions, string expected)
    {
        // Arrange
        var provider = new MockHumanInputProvider();
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(provider);

        // Act
        var result = await tool.CallAsync(Form(questions), Ct);

        // Assert
        Assert.False(result.Success);
        Assert.Contains(expected, result.Error ?? "", StringComparison.Ordinal);
        Assert.Equal(0, provider.GetFormCallCount);
    }

    [Fact]
    public async Task ShouldAskTheQuestionsTogether_WhenTheInputTypeIsForm()
    {
        // Arrange
        var provider = new MockHumanInputProvider { FormResult = new HumanInputFormResult() };
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(provider);

        // Act
        var result = await tool.CallAsync(Form(Question("db", recommended: 1), Question("why", options: false)), Ct);

        // Assert
        Assert.True(result.Success, result.Error);
        var context = provider.LastGetFormContext!;
        Assert.Equal(["db", "why"], context.Questions.Select(q => q.Id));
        Assert.Equal(["sqlite", "postgres"], context.Questions[0].Options.Select(o => o.Label));
        Assert.Equal(("a server", 1), (context.Questions[0].Options[1].Description, context.Questions[0].Recommended));
    }

    [Fact]
    public async Task ShouldReturnOneAnswerPerQuestion_WhenTheFormIsAnswered()
    {
        // Arrange
        var provider = new MockHumanInputProvider
        {
            FormResult = new HumanInputFormResult
            {
                Answers = [new HumanInputAnswer("db") { Values = ["postgres"] }, new HumanInputAnswer("why") { Other = "speed" }, new HumanInputAnswer("os")],
            },
        };
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(provider);

        // Act
        var result = await tool.CallAsync(Form(Question("db"), Question("why", options: false), Question("os")), Ct);

        // Assert
        Assert.True(result.Success, result.Error);
        var dict = (Dictionary<string, object?>)result.Result!;
        Assert.Equal("db: postgres; why: speed", dict["response"]);
        Assert.Equal((false, false), (Convert.ToBoolean(dict["cancelled"]), Convert.ToBoolean(dict["was_default"])));
        var answers = ((System.Collections.IEnumerable)dict["answers"]!).Cast<object?>().ToList();
        Assert.Equal(3, answers.Count);
        Assert.Equal(["true", "true", "false"], answers.Select(a => Field(a, "answered")));
        Assert.Equal(["db", "why", "os"], answers.Select(a => Field(a, "id")));
    }

    [Fact]
    public async Task ShouldSayCancelled_WhenTheFormWasLeft()
    {
        // Arrange
        var provider = new MockHumanInputProvider { FormResult = new HumanInputFormResult { Cancelled = true } };
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(provider);

        // Act
        var result = await tool.CallAsync(Form(Question("db")), Ct);

        // Assert
        var dict = (Dictionary<string, object?>)result.Result!;
        Assert.True(Convert.ToBoolean(dict["cancelled"]));
    }

    [Fact]
    public async Task ShouldSayWasDefault_WhenNobodyAnsweredTheForm()
    {
        // Arrange
        var provider = new MockHumanInputProvider { FormResult = new HumanInputFormResult { Answers = [new HumanInputAnswer("db")], WasDefault = true } };
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(provider);

        // Act
        var result = await tool.CallAsync(Form(Question("db")), Ct);

        // Assert
        var dict = (Dictionary<string, object?>)result.Result!;
        Assert.True(Convert.ToBoolean(dict["was_default"]));
    }

    [Fact]
    public async Task ShouldAnswerOnlyTheRecommendedOptionsAndSayWasDefault_WhenTheAutoApproverAnswersTheForm()
    {
        // Arrange
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(new Orkeon.Infrastructure.HumanInput.AutoApproveHumanInputProvider());

        // Act
        var result = await tool.CallAsync(Form(Question("db", recommended: 1), Question("why", options: false)), Ct);

        // Assert
        Assert.True(result.Success, result.Error);
        var dict = (Dictionary<string, object?>)result.Result!;
        Assert.Equal("db: postgres", dict["response"]);
        Assert.True(Convert.ToBoolean(dict["was_default"]));
        var answers = ((System.Collections.IEnumerable)dict["answers"]!).Cast<object?>().ToList();
        Assert.Equal(["true", "false"], answers.Select(a => Field(a, "answered")));
    }

    [Fact]
    public async Task ShouldReturnTheFreeAnswer_WhenADurableTaskPicksTheOtherOption()
    {
        // Arrange
        using var fx = new Orkeon.Infrastructure.Tests.HumanInput.DurableHumanInputFixture(Orkeon.Infrastructure.HumanInput.HumanInputPause.Hold);
        fx.Inner.AsksAPerson = true;
        fx.Inner.SetChoiceResult("Other...");
        fx.Inner.SetInputResult("oracle");
        fx.EnterRun();
        using var tool = new Infrastructure.Tools.HumanInput.HumanInputTool(fx.Provider);

        // Act
        var result = await tool.CallAsync(Form(Question("db")), Ct);

        // Assert
        Assert.True(result.Success, result.Error);
        var dict = (Dictionary<string, object?>)result.Result!;
        Assert.Equal("db: oracle", dict["response"]);
        Assert.Equal((1, 1), (fx.Inner.GetChoiceCallCount, fx.Inner.GetInputCallCount));
        Assert.Equal(["sqlite", "postgres", "Other..."], fx.Inner.LastGetChoiceContext!.Options);
    }

    // A field of a serialized answer, whatever shape the response serializer gives it.
    private static string? Field(object? answer, string name) => answer switch
    {
        IDictionary<string, object?> d => Convert.ToString(d[name], System.Globalization.CultureInfo.InvariantCulture)?.ToLowerInvariant(),
        System.Text.Json.JsonElement e => e.GetProperty(name).ToString().ToLowerInvariant(),
        _ => throw new InvalidOperationException($"Unexpected answer shape {answer?.GetType()}"),
    };
}
