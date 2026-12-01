using Orkeon.Cli.Abstractions.Console;
using Orkeon.Domain.HumanInput;

namespace Orkeon.ConsoleApp.Services;

/// <summary>The questions of a form turned into a panel request, and the panel's answers back into answers.</summary>
internal static class ReplForms
{
    /// <summary>The tab label of a question that names none.</summary>
    internal static string HeaderOf(HumanInputQuestion question, int index)
        => string.IsNullOrWhiteSpace(question.Header) ? $"Question {index + 1}" : question.Header;

    /// <summary>
    /// The panel request of <paramref name="questions"/>. Each question marks its recommended option; with
    /// <paramref name="preselect"/> false (the caller set a default value, its "no answer" sentinel) none is
    /// preselected, so a question left open still answers nothing.
    /// </summary>
    internal static ConsoleFormRequest Request(IReadOnlyList<HumanInputQuestion> questions, string? title, bool preselect = true) => new()
    {
        Title = title,
        Questions = [.. questions.Select((q, i) => new ConsoleFormQuestion(q.Id, HeaderOf(q, i), q.Prompt)
        {
            Detail = q.Detail,
            Options = [.. q.Options.Select(o => new ConsoleFormOption(o.Label) { Description = o.Description })],
            Multi = q.Multi,
            Recommended = q.Recommended is { } r && r >= 0 && r < q.Options.Count ? r : null,
            PreselectRecommended = preselect,
            AllowOther = q.AllowOther || q.Options.Count == 0,
        })],
    };

    /// <summary>
    /// One answer per question, in the order of the questions; a question the panel left out answers nothing. Only
    /// the option labels of the question are kept, one at most on a single question, and a free answer only where the
    /// question takes one.
    /// </summary>
    internal static IReadOnlyList<HumanInputAnswer> Answers(IReadOnlyList<HumanInputQuestion> questions, IReadOnlyList<ConsoleFormAnswer> answers)
    {
        var byId = new Dictionary<string, ConsoleFormAnswer>(StringComparer.Ordinal);
        foreach (var answer in answers)
            byId.TryAdd(answer.Id, answer);
        return [.. questions.Select(q => byId.TryGetValue(q.Id, out var a) ? Kept(q, a) : new HumanInputAnswer(q.Id))];
    }

    private static HumanInputAnswer Kept(HumanInputQuestion question, ConsoleFormAnswer answer)
    {
        var labels = question.Options.Select(o => o.Label).ToList();
        var values = labels.Where(l => answer.Values.Contains(l, StringComparer.Ordinal)).ToList();
        if (!question.Multi && values.Count > 1)
            values = [answer.Values.First(v => values.Contains(v, StringComparer.Ordinal))];
        var allowOther = question.AllowOther || question.Options.Count == 0;
        return new HumanInputAnswer(question.Id)
        {
            Values = values,
            Other = !allowOther || string.IsNullOrWhiteSpace(answer.Other) ? null : answer.Other.Trim(),
        };
    }

    /// <summary>What an answer reads as in the scrollback.</summary>
    internal static string Describe(HumanInputAnswer answer)
    {
        if (!answer.Answered)
            return "(no answer)";
        var parts = answer.Values.ToList();
        if (answer.Other is { } other)
            parts.Add($"\"{other}\"");
        return string.Join(", ", parts);
    }

    /// <summary>
    /// A typed line answering <paramref name="question"/>. A single question: the whole line as an option number in
    /// range, else an option label, else the free answer when the question takes one. A multiple question: the whole
    /// line naming an option picks it (a label holding a comma stays whole); otherwise the comma-separated items that
    /// are option numbers or labels are picked, and the other items, joined back with ", ", are the free answer when
    /// the question takes one ("Paris, France" stays whole).
    /// </summary>
    internal static (HumanInputAnswer Answer, string? Problem) Parse(HumanInputQuestion question, HumanInputContext context, string line)
    {
        if (context.Options.Count == 0)
            return (new HumanInputAnswer(question.Id) { Other = line }, null);

        if (!question.Multi)
        {
            if (ReplHumanInputProvider.Resolve(context, line) is { } value)
                return (new HumanInputAnswer(question.Id) { Values = [value] }, null);
            return question.AllowOther
                ? (new HumanInputAnswer(question.Id) { Other = line }, null)
                : (new HumanInputAnswer(question.Id), "Pick a number or a value from the list.");
        }

        if (ReplHumanInputProvider.Resolve(context, line) is { } whole)
            return (new HumanInputAnswer(question.Id) { Values = [whole] }, null);

        var picked = new List<string>();
        var rest = new List<string>();
        foreach (var part in line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryClassify(question, context, part, picked, rest))
                return (new HumanInputAnswer(question.Id), $"'{part}' is not in the list: pick numbers or values, comma-separated.");
        }

        var ordered = context.Options.Where(picked.Contains).ToList();
        return (new HumanInputAnswer(question.Id)
        {
            Values = ordered,
            Other = rest.Count == 0 ? null : string.Join(", ", rest),
        }, null);
    }

    /// <summary>Sorts one comma-separated item into the picked options or the free answer; false when it fits neither.</summary>
    private static bool TryClassify(HumanInputQuestion question, HumanInputContext context, string part, List<string> picked, List<string> rest)
    {
        if (ReplHumanInputProvider.Resolve(context, part) is { } value)
        {
            if (!picked.Contains(value, StringComparer.Ordinal))
                picked.Add(value);
            return true;
        }

        if (!question.AllowOther)
            return false;
        rest.Add(part);
        return true;
    }
}
