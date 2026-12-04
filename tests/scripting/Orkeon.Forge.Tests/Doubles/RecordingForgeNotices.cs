using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>An <see cref="IForgeNotices"/> that keeps every sentence it is given, in order.</summary>
internal sealed class RecordingForgeNotices : IForgeNotices
{
    /// <summary>The sentences said so far.</summary>
    public readonly List<string> Notices = [];

    /// <inheritdoc />
    public void Notice(string message) => Notices.Add(message);
}
