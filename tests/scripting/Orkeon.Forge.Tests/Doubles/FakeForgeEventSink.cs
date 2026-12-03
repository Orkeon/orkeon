using Orkeon.Application.Runs;
using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>An <see cref="IForgeEventSink"/> that keeps every event it is given, in order.</summary>
internal sealed class FakeForgeEventSink : IForgeEventSink
{
    /// <summary>The events published so far.</summary>
    public readonly List<RunEvent> Events = [];

    /// <inheritdoc />
    public void Publish(RunEvent forgeEvent) => Events.Add(forgeEvent);
}
