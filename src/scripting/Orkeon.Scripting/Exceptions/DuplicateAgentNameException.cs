namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when <c>crew.add(agent)</c> would introduce a second agent that shares its
/// human-readable name with one already in the crew.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class DuplicateAgentNameException : Exception
#pragma warning restore S3925
{
    /// <summary>Conflicting name.</summary>
    public string AgentName { get; }

    /// <summary>Name of the affected crew.</summary>
    public string CrewName { get; }

    /// <inheritdoc />
    public DuplicateAgentNameException(string agentName, string crewName)
        : base($"Crew '{crewName}' already contains an agent named '{agentName}'.")
    {
        AgentName = agentName;
        CrewName = crewName;
    }

    /// <inheritdoc />
    public DuplicateAgentNameException()
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }

    /// <inheritdoc />
    public DuplicateAgentNameException(string message) : base(message)
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }

    /// <inheritdoc />
    public DuplicateAgentNameException(string message, Exception innerException) : base(message, innerException)
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }
}
