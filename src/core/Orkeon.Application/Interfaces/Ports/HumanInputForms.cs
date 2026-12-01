using Orkeon.Domain.Constants.HumanInput;
using Orkeon.Domain.HumanInput;

namespace Orkeon.Application.Interfaces.Ports;

/// <summary>A form asked through a provider that shows none: its questions one after the other.</summary>
public static class HumanInputForms
{
    /// <summary>
    /// The label of the option added to a question that takes a free answer: picking it asks for the free text next.
    /// </summary>
    private const string OtherLabel = "Other...";

    /// <summary>
    /// Asks each question of <paramref name="context"/> through <paramref name="provider"/>'s own methods: a free text
    /// for a question without options, a multiple choice for one that takes several, a choice otherwise. A question
    /// that takes a free answer gets one more option, picked to type that answer as a text asked next: a free answer
    /// never goes through a choice, which a provider may replace by one of its options. The context's
    /// <see cref="HumanInputContext.DefaultValue"/> (an empty one is none) is each question's default: an answer equal
    /// to it answers nothing. Each question carries its recommended option for a provider that asks a person to mark,
    /// a person's provider answering a question left open with the default, never with that option; a provider that
    /// asks no person gets no recommended option when a default is set, so that it cannot answer on the person's
    /// behalf. A form where every question got the default was answered by nobody
    /// only when the provider asks no person (<see cref="IHumanInputProvider.AsksAPerson"/>): a person who leaves
    /// every question open answered the form, with nothing.
    /// </summary>
    public static async System.Threading.Tasks.Task<HumanInputFormResult> AskOneByOneAsync(
        IHumanInputProvider provider, HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var answers = new List<HumanInputAnswer>(context.Questions.Count);
        var defaulted = 0;
        foreach (var question in context.Questions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asked = provider.AsksAPerson || string.IsNullOrEmpty(context.DefaultValue) ? question : question with { Recommended = null };
            var (answer, wasDefault) = await AskAsync(provider, context, asked, cancellationToken).ConfigureAwait(false);
            answers.Add(answer);
            if (wasDefault) defaulted++;
        }
        return new HumanInputFormResult
        {
            Answers = answers,
            WasDefault = !provider.AsksAPerson && !string.IsNullOrEmpty(context.DefaultValue) && answers.Count > 0 && defaulted == answers.Count,
        };
    }

    private static async System.Threading.Tasks.Task<(HumanInputAnswer Answer, bool WasDefault)> AskAsync(
        IHumanInputProvider provider, HumanInputContext form, HumanInputQuestion question, CancellationToken ct)
    {
        var labels = question.Options.Select(o => o.Label).ToList();
        var prompt = PromptOf(form, question);
        var defaultValue = string.IsNullOrEmpty(form.DefaultValue) ? null : form.DefaultValue;
        if (labels.Count == 0)
        {
            var text = await provider.GetInputAsync(One(form, prompt, HumanInputDefaults.TextInputType, question, []), ct).ConfigureAwait(false);
            return Typed(question, text, defaultValue);
        }

        var other = question.AllowOther ? OtherLabelFor(labels) : null;
        var asked = other is null ? labels : [.. labels, other];
        if (question.Multi)
        {
            var values = await provider.GetMultiChoiceAsync(One(form, prompt, HumanInputDefaults.MultiInputType, question, asked), ct).ConfigureAwait(false);
            // A label matches whatever its case, as a typed line or a panel matches it, and is kept as the option names it.
            var picked = labels.Where(l => values.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
            var freeText = other is not null && values.Contains(other, StringComparer.OrdinalIgnoreCase)
                ? await AskOtherAsync(provider, form, prompt, question, ct).ConfigureAwait(false)
                : null;
            // Nothing checked is an answer a person gives: it answers nothing, but it is not the default.
            return (new HumanInputAnswer(question.Id) { Values = picked, Other = Free(freeText, defaultValue) }, false);
        }

        var choice = await provider.GetChoiceAsync(One(form, prompt, HumanInputDefaults.ChoiceInputType, question, asked), ct).ConfigureAwait(false);
        if (other is not null && string.Equals(choice, other, StringComparison.OrdinalIgnoreCase))
        {
            var text = await AskOtherAsync(provider, form, prompt, question, ct).ConfigureAwait(false);
            return Typed(question, text, defaultValue);
        }
        if (labels.FirstOrDefault(l => string.Equals(l, choice, StringComparison.OrdinalIgnoreCase)) is { } label)
            return (new HumanInputAnswer(question.Id) { Values = [label] }, false);
        return Typed(question, choice, defaultValue);
    }

    private static System.Threading.Tasks.Task<string> AskOtherAsync(
        IHumanInputProvider provider, HumanInputContext form, string prompt, HumanInputQuestion question, CancellationToken ct)
        => provider.GetInputAsync(One(form, prompt, HumanInputDefaults.TextInputType, question with { Multi = false, Recommended = null }, []), ct);

    // The added option's label: one no real option of the question carries, whatever its case.
    private static string OtherLabelFor(List<string> labels)
    {
        var label = OtherLabel;
        for (var n = 2; labels.Contains(label, StringComparer.OrdinalIgnoreCase); n++)
            label = $"{OtherLabel} ({n})";
        return label;
    }

    // The form's title and the question's header lead each question, which is asked alone.
    private static string PromptOf(HumanInputContext form, HumanInputQuestion question)
    {
        var text = string.IsNullOrWhiteSpace(question.Detail) ? question.Prompt : $"{question.Prompt}\n{question.Detail}";
        if (!string.IsNullOrWhiteSpace(question.Header))
            text = $"{question.Header.Trim()}: {text}";
        return string.IsNullOrWhiteSpace(form.Prompt) ? text : $"{form.Prompt.Trim()} - {text}";
    }

    private static string? Free(string? text, string? defaultValue)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length == 0 || string.Equals(value, defaultValue, StringComparison.Ordinal) ? null : value;
    }

    // A text typed: the default (or nothing) answers nothing, and a question that takes no free answer drops it.
    private static (HumanInputAnswer, bool) Typed(HumanInputQuestion question, string? text, string? defaultValue)
    {
        var value = Free(text, defaultValue);
        if (value is null)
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
        DefaultValue = string.IsNullOrEmpty(form.DefaultValue) ? null : form.DefaultValue,
        Timeout = form.Timeout,
        IsRequired = form.IsRequired,
    };
}
