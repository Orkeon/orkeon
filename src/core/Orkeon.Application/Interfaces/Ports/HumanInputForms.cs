using Orkeon.Domain.Constants.HumanInput;
using Orkeon.Domain.HumanInput;

namespace Orkeon.Application.Interfaces.Ports;

/// <summary>A form asked through a provider that shows none: its questions one after the other.</summary>
public static class HumanInputForms
{
    /// <summary>
    /// Asks each question of <paramref name="context"/> through <paramref name="provider"/>'s own methods: a free text
    /// for a question without options, a multiple choice for one that takes several, a choice otherwise. The
    /// context's <see cref="HumanInputContext.DefaultValue"/> is each question's default: an answer equal to it
    /// answers nothing, and a form where every question got it was answered by nobody.
    /// </summary>
    public static async System.Threading.Tasks.Task<HumanInputFormResult> AskOneByOneAsync(
        IHumanInputProvider provider, HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(context);
        var answers = new List<HumanInputAnswer>(context.Questions.Count);
        var defaulted = 0;
        foreach (var question in context.Questions)
        {
            var (answer, wasDefault) = await AskAsync(provider, context, question, cancellationToken).ConfigureAwait(false);
            answers.Add(answer);
            if (wasDefault) defaulted++;
        }
        return new HumanInputFormResult
        {
            Answers = answers,
            WasDefault = context.DefaultValue is not null && answers.Count > 0 && defaulted == answers.Count,
        };
    }

    private static async System.Threading.Tasks.Task<(HumanInputAnswer Answer, bool WasDefault)> AskAsync(
        IHumanInputProvider provider, HumanInputContext form, HumanInputQuestion question, CancellationToken ct)
    {
        var labels = question.Options.Select(o => o.Label).ToList();
        var prompt = string.IsNullOrWhiteSpace(question.Detail) ? question.Prompt : $"{question.Prompt}\n{question.Detail}";
        if (labels.Count == 0)
        {
            var text = await provider.GetInputAsync(One(form, prompt, HumanInputDefaults.TextInputType, question, []), ct).ConfigureAwait(false);
            return Typed(question, text, form.DefaultValue);
        }
        if (question.Multi)
        {
            var values = await provider.GetMultiChoiceAsync(One(form, prompt, HumanInputDefaults.MultiInputType, question, labels), ct).ConfigureAwait(false);
            var picked = labels.Where(values.Contains).ToList();
            return (new HumanInputAnswer(question.Id) { Values = picked }, picked.Count == 0);
        }
        var choice = await provider.GetChoiceAsync(One(form, prompt, HumanInputDefaults.ChoiceInputType, question, labels), ct).ConfigureAwait(false);
        if (labels.Contains(choice, StringComparer.Ordinal))
            return (new HumanInputAnswer(question.Id) { Values = [choice] }, false);
        return Typed(question, choice, form.DefaultValue);
    }

    // A text typed: the default (or nothing) answers nothing, and a question that takes no free answer drops it.
    private static (HumanInputAnswer, bool) Typed(HumanInputQuestion question, string? text, string? defaultValue)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0 || string.Equals(value, defaultValue, StringComparison.Ordinal))
            return (new HumanInputAnswer(question.Id), true);
        return (question.AllowOther ? new HumanInputAnswer(question.Id) { Other = value } : new HumanInputAnswer(question.Id), false);
    }

    private static HumanInputContext One(HumanInputContext form, string prompt, string type, HumanInputQuestion question, IReadOnlyList<string> options) => new()
    {
        AgentId = form.AgentId,
        AgentRole = form.AgentRole,
        TaskId = form.TaskId,
        TaskDescription = form.TaskDescription,
        Prompt = prompt,
        InputType = type,
        Options = options,
        Recommended = question.Recommended,
        Multi = question.Multi,
        DefaultValue = form.DefaultValue,
        Timeout = form.Timeout,
        IsRequired = form.IsRequired,
    };
}
