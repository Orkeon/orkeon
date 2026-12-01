namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when <c>crew.add(agent)</c> is called for an agent that is already a member
/// of another crew: an agent belongs to one crew at a time.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class AgentAlreadyInCrewException : Exception
#pragma warning restore S3925
{
    /// <summary>Name of the offending agent.</summary>
    public string AgentName { get; }

    /// <summary>Name of the crew the agent already belongs to.</summary>
    public string CrewName { get; }

    /// <inheritdoc />
    public AgentAlreadyInCrewException(string agentName, string crewName)
        : base($"Agent '{agentName}' is already a member of crew '{crewName}' (mono-crew enforced).")
    {
        AgentName = agentName;
        CrewName = crewName;
    }

    /// <inheritdoc />
    public AgentAlreadyInCrewException()
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }

    /// <inheritdoc />
    public AgentAlreadyInCrewException(string message) : base(message)
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }

    /// <inheritdoc />
    public AgentAlreadyInCrewException(string message, Exception innerException) : base(message, innerException)
    {
        AgentName = string.Empty;
        CrewName = string.Empty;
    }
}
