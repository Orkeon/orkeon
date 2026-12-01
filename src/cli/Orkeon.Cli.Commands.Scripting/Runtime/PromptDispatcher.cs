using Jint;
using Jint.Native;
using Jint.Native.Object;
using Orkeon.Cli.Abstractions.Console;

namespace Orkeon.Cli.Commands.Scripting.Runtime;

/// <summary>
/// Routes a <c>ctx.prompt(spec)</c> call to <see cref="IConsoleAdapter.ReadLine"/> with
/// the correct rendering for each <c>spec.type</c> (text / confirm / select / password / form).
/// </summary>
/// <remarks>
/// <para>
/// The prompt line is always rendered with a trailing <c>"> "</c> so it matches
/// <c>TerminalGuiConsoleAdapter.LooksLikePrompt</c> and is routed to the REPL pane's
/// prompt label (cf. plan §4 R3).
/// </para>
/// <para>
/// A console with panels (<see cref="IChoiceConsole"/>) asks <c>select</c> and <c>confirm</c> with one; Esc answers
/// <c>null</c> to a select and the default to a confirm. A <c>form</c> opens one tab per question and answers one
/// entry per question, or <c>null</c> when left. The others keep the numbered lines, which is also what a replay
/// reads.
/// </para>
/// <para>
/// Cancellation: <see cref="IConsoleAdapter.ReadLine"/> is sync and can't be cancelled
/// portably. We wrap the call in a <see cref="Task"/> and await with the caller's
/// <see cref="CancellationToken"/> — on cancellation the awaiting handler observes
/// <see cref="OperationCanceledException"/>. The blocked thread eventually
/// returns when the host adapter completes its input channel (test adapters expose
/// <c>CompleteInput()</c>; the runner cancels the linked CTS on Ctrl+C).
/// </para>
/// </remarks>
internal static class PromptDispatcher
{
    /// <summary>
    /// Dispatches based on the JS-side <c>spec.type</c> string. Returns the answer as a
    /// <see cref="JsValue"/> (string for text/select/password, boolean for confirm).
    /// </summary>
    public static Task<JsValue> RunAsync(Engine engine, IConsoleAdapter console, JsValue spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(spec);

        if (!spec.IsObject())
            throw new ArgumentException("ctx.prompt(spec): spec must be an object with at least { type, message }.");

        return RunCoreAsync(engine, console, spec, ct);
    }

    /// <summary>The console's panels, when it can ask one right now.</summary>
    public static IChoiceConsole? PanelsOf(IConsoleAdapter console)
        => console is IChoiceConsole { CanChoose: true } panels ? panels : null;

    /// <summary>The console's panels, when it can ask a whole form in one right now.</summary>
    public static IChoiceConsole? FormPanelsOf(IConsoleAdapter console)
        => console is IChoiceConsole { CanChoose: true, CanAskForms: true } panels ? panels : null;

    private static async Task<JsValue> RunCoreAsync(Engine engine, IConsoleAdapter console, JsValue spec, CancellationToken ct)
    {
        var obj = spec.AsObject();
        var typeVal = obj.Get("type");
        var type = typeVal.IsString() ? typeVal.AsString() : "text";

        var messageVal = obj.Get("message");
        var message = messageVal.IsString() ? messageVal.AsString() : string.Empty;

        return type switch
        {
            "confirm" when PanelsOf(console) is { } panels => await AskConfirmAsync(engine, panels, message, GetBool(obj, "default"), ct).ConfigureAwait(false),
            "confirm" => await ReadConfirmAsync(engine, console, message, GetBool(obj, "default"), ct).ConfigureAwait(false),
            "select" => await ReadSelectAsync(engine, console, message, obj, ct).ConfigureAwait(false),
            "form" => await AskFormAsync(engine, console, message, obj, ct).ConfigureAwait(false),
            "password" => await ReadTextAsync(engine, console, $"{message} > ", ct).ConfigureAwait(false),
            _ => await ReadTextAsync(engine, console, BuildTextPrompt(message, GetString(obj, "default")), ct).ConfigureAwait(false),
        };
    }

    private static async Task<JsValue> ReadTextAsync(Engine engine, IConsoleAdapter console, string prompt, CancellationToken ct)
    {
        console.Write(prompt);
        var line = await ReadLineAsync(console, ct).ConfigureAwait(false);
        return line is null ? JsValue.Null : JsValue.FromObject(engine, line);
    }

    private static async Task<JsValue> ReadConfirmAsync(Engine engine, IConsoleAdapter console, string message, bool? defaultValue, CancellationToken ct)
    {
        var hint = defaultValue switch
        {
            true => "(Y/n)",
            false => "(y/N)",
            _ => "(y/n)",
        };
        console.Write($"{message} {hint} > ");
        var line = await ReadLineAsync(console, ct).ConfigureAwait(false);
        var answer = ParseConfirmAnswer(line, defaultValue);
        return JsValue.FromObject(engine, answer);
    }

    private static bool ParseConfirmAnswer(string? line, bool? defaultValue)
    {
        if (string.IsNullOrEmpty(line)) return defaultValue ?? false;
        var trimmed = line.Trim();
        if (trimmed.Equals("y", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
            return true;
        if (trimmed.Equals("n", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("no", StringComparison.OrdinalIgnoreCase))
            return false;
        return defaultValue ?? false;
    }

    private static Task<JsValue> ReadSelectAsync(
        Engine engine,
        IConsoleAdapter console,
        string message,
        ObjectInstance spec,
        CancellationToken ct)
    {
        var choices = ReadChoices(spec);
        if (choices.Count == 0)
            throw new ArgumentException("ctx.prompt({type:'select'}): 'choices' must be a non-empty array.");

        return PanelsOf(console) is { } panels
            ? AskSelectAsync(engine, panels, message, choices, spec, ct)
            : ReadSelectCoreAsync(engine, console, message, choices, spec, ct);
    }

    private static async Task<JsValue> AskSelectAsync(
        Engine engine,
        IChoiceConsole panels,
        string message,
        List<ConsoleChoice> choices,
        ObjectInstance spec,
        CancellationToken ct)
    {
        var request = new ConsoleChoiceRequest
        {
            Title = GetString(spec, "title"),
            Description = GetString(spec, "description"),
            Question = string.IsNullOrEmpty(message) ? null : message,
            Keys = GetString(spec, "keys"),
            Control = ReadControl(spec),
            Cancellable = GetBool(spec, "cancellable") ?? true,
            DefaultValue = GetString(spec, "default"),
            Choices = choices,
        };
        var answer = await panels.ChooseAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (answer is null) return JsValue.Null;
        return Selected(engine, spec, answer.Value, answer.ControlValue);
    }

    private static async Task<JsValue> AskConfirmAsync(Engine engine, IChoiceConsole panels, string message, bool? defaultValue, CancellationToken ct)
    {
        var request = new ConsoleChoiceRequest
        {
            Question = message,
            // Yes unless the script says No. Without a default, Esc and a plain console's empty line still answer No.
            DefaultValue = defaultValue == false ? "no" : "yes",
            Keys = $"Enter to confirm, Esc answers {(defaultValue == true ? "Yes" : "No")}",
            Choices =
            [
                new ConsoleChoice("yes", "Yes") { Shortcut = "y" },
                new ConsoleChoice("no", "No") { Shortcut = "n" },
            ],
        };
        var answer = await panels.ChooseAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return JsValue.FromObject(engine, answer is null ? defaultValue ?? false : answer.Value == "yes");
    }

    private static async Task<JsValue> ReadSelectCoreAsync(
        Engine engine,
        IConsoleAdapter console,
        string message,
        List<ConsoleChoice> choices,
        ObjectInstance spec,
        CancellationToken ct)
    {
        console.WriteLine(message);
        for (var i = 0; i < choices.Count; i++)
        {
            var description = string.IsNullOrEmpty(choices[i].Description) ? string.Empty : $"  {choices[i].Description}";
            console.WriteLine($"  [{i}] {choices[i].Label}{description}");
        }

        var defaultValue = GetString(spec, "default");
        var defaultIdx = defaultValue is null ? -1 : choices.FindIndex(c => Names(c, defaultValue));

        var hint = defaultIdx >= 0 ? $"[{defaultIdx}]" : string.Empty;
        console.Write($"? {hint} > ");

        // Nothing adjusts a control on typed lines: it answers the value it opened on.
        var control = ReadControl(spec)?.Value;
        var line = await ReadLineAsync(console, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            if (defaultIdx >= 0) return Selected(engine, spec, choices[defaultIdx].Value, control);
            throw new InvalidOperationException("ctx.prompt({type:'select'}): no selection and no default.");
        }

        var trimmed = line.Trim();
        if (int.TryParse(trimmed, out var idx) && idx >= 0 && idx < choices.Count)
            return Selected(engine, spec, choices[idx].Value, control);

        var match = choices.FirstOrDefault(c => Names(c, trimmed));
        if (match is not null)
            return Selected(engine, spec, match.Value, control);

        throw new InvalidOperationException($"ctx.prompt({{type:'select'}}): '{trimmed}' is not a valid choice.");
    }

    private static async Task<JsValue> AskFormAsync(Engine engine, IConsoleAdapter console, string message, ObjectInstance spec, CancellationToken ct)
    {
        var questions = ReadQuestions(spec);
        var cancellable = ReadOptionalBool(spec, "cancellable", "cancellable") ?? true;
        IReadOnlyList<ConsoleFormAnswer>? answers;
        if (FormPanelsOf(console) is { } panels)
        {
            var request = new ConsoleFormRequest
            {
                Title = string.IsNullOrEmpty(message) ? null : message,
                Cancellable = cancellable,
                Questions = questions,
            };
            var given = await panels.AskFormAsync(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            answers = given is null ? null : [.. questions.Select(q => Kept(q, given.FirstOrDefault(a => a.Id == q.Id)))];
        }
        else
        {
            if (!string.IsNullOrEmpty(message))
                console.WriteLine(message);
            var typed = new List<ConsoleFormAnswer>(questions.Count);
            foreach (var question in questions)
                typed.Add(await ReadFormQuestionAsync(console, question, ct).ConfigureAwait(false));
            answers = typed;
        }

        if (answers is null) return JsValue.Null;
        var items = new JsValue[questions.Count];
        for (var i = 0; i < questions.Count; i++)
        {
            var id = questions[i].Id;
            var answer = answers.FirstOrDefault(a => a.Id == id) ?? new ConsoleFormAnswer(id, [], null);
            var item = new JsObject(engine);
            item.Set("id", id);
            item.Set("values", new JsArray(engine, [.. answer.Values.Select(v => (JsValue)v)]));
            item.Set("other", string.IsNullOrWhiteSpace(answer.Other) ? JsValue.Null : new JsString(answer.Other.Trim()));
            item.Set("answered", answer.Answered);
            items[i] = item;
        }
        return new JsArray(engine, items);
    }

    // What a panel answered, held to the question: only its option labels (as the options spell them), one at most on
    // a single choice, and a free answer only where the question takes one.
    private static ConsoleFormAnswer Kept(ConsoleFormQuestion question, ConsoleFormAnswer? answer)
    {
        if (answer is null) return new ConsoleFormAnswer(question.Id, [], null);
        var values = new List<string>();
        foreach (var value in answer.Values)
        {
            var label = question.Options.FirstOrDefault(o => string.Equals(o.Label, value, StringComparison.OrdinalIgnoreCase))?.Label;
            if (label is not null && !values.Contains(label, StringComparer.Ordinal))
                values.Add(label);
        }
        if (!question.Multi && values.Count > 1)
            values = [values[0]];
        else if (question.Multi)
            values = [.. question.Options.Select(o => o.Label).Where(l => values.Contains(l, StringComparer.Ordinal))];
        var other = question.AllowOther && !string.IsNullOrWhiteSpace(answer.Other) ? answer.Other : null;
        return new ConsoleFormAnswer(question.Id, values, other);
    }

    // A question of a form on numbered lines. A line that answers nothing valid is said so and the question is asked
    // again: the answers already typed are kept.
    private static async Task<ConsoleFormAnswer> ReadFormQuestionAsync(IConsoleAdapter console, ConsoleFormQuestion question, CancellationToken ct)
    {
        console.WriteLine(question.Question);
        if (!string.IsNullOrEmpty(question.Detail))
            console.WriteLine($"  {question.Detail}");
        for (var i = 0; i < question.Options.Count; i++)
        {
            var option = question.Options[i];
            var marker = i == question.Recommended ? " (recommended)" : string.Empty;
            var description = string.IsNullOrEmpty(option.Description) ? string.Empty : $"  {option.Description}";
            console.WriteLine($"  [{i + 1}] {option.Label}{marker}{description}");
        }

        var hint = question.Multi ? "? (numbers, comma-separated) > " : "? > ";
        while (true)
        {
            console.Write(hint);
            var line = (await ReadLineAsync(console, ct).ConfigureAwait(false))?.Trim() ?? string.Empty;
            var answer = ParseFormLine(question, line, out var error);
            if (answer is not null) return answer;
            console.WriteLine(error ?? string.Empty);
        }
    }

    // An empty line answers the recommended option when the question preselects it, or leaves the question unanswered. A whole line naming an option
    // (its number or its label) picks it. Several options are comma-separated items; the items that name no option
    // are joined back with ", " into the free answer, so "Paris, France" stays one answer. Null when the line is
    // invalid, with the reason in error.
    internal static ConsoleFormAnswer? ParseFormLine(ConsoleFormQuestion question, string line, out string? error)
    {
        error = null;
        if (line.Length == 0)
        {
            return question.PreselectRecommended && question.Recommended is { } r
                ? new ConsoleFormAnswer(question.Id, [question.Options[r].Label], null)
                : new ConsoleFormAnswer(question.Id, [], null);
        }

        var whole = OptionIndex(question, line);
        if (whole >= 0)
            return new ConsoleFormAnswer(question.Id, [question.Options[whole].Label], null);

        if (!question.Multi)
        {
            if (question.AllowOther)
                return new ConsoleFormAnswer(question.Id, [], line);
            error = $"'{line}' is not an option: type its number (1 to {question.Options.Count}) or its label.";
            return null;
        }

        var picked = new SortedSet<int>();
        var free = new List<string>();
        foreach (var item in line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = OptionIndex(question, item);
            if (index >= 0)
                picked.Add(index);
            else
                free.Add(item);
        }

        if (free.Count > 0 && !question.AllowOther)
        {
            error = $"'{string.Join(", ", free)}' names no option: type their numbers (1 to {question.Options.Count}) or labels, comma-separated.";
            return null;
        }

        return new ConsoleFormAnswer(question.Id, [.. picked.Select(i => question.Options[i].Label)], free.Count == 0 ? null : string.Join(", ", free));
    }

    private static int OptionIndex(ConsoleFormQuestion question, string text)
    {
        if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n >= 1 && n <= question.Options.Count)
            return n - 1;
        for (var i = 0; i < question.Options.Count; i++)
        {
            if (string.Equals(question.Options[i].Label, text, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // The rules of the human_input tool's form (HumanInputTool.ValidateForm); a field of the wrong type is refused
    // rather than ignored.
    private static List<ConsoleFormQuestion> ReadQuestions(ObjectInstance spec)
    {
        var v = spec.Get("questions");
        if (!v.IsArray() || v.AsArray().Length == 0)
            throw new ArgumentException("ctx.prompt({type:'form'}): 'questions' must be a non-empty array.");
        var array = v.AsArray();
        var list = new List<ConsoleFormQuestion>((int)array.Length);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (uint i = 0; i < array.Length; i++)
            list.Add(ReadQuestion(array.Get(i), i, ids));
        return list;
    }

    private static ConsoleFormQuestion ReadQuestion(JsValue element, uint i, HashSet<string> ids)
    {
        var at = $"questions[{i}]";
        if (!element.IsObject() || element.IsArray())
            throw FormError($"{at} must be an object.");
        var obj = element.AsObject();
        var id = GetString(obj, "id");
        if (string.IsNullOrWhiteSpace(id))
            throw FormError($"{at} needs a string 'id'.");
        if (!ids.Add(id))
            throw FormError($"{at} repeats the id '{id}'.");
        var prompt = ReadOptionalString(obj, "prompt", $"{at}.prompt");
        if (string.IsNullOrWhiteSpace(prompt))
            throw FormError($"{at} needs a non-blank 'prompt'.");
        var header = ReadOptionalString(obj, "header", $"{at}.header");
        var detail = ReadOptionalString(obj, "detail", $"{at}.detail");
        var multi = ReadOptionalBool(obj, "multi", $"{at}.multi") == true;
        var allowOther = ReadOptionalBool(obj, "allowOther", $"{at}.allowOther") ?? true;
        var options = ReadFormOptions(obj, at);
        if (multi && options.Count == 0)
            throw FormError($"{at} is multi but has no options.");
        if (options.Count == 0 && !allowOther)
            throw FormError($"{at} has no options and takes no free answer.");
        return new ConsoleFormQuestion(id, string.IsNullOrWhiteSpace(header) ? $"Question {i + 1}" : header, prompt)
        {
            Detail = detail,
            Options = options,
            Multi = multi,
            Recommended = ReadRecommended(obj, at, options.Count),
            AllowOther = allowOther,
        };
    }

    private static int? ReadRecommended(ObjectInstance question, string at, int optionCount)
    {
        var v = question.Get("recommended");
        if (v.IsUndefined() || v.IsNull()) return null;
        if (!v.IsNumber())
            throw FormError($"{at}.recommended must be an option index (a number).");
        var n = v.AsNumber();
        if (!double.IsFinite(n) || Math.Floor(n) != n || n < 0 || n >= optionCount)
            throw FormError($"{at}.recommended {v} is not an index of its options (0 to {optionCount - 1}).");
        return (int)n;
    }

    private static List<ConsoleFormOption> ReadFormOptions(ObjectInstance question, string at)
    {
        var v = question.Get("options");
        if (v.IsUndefined() || v.IsNull()) return [];
        if (!v.IsArray())
            throw FormError($"{at}.options must be an array.");
        var array = v.AsArray();
        var list = new List<ConsoleFormOption>((int)array.Length);
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; i < array.Length; i++)
        {
            var where = $"{at}.options[{i}]";
            var option = ReadFormOption(array.Get(i), where);
            if (string.IsNullOrWhiteSpace(option.Label))
                throw FormError($"{where} has a blank label.");
            if (!labels.Add(option.Label.Trim()))
                throw FormError($"{where} repeats the label '{option.Label}'.");
            list.Add(option);
        }
        return list;
    }

    private static ConsoleFormOption ReadFormOption(JsValue element, string where)
    {
        if (element.IsString() || element.IsNumber())
        {
            // A number is its text, as a select's choice is.
            return new ConsoleFormOption(element.IsString() ? element.AsString() : element.ToString());
        }
        if (element.IsObject() && !element.IsArray())
        {
            var obj = element.AsObject();
            return new ConsoleFormOption(GetString(obj, "label") ?? throw FormError($"{where} needs a string 'label'."))
            {
                Description = ReadOptionalString(obj, "description", $"{where}.description"),
            };
        }

        throw FormError($"{where} is a string, a number or an object with a string 'label'.");
    }

    private static string? ReadOptionalString(ObjectInstance obj, string key, string name)
    {
        var v = obj.Get(key);
        if (v.IsUndefined() || v.IsNull()) return null;
        return v.IsString() ? v.AsString() : throw FormError($"{name} must be a string.");
    }

    private static bool? ReadOptionalBool(ObjectInstance obj, string key, string name)
    {
        var v = obj.Get(key);
        if (v.IsUndefined() || v.IsNull()) return null;
        return v.IsBoolean() ? v.AsBoolean() : throw FormError($"{name} must be a boolean.");
    }

    private static ArgumentException FormError(string text) => new($"ctx.prompt({{type:'form'}}): {text}");

    private static bool Names(ConsoleChoice choice, string text)
        => string.Equals(choice.Value, text, StringComparison.OrdinalIgnoreCase)
           || string.Equals(choice.Label, text, StringComparison.OrdinalIgnoreCase);

    // The value alone unless the script asked for { detailed: true }, the only way to read a control.
    private static JsValue Selected(Engine engine, ObjectInstance spec, string value, string? control)
    {
        if (GetBool(spec, "detailed") != true) return JsValue.FromObject(engine, value);
        var result = new JsObject(engine);
        result.Set("value", value);
        result.Set("control", control is null ? JsValue.Null : new JsString(control));
        return result;
    }

    private static async Task<string?> ReadLineAsync(IConsoleAdapter console, CancellationToken ct)
    {
        // A console with panels has a read that cancels: nothing stays open behind a cancelled prompt.
        if (PanelsOf(console) is { } panels)
        {
            var line = await panels.ReadAnswerAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return line;
        }

        // Task.Run frees the calling thread; the underlying adapter's ReadLine remains
        // blocked until either the user submits or the adapter closes its input.
        var readTask = Task.Run(console.ReadLine, ct);
        return await readTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private static string BuildTextPrompt(string message, string? defaultValue)
        => string.IsNullOrEmpty(defaultValue)
            ? $"{message} > "
            : $"{message} [{defaultValue}] > ";

    private static string? GetString(ObjectInstance obj, string key)
    {
        var v = obj.Get(key);
        return v.IsString() ? v.AsString() : null;
    }

    private static bool? GetBool(ObjectInstance obj, string key)
    {
        var v = obj.Get(key);
        return v.IsBoolean() ? v.AsBoolean() : null;
    }

    private static List<ConsoleChoice> ReadChoices(ObjectInstance spec)
    {
        var v = spec.Get("choices");
        if (!v.IsArray()) return [];
        var arr = v.AsArray();
        var list = new List<ConsoleChoice>((int)arr.Length);
        for (uint i = 0; i < arr.Length; i++)
            list.Add(ReadChoice(arr.Get(i)));
        return list;
    }

    private static ConsoleChoice ReadChoice(JsValue element)
    {
        if (!element.IsObject() || element.IsArray())
        {
            var text = element.IsString() ? element.AsString() : element.ToString();
            return new ConsoleChoice(text, text);
        }
        var obj = element.AsObject();
        var value = GetString(obj, "value")
            ?? throw new ArgumentException("ctx.prompt({type:'select'}): a choice object needs a string 'value'.");
        return new ConsoleChoice(value, GetString(obj, "label") ?? value)
        {
            Description = GetString(obj, "description"),
            Hint = GetString(obj, "hint"),
            IsCurrent = GetBool(obj, "current") == true,
        };
    }

    private static ConsoleChoiceControl? ReadControl(ObjectInstance spec)
    {
        var v = spec.Get("control");
        if (!v.IsObject()) return null;
        var obj = v.AsObject();
        var values = obj.Get("values");
        if (!values.IsArray() || values.AsArray().Length == 0)
            throw new ArgumentException("ctx.prompt({type:'select'}): 'control.values' must be a non-empty array.");
        var array = values.AsArray();
        var list = new List<string>((int)array.Length);
        for (uint i = 0; i < array.Length; i++)
            list.Add(array.Get(i).ToString());
        var value = GetString(obj, "value");
        return new ConsoleChoiceControl(GetString(obj, "label") ?? string.Empty, list, value is not null && list.Contains(value) ? value : list[0]);
    }
}
