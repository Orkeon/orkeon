using System.Diagnostics.CodeAnalysis;
using Orkeon.Application.Runs;

namespace Orkeon.Forge;

/// <summary>
/// Where the forge's events go (#526). Every event is a <see cref="RunEvent"/>: the envelope of the run
/// event protocol (<c>v</c>, <c>seq</c>, <c>ts</c>, <c>kind</c>) and a flat payload, the kind one of
/// <see cref="Orkeon.Constants.Protocol.ForgeEventKinds"/> or a model-call kind of the run protocol (<c>llm.call.*</c>). A host
/// pushes them over its own channel; <see cref="JsonLinesForgeEventSink"/> writes them as the JSON lines
/// of <c>orkeon forge --events jsonl</c>.
/// </summary>
/// <remarks>
/// Called from the forge's own thread, one event at a time and in <c>seq</c> order; an implementation
/// returns quickly and does not throw for an event it does not handle. <c>seq</c> is numbered per verb
/// call: it starts at 1 on every call of a <see cref="ForgeWorkshop"/> verb, even on the same sink (#532).
/// </remarks>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public interface IForgeEventSink
{
    /// <summary>Receives one event, numbered and timed by the forge.</summary>
    /// <param name="forgeEvent">The event.</param>
    void Publish(RunEvent forgeEvent);
}

/// <summary>
/// The forge's events as one JSON document per line on a <see cref="TextWriter"/>: the stream of
/// <c>orkeon forge --events jsonl</c>, byte for byte (<see cref="RunEventWire.Serialize"/>), flushed
/// after each line.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed class JsonLinesForgeEventSink : IForgeEventSink
{
    private readonly TextWriter _output;

    /// <summary>Creates a sink over <paramref name="output"/>.</summary>
    /// <param name="output">The writer the lines go to.</param>
    public JsonLinesForgeEventSink(TextWriter output) =>
        _output = output ?? throw new ArgumentNullException(nameof(output));

    /// <inheritdoc />
    public void Publish(RunEvent forgeEvent)
    {
        ArgumentNullException.ThrowIfNull(forgeEvent);
        _output.WriteLine(RunEventWire.Serialize(forgeEvent));
        _output.Flush();
    }
}

/// <summary>
/// Numbers and times the forge's events and hands them to an <see cref="IForgeEventSink"/>: the
/// envelope of the shared protocol (BUS-01). Forge events carry no crew identity, so they emit with
/// none; an event a shared observer produced (the model-call observer) keeps its own identity.
/// </summary>
internal class ForgeEventStream : IRunEventSink
{
    private readonly IForgeEventSink _sink;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private int _sequence;

    /// <summary>Creates a stream over <paramref name="sink"/>, timed by <paramref name="clock"/> (the system's when null).</summary>
    public ForgeEventStream(IForgeEventSink sink, TimeProvider? clock = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Creates a stream writing JSON lines on <paramref name="output"/>.</summary>
    public ForgeEventStream(TextWriter output, TimeProvider? clock = null)
        : this(new JsonLinesForgeEventSink(output), clock)
    {
    }

    /// <summary>The sink the events go to.</summary>
    public IForgeEventSink Sink => _sink;

    /// <summary>Takes an event a shared observer produced, renumbered and retimed on this stream.</summary>
    public System.Threading.Tasks.Task WriteAsync(RunEvent runEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runEvent);
        Publish(runEvent.Kind, runEvent.CrewId, runEvent.AgentId, runEvent.CorrelationId, runEvent.CausationId,
            runEvent.Payload);
        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>Emits one event with no identity, <paramref name="payload"/>'s properties merged in flat.</summary>
    public void Emit(string kind, object? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        Publish(kind, null, null, null, null, RunEventWire.ToPayload(payload));
    }

    private void Publish(
        string kind, string? crewId, string? agentId, string? correlationId, string? causationId,
        System.Text.Json.Nodes.JsonObject? payload)
    {
        lock (_gate)
        {
            _sink.Publish(new RunEvent
            {
                Seq = ++_sequence,
                Timestamp = _clock.GetUtcNow(),
                Kind = kind,
                CrewId = crewId,
                AgentId = agentId,
                CorrelationId = correlationId,
                CausationId = causationId,
                Payload = payload,
            });
        }
    }
}
