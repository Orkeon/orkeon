using System.Globalization;
using Orkeon.Domain.Autonomous;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Configuration;

namespace Orkeon.Scripting.Runtime;

/// <summary>What one run of an agent instance carries into its context: the registry, its id and the transcript it resumes from.</summary>
internal sealed record AgentInstanceRun(AgentInstanceRegistry Registry, string Id, IReadOnlyList<LlmMessage> Seed, string? SeedPrefix = null)
{
    /// <summary>#509: the run of the instance this is; a transcript it keeps after a later run began is dropped.</summary>
    internal int Generation { get; init; } = AgentInstanceRegistry.FirstRun;
}

/// <summary>What <see cref="AgentInstanceRegistry.BeginSend"/> hands the follow-up run: the agent, its token, its fresh child budget and its context binding.</summary>
internal sealed record AgentInstanceSend(JsAgent Agent, AgentExecutionBudget Budget, AgentInstanceRun Run, string? InheritedRoot, CancellationToken Signal)
{
    /// <summary>#509: the number of this run of the instance; only its own <see cref="AgentInstanceRegistry.Finish"/> ends it.</summary>
    internal int Generation { get; init; }

    /// <summary>SEC-7: the mode of the act that spawned the instance; its sends stay held to it.</summary>
    internal string? PermissionFloor { get; init; }

    /// <summary>#349: the file-system scope the instance's parent handed it; its sends stay held to it.</summary>
    internal Orkeon.Domain.FileSystem.AgentFileSystemScope? InheritedFileSystem { get; init; }
}

/// <summary>The addressable child agents of a crew (RT-03): ids, states and the transcript each keeps.</summary>
internal sealed class AgentInstanceRegistry
{
    /// <summary>The default cap on messages one instance keeps in its transcript.</summary>
    internal const int MaxTranscriptMessages = 40;

    /// <summary>The default cap on characters (sum of message contents) one instance keeps in its transcript.</summary>
    internal const int MaxTranscriptCharacters = 32_000;

    private readonly Lock _sync = new();
    private readonly List<Entry> _entries = [];
    private readonly int _maxInstances;
    private readonly int _maxTranscriptMessages;
    private readonly int _maxTranscriptCharacters;
    private int _last;

    /// <summary>The generation of an instance's first run, the one <see cref="Register"/> starts.</summary>
    internal const int FirstRun = 1;

    /// <summary>Builds the registry; <paramref name="options"/> (validated here, once) sets the transcript caps, the defaults when null.</summary>
    internal AgentInstanceRegistry(int maxInstances, ScriptAgentInstanceOptions? options = null)
    {
        options?.Validate();
        _maxInstances = maxInstances;
        _maxTranscriptMessages = options?.MaxTranscriptMessages ?? MaxTranscriptMessages;
        _maxTranscriptCharacters = options?.MaxTranscriptCharacters ?? MaxTranscriptCharacters;
    }

    /// <summary>The transcript cut to the default caps, the oldest messages dropped first.</summary>
    internal static IReadOnlyList<LlmMessage> BoundTranscript(IReadOnlyList<LlmMessage> transcript)
        => BoundTranscript(transcript, MaxTranscriptMessages, MaxTranscriptCharacters);

    /// <remarks>
    /// A cut removes the messages the kept turns' signed thinking was produced after, so a transcript that lost any
    /// message keeps no thinking block: replayed, the API would refuse it as bound to a different conversation (#498).
    /// </remarks>
    private static List<LlmMessage> BoundTranscript(IReadOnlyList<LlmMessage> transcript, int maxMessages, int maxCharacters)
    {
        var kept = 0;
        var characters = 0;
        for (var i = transcript.Count - 1; i >= 0 && kept < maxMessages; i--)
        {
            characters += transcript[i].Content.Length;
            if (characters > maxCharacters) break;
            kept++;
        }

        List<LlmMessage> bound = [.. transcript.Skip(transcript.Count - kept)];
        if (kept < transcript.Count)
            LlmThinkingBinding.DropFrom(bound, 0);
        return bound;
    }

    /// <summary>
    /// Adds a running instance of <paramref name="agent"/>, whose sends count against the <paramref name="budget"/> it runs under; returns its id.
    /// Its sends run under <paramref name="inheritedRoot"/>, the working root its parent handed it (RT-06), and
    /// <paramref name="inheritedFileSystem"/>, its parent's file-system scope (#349). The oldest ended instance goes when the cap is exceeded.
    /// </summary>
    internal string Register(JsAgent agent, AgentExecutionBudget budget, CancellationTokenSource cancellation, string? inheritedRoot = null, string? permissionFloor = null,
        Orkeon.Domain.FileSystem.AgentFileSystemScope? inheritedFileSystem = null)
    {
        lock (_sync)
        {
            var id = "a" + (++_last).ToString(CultureInfo.InvariantCulture);
            _entries.Add(new Entry(id, agent, budget) { Cancellation = cancellation, InheritedRoot = inheritedRoot, PermissionFloor = permissionFloor, InheritedFileSystem = inheritedFileSystem });
            Evict();
            return id;
        }
    }

    /// <summary>
    /// Ends run <paramref name="generation"/> of a running instance as completed or failed; a stopped, ended or
    /// unknown one is left as it is, and so is a later run (#509): a stopped run that settles after a send
    /// restarted the instance leaves the new run's state and cancellation alone.
    /// </summary>
    internal void Finish(string id, bool succeeded, int generation = FirstRun)
    {
        lock (_sync)
        {
            if (Find(id) is not { State: State.Running } entry || entry.Generation != generation) return;
            entry.State = succeeded ? State.Completed : State.Failed;
            entry.Cancellation?.Dispose();
            entry.Cancellation = null;
            Evict();
        }
    }

    /// <summary>Cancels a running instance at once; <c>false</c> when there is none running under that id.</summary>
    internal bool Stop(string id)
    {
        lock (_sync)
        {
            if (Find(id) is not { State: State.Running } entry) return false;
            entry.State = State.Stopped;
            entry.Cancellation!.Cancel();
            entry.Cancellation.Dispose();
            entry.Cancellation = null;
            return true;
        }
    }

    /// <summary>
    /// Whether run <paramref name="generation"/> of instance <paramref name="id"/> is still running; <c>false</c> once
    /// it ended, failed, was stopped or evicted, or a send started a later run (#509).
    /// </summary>
    internal bool IsRunning(string id, int generation = FirstRun)
    {
        lock (_sync) return Find(id) is { State: State.Running } entry && entry.Generation == generation;
    }

    /// <summary>
    /// Starts a follow-up run of an ended instance: draws a spawn and a child budget from the one it runs under
    /// (refused past <see cref="AgentExecutionBudget.MaxSpawnedAgents"/>) and marks it running, which
    /// refuses a second send until <see cref="Finish"/>.
    /// </summary>
    internal AgentInstanceSend BeginSend(string id)
    {
        lock (_sync)
        {
            var entry = Find(id) ?? throw new InvalidOperationException($"No agent instance '{id}': it never started, or it was evicted.");
            if (entry.State == State.Running)
                throw new InvalidOperationException($"Agent instance '{id}' is running: send to it once it has ended.");
            if (entry.SendsLeft <= 0)
                throw new BudgetExhaustedException(BudgetDimension.SpawnedAgents,
                    $"Spawn budget spent: agent instance '{id}' has run {entry.Budget.MaxSpawnedAgents} times, its first run and "
                    + $"{Math.Max(0, entry.Budget.MaxSpawnedAgents - 1)} sends (limit {entry.Budget.MaxSpawnedAgents} spawnedAgents). "
                    + "Carry on with the results you hold.");
            var budget = entry.Budget.CreateChildBudget();
            entry.SendsLeft--;
            entry.Generation++;
            entry.State = State.Running;
            entry.Cancellation = new CancellationTokenSource();
            return new AgentInstanceSend(entry.Agent, budget, new AgentInstanceRun(this, id, entry.Transcript, entry.TranscriptPrefix) { Generation = entry.Generation }, entry.InheritedRoot, entry.Cancellation.Token)
                { Generation = entry.Generation, PermissionFloor = entry.PermissionFloor, InheritedFileSystem = entry.InheritedFileSystem };
        }
    }

    /// <summary>
    /// Stores what an ended act exchanged as the instance's transcript, system messages left out, with
    /// <paramref name="prefix"/>, the system prompt and tools its thinking recorded (#498). An act
    /// ended by an interrupt loses its trailing assistant turn: the tool calls it made have no results. That turn is
    /// the newest, so the thinking before it stays valid: only an earlier change invalidates a block.
    /// </summary>
    /// <remarks>#509: a transcript kept by run <paramref name="generation"/> once a later run began is dropped, so a
    /// stopped run that ends late never overwrites what the send that restarted the instance keeps.</remarks>
    internal void Keep(string id, IReadOnlyList<LlmMessage> messages, bool interrupted, string? prefix = null, int generation = FirstRun)
    {
        var transcript = messages.Where(m => m.Role != "system").ToList();
        if (interrupted && transcript is [.., { Role: "assistant", RawToolCalls: not null }])
            transcript.RemoveAt(transcript.Count - 1);
        lock (_sync)
        {
            if (Find(id) is { } entry && entry.Generation == generation)
            {
                entry.Transcript = BoundTranscript(transcript, _maxTranscriptMessages, _maxTranscriptCharacters);
                entry.TranscriptPrefix = prefix;
            }
        }
    }

    /// <summary>The kept instances, oldest first, with the id of their agent and their state label.</summary>
    internal List<(string Id, string Agent, string State)> List()
    {
        lock (_sync)
        {
            return [.. _entries.Select(e => (e.Id, e.Agent.id, e.State switch
            {
                State.Running => "running",
                State.Completed => "completed",
                State.Failed => "failed",
                _ => "stopped",
            }))];
        }
    }

    /// <summary>#508: the agent instance <paramref name="id"/> runs, or <see langword="null"/> when there is none under that id.</summary>
    internal JsAgent? AgentOf(string id)
    {
        lock (_sync) return Find(id)?.Agent;
    }

    private Entry? Find(string id) => _entries.Find(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    private void Evict()
    {
        while (_entries.Count > _maxInstances)
        {
            var oldestEnded = _entries.FindIndex(e => e.State != State.Running);
            if (oldestEnded < 0) return;
            _entries.RemoveAt(oldestEnded);
        }
    }

    private enum State { Running, Completed, Failed, Stopped }

    private sealed class Entry
    {
        internal Entry(string id, JsAgent agent, AgentExecutionBudget budget)
        {
            Id = id;
            Agent = agent;
            Budget = budget;
            // The run that started the instance is one of the spawns its budget allows; each send takes another.
            // A plain count (#422): a budget of its own here carried the default five-minute wall time,
            // which refused every send to an instance started more than five minutes before.
            SendsLeft = Math.Max(0, budget.MaxSpawnedAgents - 1);
            State = State.Running;
            Transcript = [];
        }

        internal string Id { get; }
        internal JsAgent Agent { get; }
        internal AgentExecutionBudget Budget { get; }
        /// <summary>The sends this instance may still take; read and written under the registry's lock.</summary>
        internal int SendsLeft { get; set; }
        /// <summary>The number of the instance's current run: <see cref="FirstRun"/>, then one more per send.</summary>
        internal int Generation { get; set; } = FirstRun;
        internal State State { get; set; }
        internal CancellationTokenSource? Cancellation { get; set; }
        internal string? InheritedRoot { get; init; }
        internal Orkeon.Domain.FileSystem.AgentFileSystemScope? InheritedFileSystem { get; init; }

        internal string? PermissionFloor { get; init; }
        internal IReadOnlyList<LlmMessage> Transcript { get; set; }
        /// <summary>The system prompt and tools the transcript's thinking recorded; null before a run kept one.</summary>
        internal string? TranscriptPrefix { get; set; }
    }
}
