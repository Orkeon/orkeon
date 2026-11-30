using System.Collections.Immutable;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Exceptions;

namespace Orkeon.Scripting.Runtime;

/// <summary>
/// #512: the chain of agents a spawned or delegated run is started from (<see cref="JsExecutionEnvironment.Lineage"/>),
/// handed to <c>runChild</c> and <c>runAgent</c> in the <c>lineage</c> option. The caller judges re-entrance against it
/// before the child is started: each agent on it holds its instance semaphore while the run below it works, so
/// starting one of them again would wait on itself. Two siblings of the same agent are not on each other's chain:
/// the second waits for the first's instance instead of being refused.
/// </summary>
internal sealed record CallerLineage(ImmutableArray<string> Ids)
{
    /// <summary>Refuses <paramref name="agent"/> when it is on <paramref name="lineage"/>.</summary>
    internal static void ThrowIfOnChain(ImmutableArray<string> lineage, JsAgent agent)
    {
        if (!lineage.IsDefault && lineage.Contains(agent.id, StringComparer.Ordinal))
            throw new RecursiveAgentInvocationException(agent.name);
    }
}
