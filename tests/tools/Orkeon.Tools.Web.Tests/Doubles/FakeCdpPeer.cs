using System.Text.Json.Nodes;
using System.Threading.Channels;
using Orkeon.Tools.Web.Firefox.BiDi;

namespace Orkeon.Tools.Web.Tests.Doubles;

/// <summary>
/// A scripted Obscura end of a Chrome DevTools Protocol channel. Every command sent is recorded in
/// <see cref="Commands"/> and answered at once by the handler of its method: <c>Target.createTarget</c> and
/// <c>Target.attachToTarget</c> have a default (tabs <c>page-1</c>, <c>page-2</c>... on sessions <c>s1</c>,
/// <c>s2</c>...), any other method an empty result. A handler that throws <see cref="FakeCdpError"/> answers
/// a DevTools error. <see cref="PushEvent"/> and <see cref="Close"/> drive the channel by hand.
/// </summary>
internal sealed class FakeCdpPeer : IBiDiTransport
{
    private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
    private readonly List<CdpCommand> _commands = [];
    private readonly Lock _sync = new();
    private int _tabs;

    public Dictionary<string, Func<JsonObject, JsonNode>> Handlers { get; } = new(StringComparer.Ordinal);

    public bool Disposed { get; private set; }

    /// <summary>When set, every command sent from now on throws it, as a channel that broke does.</summary>
    public Exception? SendFailure { get; set; }

    public IReadOnlyList<CdpCommand> Commands
    {
        get
        {
            lock (_sync) return [.. _commands];
        }
    }

    public IReadOnlyList<string> Methods => [.. Commands.Select(c => c.Method)];

    public IReadOnlyList<CdpCommand> Of(string method) => [.. Commands.Where(c => c.Method == method)];

    public Task SendAsync(string message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SendFailure is { } failure)
            return Task.FromException(failure);
        var envelope = JsonNode.Parse(message)!.AsObject();
        var method = envelope["method"]!.GetValue<string>();
        var parameters = envelope["params"]!.DeepClone().AsObject();
        var session = envelope["sessionId"]?.GetValue<string>();
        lock (_sync) _commands.Add(new CdpCommand(method, parameters, session));

        var id = envelope["id"]!.GetValue<long>();
        try
        {
            var result = Handlers.TryGetValue(method, out var handler) ? handler(parameters) : Default(method, parameters);
            Push(new JsonObject { ["id"] = id, ["result"] = result }.ToJsonString());
        }
        catch (FakeCdpError error)
        {
            Push(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = error.Message } }.ToJsonString());
        }

        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException closed)
        {
            // Closed: the end of the channel. Failed: the error the channel broke with.
            if (closed.InnerException is { } failure)
                throw failure;
            return null;
        }
    }

    /// <summary>Raises a DevTools event, on <paramref name="session"/> when one is given.</summary>
    public void PushEvent(string method, JsonObject parameters, string? session = null)
    {
        var envelope = new JsonObject { ["method"] = method, ["params"] = parameters };
        if (session is not null)
            envelope["sessionId"] = session;
        Push(envelope.ToJsonString());
    }

    /// <summary>Delivers <paramref name="message"/> to the connection as the browser would.</summary>
    public void Push(string message) => _incoming.Writer.TryWrite(message);

    /// <summary>The browser closes the channel.</summary>
    public void Close() => _incoming.Writer.TryComplete();

    /// <summary>The channel breaks: the next receive throws <paramref name="failure"/>.</summary>
    public void Fail(Exception failure) => _incoming.Writer.TryComplete(failure);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Close();
        return ValueTask.CompletedTask;
    }

    private JsonObject Default(string method, JsonObject parameters)
    {
        switch (method)
        {
            case "Target.createTarget":
                return new JsonObject { ["targetId"] = "page-" + Interlocked.Increment(ref _tabs) };
            case "Target.attachToTarget":
                return new JsonObject { ["sessionId"] = "s" + parameters["targetId"]!.GetValue<string>()["page-".Length..] };
            default:
                return [];
        }
    }
}

/// <summary>One command a <see cref="FakeCdpPeer"/> received.</summary>
internal sealed record CdpCommand(string Method, JsonObject Params, string? SessionId);

/// <summary>Thrown by a <see cref="FakeCdpPeer"/> handler to answer a DevTools error.</summary>
internal sealed class FakeCdpError(string message) : Exception(message);
