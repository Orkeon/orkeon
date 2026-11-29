using System.Runtime.CompilerServices;
using Jint;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// The open attempts of every crew on an engine, in opening order — the engine-wide counterpart of a
/// crew's own attribution (<see cref="JsCrew.BeginBrokerScope"/>), kept for one reader: a run opened
/// from a body. Its parent is the innermost attempt open on the engine, whichever crew's, so a sub-crew
/// run from crew X's body is cancelled with X's run — the sub-crew has no open attempt of its own to
/// read, and a per-crew reading left such a run unlinked, its semaphore held for good once X was
/// cancelled under a body that never settles. The entries form a set in opening order, not a stack:
/// interleaved runs close their attempts in any order. Best-effort under interleaving — the innermost
/// open attempt is the most recently opened one still open, the caller under sequential nesting and a
/// neighbour under a fan-out; <c>{ signal: ctx.signal }</c> is the explicit form.
/// </summary>
/// <remarks>
/// A <see cref="ConditionalWeakTable{TKey,TValue}"/> keyed on the engine, like <see cref="JsEngineGate"/>:
/// the registry lives exactly as long as the engine, with nothing to clean up. Entries open on the
/// draining thread and close there or, when a host abandons its run, on the host thread.
/// </remarks>
internal static class JsEngineAttempts
{
    private static readonly ConditionalWeakTable<Engine, Registry> Registries = new();

    internal static void Open(Engine engine, BrokerAttribution attempt)
    {
        var registry = Registries.GetValue(engine, static _ => new Registry());
        lock (registry.Sync) registry.Entries.Add(attempt);
    }

    internal static void Close(Engine engine, BrokerAttribution attempt)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return;
        lock (registry.Sync) registry.Entries.Remove(attempt);
    }

    /// <summary>
    /// #508: the most recently opened attempt still open on <paramref name="engine"/> that does not belong to a
    /// stopped earlier run of instance <paramref name="instanceId"/> (that run's own attempt, or one nested
    /// under it): a send right after <c>crew.stop</c> must not be parented to the run it replaces, whose
    /// cancelled token would cancel it from the start.
    /// </summary>
    internal static BrokerAttribution? InnermostOutside(Engine engine, string instanceId)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        lock (registry.Sync)
        {
            for (var i = registry.Entries.Count - 1; i >= 0; i--)
            {
                if (!IsUnder(registry.Entries[i].Scope, instanceId))
                    return registry.Entries[i];
            }
            return null;
        }
    }

    private static bool IsUnder(CrewRunScope? scope, string instanceId)
    {
        for (; scope is not null; scope = scope.Parent)
        {
            if (scope.IsCancelled && string.Equals(scope.Instance?.Id, instanceId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The most recently opened attempt still open on <paramref name="engine"/>, or none.</summary>
    internal static BrokerAttribution? Innermost(Engine engine)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        lock (registry.Sync) return registry.Entries.Count == 0 ? null : registry.Entries[^1];
    }

    /// <summary>
    /// RT-06: the run scope a tool called from code through the global <c>tools</c> namespace runs in, which
    /// holds it to the open agents' working root. <c>null</c> when no open attempt has a root (nothing
    /// changes); the innermost attempt's scope when every open attempt has the same root; otherwise the
    /// call cannot be held to one root, and is refused rather than run under a neighbour's or none.
    /// </summary>
    internal static Orkeon.Domain.Execution.AgentRunScope? ScopeForCode(Engine engine, string jsName)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        List<BrokerAttribution> open;
        lock (registry.Sync) open = [.. registry.Entries];
        // #349: a file-system scope holds the call as a root does, compared by what it grants.
        var areas = open.Select(entry => (entry.RunScope?.Root, Scope: GrantKey(entry.RunScope?.FileSystem))).Distinct().ToList();
        if (areas.All(area => area.Root is null && area.Scope is null)) return null;
        if (areas.Count == 1) return open[^1].RunScope;
        throw new InvalidOperationException(
            $"tools.{jsName} was called from code while agents with different working roots run (or different file-system scopes): the call cannot be held to one of them. " +
            $"Call it as ctx.tools.{jsName}(...) from the agent's body.");
    }

    // #500: the run scopes of the agents declared read-only, so a call that runs in one (AgentRunScope.Current,
    // a tool of an act) is known as theirs. Keyed weakly: an ended run's scope leaves with it.
    private static readonly ConditionalWeakTable<Orkeon.Domain.Execution.AgentRunScope, string> ReadOnlyScopes = new();

    /// <summary>#500: records that <paramref name="scope"/> is the run of <paramref name="agent"/>, declared read-only.</summary>
    internal static void MarkReadOnly(Orkeon.Domain.Execution.AgentRunScope scope, string agent)
        => ReadOnlyScopes.AddOrUpdate(scope, agent);

    /// <summary>
    /// #500: the read-only agent a call from code through the global <c>tools</c> namespace is held for, or
    /// null. Such a call cannot tell whose code makes it, so it fails closed: the run it runs in
    /// (<see cref="Orkeon.Domain.Execution.AgentRunScope.Current"/>, or one of its parents) is a read-only
    /// agent's, or any attempt open on <paramref name="engine"/> belongs to a read-only agent.
    /// </summary>
    internal static string? ReadOnlyAgentForCode(Engine engine)
    {
        for (var scope = Orkeon.Domain.Execution.AgentRunScope.Current; scope is not null; scope = scope.Parent)
        {
            if (ReadOnlyScopes.TryGetValue(scope, out var agent))
                return agent;
        }
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        lock (registry.Sync)
            return registry.Entries.Find(entry => entry.ReadOnlyAgent is not null)?.ReadOnlyAgent;
    }

    /// <summary>
    /// #349: the file-system scope a run or a call started from code (<c>crew.run</c>, <c>crew.runAgent</c>
    /// of any crew, <c>rag.ingest</c>) is held to: that of the open attempts, read as
    /// <see cref="ScopeForCode"/> reads them. <c>null</c> when no open attempt has one; the innermost
    /// attempt's when every open attempt has the same; otherwise the work cannot be held to one of them
    /// and is refused rather than started under a neighbour's scope or none.
    /// </summary>
    /// <param name="engine">The engine whose open attempts are read.</param>
    /// <param name="surface">The call, as the refusal names it.</param>
    /// <param name="hint">What to do instead, as the refusal says it.</param>
    internal static Orkeon.Domain.FileSystem.AgentFileSystemScope? FileSystemForCode(Engine engine, string surface, string hint)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        List<BrokerAttribution> open;
        lock (registry.Sync) open = [.. registry.Entries];
        var scopes = open.Select(entry => GrantKey(entry.RunScope?.FileSystem)).Distinct(StringComparer.Ordinal).ToList();
        if (scopes.All(scope => scope is null)) return null;
        if (scopes.Count == 1) return open[^1].RunScope?.FileSystem;
        throw new InvalidOperationException(
            $"{surface} was called from code while agents with different file-system scopes run: it cannot be held to one of them. {hint}");
    }

    /// <summary>
    /// #349: what a file-system scope grants, as a comparison key: its entries and those of every scope
    /// that bounds it, since two scopes that print alike grant different rights under different parents.
    /// </summary>
    private static string? GrantKey(Orkeon.Domain.FileSystem.AgentFileSystemScope? scope)
    {
        if (scope is null) return null;
        var chain = new List<string>();
        for (var s = scope; s is not null; s = s.Parent)
            chain.Add(s.Describe());
        return string.Join(" | ", chain);
    }

    /// <summary>
    /// #189: the budget <c>crew.runAgent(agent, input, { charge: "crew" })</c> charges. A call from code
    /// cannot name the body it comes from, so the budget is read off the open attempts: the one budget
    /// they all run under; <c>null</c> when none is open or none of them runs under a budget. Attempts
    /// under different budgets (a fan-out, a budgeted delegated run beside the crew's bodies) leave the
    /// charge ambiguous, and it is refused rather than charged to a neighbour's budget:
    /// <c>ctx.delegate</c> names its own context's.
    /// </summary>
    internal static Orkeon.Domain.Autonomous.AgentExecutionBudget? BudgetToCharge(Engine engine)
    {
        if (!Registries.TryGetValue(engine, out var registry)) return null;
        List<BrokerAttribution> open;
        lock (registry.Sync) open = [.. registry.Entries];
        var budgets = open.Select(entry => entry.Scope.Budget).Distinct(ReferenceEqualityComparer.Instance).ToList();
        if (budgets.Count <= 1) return budgets.Count == 0 ? null : (Orkeon.Domain.Autonomous.AgentExecutionBudget?)budgets[0];
        throw new Orkeon.Scripting.Exceptions.InvalidScriptException(
            "crew.runAgent / ctx.delegate options: charge: \"crew\" from crew.runAgent cannot tell which budget to charge: "
            + "runs under different budgets are open. Call ctx.delegate(agent, input, { charge: \"crew\" }) from the agent's body, "
            + "which charges that body's budget.");
    }

    private sealed class Registry
    {
        internal readonly Lock Sync = new();
        internal readonly List<BrokerAttribution> Entries = new();
    }
}
