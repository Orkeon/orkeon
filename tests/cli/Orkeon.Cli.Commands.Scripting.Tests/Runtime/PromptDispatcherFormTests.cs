using Jint;
using Jint.Native;
using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.Commands.Scripting.Runtime;
using Orkeon.Cli.Commands.Scripting.Tests.Doubles;
using Orkeon.Cli.Commands.Scripting.Tests.Fixtures;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.Cli.Commands.Scripting.Tests.Runtime;

/// <summary><c>ctx.prompt({type:'form'})</c>: a panel on a console that shows one, numbered lines otherwise.</summary>
public sealed class PromptDispatcherFormTests : IDisposable
{
    private const string TwoQuestions =
        "{type:'form',message:'A few questions',questions:["
        + "{id:'db',header:'DB',question:'Which database?',options:['sqlite',{label:'postgres',description:'a server'}],recommended:1},"
        + "{id:'mods',question:'Which modules?',options:['core','cli','docs'],multi:true}]}";

    private readonly Engine _engine = new(opt =>
    {
        Orkeon.Scripting.JsEngineFactory.ApplyInteropPolicy(opt);
        opt.Constraints.PromiseTimeout = HangGuards.EnginePromise;
    });

    public void Dispose() => _engine.Dispose();

    private JsValue Spec(string literal) => _engine.Evaluate($"({literal})");

    private Task<JsValue> Run(IConsoleAdapter console, string literal)
        => PromptDispatcher.RunAsync(_engine, console, Spec(literal), CancellationToken.None);

    private static string Json(JsValue value) => System.Text.Json.JsonSerializer.Serialize(value.ToObject());

    [Fact]
    public async Task A_form_opens_a_panel_with_what_the_spec_describes()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };

        // Act
        await Run(console, TwoQuestions);

        // Assert
        var request = console.FormRequest!;
        Assert.Equal(("A few questions", true), (request.Title, request.Cancellable));
        Assert.Equal(["DB", "Question 2"], request.Questions.Select(q => q.Header));
        Assert.Equal(("a server", 1, false), (request.Questions[0].Options[1].Description, request.Questions[0].Recommended, request.Questions[0].Multi));
        Assert.True(request.Questions[1].Multi);
    }

    [Fact]
    public async Task A_form_answers_one_entry_per_question_from_the_panel()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [new ConsoleFormAnswer("db", [], " oracle ")] };

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":[],"other":"oracle","answered":true},{"id":"mods","values":[],"other":null,"answered":false}]""",
            Json(result));
    }

    [Fact]
    public async Task A_form_left_in_the_panel_answers_null()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = null };

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.True(result.IsNull());
    }

    [Fact]
    public async Task A_form_on_a_console_without_panels_reads_numbered_lines()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("2");
        console.EnqueueLine("3, 1");

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":["postgres"],"other":null,"answered":true},{"id":"mods","values":["core","docs"],"other":null,"answered":true}]""",
            Json(result));
        Assert.Contains("[2] postgres (recommended)", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_line_leaves_a_question_unanswered_and_free_text_is_the_free_answer()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("oracle");
        console.EnqueueLine("");

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":[],"other":"oracle","answered":true},{"id":"mods","values":[],"other":null,"answered":false}]""",
            Json(result));
    }

    [Fact]
    public async Task A_typed_line_that_names_no_option_of_a_multi_question_throws()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("1");
        console.EnqueueLine("1, nope");

        // Act
        var error = await Record.ExceptionAsync(() => Run(console, TwoQuestions));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
    }

    public static TheoryData<string, string> InvalidSpecs => new()
    {
        { "no questions", "{type:'form',questions:[]}" },
        { "questions not an array", "{type:'form',questions:'a'}" },
        { "a question that is not an object", "{type:'form',questions:['a']}" },
        { "a repeated id", "{type:'form',questions:[{id:'a',question:'A?'},{id:'a',question:'B?'}]}" },
        { "a question without its text", "{type:'form',questions:[{id:'a'}]}" },
        { "no options and no free answer", "{type:'form',questions:[{id:'a',question:'A?',allowOther:false}]}" },
        { "a recommended index outside the options", "{type:'form',questions:[{id:'a',question:'A?',options:['x'],recommended:3}]}" },
        { "an option without a label", "{type:'form',questions:[{id:'a',question:'A?',options:[{description:'d'}]}]}" },
    };

    [Theory]
    [MemberData(nameof(InvalidSpecs))]
    public async Task An_invalid_form_spec_throws(string _, string literal)
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };

        // Act
        var error = await Record.ExceptionAsync(() => Run(console, literal));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Null(console.FormRequest);
    }
}
