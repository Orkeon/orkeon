namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when an agent attempts to invoke itself recursively: <c>ctx.spawn</c> of its own name,
/// <c>crew.runAgent</c> or <c>crew.send</c> of the agent of the crew's most recent live run, or a spawn or a
/// delegation of the caller or of an agent that spawned or delegated to it (#512). An agent's invocation is
/// not reentrant; two sibling spawns of one agent are not a recursion: they queue on its instance lock.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class RecursiveAgentInvocationException : Exception
#pragma warning restore S3925
{
    /// <summary>Name of the agent being recursively invoked.</summary>
    public string AgentName { get; }

    /// <inheritdoc />
    public RecursiveAgentInvocationException(string agentName)
        : base($"Recursive invocation of agent '{agentName}' is not supported.")
    {
        AgentName = agentName;
    }

    /// <inheritdoc />
    public RecursiveAgentInvocationException()
    {
        AgentName = string.Empty;
    }

    /// <inheritdoc />
    public RecursiveAgentInvocationException(string message, Exception innerException) : base(message, innerException)
    {
        AgentName = string.Empty;
    }
}
