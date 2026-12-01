using System.Security.Cryptography;
using System.Text;

namespace Orkeon.Host;

/// <summary>The conversation a run belongs to. A run asked over the host API or A2A has none.</summary>
internal sealed record HostedConversation
{
    /// <summary>The channel it is on.</summary>
    public required string Channel { get; init; }

    /// <summary>The channel's identifier of it: on Teams it holds characters no folder name takes.</summary>
    public required string ConversationId { get; init; }

    /// <summary>What names the conversation where a name is restricted: a hash of its channel and identifier.</summary>
    public string Key => new ConversationRef(Channel, ConversationId).Key;

    /// <summary>
    /// Prepares the run, once it is admitted and acknowledged, under the run's own token and deadline. What it returns
    /// replaces the run's prompt and variables.
    /// </summary>
    public required Func<CancellationToken, Task<PreparedRun>> PrepareAsync { get; init; }

    /// <summary>Sends files to this conversation, and to no other; null when its runs send none.</summary>
    public Func<IReadOnlyList<Gateway.OutboundFile>, CancellationToken, Task<IReadOnlyList<Gateway.FileSendResult>>>? SendFilesAsync { get; init; }
}

/// <summary>A conversation, named by its channel and the channel's identifier of it.</summary>
/// <param name="Channel">The channel it is on.</param>
/// <param name="ConversationId">The channel's identifier of it.</param>
internal readonly record struct ConversationRef(string Channel, string ConversationId)
{
    /// <summary>What names the conversation where a name is restricted.</summary>
    public string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Channel}\n{ConversationId}")));
}

/// <summary>What a run starts on, once its conversation is prepared.</summary>
/// <param name="Prompt">The prompt.</param>
/// <param name="Variables">The input variables.</param>
internal sealed record PreparedRun(string Prompt, IReadOnlyDictionary<string, string>? Variables = null)
{
    /// <summary>The files that were not taken.</summary>
    public IReadOnlyList<RefusedFile> RefusedFiles { get; init; } = [];

    /// <summary>The images that came with the message, by reference: the run's tasks see them.</summary>
    public IReadOnlyList<Application.Interfaces.Services.CrewInputImage> Images { get; init; } = [];
}

/// <summary>A file that was not taken.</summary>
/// <param name="Name">Its name, made safe.</param>
/// <param name="Reason">Why, in words for a person.</param>
internal sealed record RefusedFile(string Name, string Reason);

/// <summary>A file of the conversation's outbox.</summary>
/// <param name="Path">Its virtual path.</param>
/// <param name="Size">Its size in bytes.</param>
internal sealed record OutboxFile(string Path, long Size);

/// <summary>A preparation that was stopped: the files it had refused by then are told all the same.</summary>
internal sealed class PreparationStoppedException : OperationCanceledException
{
    /// <summary>Builds the stop.</summary>
    public PreparationStoppedException()
    {
    }

    /// <summary>Builds the stop from a message.</summary>
    public PreparationStoppedException(string message)
        : base(message)
    {
    }

    /// <summary>Builds the stop from a message and what it comes from.</summary>
    public PreparationStoppedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The files refused before the stop.</summary>
    public IReadOnlyList<RefusedFile> RefusedFiles { get; init; } = [];
}

/// <summary>A preparation that failed for a reason the person is told: the message is shown as it is.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Critical Code Smell", "S3871:Exception types should be \"public\"",
    Justification = "orkeon-host is an executable, not a library: no assembly outside it can reference this type, and CA1515 would flag the public form (same reasoning as HostConfigurationException).")]
internal sealed class ConversationPreparationException : Exception
{
    /// <summary>Builds the failure without a reason to show.</summary>
    public ConversationPreparationException()
        : this("This message could not be prepared.")
    {
    }

    /// <summary>Builds the failure from the words shown to the person.</summary>
    public ConversationPreparationException(string message)
        : base(message)
    {
    }

    /// <summary>Builds the failure from the words shown to the person and its cause, which only the log keeps.</summary>
    public ConversationPreparationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
