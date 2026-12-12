using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Orkeon.Tools.Web.Firefox.BiDi;

namespace Orkeon.Tools.Web.Obscura;

/// <summary>
/// The channel to Obscura: the WebDriver BiDi commands the sessions send, translated into the subset of the
/// Chrome DevTools Protocol <c>obscura serve</c> speaks, one at a time, and its events translated back. Each
/// tab is a target attached on the one connection; the page side of BiDi (node references, values,
/// dialogs) is done by scripts in the page (<see cref="ObscuraScripts"/>).
/// </summary>
internal sealed partial class ObscuraTransport : IBiDiTransport
{
    /// <summary>What a no-render build of Obscura says when asked for a capture.</summary>
    internal const string NoRenderSignal = "render feature";

    /// <summary>The refusal of <c>screenshot</c> on a no-render build.</summary>
    internal const string NoRenderRefusal =
        "screenshot is refused: this Obscura is a no-render build, which has no layout or paint. Install the rendering archive (obscura-<arch>-<os>, without -no-render) to take screenshots.";

    private const int Alt = 1;
    private const int Control = 2;
    private const int Meta = 4;
    private const int Shift = 8;

    /// <summary>The most dialogs one read of a page reports: what comes back from a page is untrusted.</summary>
    internal const int MaxDialogsPerRead = 16;

    /// <summary>The longest dialog message reported, in characters.</summary>
    internal const int MaxDialogMessageLength = 1000;

    /// <summary>The longest dialog record read from a page, in characters: a longer one is dropped whole.</summary>
    internal const int MaxDialogRecordLength = 64 * 1024;

    private readonly IBiDiTransport _cdp;
    private readonly ILogger? _logger;
    private readonly TimeSpan _limit;
    private readonly Channel<string> _commands = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _sync = new();
    private readonly List<string> _contexts = [];
    private readonly Dictionary<string, string> _sessionOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _contextOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _loading = new(StringComparer.Ordinal);
    private readonly List<(string Key, string Code, int KeyCode)> _keysHeld = [];
    private Task _receiver = Task.CompletedTask;
    private Task _pump = Task.CompletedTask;
    private long _lastId;
    private int _modifiers;
    private double _x;
    private double _y;
    private string? _buttonHeld;
    private int _disposed;
    private int _faulted;

    private ObscuraTransport(IBiDiTransport cdp, TimeSpan commandTimeout, ILogger? logger)
    {
        _cdp = cdp;
        _logger = logger;

        // Obscura gives up on a page first: a command it holds holds the ones behind it.
        _limit = commandTimeout + TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Connects to <c>obscura serve</c> at <paramref name="endpoint"/>, presenting <paramref name="token"/>
    /// as a bearer token, and opens the first tab.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "The channel is handed to the transport returned, which disposes it; a start that fails disposes it.")]
    public static async Task<ObscuraTransport> ConnectAsync(
        Uri endpoint, string token, TimeSpan commandTimeout, ILogger? logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrEmpty(token);
        var channel = await WebSocketBiDiTransport.ConnectAsync(endpoint, token, cancellationToken).ConfigureAwait(false);
        return await StartAsync(channel, commandTimeout, cancellationToken, logger).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts on an open DevTools channel, which the transport returned owns: opens the tab the first session
    /// drives. A fault of the channel is logged once on <paramref name="logger"/>.
    /// </summary>
    internal static async Task<ObscuraTransport> StartAsync(
        IBiDiTransport cdp, TimeSpan commandTimeout, CancellationToken cancellationToken, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(cdp);
        var transport = new ObscuraTransport(cdp, commandTimeout, logger);
        transport._receiver = transport.ReceiveLoopAsync();
        try
        {
            await transport.OpenTabAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        transport._pump = transport.PumpAsync();
        return transport;
    }

    /// <inheritdoc/>
    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        if (!_commands.Writer.TryWrite(message))
            await _commands.Writer.WriteAsync(message, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken) =>
        await _messages.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) && _messages.Reader.TryRead(out var message)
            ? message
            : null;

    /// <inheritdoc/>
    [SuppressMessage("Design", "CA1031", Justification = "Disposal ends what is left: a loop that failed has nothing more to say.")]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _commands.Writer.TryComplete();
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _cdp.DisposeAsync().ConfigureAwait(false);
        foreach (var task in new[] { _pump, _receiver })
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Stopped.
            }
        }

        _messages.Writer.TryComplete();
        _stopping.Dispose();
    }

    [SuppressMessage("Design", "CA1031", Justification = "A message of an unexpected shape is skipped, not the end of the channel.")]
    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (await _cdp.ReceiveAsync(_stopping.Token).ConfigureAwait(false) is { } text)
            {
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(text) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (message is null)
                    continue;
                if (Number(message["id"]) is { } id)
                {
                    if (_pending.TryRemove(id, out var waiting))
                        waiting.TrySetResult(message);
                    continue;
                }

                if (Text(message["method"]) is { } method)
                    OnEvent(method, message["params"] as JsonObject ?? [], Text(message["sessionId"]));
            }
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested)
        {
            // The connection broke: every waiter fails with the cause.
            Fault(ex);
        }
        catch (Exception)
        {
            // Stopped.
        }
        finally
        {
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var waiting))
                    waiting.TrySetException(new BiDiException(BiDiException.ConnectionClosed, "Obscura closed its DevTools channel."));
            }

            _commands.Writer.TryComplete();
            _messages.Writer.TryComplete();
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "One command that fails is answered with an error, not the end of the channel; a channel that broke faults the transport.")]
    private async Task PumpAsync()
    {
        try
        {
            await foreach (var message in _commands.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                JsonObject? command;
                try
                {
                    command = JsonNode.Parse(message) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (command?["id"] is not JsonValue id || Text(command["method"]) is not { } method)
                    continue;

                if (await AnswerAsync(id, method, command["params"] as JsonObject ?? []).ConfigureAwait(false) is { } answer)
                    _messages.Writer.TryWrite(answer.ToJsonString());
            }
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested)
        {
            Fault(ex);
        }
        catch (Exception)
        {
            // Stopped.
        }
    }

    /// <summary>
    /// The answer to one command: its result, or the error Obscura or the translation raised. An error no
    /// command expects is that command's <c>unknown error</c>, and the next command is served; a channel
    /// that broke faults the whole transport and answers nothing (<c>null</c>).
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification = "Whatever one command raises is its answer: the pump serves the next one.")]
    private async Task<JsonObject?> AnswerAsync(JsonValue id, string method, JsonObject parameters)
    {
        var answer = new JsonObject { ["id"] = id.DeepClone() };
        try
        {
            answer["result"] = await RunAsync(method, parameters, _stopping.Token).ConfigureAwait(false);
            answer["type"] = "success";
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsChannelFault(ex))
        {
            Fault(ex);
            return null;
        }
        catch (Exception ex)
        {
            answer["type"] = "error";
            answer["error"] = ex switch
            {
                BiDiException refused => refused.Code,
                ArgumentException => "invalid argument",
                OperationCanceledException or TimeoutException => BiDiException.Timeout,
                _ => "unknown error",
            };
            if (ex is BiDiException or CdpException or ArgumentException or OperationCanceledException or TimeoutException)
            {
                answer["message"] = ex is BiDiException bidi && bidi.Message.StartsWith(bidi.Code + ": ", StringComparison.Ordinal)
                    ? bidi.Message[(bidi.Code.Length + 2)..]
                    : ex.Message;
            }
            else
            {
                // A failure of the translation itself: its message may quote what the page answered, so only its kind is said.
                if (_logger is not null)
                    LogCommandFailed(_logger, method, ex.GetType().Name);
                answer["message"] = $"The obscura engine could not serve '{method}' ({ex.GetType().Name}).";
            }
        }

        return answer;
    }

    /// <summary>Whether <paramref name="ex"/> says the DevTools channel itself is gone, rather than that one command failed.</summary>
    private static bool IsChannelFault(Exception ex) =>
        ex is WebSocketException or ObjectDisposedException or IOException or ChannelClosedException;

    /// <summary>
    /// The DevTools channel broke: every waiter - the commands Obscura holds, the session reading the
    /// transport - fails at once with <paramref name="cause"/>, which is logged once.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification = "A transport disposed meanwhile has stopped already.")]
    private void Fault(Exception cause)
    {
        if (Interlocked.Exchange(ref _faulted, 1) != 0)
            return;

        if (_logger is not null)
            LogChannelFault(_logger, cause.GetType().Name, cause);
        var failure = new BiDiException(BiDiException.ConnectionClosed, $"the channel to Obscura broke ({cause.GetType().Name}).", cause);
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var waiting))
                waiting.TrySetException(failure);
        }

        _commands.Writer.TryComplete();
        _messages.Writer.TryComplete(failure);
        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile.
        }
    }

    private async Task<JsonObject> RunAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "session.new":
                return new JsonObject { ["sessionId"] = "obscura", ["capabilities"] = new JsonObject() };
            case "session.subscribe" or "session.unsubscribe" or "browsingContext.handleUserPrompt":
                // The dialogs were answered in the page as they opened: there is nothing left to answer.
                return [];
            case "browser.close":
                // Obscura answers and keeps serving: its process is ended by the host.
                await CallAsync("Browser.close", [], null, cancellationToken).ConfigureAwait(false);
                return [];
            case "browsingContext.getTree":
                return await TreeAsync(Text(parameters["root"]), cancellationToken).ConfigureAwait(false);
            case "browsingContext.create":
                return new JsonObject { ["context"] = await OpenTabAsync(cancellationToken).ConfigureAwait(false) };
        }

        var context = Text(parameters["context"]) ?? Text(parameters["target"]?["context"])
            ?? throw new BiDiException("invalid argument", $"'{method}' names no tab.");
        var session = SessionOf(context);
        switch (method)
        {
            case "browsingContext.activate":
                await CallAsync("Target.activateTarget", new JsonObject { ["targetId"] = context }, null, cancellationToken).ConfigureAwait(false);
                return [];
            case "browsingContext.close":
                await CallAsync("Target.closeTarget", new JsonObject { ["targetId"] = context }, null, cancellationToken).ConfigureAwait(false);
                Forget(context);
                return [];
            case "browsingContext.navigate":
                return await NavigateAsync(context, session, Text(parameters["url"]) ?? string.Empty, cancellationToken).ConfigureAwait(false);
            case "browsingContext.traverseHistory":
                await TraverseAsync(context, session, Number(parameters["delta"]) ?? -1, cancellationToken).ConfigureAwait(false);
                return [];
            case "browsingContext.captureScreenshot":
                return await CaptureAsync(session, cancellationToken).ConfigureAwait(false);
            case "script.evaluate":
                return await ScriptAsync(context, session, ObscuraScripts.Evaluate(
                    Text(parameters["expression"]) ?? string.Empty, Flag(parameters["awaitPromise"]), Depth(parameters)), cancellationToken).ConfigureAwait(false);
            case "script.callFunction":
                return await ScriptAsync(context, session, ObscuraScripts.CallFunction(
                    Text(parameters["functionDeclaration"]) ?? string.Empty, parameters["arguments"] as JsonArray ?? [],
                    Flag(parameters["awaitPromise"]), Depth(parameters)), cancellationToken).ConfigureAwait(false);
            case "input.performActions":
                await PerformAsync(session, parameters["actions"] as JsonArray ?? [], cancellationToken).ConfigureAwait(false);
                await LookForDialogsAsync(context, session, cancellationToken).ConfigureAwait(false);
                return [];
            case "input.releaseActions":
                await ReleaseAsync(session, cancellationToken).ConfigureAwait(false);
                return [];
            default:
                throw new BiDiException("unknown command", $"'{method}' is not served by the obscura engine.");
        }
    }

    /// <summary>Opens a tab, attaches to it and makes its pages note their dialogs; returns its context.</summary>
    private async Task<string> OpenTabAsync(CancellationToken cancellationToken)
    {
        var created = await CallAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, null, cancellationToken).ConfigureAwait(false);
        var context = Text(created["targetId"]) ?? throw new BiDiException("unknown error", "Obscura opened a tab without an id.");
        var attached = await CallAsync("Target.attachToTarget", new JsonObject { ["targetId"] = context, ["flatten"] = true }, null, cancellationToken)
            .ConfigureAwait(false);
        var session = Text(attached["sessionId"]) ?? throw new BiDiException("unknown error", "Obscura attached to a tab without a session.");
        lock (_sync)
        {
            _contexts.Add(context);
            _sessionOf[context] = session;
            _contextOf[session] = context;
        }

        await CallAsync("Page.enable", [], session, cancellationToken).ConfigureAwait(false);
        await CallAsync("Page.setLifecycleEventsEnabled", new JsonObject { ["enabled"] = true }, session, cancellationToken).ConfigureAwait(false);
        await CallAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = ObscuraScripts.DialogScript }, session, cancellationToken)
            .ConfigureAwait(false);

        // The blank page is there already: it notes its dialogs as well.
        await CallAsync("Runtime.evaluate", new JsonObject { ["expression"] = ObscuraScripts.DialogScript }, session, cancellationToken).ConfigureAwait(false);
        return context;
    }

    private async Task<JsonObject> TreeAsync(string? root, CancellationToken cancellationToken)
    {
        List<string> contexts;
        lock (_sync)
            contexts = [.. _contexts];
        if (root is not null && !contexts.Contains(root))
            throw new BiDiException(BiDiException.NoSuchFrame, $"No tab '{root}'.");

        var targets = await CallAsync("Target.getTargets", [], null, cancellationToken).ConfigureAwait(false);
        var urls = (targets["targetInfos"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(info => Text(info["targetId"]) is not null)
            .GroupBy(info => Text(info["targetId"])!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Text(group.First()["url"]) ?? string.Empty, StringComparer.Ordinal);
        var tree = new JsonArray();
        foreach (var context in root is null ? contexts : [root])
        {
            tree.Add(new JsonObject
            {
                ["context"] = context,
                ["url"] = urls.GetValueOrDefault(context, "about:blank"),
                ["parent"] = null,
                ["children"] = new JsonArray(),
            });
        }

        return new JsonObject { ["contexts"] = tree };
    }

    private async Task<JsonObject> NavigateAsync(string context, string session, string url, CancellationToken cancellationToken)
    {
        // Obscura answers once the page has loaded.
        var answer = await CallAsync("Page.navigate", new JsonObject { ["url"] = url }, session, cancellationToken).ConfigureAwait(false);
        if (Text(answer["errorText"]) is { Length: > 0 } failed)
            throw new BiDiException("unknown error", failed);
        await LookForDialogsAsync(context, session, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["navigation"] = Text(answer["loaderId"]), ["url"] = url };
    }

    private async Task TraverseAsync(string context, string session, long delta, CancellationToken cancellationToken)
    {
        // Obscura has no Page.goBack: the entry is picked from the history and loaded.
        var history = await CallAsync("Page.getNavigationHistory", [], session, cancellationToken).ConfigureAwait(false);
        var entries = history["entries"] as JsonArray ?? [];
        var index = (Number(history["currentIndex"]) ?? entries.Count - 1) + delta;
        if (index < 0 || index >= entries.Count || Number(entries[(int)index]?["id"]) is not { } entry)
            throw new BiDiException("no such history entry", "The tab has no page that far in its history.");
        await CallAsync("Page.navigateToHistoryEntry", new JsonObject { ["entryId"] = entry }, session, cancellationToken).ConfigureAwait(false);
        await LookForDialogsAsync(context, session, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> CaptureAsync(string session, CancellationToken cancellationToken)
    {
        JsonObject shot;
        try
        {
            shot = await CallAsync("Page.captureScreenshot", new JsonObject { ["format"] = "png" }, session, cancellationToken).ConfigureAwait(false);
        }
        catch (CdpException ex) when (ex.Message.Contains(NoRenderSignal, StringComparison.OrdinalIgnoreCase))
        {
            throw new BiDiException("unsupported operation", NoRenderRefusal, ex);
        }

        return new JsonObject { ["data"] = Text(shot["data"]) ?? string.Empty };
    }

    /// <summary>Runs a script of <see cref="ObscuraScripts"/> and answers as <c>script.evaluate</c> does.</summary>
    private async Task<JsonObject> ScriptAsync(string context, string session, string expression, CancellationToken cancellationToken)
    {
        var answer = await CallAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = expression,
            ["awaitPromise"] = true,
            ["returnByValue"] = true,
        }, session, cancellationToken).ConfigureAwait(false);
        if (answer["exceptionDetails"] is JsonObject details)
        {
            var text = Describe(details);
            if (text.Contains(ObscuraScripts.NoSuchNodeMarker, StringComparison.Ordinal))
                throw new BiDiException(BiDiException.NoSuchNode, "The node is no longer in the page.");
            return new JsonObject
            {
                ["type"] = "exception",
                ["exceptionDetails"] = new JsonObject { ["text"] = text },
                ["realm"] = context,
            };
        }

        var outcome = Text(answer["result"]?["value"]) is { } json ? JsonNode.Parse(json) as JsonObject : null;
        Announce(context, Text(outcome?["d"]));
        return new JsonObject
        {
            ["type"] = "success",
            ["result"] = (outcome?["v"] as JsonObject)?.DeepClone() ?? new JsonObject { ["type"] = "undefined" },
            ["realm"] = context,
        };
    }

    /// <summary>Raises the dialogs a page noted since it was last asked.</summary>
    [SuppressMessage("Design", "CA1031", Justification = "Best effort: a page that is being replaced has no dialog to tell.")]
    private async Task LookForDialogsAsync(string context, string session, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await CallAsync("Runtime.evaluate", new JsonObject
            {
                ["expression"] = ObscuraScripts.DrainDialogs,
                ["returnByValue"] = true,
            }, session, cancellationToken).ConfigureAwait(false);
            Announce(context, Text(answer["result"]?["value"]));
        }
        catch (Exception ex) when (ex is CdpException or BiDiException { Code: not BiDiException.ConnectionClosed })
        {
            // Nothing to tell.
        }
    }

    /// <summary>
    /// Raises the dialogs of <paramref name="record"/>, the JSON text <c>[[type, message], ...]</c> the page
    /// gave back. A page script could have written it: it is read as untrusted text - bounded in size, in
    /// count and in message length, its type one of the three dialogs - and a record that does not parse says nothing.
    /// </summary>
    private void Announce(string context, string? record)
    {
        if (record is null || record.Length > MaxDialogRecordLength)
            return;
        JsonArray? dialogs;
        try
        {
            dialogs = JsonNode.Parse(record) as JsonArray;
        }
        catch (JsonException)
        {
            return;
        }

        foreach (var dialog in (dialogs ?? []).OfType<JsonArray>().Take(MaxDialogsPerRead))
        {
            var type = Text(dialog.ElementAtOrDefault(0)) switch
            {
                "confirm" => "confirm",
                "prompt" => "prompt",
                _ => "alert",
            };
            var message = Text(dialog.ElementAtOrDefault(1)) ?? string.Empty;
            Raise("browsingContext.userPromptOpened", new JsonObject
            {
                ["context"] = context,
                ["type"] = type,
                ["message"] = message.Length > MaxDialogMessageLength ? message[..MaxDialogMessageLength] : message,
                ["handler"] = "dismiss",
            });
        }
    }

    private async Task PerformAsync(string session, JsonArray sources, CancellationToken cancellationToken)
    {
        foreach (var source in sources.OfType<JsonObject>())
        {
            var kind = Text(source["type"]);
            foreach (var action in (source["actions"] as JsonArray ?? []).OfType<JsonObject>())
            {
                switch (kind, Text(action["type"]))
                {
                    case ("pointer", "pointerMove"):
                        await MoveAsync(session, action, cancellationToken).ConfigureAwait(false);
                        break;
                    case ("pointer", "pointerDown"):
                        _buttonHeld = Button(action);
                        await MouseAsync(session, "mousePressed", _buttonHeld, cancellationToken).ConfigureAwait(false);
                        break;
                    case ("pointer", "pointerUp"):
                        await MouseAsync(session, "mouseReleased", Button(action), cancellationToken).ConfigureAwait(false);
                        _buttonHeld = null;
                        break;
                    case ("key", "keyDown"):
                        await KeyDownAsync(session, Text(action["value"]) ?? string.Empty, cancellationToken).ConfigureAwait(false);
                        break;
                    case ("key", "keyUp"):
                        await KeyUpAsync(session, Text(action["value"]) ?? string.Empty, cancellationToken).ConfigureAwait(false);
                        break;
                    case (_, "pause"):
                        break;
                    default:
                        throw new BiDiException("invalid argument", $"The action '{Text(action["type"])}' of a '{kind}' source is not served by the obscura engine.");
                }
            }
        }
    }

    private async Task MoveAsync(string session, JsonObject action, CancellationToken cancellationToken)
    {
        double x = Real(action["x"]), y = Real(action["y"]);
        var origin = action["origin"];
        if (origin is JsonObject { } element && Text(element["element"]?["sharedId"]) is { } sharedId)
        {
            // The pointer goes to the middle of the element, as BiDi says, offset by x and y.
            var answer = await CallAsync("Runtime.evaluate", new JsonObject
            {
                ["expression"] = ObscuraScripts.Center(sharedId),
                ["returnByValue"] = true,
            }, session, cancellationToken).ConfigureAwait(false);
            if (answer["exceptionDetails"] is JsonObject details)
            {
                throw Describe(details).Contains(ObscuraScripts.NoSuchNodeMarker, StringComparison.Ordinal)
                    ? new BiDiException(BiDiException.NoSuchNode, "The node is no longer in the page.")
                    : new BiDiException("unknown error", Describe(details));
            }

            var center = Text(answer["result"]?["value"]) is { } json ? JsonNode.Parse(json)?["v"] : null;
            if (center?["value"] is not JsonArray { Count: 2 } point)
                throw new BiDiException("move target out of bounds", "The element has no point the pointer can reach.");
            x += Real(point[0]?["value"]);
            y += Real(point[1]?["value"]);
        }
        else if (Text(origin) == "pointer")
        {
            x += _x;
            y += _y;
        }

        (_x, _y) = (x, y);
        await MouseAsync(session, "mouseMoved", _buttonHeld, cancellationToken).ConfigureAwait(false);
    }

    private Task<JsonObject> MouseAsync(string session, string type, string? button, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject { ["type"] = type, ["x"] = _x, ["y"] = _y, ["modifiers"] = _modifiers };
        if (button is not null)
        {
            parameters["button"] = button;
            parameters["clickCount"] = 1;
        }

        return CallAsync("Input.dispatchMouseEvent", parameters, session, cancellationToken);
    }

    private async Task KeyDownAsync(string session, string value, CancellationToken cancellationToken)
    {
        var (key, code, keyCode, text) = Key(value);
        _modifiers |= Modifier(value);
        _keysHeld.Add((key, code, keyCode));

        // A chord with Control, Alt or Meta is a command, not text.
        if ((_modifiers & (Control | Alt | Meta)) != 0 && Modifier(value) == 0)
            text = null;
        var parameters = new JsonObject
        {
            ["type"] = text is null ? "rawKeyDown" : "keyDown",
            ["key"] = key,
            ["code"] = code,
            ["windowsVirtualKeyCode"] = keyCode,
            ["modifiers"] = _modifiers,
        };
        if (text is not null)
        {
            parameters["text"] = text;
            parameters["unmodifiedText"] = text;
        }

        await CallAsync("Input.dispatchKeyEvent", parameters, session, cancellationToken).ConfigureAwait(false);
    }

    private async Task KeyUpAsync(string session, string value, CancellationToken cancellationToken)
    {
        var (key, code, keyCode, _) = Key(value);
        _modifiers &= ~Modifier(value);
        var held = _keysHeld.FindIndex(entry => entry.Key == key);
        if (held >= 0)
            _keysHeld.RemoveAt(held);
        await CallAsync("Input.dispatchKeyEvent", new JsonObject
        {
            ["type"] = "keyUp",
            ["key"] = key,
            ["code"] = code,
            ["windowsVirtualKeyCode"] = keyCode,
            ["modifiers"] = _modifiers,
        }, session, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReleaseAsync(string session, CancellationToken cancellationToken)
    {
        if (_buttonHeld is { } button)
        {
            await MouseAsync(session, "mouseReleased", button, cancellationToken).ConfigureAwait(false);
            _buttonHeld = null;
        }

        for (var i = _keysHeld.Count - 1; i >= 0; i--)
        {
            var (key, code, keyCode) = _keysHeld[i];
            await CallAsync("Input.dispatchKeyEvent", new JsonObject
            {
                ["type"] = "keyUp",
                ["key"] = key,
                ["code"] = code,
                ["windowsVirtualKeyCode"] = keyCode,
            }, session, cancellationToken).ConfigureAwait(false);
        }

        _keysHeld.Clear();
        _modifiers = 0;
    }

    /// <summary>Runs on the receive loop: Obscura's events, as BiDi names them.</summary>
    private void OnEvent(string method, JsonObject parameters, string? session)
    {
        string? context;
        lock (_sync)
            context = session is not null ? _contextOf.GetValueOrDefault(session) : null;

        switch (method)
        {
            case "Target.targetDestroyed" or "Target.detachedFromTarget":
                if (Text(parameters["targetId"]) is { } gone && Forget(gone))
                    Raise("browsingContext.contextDestroyed", new JsonObject { ["context"] = gone });
                return;
        }

        // The events of the tab's main frame: its id is the target's.
        if (context is null || (Text(parameters["frameId"]) is { } frame && frame != context))
            return;

        switch (method)
        {
            case "Page.lifecycleEvent" when Text(parameters["name"]) == "init":
                var started = Text(parameters["loaderId"]) ?? string.Empty;
                lock (_sync)
                    _loading[context] = started;
                Raise("browsingContext.navigationStarted", new JsonObject { ["context"] = context, ["navigation"] = started });
                break;
            case "Page.lifecycleEvent" when Text(parameters["name"]) == "load":
                var loaded = Text(parameters["loaderId"]);
                lock (_sync)
                    _loading.Remove(context);
                Raise("browsingContext.load", new JsonObject { ["context"] = context, ["navigation"] = loaded });
                break;
            case "Page.frameStoppedLoading":
                string? failed;
                lock (_sync)
                    failed = _loading.Remove(context, out var loader) ? loader : null;
                if (failed is not null)
                    Raise("browsingContext.navigationFailed", new JsonObject { ["context"] = context, ["navigation"] = failed });
                break;
            case "Page.navigatedWithinDocument":
                Raise("browsingContext.fragmentNavigated", new JsonObject { ["context"] = context, ["url"] = Text(parameters["url"]) });
                break;
        }
    }

    /// <summary>Drops a tab that is gone; <c>false</c> when it was gone already.</summary>
    private bool Forget(string context)
    {
        lock (_sync)
        {
            if (!_contexts.Remove(context))
                return false;
            if (_sessionOf.Remove(context, out var session))
                _contextOf.Remove(session);
            _loading.Remove(context);
            return true;
        }
    }

    private string SessionOf(string context)
    {
        lock (_sync)
        {
            return _sessionOf.TryGetValue(context, out var session)
                ? session
                : throw new BiDiException(BiDiException.NoSuchFrame, $"No tab '{context}'.");
        }
    }

    private void Raise(string method, JsonObject parameters) => _messages.Writer.TryWrite(
        new JsonObject { ["type"] = "event", ["method"] = method, ["params"] = parameters }.ToJsonString());

    /// <summary>One DevTools command, waited for under the transport's limit.</summary>
    private async Task<JsonObject> CallAsync(string method, JsonObject parameters, string? session, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _lastId);
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiting;
        var command = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
        if (session is not null)
            command["sessionId"] = session;
        try
        {
            await _cdp.SendAsync(command.ToJsonString(), cancellationToken).ConfigureAwait(false);
            var answer = await waiting.Task.WaitAsync(_limit, cancellationToken).ConfigureAwait(false);
            return answer["error"] is JsonObject error
                ? throw new CdpException(method, Text(error["message"]) ?? "refused")
                : answer["result"] as JsonObject ?? [];
        }
        catch (TimeoutException ex)
        {
            throw new BiDiException(BiDiException.Timeout, $"Obscura did not answer '{method}' within {_limit.TotalSeconds:0} s.", ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>The DevTools key of a WebDriver key value: its name, code, Windows key code and the text it types.</summary>
    internal static (string Key, string Code, int KeyCode, string? Text) Key(string value) => value switch
    {
        "" => ("Backspace", "Backspace", 8, null),
        "" => ("Tab", "Tab", 9, null),
        "" or "" => ("Enter", "Enter", 13, "\r"),
        "" => ("Shift", "ShiftLeft", 16, null),
        "" => ("Control", "ControlLeft", 17, null),
        "" => ("Alt", "AltLeft", 18, null),
        "" => ("Escape", "Escape", 27, null),
        "" or " " => (" ", "Space", 32, " "),
        "" => ("PageUp", "PageUp", 33, null),
        "" => ("PageDown", "PageDown", 34, null),
        "" => ("End", "End", 35, null),
        "" => ("Home", "Home", 36, null),
        "" => ("ArrowLeft", "ArrowLeft", 37, null),
        "" => ("ArrowUp", "ArrowUp", 38, null),
        "" => ("ArrowRight", "ArrowRight", 39, null),
        "" => ("ArrowDown", "ArrowDown", 40, null),
        "" => ("Insert", "Insert", 45, null),
        "" => ("Delete", "Delete", 46, null),
        "" => ("Meta", "MetaLeft", 91, null),
        _ when value.Length == 1 && value[0] >= '' && value[0] <= '' => FunctionKey(value[0] - ''),
        _ => (value, Code(value), KeyCodeOf(value), value),
    };

    private static (string, string, int, string?) FunctionKey(int number)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"F{number}");
        return (name, name, 111 + number, null);
    }

    private static string Code(string value) => value.Length == 1 && char.IsAsciiLetter(value[0])
        ? "Key" + char.ToUpperInvariant(value[0])
        : value.Length == 1 && char.IsAsciiDigit(value[0]) ? "Digit" + value : string.Empty;

    private static int KeyCodeOf(string value) => value.Length == 1 && char.IsAsciiLetterOrDigit(value[0]) ? char.ToUpperInvariant(value[0]) : 0;

    private static int Modifier(string value) => value switch
    {
        "" => Shift,
        "" => Control,
        "" => Alt,
        "" => Meta,
        _ => 0,
    };

    private static string Button(JsonObject action) => Number(action["button"]) switch
    {
        1 => "middle",
        2 => "right",
        _ => "left",
    };

    private static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static int Depth(JsonObject parameters) =>
        Number(parameters["serializationOptions"]?["maxObjectDepth"]) is { } depth and >= 0 ? (int)Math.Min(depth, 32) : 4;

    private static string Describe(JsonObject details)
    {
        var text = Text(details["exception"]?["description"]) ?? Text(details["text"]) ?? "unknown error";
        var stack = text.IndexOf("\n    at ", StringComparison.Ordinal);
        return stack > 0 ? text[..stack] : text;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double Real(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var real) ? real : 0;

    private static long? Number(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<long>(out var whole))
            return whole;
        return value.TryGetValue<double>(out var real) && Math.Abs(real % 1) < double.Epsilon ? (long)real : null;
    }

    [SuppressMessage("Design", "CA1032", Justification = "Never leaves the transport, and always carries the method refused.")]
    [SuppressMessage("Design", "CA1064", Justification = "Never leaves the transport.")]
    [SuppressMessage("Critical Code Smell", "S3871:Exception types should be \"public\"", Justification = "Never leaves the transport: every catch is inside this class.")]
    private sealed class CdpException(string method, string message) : Exception($"Obscura refused '{method}': {message}");

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The channel to Obscura broke ({Kind}): every command waiting on it fails, and the browser is given up.")]
    private static partial void LogChannelFault(ILogger logger, string kind, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The obscura engine could not serve '{Method}' ({Kind}): the command was answered with an error.")]
    private static partial void LogCommandFailed(ILogger logger, string method, string kind);
}
