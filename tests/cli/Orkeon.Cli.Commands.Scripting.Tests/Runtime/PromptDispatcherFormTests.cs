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
        + "{id:'db',header:'DB',prompt:'Which database?',options:['sqlite',{label:'postgres',description:'a server'}],recommended:1},"
        + "{id:'mods',prompt:'Which modules?',options:['core','cli','docs'],multi:true}]}";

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
    public async Task Items_of_a_multi_question_that_name_no_option_are_joined_into_the_free_answer()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("1");
        console.EnqueueLine("cli, Paris, 1, France");

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":["sqlite"],"other":null,"answered":true},{"id":"mods","values":["core","cli"],"other":"Paris, France","answered":true}]""",
            Json(result));
    }

    [Fact]
    public async Task A_number_outside_the_options_of_a_single_question_is_its_free_answer()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("42");
        console.EnqueueLine("");

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":[],"other":"42","answered":true},{"id":"mods","values":[],"other":null,"answered":false}]""",
            Json(result));
    }

    [Fact]
    public async Task An_empty_line_answers_the_recommended_option()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("");
        console.EnqueueLine("");

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":["postgres"],"other":null,"answered":true},{"id":"mods","values":[],"other":null,"answered":false}]""",
            Json(result));
    }

    [Fact]
    public async Task A_line_that_names_no_option_without_a_free_answer_asks_again_and_keeps_the_answers_typed()
    {
        // Arrange
        const string literal =
            "{type:'form',questions:[{id:'a',prompt:'A?'},"
            + "{id:'b',prompt:'B?',options:['x','y'],allowOther:false},"
            + "{id:'c',prompt:'C?',options:['p','q'],multi:true,allowOther:false}]}";
        var console = new ScriptedTestConsole();
        console.EnqueueLine("first");
        console.EnqueueLine("z");
        console.EnqueueLine("3");
        console.EnqueueLine("Y");
        console.EnqueueLine("p, nope");
        console.EnqueueLine("2, 1");

        // Act
        var result = await Run(console, literal);

        // Assert
        Assert.Equal(
            """[{"id":"a","values":[],"other":"first","answered":true},{"id":"b","values":["y"],"other":null,"answered":true},{"id":"c","values":["p","q"],"other":null,"answered":true}]""",
            Json(result));
        Assert.Contains("'z' is not an option", console.Output, StringComparison.Ordinal);
        Assert.Contains("'nope' names no option", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Numeric_options_are_their_text()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };

        // Act
        await Run(console, "{type:'form',questions:[{id:'n',prompt:'How many?',options:[1,2.5,'3']}]}");

        // Assert
        Assert.Equal(["1", "2.5", "3"], console.FormRequest!.Questions[0].Options.Select(o => o.Label));
    }

    [Fact]
    public async Task A_blank_header_falls_back_to_the_question_number()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };

        // Act
        await Run(console, "{type:'form',questions:[{id:'a',header:'  ',prompt:'A?'}]}");

        // Assert
        Assert.Equal("Question 1", console.FormRequest!.Questions[0].Header);
    }

    [Fact]
    public async Task A_cancelled_form_is_seen_as_a_cancellation()
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var error = await Record.ExceptionAsync(() => PromptDispatcher.RunAsync(_engine, console, Spec(TwoQuestions), cts.Token));

        // Assert
        Assert.IsType<OperationCanceledException>(error, exactMatch: false);
        Assert.NotNull(console.FormRequest);
    }

    [Fact]
    public async Task A_console_with_panels_but_no_form_reads_the_typed_lines()
    {
        // Arrange
        var console = new FakeChoiceConsole { CanAskForms = false, Line = "1", FormAnswers = [] };

        // Act
        var result = await Run(console, TwoQuestions);

        // Assert
        Assert.Null(console.FormRequest);
        Assert.Equal(
            """[{"id":"db","values":["sqlite"],"other":null,"answered":true},{"id":"mods","values":["core"],"other":null,"answered":true}]""",
            Json(result));
    }

    public static TheoryData<string, string, string> InvalidSpecs => new()
    {
        { "no questions", "{type:'form',questions:[]}", "'questions'" },
        { "questions not an array", "{type:'form',questions:'a'}", "'questions'" },
        { "a question that is not an object", "{type:'form',questions:['a']}", "questions[0]" },
        { "a repeated id", "{type:'form',questions:[{id:'a',prompt:'A?'},{id:'a',prompt:'B?'}]}", "questions[1]" },
        { "a question without its text", "{type:'form',questions:[{id:'a'}]}", "questions[0]" },
        { "the former question field", "{type:'form',questions:[{id:'a',question:'A?'}]}", "questions[0]" },
        { "a blank prompt", "{type:'form',questions:[{id:'a',prompt:'  '}]}", "questions[0]" },
        { "a prompt that is not a string", "{type:'form',questions:[{id:'a',prompt:3}]}", "questions[0].prompt" },
        { "no options and no free answer", "{type:'form',questions:[{id:'a',prompt:'A?',allowOther:false}]}", "questions[0]" },
        { "multi without options", "{type:'form',questions:[{id:'a',prompt:'A?',multi:true}]}", "questions[0]" },
        { "a recommended index outside the options", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x'],recommended:3}]}", "questions[0].recommended" },
        { "a negative recommended index", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x'],recommended:-0.5}]}", "questions[0].recommended" },
        { "a fractional recommended index", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x','y'],recommended:1.7}]}", "questions[0].recommended" },
        { "a NaN recommended index", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x'],recommended:NaN}]}", "questions[0].recommended" },
        { "a recommended index that is a string", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x'],recommended:'0'}]}", "questions[0].recommended" },
        { "an option without a label", "{type:'form',questions:[{id:'a',prompt:'A?',options:[{description:'d'}]}]}", "questions[0].options[0]" },
        { "a blank option label", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x',' ']}]}", "questions[0].options[1]" },
        { "a repeated option label", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x',{label:'X'}]}]}", "questions[0].options[1]" },
        { "options not an array", "{type:'form',questions:[{id:'a',prompt:'A?',options:'x'}]}", "questions[0].options" },
        { "multi not a boolean", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x'],multi:'yes'}]}", "questions[0].multi" },
        { "allowOther not a boolean", "{type:'form',questions:[{id:'a',prompt:'A?',allowOther:0}]}", "questions[0].allowOther" },
        { "header not a string", "{type:'form',questions:[{id:'a',prompt:'A?',header:1}]}", "questions[0].header" },
        { "detail not a string", "{type:'form',questions:[{id:'a',prompt:'A?',detail:{}}]}", "questions[0].detail" },
        { "a boolean option", "{type:'form',questions:[{id:'a',prompt:'A?',options:['x',true]}]}", "questions[0].options[1]" },
        { "cancellable not a boolean", "{type:'form',cancellable:'no',questions:[{id:'a',prompt:'A?'}]}", "cancellable" },
    };

    [Theory]
    [MemberData(nameof(InvalidSpecs))]
    public async Task An_invalid_form_spec_throws(string _, string literal, string named)
    {
        // Arrange
        var console = new FakeChoiceConsole { FormAnswers = [] };

        // Act
        var error = await Record.ExceptionAsync(() => Run(console, literal));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
        Assert.Null(console.FormRequest);
    }
    [Fact]
    public async Task A_multi_line_naming_a_label_that_holds_a_comma_picks_that_option_whole()
    {
        // Arrange
        var console = new ScriptedTestConsole();
        console.EnqueueLine("Paris, France");
        const string literal = "{type:'form',questions:[{id:'c',prompt:'Where?',options:['Paris, France','Lyon'],multi:true,allowOther:false}]}";

        // Act
        var result = await Run(console, literal);

        // Assert
        Assert.Equal("""[{"id":"c","values":["Paris, France"],"other":null,"answered":true}]""", Json(result));
    }

    [Fact]
    public async Task A_panel_answer_is_held_to_the_question()
    {
        // Arrange
        var console = new FakeChoiceConsole
        {
            FormAnswers =
            [
                new ConsoleFormAnswer("db", ["SQLITE", "postgres", "mysql"], null),
                new ConsoleFormAnswer("mods", ["docs", "nope", "core"], "free"),
            ],
        };
        const string literal =
            "{type:'form',questions:[{id:'db',prompt:'DB?',options:['sqlite','postgres']},"
            + "{id:'mods',prompt:'Mods?',options:['core','cli','docs'],multi:true,allowOther:false}]}";

        // Act
        var result = await Run(console, literal);

        // Assert
        Assert.Equal(
            """[{"id":"db","values":["sqlite"],"other":null,"answered":true},{"id":"mods","values":["core","docs"],"other":null,"answered":true}]""",
            Json(result));
    }

    [Theory]
    [InlineData(true, "postgres")]
    [InlineData(false, null)]
    public void An_empty_typed_line_takes_the_recommended_option_only_when_it_is_preselected(bool preselect, string? expected)
    {
        // Arrange
        var question = new ConsoleFormQuestion("db", "DB", "Which database?")
        {
            Options = [new ConsoleFormOption("sqlite"), new ConsoleFormOption("postgres")],
            Recommended = 1,
            PreselectRecommended = preselect,
        };

        string[] wanted = expected is null ? [] : [expected];

        // Act
        var answer = PromptDispatcher.ParseFormLine(question, string.Empty, out var error);

        // Assert
        Assert.Null(error);
        Assert.NotNull(answer);
        Assert.Equal(wanted, answer.Values);
        Assert.Null(answer.Other);
    }
}
