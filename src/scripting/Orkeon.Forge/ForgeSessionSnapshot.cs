using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Orkeon.Forge;

/// <summary>What a session's budget allows and what it has spent (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeBudgetSnapshot
{
    /// <summary>The iteration ceiling.</summary>
    public int MaxIterations { get; init; }

    /// <summary>The token ceiling; 0 when there is none.</summary>
    public long MaxTokens { get; init; }

    /// <summary>The wall-clock ceiling in seconds; 0 when there is none.</summary>
    public long MaxWallSeconds { get; init; }

    /// <summary>The iterations spent.</summary>
    public int ConsumedIterations { get; init; }

    /// <summary>The tokens spent, the trial's and the assistant's.</summary>
    public long ConsumedTokens { get; init; }

    /// <summary>The prompt tokens among them.</summary>
    public long ConsumedPromptTokens { get; init; }

    /// <summary>The completion tokens among them.</summary>
    public long ConsumedCompletionTokens { get; init; }

    /// <summary>The tokens estimated rather than reported by a provider.</summary>
    public long ConsumedEstimatedTokens { get; init; }

    /// <summary>The tokens the forge's own System One spent.</summary>
    public long ConsumedSystemOneTokens { get; init; }

    /// <summary>The wall-clock seconds spent.</summary>
    public long ConsumedWallSeconds { get; init; }
}

/// <summary>
/// A session as it stands (#526): where the cycle is, the conversation so far, the brief, the draft crew, the budget
/// and the last verdict. The documents are the session's own JSON, as the events carry them.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeSessionSnapshot
{
    /// <summary>The session as the workshop lists it.</summary>
    public required ForgeSessionSummary Summary { get; init; }

    /// <summary>The crew's decision mode (<c>none</c>, <c>optional</c>, <c>required</c>); null for a session older than the mode.</summary>
    public string? CrewDecision { get; init; }

    /// <summary>The use case the session is composed from, by its catalogue id; null when none.</summary>
    public string? ReferenceId { get; init; }

    /// <summary>The conversation, oldest turn first.</summary>
    public required IReadOnlyList<ForgeTranscriptTurn> Transcript { get; init; }

    /// <summary>The brief the interview produced (<c>brief.ready</c>); null until there is one.</summary>
    public JsonElement? Brief { get; init; }

    /// <summary>The draft crew (<c>blueprint.ready</c>); null until there is one.</summary>
    public JsonElement? Blueprint { get; init; }

    /// <summary>The last trial's verdict (<c>verdict.ready</c>); null until there is one.</summary>
    public JsonElement? Verdict { get; init; }

    /// <summary>The budget and what it spent.</summary>
    public required ForgeBudgetSnapshot Budget { get; init; }

    /// <summary>The last error the session recorded; null when none.</summary>
    public string? Error { get; init; }

    internal static ForgeSessionSnapshot Of(ForgeSession session)
    {
        var budget = session.Document.Budget;
        return new ForgeSessionSnapshot
        {
            Summary = SummaryOf(session),
            CrewDecision = session.Document.CrewDecision,
            ReferenceId = session.Document.Reference?.Id,
            Transcript = session.LoadTranscript(),
            Brief = Document(session, ForgeSession.BriefFileName),
            Blueprint = Document(session, ForgeSession.BlueprintFileName),
            Verdict = Document(session, ForgeSession.VerdictFileName),
            Budget = new ForgeBudgetSnapshot
            {
                MaxIterations = budget.MaxIterations,
                MaxTokens = budget.MaxTokens,
                MaxWallSeconds = budget.MaxWallSeconds,
                ConsumedIterations = budget.ConsumedIterations,
                ConsumedTokens = budget.ConsumedTokens,
                ConsumedPromptTokens = budget.ConsumedPromptTokens,
                ConsumedCompletionTokens = budget.ConsumedCompletionTokens,
                ConsumedEstimatedTokens = budget.ConsumedEstimatedTokens,
                ConsumedSystemOneTokens = budget.ConsumedSystemOneTokens,
                ConsumedWallSeconds = budget.ConsumedWallSeconds,
            },
            Error = session.Document.Error,
        };
    }

    private static JsonElement? Document(ForgeSession session, string fileName)
    {
        using var document = session.TryLoadArtifact<JsonDocument>(fileName);
        return document?.RootElement.Clone();
    }

    internal static ForgeSessionSummary SummaryOf(ForgeSession session)
    {
        var document = session.Document;
        return new ForgeSessionSummary
        {
            Slug = document.Slug,
            Id = document.Id,
            Title = document.Title,
            State = SpellState(document.State),
            Status = document.Status,
            Format = document.Format,
            Iteration = document.Iteration,
            Directory = session.Directory,
            PromotedTo = document.PromotedTo,
            CreatedAt = document.CreatedAt,
            UpdatedAt = document.UpdatedAt,
        };
    }

    /// <summary>States in the protocol's lowercase spelling; an unknown string passes through.</summary>
    internal static string SpellState(string state) =>
        Enum.TryParse<ForgeState>(state, out var parsed) ? ForgeEventWriter.Spell(parsed) : state;
}
