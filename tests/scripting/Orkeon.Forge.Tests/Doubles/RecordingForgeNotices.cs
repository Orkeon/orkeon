using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>An <see cref="IForgeNotices"/> that records every sentence the workshop says to the person, in order.</summary>
internal sealed class RecordingForgeNotices : IForgeNotices
{
    /// <summary>Every sentence received.</summary>
    public readonly List<string> Messages = [];

    /// <inheritdoc />
    public void Notice(string message)
    {
        lock (Messages)
            Messages.Add(message);
    }
}
