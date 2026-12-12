using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.Timing;
using Orkeon.Tools.Web.Firefox.BiDi;
using Orkeon.Tools.Web.Obscura;
using Orkeon.Tools.Web.Tests.Doubles;

namespace Orkeon.Tools.Web.Tests.Obscura;

public sealed class ObscuraTransportTests : IAsyncDisposable
{
    private const string Enter = "";
    private const string NumpadEnter = "";
    private const string Control = "";
    private const string Shift = "";

    private readonly FakeCdpPeer _peer = new();
    private readonly List<JsonObject> _events = [];
    private ObscuraTransport? _transport;
    private int _id;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_transport is not null)
            await _transport.DisposeAsync();
        await _peer.DisposeAsync();
    }

    [Fact]
    public async Task Should_OpenATabAndNoteItsDialogs_When_Started()
    {
        await StartAsync();

        Assert.Equal(
            ["Target.createTarget", "Target.attachToTarget", "Page.enable", "Page.setLifecycleEventsEnabled", "Page.addScriptToEvaluateOnNewDocument", "Runtime.evaluate"],
            _peer.Methods);
        Assert.Equal("about:blank", _peer.Of("Target.createTarget")[0].Params["url"]!.GetValue<string>());
        var attach = _peer.Of("Target.attachToTarget")[0].Params;
        Assert.Equal("page-1", attach["targetId"]!.GetValue<string>());
        Assert.True(attach["flatten"]!.GetValue<bool>());
        Assert.All(_peer.Commands.Skip(2), command => Assert.Equal("s1", command.SessionId));
        Assert.Equal(ObscuraScripts.DialogScript, _peer.Of("Page.addScriptToEvaluateOnNewDocument")[0].Params["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_DisposeTheChannel_When_StartingFails()
    {
        _peer.Handlers["Target.createTarget"] = _ => throw new FakeCdpError("no tab");

        await Assert.ThrowsAnyAsync<Exception>(() => ObscuraTransport.StartAsync(_peer, Minute, Ct));

        Assert.True(_peer.Disposed);
    }

    [Fact]
    public async Task Should_AnswerWithoutADevToolsCall_When_ASessionIsCreatedOrSubscribed()
    {
        await StartAsync();
        var before = _peer.Commands.Count;

        var created = await SendAsync("session.new", new JsonObject { ["capabilities"] = new JsonObject() });
        var subscribed = await SendAsync("session.subscribe", new JsonObject { ["events"] = new JsonArray("browsingContext") });
        var prompt = await SendAsync("browsingContext.handleUserPrompt", new JsonObject { ["context"] = "page-1", ["accept"] = false });

        Assert.Equal("success", created["type"]!.GetValue<string>());
        Assert.Equal("obscura", created["result"]!["sessionId"]!.GetValue<string>());
        Assert.Equal("success", subscribed["type"]!.GetValue<string>());
        Assert.Equal("success", prompt["type"]!.GetValue<string>());
        Assert.Equal(before, _peer.Commands.Count);
    }

    [Fact]
    public async Task Should_ListTheTabsWithTheirUrl()
    {
        await StartAsync();
        _peer.Handlers["Target.getTargets"] = _ => Json("""{"targetInfos":[{"targetId":"page-1","url":"http://a/"},{"targetId":"other","url":"http://b/"}]}""");

        var answer = await SendAsync("browsingContext.getTree", new JsonObject());

        Assert.Single(_peer.Of("Target.getTargets"));
        var tab = Assert.Single(answer["result"]!["contexts"]!.AsArray());
        Assert.Equal("page-1", tab!["context"]!.GetValue<string>());
        Assert.Equal("http://a/", tab["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerNoSuchFrame_When_TheTreeRootIsNotATab()
    {
        await StartAsync();

        var answer = await SendAsync("browsingContext.getTree", new JsonObject { ["root"] = "elsewhere" });

        AssertError(answer, "no such frame");
    }

    [Fact]
    public async Task Should_OpenAndAttachATab_When_AContextIsCreated()
    {
        await StartAsync();

        var answer = await SendAsync("browsingContext.create", new JsonObject { ["type"] = "tab" });

        Assert.Equal("page-2", answer["result"]!["context"]!.GetValue<string>());
        Assert.Equal(2, _peer.Of("Target.createTarget").Count);
        Assert.Equal("page-2", _peer.Of("Target.attachToTarget")[1].Params["targetId"]!.GetValue<string>());
        Assert.Equal("s2", _peer.Of("Page.enable")[1].SessionId);
    }

    [Fact]
    public async Task Should_ActivateTheTarget()
    {
        await StartAsync();

        var answer = await SendAsync("browsingContext.activate", new JsonObject { ["context"] = "page-1" });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        Assert.Equal("page-1", _peer.Of("Target.activateTarget")[0].Params["targetId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_CloseTheTargetAndForgetIt()
    {
        await StartAsync();

        var closed = await SendAsync("browsingContext.close", new JsonObject { ["context"] = "page-1" });
        var again = await SendAsync("browsingContext.navigate", new JsonObject { ["context"] = "page-1", ["url"] = "http://a/" });

        Assert.Equal("success", closed["type"]!.GetValue<string>());
        Assert.Equal("page-1", _peer.Of("Target.closeTarget")[0].Params["targetId"]!.GetValue<string>());
        AssertError(again, "no such frame");
        Assert.Empty(_peer.Of("Page.navigate"));
    }

    [Fact]
    public async Task Should_AskTheBrowserToClose()
    {
        await StartAsync();

        var answer = await SendAsync("browser.close", new JsonObject());

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        var close = Assert.Single(_peer.Of("Browser.close"));
        Assert.Null(close.SessionId);
    }

    [Fact]
    public async Task Should_NavigateTheTabOnItsSession()
    {
        await StartAsync();
        _peer.Handlers["Page.navigate"] = _ => Json("""{"frameId":"page-1","loaderId":"L1"}""");

        var answer = await SendAsync("browsingContext.navigate", new JsonObject { ["context"] = "page-1", ["url"] = "http://a/", ["wait"] = "complete" });

        var navigate = Assert.Single(_peer.Of("Page.navigate"));
        Assert.Equal("http://a/", navigate.Params["url"]!.GetValue<string>());
        Assert.Equal("s1", navigate.SessionId);
        Assert.Equal("L1", answer["result"]!["navigation"]!.GetValue<string>());
        Assert.Equal("http://a/", answer["result"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerAnError_When_TheNavigationFailsOnThePage()
    {
        await StartAsync();
        _peer.Handlers["Page.navigate"] = _ => Json("""{"errorText":"net::ERR_NAME_NOT_RESOLVED"}""");

        var answer = await SendAsync("browsingContext.navigate", new JsonObject { ["context"] = "page-1", ["url"] = "http://nowhere/" });

        AssertError(answer, "unknown error");
        Assert.Equal("net::ERR_NAME_NOT_RESOLVED", answer["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerAnError_When_ObscuraRefusesTheNavigation()
    {
        await StartAsync();
        _peer.Handlers["Page.navigate"] = _ => throw new FakeCdpError("blocked address");

        var answer = await SendAsync("browsingContext.navigate", new JsonObject { ["context"] = "page-1", ["url"] = "http://127.0.0.1/" });

        AssertError(answer, "unknown error");
        Assert.Contains("Page.navigate", answer["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("blocked address", answer["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_LoadThePreviousEntry_When_TheHistoryMovesBack()
    {
        await StartAsync();
        _peer.Handlers["Page.getNavigationHistory"] = _ => Json("""{"currentIndex":1,"entries":[{"id":10},{"id":11}]}""");

        var answer = await SendAsync("browsingContext.traverseHistory", new JsonObject { ["context"] = "page-1", ["delta"] = -1 });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        var load = Assert.Single(_peer.Of("Page.navigateToHistoryEntry"));
        Assert.Equal(10, load.Params["entryId"]!.GetValue<int>());
        Assert.Equal("s1", load.SessionId);
    }

    [Fact]
    public async Task Should_AnswerNoSuchHistoryEntry_When_TheTabIsAtTheStartOfItsHistory()
    {
        await StartAsync();
        _peer.Handlers["Page.getNavigationHistory"] = _ => Json("""{"currentIndex":0,"entries":[{"id":10},{"id":11}]}""");

        var answer = await SendAsync("browsingContext.traverseHistory", new JsonObject { ["context"] = "page-1", ["delta"] = -1 });

        AssertError(answer, "no such history entry");
        Assert.Empty(_peer.Of("Page.navigateToHistoryEntry"));
    }

    [Fact]
    public async Task Should_EvaluateInThePage_AndAnswerTheValueTheScriptSerialized()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated("""{"v":{"type":"number","value":2},"d":"[]"}""");

        var answer = await SendAsync("script.evaluate", new JsonObject
        {
            ["expression"] = "document.title",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["awaitPromise"] = true,
        });

        var sent = _peer.Of("Runtime.evaluate")[^1];
        Assert.Equal("s1", sent.SessionId);
        Assert.True(sent.Params["awaitPromise"]!.GetValue<bool>());
        Assert.True(sent.Params["returnByValue"]!.GetValue<bool>());
        Assert.Contains("document.title", sent.Params["expression"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("success", answer["result"]!["type"]!.GetValue<string>());
        Assert.Equal("number", answer["result"]!["result"]!["type"]!.GetValue<string>());
        Assert.Equal(2, answer["result"]!["result"]!["value"]!.GetValue<int>());
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Should_CallAFunctionInThePage_AndRaiseTheDialogsItNoted()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated("""{"v":{"type":"string","value":"x"},"d":"[[\"alert\",\"hello\"],[\"confirm\",\"sure?\"]]"}""");

        var answer = await SendAsync("script.callFunction", new JsonObject
        {
            ["functionDeclaration"] = "(a) => a",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["arguments"] = new JsonArray(new JsonObject { ["type"] = "string", ["value"] = "x" }),
            ["awaitPromise"] = false,
        });

        var sent = _peer.Of("Runtime.evaluate")[^1];
        Assert.True(sent.Params["awaitPromise"]!.GetValue<bool>());
        Assert.True(sent.Params["returnByValue"]!.GetValue<bool>());
        Assert.Contains("(a) => a", sent.Params["expression"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("x", answer["result"]!["result"]!["value"]!.GetValue<string>());
        Assert.Equal(2, _events.Count);
        Assert.All(_events, e => Assert.Equal("browsingContext.userPromptOpened", e["method"]!.GetValue<string>()));
        Assert.Equal("page-1", _events[0]["params"]!["context"]!.GetValue<string>());
        Assert.Equal("alert", _events[0]["params"]!["type"]!.GetValue<string>());
        Assert.Equal("hello", _events[0]["params"]!["message"]!.GetValue<string>());
        Assert.Equal("confirm", _events[1]["params"]!["type"]!.GetValue<string>());
        Assert.Equal("sure?", _events[1]["params"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerUndefined_When_ThePageSaysNothing()
    {
        await StartAsync();

        var answer = await SendAsync("script.evaluate", new JsonObject { ["expression"] = "void 0", ["target"] = new JsonObject { ["context"] = "page-1" } });

        Assert.Equal("success", answer["result"]!["type"]!.GetValue<string>());
        Assert.Equal("undefined", answer["result"]!["result"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerAnException_When_TheScriptThrows()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Json("""{"exceptionDetails":{"text":"Uncaught","exception":{"description":"Error: boom\n    at <anonymous>:1:7"}}}""");

        var answer = await SendAsync("script.evaluate", new JsonObject { ["expression"] = "throw 1", ["target"] = new JsonObject { ["context"] = "page-1" } });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        Assert.Equal("exception", answer["result"]!["type"]!.GetValue<string>());
        Assert.Equal("Error: boom", answer["result"]!["exceptionDetails"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerNoSuchNode_When_TheScriptSaysTheNodeIsGone()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Json(
            new JsonObject { ["exceptionDetails"] = new JsonObject { ["exception"] = new JsonObject { ["description"] = "Error: " + ObscuraScripts.NoSuchNodeMarker } } }.ToJsonString());

        var answer = await SendAsync("script.callFunction", new JsonObject
        {
            ["functionDeclaration"] = "(n) => n.id",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["arguments"] = new JsonArray(new JsonObject { ["sharedId"] = "gone" }),
        });

        AssertError(answer, "no such node");
    }

    [Fact]
    public async Task Should_ClickTheCenterOfAnElement()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated("""{"v":{"type":"array","value":[{"type":"number","value":10},{"type":"number","value":20}]}}""");

        var answer = await SendAsync("input.performActions", new JsonObject
        {
            ["context"] = "page-1",
            ["actions"] = new JsonArray(new JsonObject
            {
                ["type"] = "pointer",
                ["id"] = "mouse",
                ["actions"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "pointerMove",
                        ["x"] = 2,
                        ["y"] = 3,
                        ["origin"] = new JsonObject { ["type"] = "element", ["element"] = new JsonObject { ["sharedId"] = "n1" } },
                    },
                    new JsonObject { ["type"] = "pointerDown", ["button"] = 0 },
                    new JsonObject { ["type"] = "pointerUp", ["button"] = 0 }),
            }),
        });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        var center = _peer.Of("Runtime.evaluate")[^2];
        Assert.Contains("n1", center.Params["expression"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(center.Params["returnByValue"]!.GetValue<bool>());
        var mouse = _peer.Of("Input.dispatchMouseEvent");
        Assert.Equal(["mouseMoved", "mousePressed", "mouseReleased"], mouse.Select(m => m.Params["type"]!.GetValue<string>()));
        Assert.All(mouse, m =>
        {
            Assert.Equal("s1", m.SessionId);
            Assert.Equal(12, m.Params["x"]!.GetValue<double>());
            Assert.Equal(23, m.Params["y"]!.GetValue<double>());
        });
        Assert.False(mouse[0].Params.ContainsKey("button"));
        Assert.Equal("left", mouse[1].Params["button"]!.GetValue<string>());
        Assert.Equal(1, mouse[1].Params["clickCount"]!.GetValue<int>());
        Assert.Equal("left", mouse[2].Params["button"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerMoveTargetOutOfBounds_When_TheElementHasNoCenter()
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated("""{"v":null}""");

        var answer = await SendAsync("input.performActions", new JsonObject
        {
            ["context"] = "page-1",
            ["actions"] = new JsonArray(new JsonObject
            {
                ["type"] = "pointer",
                ["id"] = "mouse",
                ["actions"] = new JsonArray(new JsonObject
                {
                    ["type"] = "pointerMove",
                    ["x"] = 0,
                    ["y"] = 0,
                    ["origin"] = new JsonObject { ["type"] = "element", ["element"] = new JsonObject { ["sharedId"] = "n1" } },
                }),
            }),
        });

        AssertError(answer, "move target out of bounds");
        Assert.Empty(_peer.Of("Input.dispatchMouseEvent"));
    }

    [Fact]
    public async Task Should_TypeACharacterAsText()
    {
        await StartAsync();

        await PressAsync("a");

        var keys = _peer.Of("Input.dispatchKeyEvent");
        Assert.Equal(["keyDown", "keyUp"], keys.Select(k => k.Params["type"]!.GetValue<string>()));
        Assert.Equal("s1", keys[0].SessionId);
        Assert.Equal("a", keys[0].Params["key"]!.GetValue<string>());
        Assert.Equal("KeyA", keys[0].Params["code"]!.GetValue<string>());
        Assert.Equal(65, keys[0].Params["windowsVirtualKeyCode"]!.GetValue<int>());
        Assert.Equal("a", keys[0].Params["text"]!.GetValue<string>());
        Assert.False(keys[1].Params.ContainsKey("text"));
    }

    [Theory]
    [InlineData(Enter)]
    [InlineData(NumpadEnter)]
    public async Task Should_TypeEnterAsACarriageReturn(string value)
    {
        await StartAsync();

        await PressAsync(value);

        var down = _peer.Of("Input.dispatchKeyEvent")[0].Params;
        Assert.Equal("keyDown", down["type"]!.GetValue<string>());
        Assert.Equal("Enter", down["key"]!.GetValue<string>());
        Assert.Equal("\r", down["text"]!.GetValue<string>());
        Assert.Equal(13, down["windowsVirtualKeyCode"]!.GetValue<int>());
    }

    [Fact]
    public async Task Should_SendACharacterWithoutText_When_ControlIsHeld()
    {
        await StartAsync();

        var answer = await SendAsync("input.performActions", new JsonObject
        {
            ["context"] = "page-1",
            ["actions"] = new JsonArray(KeySource(("keyDown", Control), ("keyDown", "a"), ("keyUp", "a"), ("keyUp", Control))),
        });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        var keys = _peer.Of("Input.dispatchKeyEvent").Select(k => k.Params).ToList();
        Assert.Equal("rawKeyDown", keys[0]["type"]!.GetValue<string>());
        Assert.Equal("Control", keys[0]["key"]!.GetValue<string>());
        Assert.Equal("rawKeyDown", keys[1]["type"]!.GetValue<string>());
        Assert.Equal("a", keys[1]["key"]!.GetValue<string>());
        Assert.False(keys[1].ContainsKey("text"));
        Assert.Equal(2, keys[1]["modifiers"]!.GetValue<int>());
        Assert.Equal(0, keys[3]["modifiers"]!.GetValue<int>());
    }

    [Fact]
    public async Task Should_ReleaseWhatIsHeld_When_ActionsAreReleased()
    {
        await StartAsync();
        await SendAsync("input.performActions", new JsonObject
        {
            ["context"] = "page-1",
            ["actions"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "pointer",
                    ["id"] = "mouse",
                    ["actions"] = new JsonArray(new JsonObject { ["type"] = "pointerDown", ["button"] = 2 }),
                },
                KeySource(("keyDown", Shift))),
        });
        var before = _peer.Commands.Count;

        var answer = await SendAsync("input.releaseActions", new JsonObject { ["context"] = "page-1" });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        var sent = _peer.Commands.Skip(before).ToList();
        Assert.Equal(["Input.dispatchMouseEvent", "Input.dispatchKeyEvent"], sent.Select(c => c.Method));
        Assert.Equal("mouseReleased", sent[0].Params["type"]!.GetValue<string>());
        Assert.Equal("right", sent[0].Params["button"]!.GetValue<string>());
        Assert.Equal("keyUp", sent[1].Params["type"]!.GetValue<string>());
        Assert.Equal("Shift", sent[1].Params["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_AnswerInvalidArgument_When_AnActionIsNotServed()
    {
        await StartAsync();

        var answer = await SendAsync("input.performActions", new JsonObject
        {
            ["context"] = "page-1",
            ["actions"] = new JsonArray(new JsonObject
            {
                ["type"] = "wheel",
                ["id"] = "w",
                ["actions"] = new JsonArray(new JsonObject { ["type"] = "scroll" }),
            }),
        });

        AssertError(answer, "invalid argument");
    }

    [Fact]
    public async Task Should_CapturePngScreenshot()
    {
        await StartAsync();
        _peer.Handlers["Page.captureScreenshot"] = _ => Json("""{"data":"iVBORw0KGgo="}""");

        var answer = await SendAsync("browsingContext.captureScreenshot", new JsonObject { ["context"] = "page-1" });

        var shot = Assert.Single(_peer.Of("Page.captureScreenshot"));
        Assert.Equal("png", shot.Params["format"]!.GetValue<string>());
        Assert.Equal("s1", shot.SessionId);
        Assert.Equal("iVBORw0KGgo=", answer["result"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_RefuseTheScreenshot_When_ObscuraIsANoRenderBuild()
    {
        await StartAsync();
        _peer.Handlers["Page.captureScreenshot"] = _ => throw new FakeCdpError("Page.captureScreenshot requires a build with the render feature");

        var answer = await SendAsync("browsingContext.captureScreenshot", new JsonObject { ["context"] = "page-1" });

        AssertError(answer, "unsupported operation");
        var message = answer["message"]!.GetValue<string>();
        Assert.Equal(ObscuraTransport.NoRenderRefusal, message);
        Assert.Contains("screenshot", message, StringComparison.Ordinal);
        Assert.Contains("no-render build", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_NotCallARefusalANoRenderBuild_When_TheScreenshotFailsForAnotherReason()
    {
        await StartAsync();
        _peer.Handlers["Page.captureScreenshot"] = _ => throw new FakeCdpError("the page crashed");

        var answer = await SendAsync("browsingContext.captureScreenshot", new JsonObject { ["context"] = "page-1" });

        AssertError(answer, "unknown error");
        Assert.DoesNotContain("no-render", answer["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_AnswerUnknownCommand_When_TheMethodIsNotServed()
    {
        await StartAsync();

        var answer = await SendAsync("network.addIntercept", new JsonObject { ["context"] = "page-1" });

        AssertError(answer, "unknown command");
        Assert.Contains("network.addIntercept", answer["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_AnswerNoSuchFrame_When_TheContextIsNotATab()
    {
        await StartAsync();
        var before = _peer.Commands.Count;

        var answer = await SendAsync("browsingContext.navigate", new JsonObject { ["context"] = "elsewhere", ["url"] = "http://a/" });

        AssertError(answer, "no such frame");
        Assert.Equal(before, _peer.Commands.Count);
    }

    [Fact]
    public async Task Should_AnswerInvalidArgument_When_ACommandNamesNoTab()
    {
        await StartAsync();

        var answer = await SendAsync("browsingContext.navigate", new JsonObject { ["url"] = "http://a/" });

        AssertError(answer, "invalid argument");
    }

    [Fact]
    public async Task Should_RaiseNavigationStarted_When_TheMainFrameInitializes()
    {
        await StartAsync();

        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L7","name":"init"}"""), "s1");

        var raised = await NextAsync();
        Assert.Equal("event", raised["type"]!.GetValue<string>());
        Assert.Equal("browsingContext.navigationStarted", raised["method"]!.GetValue<string>());
        Assert.Equal("page-1", raised["params"]!["context"]!.GetValue<string>());
        Assert.Equal("L7", raised["params"]!["navigation"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_RaiseLoad_When_TheMainFrameLoads()
    {
        await StartAsync();

        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L7","name":"load"}"""), "s1");

        var raised = await NextAsync();
        Assert.Equal("browsingContext.load", raised["method"]!.GetValue<string>());
        Assert.Equal("page-1", raised["params"]!["context"]!.GetValue<string>());
        Assert.Equal("L7", raised["params"]!["navigation"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_RaiseNavigationFailed_When_TheFrameStopsLoadingWithoutLoading()
    {
        await StartAsync();

        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L7","name":"init"}"""), "s1");
        _peer.PushEvent("Page.frameStoppedLoading", Json("""{"frameId":"page-1"}"""), "s1");

        Assert.Equal("browsingContext.navigationStarted", (await NextAsync())["method"]!.GetValue<string>());
        var failed = await NextAsync();
        Assert.Equal("browsingContext.navigationFailed", failed["method"]!.GetValue<string>());
        Assert.Equal("page-1", failed["params"]!["context"]!.GetValue<string>());
        Assert.Equal("L7", failed["params"]!["navigation"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_NotRaiseNavigationFailed_When_TheFrameLoadedFirst()
    {
        await StartAsync();

        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L7","name":"init"}"""), "s1");
        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L7","name":"load"}"""), "s1");
        _peer.PushEvent("Page.frameStoppedLoading", Json("""{"frameId":"page-1"}"""), "s1");
        _peer.PushEvent("Page.navigatedWithinDocument", Json("""{"frameId":"page-1","url":"http://a/#x"}"""), "s1");

        var methods = new List<string>();
        for (var i = 0; i < 3; i++)
            methods.Add((await NextAsync())["method"]!.GetValue<string>());
        Assert.Equal(["browsingContext.navigationStarted", "browsingContext.load", "browsingContext.fragmentNavigated"], methods);
    }

    [Fact]
    public async Task Should_RaiseFragmentNavigated_When_TheUrlChangesWithinTheDocument()
    {
        await StartAsync();

        _peer.PushEvent("Page.navigatedWithinDocument", Json("""{"frameId":"page-1","url":"http://a/#x"}"""), "s1");

        var raised = await NextAsync();
        Assert.Equal("browsingContext.fragmentNavigated", raised["method"]!.GetValue<string>());
        Assert.Equal("page-1", raised["params"]!["context"]!.GetValue<string>());
        Assert.Equal("http://a/#x", raised["params"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_IgnoreTheEventsOfASubFrameOrAnUnknownSession()
    {
        await StartAsync();

        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"child","loaderId":"L1","name":"init"}"""), "s1");
        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L2","name":"init"}"""), "unknown");
        _peer.PushEvent("Page.lifecycleEvent", Json("""{"frameId":"page-1","loaderId":"L3","name":"init"}"""), "s1");

        var raised = await NextAsync();
        Assert.Equal("L3", raised["params"]!["navigation"]!.GetValue<string>());
    }

    [Fact]
    public async Task Should_RaiseContextDestroyed_OnceWhenTheTargetIsDestroyed()
    {
        await StartAsync();

        _peer.PushEvent("Target.targetDestroyed", Json("""{"targetId":"page-1"}"""));
        _peer.PushEvent("Target.targetDestroyed", Json("""{"targetId":"page-1"}"""));
        _peer.PushEvent("Page.navigatedWithinDocument", Json("""{"frameId":"page-1","url":"http://a/#x"}"""), "s1");

        var destroyed = await NextAsync();
        Assert.Equal("browsingContext.contextDestroyed", destroyed["method"]!.GetValue<string>());
        Assert.Equal("page-1", destroyed["params"]!["context"]!.GetValue<string>());

        // The second destruction and the event of the forgotten session are both dropped: the channel closes on nothing more.
        _peer.Close();
        Assert.Null(await _transport!.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Should_ReceiveNull_When_TheDevToolsChannelCloses()
    {
        await StartAsync();

        _peer.Close();

        Assert.Null(await _transport!.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Should_DisposeTheDevToolsChannel_When_Disposed()
    {
        await StartAsync();

        await _transport!.DisposeAsync();

        Assert.True(_peer.Disposed);
        Assert.Null(await _transport.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Should_AnswerTheCommandWithAnError_AndServeTheNextOne_When_ItsTranslationFails()
    {
        var logger = new FakeLogger();
        await StartAsync(logger);
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated("not json { secret-of-the-page");

        var failed = await SendAsync("script.evaluate", new JsonObject
        {
            ["expression"] = "1",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["awaitPromise"] = false,
        });
        var next = await SendAsync("browsingContext.activate", new JsonObject { ["context"] = "page-1" });

        AssertError(failed, "unknown error");
        Assert.DoesNotContain("secret-of-the-page", failed["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("success", next["type"]!.GetValue<string>());
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Should_FailEveryWaiterWithTheCause_AndLogItOnce_When_TheChannelBreaksOnASend()
    {
        var logger = new FakeLogger();
        await StartAsync(logger);
        _peer.SendFailure = new WebSocketException("the socket is gone");

        await _transport!.SendAsync(Command(1, "browsingContext.activate", new JsonObject { ["context"] = "page-1" }), Ct);
        var failure = await Assert.ThrowsAsync<BiDiException>(() => _transport.ReceiveAsync(Ct).WaitAsync(Polling.DefaultTimeout, Ct));

        Assert.Equal(BiDiException.ConnectionClosed, failure.Code);
        Assert.IsType<WebSocketException>(failure.InnerException);
        await Assert.ThrowsAsync<BiDiException>(() => _transport.ReceiveAsync(Ct).WaitAsync(Polling.DefaultTimeout, Ct));
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Should_FailTheReaderWithTheCause_When_TheChannelBreaksOnAReceive()
    {
        var logger = new FakeLogger();
        await StartAsync(logger);

        _peer.Fail(new WebSocketException("the socket is gone"));
        var failure = await Assert.ThrowsAsync<BiDiException>(() => _transport!.ReceiveAsync(Ct).WaitAsync(Polling.DefaultTimeout, Ct));

        Assert.Equal(BiDiException.ConnectionClosed, failure.Code);
        Assert.IsType<WebSocketException>(failure.InnerException);
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Should_BoundTheDialogsAPageReports_AndKeepTheirTypeToTheThreeDialogs()
    {
        await StartAsync();
        var record = new JsonArray([.. Enumerable.Range(0, 40).Select(i => (JsonNode)new JsonArray(i == 0 ? "forged" : "confirm", new string('x', 1500)))]);
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated(new JsonObject
        {
            ["v"] = new JsonObject { ["type"] = "undefined" },
            ["d"] = record.ToJsonString(),
        }.ToJsonString());

        var answer = await SendAsync("script.evaluate", new JsonObject
        {
            ["expression"] = "1",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["awaitPromise"] = false,
        });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        Assert.Equal(ObscuraTransport.MaxDialogsPerRead, _events.Count);
        Assert.Equal("alert", _events[0]["params"]!["type"]!.GetValue<string>());
        Assert.All(_events.Skip(1), e => Assert.Equal("confirm", e["params"]!["type"]!.GetValue<string>()));
        Assert.All(_events, e => Assert.Equal(ObscuraTransport.MaxDialogMessageLength, e["params"]!["message"]!.GetValue<string>().Length));
    }

    [Theory]
    [InlineData("not a record")]
    [InlineData("{\"type\":\"alert\"}")]
    public async Task Should_ReportNoDialog_When_ThePageGivesBackARecordThatIsNotAList(string record)
    {
        await StartAsync();
        _peer.Handlers["Runtime.evaluate"] = _ => Evaluated(new JsonObject
        {
            ["v"] = new JsonObject { ["type"] = "undefined" },
            ["d"] = record,
        }.ToJsonString());

        var answer = await SendAsync("script.evaluate", new JsonObject
        {
            ["expression"] = "1",
            ["target"] = new JsonObject { ["context"] = "page-1" },
            ["awaitPromise"] = false,
        });

        Assert.Equal("success", answer["type"]!.GetValue<string>());
        Assert.Empty(_events);
    }

    [Fact]
    public void Should_KeepTheDialogsNotedOutOfThePagesReach()
    {
        // The notes live in a closure; the page sees a function on a property it cannot write, redefine or list.
        Assert.DoesNotContain("window[key] = [", ObscuraScripts.DialogScript, StringComparison.Ordinal);
        Assert.Contains("Object.defineProperty(window, key, { value: drain, writable: false, enumerable: false, configurable: false })",
            ObscuraScripts.DialogScript, StringComparison.Ordinal);
        Assert.DoesNotContain(".splice(", ObscuraScripts.DrainDialogs, StringComparison.Ordinal);
    }

    private static TimeSpan Minute => TimeSpan.FromMinutes(1);

    private static string Command(int id, string method, JsonObject parameters) =>
        new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString();

    private async Task StartAsync(ILogger logger) => _transport = await ObscuraTransport.StartAsync(_peer, Minute, Ct, logger);

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>A <c>Runtime.evaluate</c> answer whose value is the JSON text <paramref name="value"/>, as the scripts of the transport return it.</summary>
    private static JsonObject Evaluated(string value) => new() { ["result"] = new JsonObject { ["value"] = value } };

    private static JsonObject KeySource(params (string Type, string Value)[] actions) => new()
    {
        ["type"] = "key",
        ["id"] = "keyboard",
        ["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)new JsonObject { ["type"] = a.Type, ["value"] = a.Value })]),
    };

    private static void AssertError(JsonObject answer, string code)
    {
        Assert.Equal("error", answer["type"]!.GetValue<string>());
        Assert.Equal(code, answer["error"]!.GetValue<string>());
    }

    private async Task StartAsync() => _transport = await ObscuraTransport.StartAsync(_peer, Minute, Ct);

    private Task<JsonObject> PressAsync(string value) => SendAsync("input.performActions", new JsonObject
    {
        ["context"] = "page-1",
        ["actions"] = new JsonArray(KeySource(("keyDown", value), ("keyUp", value))),
    });

    /// <summary>Sends a BiDi command and reads until its answer; the events met on the way are kept in <c>_events</c>.</summary>
    private async Task<JsonObject> SendAsync(string method, JsonObject parameters)
    {
        var id = ++_id;
        await _transport!.SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString(), Ct);
        while (true)
        {
            var message = await NextAsync();
            if (message["type"]!.GetValue<string>() == "event")
                _events.Add(message);
            else if (message["id"]!.GetValue<int>() == id)
                return message;
        }
    }

    private async Task<JsonObject> NextAsync() =>
        JsonNode.Parse(await _transport!.ReceiveAsync(Ct) ?? throw new InvalidOperationException("The channel closed."))!.AsObject();
}
