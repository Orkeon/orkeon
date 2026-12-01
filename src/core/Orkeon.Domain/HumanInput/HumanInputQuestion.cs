namespace Orkeon.Domain.HumanInput;

/// <summary>One option of a <see cref="HumanInputQuestion"/>.</summary>
/// <param name="Label">What the option shows, and what the answer carries when it is picked.</param>
public sealed record HumanInputOption(string Label)
{
    /// <summary>A line under the label: what picking the option means.</summary>
    public string? Description { get; init; }
}

/// <summary>One question of a form (<see cref="HumanInputContext.Questions"/>): one tab of a console that shows tabs.</summary>
public sealed record HumanInputQuestion
{
    /// <summary>What the answer is matched by.</summary>
    public required string Id { get; init; }

    /// <summary>A word or two that names the question: the label of its tab.</summary>
    public string Header { get; init; } = string.Empty;

    /// <summary>The question.</summary>
    public required string Prompt { get; init; }

    /// <summary>A text set apart under the question: what the answer changes.</summary>
    public string? Detail { get; init; }

    /// <summary>The options; none leaves the free answer alone.</summary>
    public IReadOnlyList<HumanInputOption> Options { get; init; } = [];

    /// <summary>Whether several options may be picked.</summary>
    public bool Multi { get; init; }

    /// <summary>The index of the option recommended.</summary>
    public int? Recommended { get; init; }

    /// <summary>Whether a free answer may be given in place of the options.</summary>
    public bool AllowOther { get; init; } = true;
}

/// <summary>What one question of a form was answered with.</summary>
/// <param name="Id">The question's id.</param>
public sealed record HumanInputAnswer(string Id)
{
    /// <summary>The labels of the options picked, in the order of the options.</summary>
    public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>The free answer, when one was given.</summary>
    public string? Other { get; init; }

    /// <summary>Whether the question got an answer: an option picked or a free answer given.</summary>
    public bool Answered => Values.Count > 0 || !string.IsNullOrWhiteSpace(Other);
}

/// <summary>What a form was answered with.</summary>
public sealed record HumanInputFormResult
{
    /// <summary>One answer per question, in the order of the questions; empty when the form was left.</summary>
    public IReadOnlyList<HumanInputAnswer> Answers { get; init; } = [];

    /// <summary>Whether the person left the form without giving the answers.</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// Whether nobody answered: every question got the context's default value, as an unattended provider gives it, or
    /// no question got a reply on the channel it was asked on (#519).
    /// </summary>
    public bool WasDefault { get; init; }
}
