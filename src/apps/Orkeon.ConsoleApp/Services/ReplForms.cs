using Orkeon.Cli.Abstractions.Console;
using Orkeon.Domain.HumanInput;

namespace Orkeon.ConsoleApp.Services;

/// <summary>The questions of a form turned into a panel request, and the panel's answers back into answers.</summary>
internal static class ReplForms
{
    /// <summary>The tab label of a question that names none.</summary>
    internal static string HeaderOf(HumanInputQuestion question, int index)
        => string.IsNullOrWhiteSpace(question.Header) ? $"Question {index + 1}" : question.Header;

    internal static ConsoleFormRequest Request(IReadOnlyList<HumanInputQuestion> questions, string? title) => new()
    {
        Title = title,
        Questions = [.. questions.Select((q, i) => new ConsoleFormQuestion(q.Id, HeaderOf(q, i), q.Prompt)
        {
            Detail = q.Detail,
            Options = [.. q.Options.Select(o => new ConsoleFormOption(o.Label) { Description = o.Description })],
            Multi = q.Multi,
            Recommended = q.Recommended is { } r && r >= 0 && r < q.Options.Count ? r : null,
            AllowOther = q.AllowOther || q.Options.Count == 0,
        })],
    };

    /// <summary>One answer per question, in the order of the questions; a question the panel left out answers nothing.</summary>
    internal static IReadOnlyList<HumanInputAnswer> Answers(IReadOnlyList<HumanInputQuestion> questions, IReadOnlyList<ConsoleFormAnswer> answers)
    {
        var byId = new Dictionary<string, ConsoleFormAnswer>(StringComparer.Ordinal);
        foreach (var answer in answers)
            byId.TryAdd(answer.Id, answer);
        return [.. questions.Select(q => byId.TryGetValue(q.Id, out var a)
            ? new HumanInputAnswer(q.Id)
            {
                Values = [.. a.Values],
                Other = string.IsNullOrWhiteSpace(a.Other) ? null : a.Other.Trim(),
            }
            : new HumanInputAnswer(q.Id))];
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
    /// A typed line answering <paramref name="question"/>: option numbers or values (comma-separated when several
    /// may be picked), or a free answer when the question takes one.
    /// </summary>
    internal static (HumanInputAnswer Answer, string? Problem) Parse(HumanInputQuestion question, HumanInputContext context, string line)
    {
        if (context.Options.Count == 0)
            return (new HumanInputAnswer(question.Id) { Other = line }, null);

        var parts = question.Multi
            ? line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [line];
        var picked = new List<string>();
        foreach (var part in parts)
        {
            if (ReplHumanInputProvider.Resolve(context, part) is not { } value)
            {
                if (question.AllowOther && parts.Length == 1)
                    return (new HumanInputAnswer(question.Id) { Other = line }, null);
                return (new HumanInputAnswer(question.Id), question.Multi
                    ? $"'{part}' is not in the list: pick numbers or values, comma-separated."
                    : "Pick a number or a value from the list.");
            }
            if (!picked.Contains(value, StringComparer.Ordinal))
                picked.Add(value);
        }

        var ordered = context.Options.Where(picked.Contains).ToList();
        return (new HumanInputAnswer(question.Id) { Values = ordered }, null);
    }
}
