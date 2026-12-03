using Orkeon.Forge;
using Orkeon.Tests.Shared.Doubles;
using System.Text.Json;

namespace Orkeon.Tests.Shared.Forge;

/// <summary>Shared valid documents for the schema, compiler and stage tests.</summary>
internal static class ForgeDocuments
{
    /// <summary>A schema-valid brief, French problem included.</summary>
    public const string ValidBrief = """
        {
          "goal": "Résumer chaque matin les nouvelles offres du fournisseur",
          "context": "Achat de composants électroniques",
          "inputs": [ { "name": "supplier_url", "description": "La page des offres", "example": "https://exemple.fr/offres" } ],
          "expectedOutput": { "format": "markdown", "description": "Un résumé d'une page, sources citées" },
          "constraints": [ "moins d'une page", "en français" ],
          "toolHints": [ "lire une page web" ],
          "acceptance": [
            { "id": "A1", "statement": "Le résumé cite ses sources", "kind": "must" },
            { "id": "A2", "statement": "Moins d'une page", "kind": "should" }
          ],
          "sample": { "variables": { "supplier_url": "https://exemple.fr/offres" }, "initialContext": "Premier essai" },
          "language": "fr"
        }
        """;

    /// <summary>A schema-valid blueprint using only the tools the tests declare as known.</summary>
    public const string ValidBlueprint = """
        {
          "crew": { "name": "veille-fournisseur", "goal": "Résumer les nouvelles offres", "process": "sequential" },
          "agents": [
            { "key": "collecteur", "role": "Web Researcher", "goal": "Collecter les offres", "tools": [ "web_scrape" ] },
            { "key": "redacteur", "role": "Writer", "goal": "Rédiger le résumé", "tools": [ "file_write" ] }
          ],
          "tasks": [
            { "key": "collecte", "description": "Collecter les offres du jour", "expectedOutput": "La liste brute", "agent": "collecteur" },
            { "key": "resume", "description": "Rédiger le résumé", "expectedOutput": "Le résumé cité",
              "agent": "redacteur", "dependencies": [ "collecte" ], "deliverable": "/output/resume.md" }
          ],
          "rationale": "Deux rôles séparés: collecter puis rédiger, séquentiel."
        }
        """;

    /// <summary>The catalogue the valid blueprint draws from.</summary>
    public static readonly IReadOnlyCollection<string> KnownTools = ["web_scrape", "file_write", "file_read"];
}

/// <summary>Scripted <see cref="IForgeJudge"/>: a queue of verdicts (null = judge unavailable).</summary>
internal sealed class FakeJudge : IForgeJudge
{
    private readonly Queue<ForgeVerdict?> _verdicts = new();

    /// <summary>How many times the judge ran.</summary>
    public int Calls { get; private set; }

    /// <summary>Queues a conforming verdict.</summary>
    public FakeJudge Approves(double score = 0.9)
    {
        _verdicts.Enqueue(new ForgeVerdict { Score = score, Passing = true, Judge = ForgeVerdict.JudgeLlm });
        return this;
    }

    /// <summary>Queues a non-conforming verdict with one finding and one suggestion.</summary>
    public FakeJudge Rejects(string statement = "Les prix ne sont pas comparés", string acceptance = "A1")
    {
        _verdicts.Enqueue(new ForgeVerdict
        {
            Score = 0.4,
            Judge = ForgeVerdict.JudgeLlm,
            Findings = [new ForgeFinding { Id = "F1", Severity = "major", Acceptance = acceptance, Statement = statement }],
            Suggestions = [new ForgeSuggestion { Target = "agent:redacteur", Change = "comparer aux prix d'hier", Reason = "critère A1" }],
        });
        return this;
    }

    /// <summary>The simulated mail actions each call received.</summary>
    public List<IReadOnlyList<ForgeMailAction>> MailActions { get; } = [];

    /// <summary>Tokens each call reports, charged to the session budget.</summary>
    public long TokensPerCall { get; set; }

    /// <inheritdoc />
    public Task<ForgeJudgement> JudgeAsync(
        ForgeBrief brief, string output, IReadOnlyList<ForgeMailAction> mailActions, CancellationToken cancellationToken)
    {
        Calls++;
        MailActions.Add(mailActions);
        return Task.FromResult(new ForgeJudgement(
            _verdicts.Count > 0 ? _verdicts.Dequeue() : null,
            new ForgeUsageSnapshot(TokensPerCall, 0, 0)));
    }
}

/// <summary>Scripted <see cref="IForgeAssistant"/>: a queue of replies, and every request kept.</summary>
internal sealed class ScriptedAssistant : IForgeAssistant
{
    private readonly Queue<ForgeAssistantReply> _replies = new();

    /// <summary>Every request received, in call order.</summary>
    public List<ForgeAssistantRequest> Requests { get; } = [];

    /// <summary>Queues a conversation turn.</summary>
    /// <param name="message">What the assistant says.</param>
    /// <param name="usage">What the turn cost; default is a free turn.</param>
    public ScriptedAssistant Says(string message, ForgeUsageSnapshot usage = default)
    {
        _replies.Enqueue(new ForgeAssistantReply { Message = message, Usage = usage });
        return this;
    }

    /// <summary>Queues a <c>brief_submit</c>.</summary>
    /// <param name="json">The submitted brief.</param>
    /// <param name="usage">What the turn cost; default is a free turn.</param>
    public ScriptedAssistant SubmitsBrief(string json, ForgeUsageSnapshot usage = default)
    {
        _replies.Enqueue(new ForgeAssistantReply { BriefJson = json, Usage = usage });
        return this;
    }

    /// <summary>Queues a <c>blueprint_submit</c>.</summary>
    public ScriptedAssistant SubmitsBlueprint(string json)
    {
        _replies.Enqueue(new ForgeAssistantReply { BlueprintJson = json });
        return this;
    }

    /// <summary>The mid-turn readings each queued reply announces before it returns.</summary>
    public List<ForgeUsageSnapshot> Steps { get; } = [];

    /// <inheritdoc />
    public Task<ForgeAssistantReply> NextAsync(
        ForgeAssistantRequest request,
        Action<ForgeUsageSnapshot>? spent,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var reply = _replies.Count > 0 ? _replies.Dequeue() : new ForgeAssistantReply();

        // A real turn is several model calls. The double reports the turn's spend in two
        // instalments so a caller that only listens to the RETURN value fails the test.
        if (spent is not null && reply.Usage.TotalTokens > 0)
        {
            var half = new ForgeUsageSnapshot(
                reply.Usage.PromptTokens / 2, reply.Usage.CompletionTokens / 2, reply.Usage.EstimatedTokens / 2);
            Steps.Add(half);
            spent(half);
            Steps.Add(reply.Usage);
            spent(reply.Usage);
        }

        return Task.FromResult(reply);
    }
}

/// <summary>Scripted <see cref="IForgeUserChannel"/>: queued messages, decisions and blueprints, then EOF.</summary>
internal sealed class ScriptedUserChannel(params string[] messages) : IForgeUserChannel
{
    private readonly Queue<string> _messages = new(messages);
    private readonly Queue<string> _decisions = new();
    private readonly Queue<string> _blueprints = new();

    /// <summary>Queues an arbitration answer.</summary>
    public ScriptedUserChannel Decides(string decision)
    {
        _decisions.Enqueue(decision);
        return this;
    }

    /// <summary>Queues the blueprint an <c>edit</c> decision will hand back.</summary>
    public ScriptedUserChannel Edits(string blueprintJson)
    {
        _blueprints.Enqueue(blueprintJson);
        return this;
    }

    /// <inheritdoc />
    public Task<string?> ReadUserMessageAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_messages.Count > 0 ? _messages.Dequeue() : null);

    /// <inheritdoc />
    public Task<string?> ReadDecisionAsync(IReadOnlyList<string> options, CancellationToken cancellationToken) =>
        Task.FromResult(_decisions.Count > 0 ? _decisions.Dequeue() : null);

    /// <inheritdoc />
    public Task<string?> ReadBlueprintAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_blueprints.Count > 0 ? _blueprints.Dequeue() : null);

    private readonly Queue<IReadOnlyList<ForgeFolder>?> _folders = new();

    /// <summary>Every folder list the engine proposed, in order.</summary>
    public List<IReadOnlyList<ForgeFolder>> ProposedFolders { get; } = [];

    /// <summary>
    /// Queues the folder list the next <c>folders.proposed</c> is answered with; null closes
    /// the channel there. Without one queued, the proposal is confirmed as it is.
    /// </summary>
    public ScriptedUserChannel ConfirmsFolders(IReadOnlyList<ForgeFolder>? folders)
    {
        _folders.Enqueue(folders);
        return this;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ForgeFolder>?> ReadFoldersAsync(
        IReadOnlyList<ForgeFolder> proposed, CancellationToken cancellationToken)
    {
        ProposedFolders.Add(proposed);
        return Task.FromResult(_folders.Count > 0 ? _folders.Dequeue() : proposed);
    }

    /// <summary>Every held list the fill step waited on, in order.</summary>
    public List<IReadOnlyList<ForgeFolder>> FillWaits { get; } = [];

    /// <summary>Runs while the engine waits on the fill step — the user dropping files — before it is settled.</summary>
    public Action<IReadOnlyList<ForgeFolder>>? WhileFilling { get; set; }

    /// <summary>When set, the channel closes at the fill step instead of settling it.</summary>
    public bool ClosesAtFill { get; set; }

    /// <inheritdoc />
    public Task<bool> ReadFolderFillAsync(IReadOnlyList<ForgeFolder> held, CancellationToken cancellationToken)
    {
        FillWaits.Add(held);
        if (ClosesAtFill)
            return Task.FromResult(false);

        WhileFilling?.Invoke(held);
        return Task.FromResult(true);
    }
}

/// <summary>Blueprints several forge test classes share.</summary>
internal static class ForgeBlueprints
{
    /// <summary>A triage crew: a decision task with no agent and no expected output, a relay agent that runs no task.</summary>
    internal const string TriageBlueprint = """
        {
          "crew": { "name": "tri-demandes", "goal": "Trier les demandes entrantes", "process": "sequential" },
          "agents": [
            { "key": "lecteur", "role": "Reader", "goal": "Lire la demande" },
            { "key": "relais", "role": "Triage relay", "goal": "Repondre aux questions de tri" },
            { "key": "correcteur", "role": "Fixer", "goal": "Proposer un correctif" }
          ],
          "tasks": [
            { "key": "lecture", "description": "Lire la demande", "expectedOutput": "La demande resumee", "agent": "lecteur" },
            { "key": "triage", "description": "Classer la demande", "dependencies": [ "lecture" ],
              "decision": { "questions": { "category": { "choice": { "bug": "un defaut", "feature": "une demande" } } },
                            "without": { "agent": "relais" } } },
            { "key": "correction", "description": "Proposer un correctif", "expectedOutput": "Le correctif",
              "agent": "correcteur", "dependencies": [ "triage" ], "when": { "triage.category": [ "bug" ] } }
          ],
          "rationale": "Lire, trier, corriger seulement les defauts."
        }
        """;

    /// <summary>The valid blueprint with its writer stripped of <c>file_write</c> (#392).</summary>
    internal static readonly string BlueprintWithoutFileWrite = ForgeDocuments.ValidBlueprint.Replace(
        "\"tools\": [ \"file_write\" ]", "\"tools\": [ \"file_read\" ]", StringComparison.Ordinal);
}

/// <summary>Scripted <see cref="IForgeTestBench"/>: a queue of runs, or a crash.</summary>
internal sealed class FakeTestBench : IForgeTestBench
{
    private readonly Queue<ForgeTestRun> _runs = new();

    /// <summary>How many times the bench executed.</summary>
    public int Executions { get; private set; }

    /// <summary>Queues a successful run.</summary>
    public FakeTestBench Succeeds(
        string output = "Le résumé, sources citées.",
        long tokens = 500,
        long? cacheHit = null,
        long? cacheMiss = null)
    {
        _runs.Enqueue(new ForgeTestRun
        {
            Success = true,
            Output = output,
            TaskCount = 2,
            DurationMs = 40,
            Tokens = tokens,
            CacheHitTokens = cacheHit,
            CacheMissTokens = cacheMiss,
        });
        return this;
    }

    /// <summary>Queues a failed run.</summary>
    /// <summary>Queues a successful run that simulated the given mail actions.</summary>
    public FakeTestBench SucceedsWithMail(params ForgeMailAction[] actions)
    {
        _runs.Enqueue(new ForgeTestRun
        {
            Success = true,
            Output = "Le résumé, sources citées.",
            TaskCount = 2,
            DurationMs = 40,
            Tokens = 500,
            MailActions = [.. actions],
        });
        return this;
    }

    public FakeTestBench Fails(string error = "Crew execution failed: boom")
    {
        _runs.Enqueue(new ForgeTestRun { Success = false, Output = error, Error = error });
        return this;
    }

    /// <inheritdoc />
    public Task<ForgeTestRun> ExecuteAsync(ForgeSession session, int runNumber, CancellationToken cancellationToken)
    {
        Executions++;
        var run = _runs.Count > 0 ? _runs.Dequeue() : new ForgeTestRun { Success = true, Output = "(default)" };
        return Task.FromResult(run with { Run = runNumber });
    }
}
