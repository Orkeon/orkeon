using System.Runtime.CompilerServices;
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

    // The provider call being listened to (ListenForNoReplyAsync): set when it got no reply (#519).
    private static readonly AsyncLocal<StrongBox<bool>?> NoReplyToCall = new();

    /// <summary>
    /// Says that the question being asked got no reply: the channel it went on stayed silent or closed, and the answer
    /// the provider returns is its own fallback, not one a person gave. A provider whose questions travel on such a
    /// channel (the run event stream, a reader at its end) calls it before falling back; a cancelled question is not
    /// one. A form asked one question at a time through <see cref="AskOneByOneAsync"/> then leaves that question
    /// unanswered, and a form where no question got a reply was answered by nobody
    /// (<see cref="HumanInputFormResult.WasDefault"/>), whatever the provider. Outside a call
    /// <see cref="ListenForNoReplyAsync"/> listens to, it does nothing.
    /// </summary>
    public static void NoteNoReply()
    {
        if (NoReplyToCall.Value is { } noReply)
            noReply.Value = true;
    }

    /// <summary>
    /// Runs <paramref name="ask"/>, one call to a provider, and tells whether it got no reply
    /// (<see cref="NoteNoReply"/>). A note made inside the call reaches this listener only, never an outer one: a
    /// provider that wraps another one and races it against another source of answers listens to it, and passes the
    /// note on with <see cref="NoteNoReply"/> only when the answer it returns is that provider's.
    /// </summary>
    public static async System.Threading.Tasks.Task<(T Value, bool NoReply)> ListenForNoReplyAsync<T>(Func<System.Threading.Tasks.Task<T>> ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        var noReply = new StrongBox<bool>();
        NoReplyToCall.Value = noReply;
        var value = await ask().ConfigureAwait(false);
        return (value, noReply.Value);
    }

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
    /// every question open answered the form, with nothing. A question the provider got no reply to
    /// (<see cref="NoteNoReply"/>) is left unanswered, and a form where no question got a reply was answered by nobody.
    /// </summary>
    public static async System.Threading.Tasks.Task<HumanInputFormResult> AskOneByOneAsync(
        IHumanInputProvider provider, HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var answers = new List<HumanInputAnswer>(context.Questions.Count);
        var defaulted = 0;
        var unreplied = 0;
        foreach (var question in context.Questions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asked = provider.AsksAPerson || string.IsNullOrEmpty(context.DefaultValue) ? question : question with { Recommended = null };
            var (answer, wasDefault, noReply) = await AskAsync(provider, context, asked, cancellationToken).ConfigureAwait(false);
            answers.Add(answer);
            if (wasDefault) defaulted++;
            if (noReply) unreplied++;
        }
        // A question cancelled while the provider fell back is not a form nobody answered.
        cancellationToken.ThrowIfCancellationRequested();
        var unattended = !provider.AsksAPerson && !string.IsNullOrEmpty(context.DefaultValue) && defaulted == answers.Count;
        return new HumanInputFormResult
        {
            Answers = answers,
            WasDefault = answers.Count > 0 && (unattended || unreplied == answers.Count),
        };
    }

    // One question: its answer, whether it is the default, and whether the question got no reply at all, which leaves
    // it unanswered whatever the provider fell back to. A follow-up free text that gets no reply drops that text only.
    private static async System.Threading.Tasks.Task<(HumanInputAnswer Answer, bool WasDefault, bool NoReply)> AskAsync(
        IHumanInputProvider provider, HumanInputContext form, HumanInputQuestion question, CancellationToken ct)
    {
        var labels = question.Options.Select(o => o.Label).ToList();
        var prompt = PromptOf(form, question);
        var defaultValue = string.IsNullOrEmpty(form.DefaultValue) ? null : form.DefaultValue;
        var unanswered = (new HumanInputAnswer(question.Id), true, true);
        if (labels.Count == 0)
        {
            var (text, silent) = await ListenForNoReplyAsync(() => provider.GetInputAsync(One(form, prompt, HumanInputDefaults.TextInputType, question, []), ct)).ConfigureAwait(false);
            return silent ? unanswered : Typed(question, text, defaultValue);
        }

        var other = question.AllowOther ? OtherLabelFor(labels) : null;
        var asked = other is null ? labels : [.. labels, other];
        if (question.Multi)
        {
            var (values, silent) = await ListenForNoReplyAsync(() => provider.GetMultiChoiceAsync(One(form, prompt, HumanInputDefaults.MultiInputType, question, asked), ct)).ConfigureAwait(false);
            if (silent)
                return unanswered;
            // A label matches whatever its case, as a typed line or a panel matches it, and is kept as the option names it.
            var picked = labels.Where(l => values.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
            var freeText = other is not null && values.Contains(other, StringComparer.OrdinalIgnoreCase)
                ? await AskOtherAsync(provider, form, prompt, question, ct).ConfigureAwait(false)
                : null;
            // Nothing checked is an answer a person gives: it answers nothing, but it is not the default.
            return (new HumanInputAnswer(question.Id) { Values = picked, Other = Free(freeText, defaultValue) }, false, false);
        }

        var (choice, unchosen) = await ListenForNoReplyAsync(() => provider.GetChoiceAsync(One(form, prompt, HumanInputDefaults.ChoiceInputType, question, asked), ct)).ConfigureAwait(false);
        if (unchosen)
            return unanswered;
        if (other is not null && string.Equals(choice, other, StringComparison.OrdinalIgnoreCase))
        {
            var text = await AskOtherAsync(provider, form, prompt, question, ct).ConfigureAwait(false);
            return Typed(question, text, defaultValue);
        }
        if (labels.FirstOrDefault(l => string.Equals(l, choice, StringComparison.OrdinalIgnoreCase)) is { } label)
            return (new HumanInputAnswer(question.Id) { Values = [label] }, false, false);
        return Typed(question, choice, defaultValue);
    }

    // The free text after the added option was picked; a follow-up that gets no reply answers nothing.
    private static async System.Threading.Tasks.Task<string?> AskOtherAsync(
        IHumanInputProvider provider, HumanInputContext form, string prompt, HumanInputQuestion question, CancellationToken ct)
    {
        var (text, silent) = await ListenForNoReplyAsync(() => provider.GetInputAsync(One(form, prompt, HumanInputDefaults.TextInputType, question with { Multi = false, Recommended = null }, []), ct)).ConfigureAwait(false);
        return silent ? null : text;
    }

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
    private static (HumanInputAnswer, bool, bool) Typed(HumanInputQuestion question, string? text, string? defaultValue)
    {
        var value = Free(text, defaultValue);
        if (value is null)
            return (new HumanInputAnswer(question.Id), true, false);
        return (question.AllowOther ? new HumanInputAnswer(question.Id) { Other = value } : new HumanInputAnswer(question.Id), false, false);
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
