namespace Orkeon.Cli.Abstractions.Console;

/// <summary>One option of a <see cref="ConsoleFormQuestion"/>.</summary>
/// <param name="Label">What the option shows, and what the answer carries when it is picked.</param>
public sealed record ConsoleFormOption(string Label)
{
    /// <summary>A line shown under the label, what picking the option means.</summary>
    public string? Description { get; init; }
}

/// <summary>One question of a <see cref="ConsoleFormRequest"/>, one tab of the form.</summary>
/// <param name="Id">What the answer is matched by.</param>
/// <param name="Header">The tab's label: a word or two.</param>
/// <param name="Question">The question put above the options.</param>
public sealed record ConsoleFormQuestion(string Id, string Header, string Question)
{
    /// <summary>A text set apart under the question: what the answer changes.</summary>
    public string? Detail { get; init; }

    /// <summary>The options; none leaves the free answer alone.</summary>
    public IReadOnlyList<ConsoleFormOption> Options { get; init; } = [];

    /// <summary>Whether several options may be checked.</summary>
    public bool Multi { get; init; }

    /// <summary>
    /// The index of the option recommended: always marked in the list, and selected on opening when
    /// <see cref="PreselectRecommended"/> holds.
    /// </summary>
    public int? Recommended { get; init; }

    /// <summary>
    /// Whether the recommended option is selected on opening, and taken when the question is left without an answer
    /// (an empty line where the form is typed). False when the caller has an answer of its own for a question left
    /// open, such as a default value: the option is then marked only.
    /// </summary>
    public bool PreselectRecommended { get; init; } = true;

    /// <summary>Whether a free answer may be typed in place of the options.</summary>
    public bool AllowOther { get; init; } = true;
}

/// <summary>Several questions asked at once, one tab each, answered together.</summary>
public sealed record ConsoleFormRequest
{
    /// <summary>The questions, at least one.</summary>
    public required IReadOnlyList<ConsoleFormQuestion> Questions { get; init; }

    /// <summary>A line above the tabs: who asks.</summary>
    public string? Title { get; init; }

    /// <summary>Whether Esc leaves the form without an answer.</summary>
    public bool Cancellable { get; init; } = true;
}

/// <summary>What one question of a form was answered with.</summary>
/// <param name="Id">The question's id.</param>
/// <param name="Values">The labels of the options picked, in the order of the options.</param>
/// <param name="Other">The free answer typed, when one was.</param>
public sealed record ConsoleFormAnswer(string Id, IReadOnlyList<string> Values, string? Other)
{
    /// <summary>Whether the question got an answer: an option picked or a free answer typed.</summary>
    public bool Answered => Values.Count > 0 || !string.IsNullOrWhiteSpace(Other);
}
