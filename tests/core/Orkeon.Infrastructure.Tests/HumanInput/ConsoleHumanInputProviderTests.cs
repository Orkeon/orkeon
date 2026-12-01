using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.HumanInput;
using Orkeon.Infrastructure.HumanInput;

namespace Orkeon.Infrastructure.Tests.HumanInput;

public sealed class ConsoleHumanInputProviderTests
{
    private static readonly string[] Expected = ["alpha", "gamma"];
    private static readonly string[] Options = ["alpha", "beta", "gamma"];

    private static HumanInputContext Context() =>
        new() { Prompt = "Pick", Options = Options, Recommended = 1 };

    [Fact]
    [Trait("BR", "RT-08")]
    public async Task ShouldMarkRecommendedOption_WhenConsoleRendersChoice()
    {
        using var input = new StringReader("2\n");
        using var output = new StringWriter();
        IHumanInputProvider provider = new ConsoleHumanInputProvider(NullLogger<ConsoleHumanInputProvider>.Instance, input, output);

        var answer = await provider.GetChoiceAsync(Context(), TestContext.Current.CancellationToken);

        Assert.Equal("beta", answer);
        var rendered = output.ToString();
        Assert.Contains("2. beta (recommended)", rendered);
        Assert.DoesNotContain("alpha (recommended)", rendered);
    }

    [Fact]
    [Trait("BR", "RT-08")]
    public async Task ShouldReturnList_WhenConsoleReadsMultiAnswer()
    {
        using var input = new StringReader("1, gamma\n");
        using var output = new StringWriter();
        IHumanInputProvider provider = new ConsoleHumanInputProvider(NullLogger<ConsoleHumanInputProvider>.Instance, input, output);

        var answer = await provider.GetMultiChoiceAsync(Context(), TestContext.Current.CancellationToken);

        Assert.Equal(Expected, answer);
    }

    private static HumanInputContext Form() => new()
    {
        Prompt = "Form",
        InputType = "form",
        DefaultValue = "none",
        Questions =
        [
            new HumanInputQuestion { Id = "db", Prompt = "Which?", Options = [new("sqlite"), new("postgres")] },
            new HumanInputQuestion { Id = "why", Prompt = "Why?" },
        ],
    };

    [Theory]
    [InlineData("", true)]       // the input ends: nobody answers (#519)
    [InlineData("\n\n", false)]  // two empty lines: a person leaves both questions open
    public async Task A_form_was_answered_by_nobody_only_when_the_input_ends(string typed, bool nobody)
    {
        using var input = new StringReader(typed);
        using var output = new StringWriter();
        IHumanInputProvider provider = new ConsoleHumanInputProvider(NullLogger<ConsoleHumanInputProvider>.Instance, input, output);

        var form = await provider.GetFormAsync(Form(), TestContext.Current.CancellationToken);

        Assert.Equal(nobody, form.WasDefault);
        Assert.All(form.Answers, a => Assert.False(a.Answered));
    }
}
