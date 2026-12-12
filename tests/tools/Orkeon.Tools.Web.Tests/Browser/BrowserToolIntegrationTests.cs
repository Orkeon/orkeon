using Orkeon.Tests.Shared.Doubles;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orkeon.Domain.Execution;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tests.Shared.Network;
using Orkeon.Tests.Shared.Timing;
using Orkeon.Tools.Web.Browser;
using Orkeon.Tools.Web.Chromium;
using Microsoft.Extensions.Logging;
using Orkeon.Tools.Web.Firefox;
using Orkeon.Tools.Web.Obscura;
using Orkeon.Tools.Web.Safari;
using Orkeon.Tools.Web.Tests.Doubles;

namespace Orkeon.Tools.Web.Tests.Browser;

/// <summary>
/// The <c>browser</c> tool on a browser of the machine, headless, against pages served on the loopback:
/// what the unit tests assume of the browser (the events it sends, the dialogs, the tabs) is checked here,
/// the same for every engine. Skipped where the browser is not installed; <c>ORKEON_TEST_BROWSER_CHROME</c>
/// (and <c>_EDGE</c>, <c>_BRAVE</c>, <c>_FIREFOX</c>) names the program of another one.
/// </summary>
public abstract class BrowserToolIntegrationTests : IDisposable
{
    private const string HomePage = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>Orkeon test page</title></head><body>
        <nav aria-label="Main"><a href="second">Second page</a> <a href="third" target="_blank">Third page</a></nav>
        <h1>Welcome</h1>
        <p>This page is served to a real browser.</p>
        <h2>Greeting</h2>
        <form id="form"><label for="who">Name</label> <input id="who" type="text">
        <button type="button" id="greet">Greet</button></form>
        <p id="out">Nobody yet.</p>
        <h2>Questions</h2>
        <p>A button that asks before it answers.</p>
        <button type="button" id="ask">Ask</button>
        <script>
        const out = document.getElementById('out');
        const who = document.getElementById('who');
        document.getElementById('greet').addEventListener('click', () => { out.textContent = 'Hello, ' + who.value + '.'; });
        document.getElementById('form').addEventListener('submit', e => { e.preventDefault(); out.textContent = 'Submitted ' + who.value + '.'; });
        document.getElementById('ask').addEventListener('click', () => { alert('Are you sure?'); out.textContent = 'Asked.'; });
        </script>
        </body></html>
        """;

    private readonly PageServer _server = new();
    private readonly FakeFileSystemService _files = new FakeFileSystemService().AddMount("/output", FileAccessRights.ReadWrite);
    private readonly FakeEphemeralCollectionSearch _search = new();
    private readonly FakeLogger _logger = new();
    // The start is bounded by a hang guard, not the product's default: a cold start on a loaded
    // runner outlasted 30 s (#379), and no test here is about how long Firefox takes to start.
    private readonly FirefoxToolOptions _options;

    private protected BrowserToolIntegrationTests(string engine, bool headless = true) => _options = new FirefoxToolOptions
    {
        Engine = engine,
        ExecutablePath = Environment.GetEnvironmentVariable("ORKEON_TEST_BROWSER_" + engine.ToUpperInvariant()),
        Headless = headless,

        // The pages are served on the loopback, which obscura refuses unless allowed; other engines ignore it.
        AllowPrivateNetwork = true,
        StartupTimeoutSeconds = (int)HangGuards.ProcessStart.TotalSeconds,
    };

    /// <summary>Whether the browser is on this machine.</summary>
    private protected abstract bool IsInstalled(FirefoxToolOptions options);

    /// <summary>Where this machine's browser can read a profile folder.</summary>
    private protected abstract string ProfileRoot { get; }

    /// <summary>A file the browser writes in the folder of its profile.</summary>
    private protected abstract string ProfileFile { get; }

    /// <summary>Puts in a new profile folder what keeps its first run quiet.</summary>
    private protected virtual void Prepare(string folder)
    {
    }

    /// <summary>Whether the browser starts on a profile folder named.</summary>
    private protected virtual bool NamedProfiles => true;

    /// <summary>The engine the tool drives; the one the options name by default.</summary>
    private protected virtual IBrowserEngine CreateEngine(FirefoxToolOptions options, ILogger logger) => BrowserEngines.Create(options, logger);

    /// <summary>A secret the engine hands the browser at launch, which no log and no answer may carry; <c>null</c> when it has none.</summary>
    private protected virtual string? Secret => null;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Home => _server.BaseAddress.ToString();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
            _server.Dispose();
    }

    private FirefoxTool Tool()
    {
        Assert.SkipUnless(
            IsInstalled(_options),
            $"The browser of the engine '{_options.Engine}' is not installed on this machine.");
        return new FirefoxTool(CreateEngine(_options, _logger), _options, _files, new AllowAllUrlValidator(), _search, _logger);
    }

    private static async Task<JsonObject> CallAsync(FirefoxTool tool, string action, params (string Name, object? Value)[] arguments)
    {
        var parameters = new Dictionary<string, object?> { ["action"] = action };
        foreach (var (name, value) in arguments)
            parameters[name] = value;

        var response = await tool.CallAsync(new ToolCallRequest(ToolName: "browser", Parameters: parameters), Ct);
        Assert.True(response.Success, response.Error);
        return Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(response.Result));
    }

    private static string Text(JsonObject body, string key) => body[key]?.GetValue<string>() ?? string.Empty;

    /// <summary>One line per node: <c>kind role name</c>.</summary>
    private static string[] Lines(JsonObject body) =>
        [.. body["nodes"]!.AsArray().Select(node => $"{node!["kind"]} {node["role"]} {node["name"]}")];

    private static async Task<string> NodeAsync(FirefoxTool tool, string kind, string name)
    {
        var found = await CallAsync(tool, "find", ("kind", kind), ("name", name));
        return Assert.Single(found["nodes"]!.AsArray())!["id"]!.GetValue<string>();
    }

    [Fact]
    public async Task Should_ReadAPage_FillItsField_AndClickItsButton()
    {
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");

        var page = await CallAsync(tool, "navigate", ("url", Home));

        Assert.Equal(Home, Text(page, "url"));
        Assert.Equal("Orkeon test page", Text(page, "title"));
        Assert.Equal(_options.Engine, Text(page, "engine"));
        var lines = Lines(page);
        Assert.Contains("section h1 Welcome", lines);
        Assert.Contains("section h2 Greeting", lines);
        Assert.Contains("link link Second page", lines);
        Assert.Contains("control textbox Name", lines);
        Assert.Contains("control button Greet", lines);

        await CallAsync(tool, "type", ("node_id", await NodeAsync(tool, "control", "Name")), ("text", "Ada"));
        await CallAsync(tool, "click", ("node_id", await NodeAsync(tool, "control", "Greet")));
        Assert.Contains("Hello, Ada.", Text(await CallAsync(tool, "read"), "text"), StringComparison.Ordinal);

        // The field kept the focus of the typing: Enter submits its form.
        await CallAsync(tool, "type", ("node_id", await NodeAsync(tool, "control", "Name")), ("text", "Grace"));
        await CallAsync(tool, "press", ("key", "Enter"));
        Assert.Contains("Submitted Grace.", Text(await CallAsync(tool, "read"), "text"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_FollowALink_GoBack_AndFollowTheTabALinkOpens()
    {
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");
        await CallAsync(tool, "navigate", ("url", Home));

        var second = await CallAsync(tool, "click", ("node_id", await NodeAsync(tool, "link", "Second page")));
        Assert.Equal(Home + "second", Text(second, "url"));
        Assert.Equal("Second page", Text(second, "title"));

        var back = await CallAsync(tool, "back");
        Assert.Equal(Home, Text(back, "url"));

        var third = await CallAsync(tool, "click", ("node_id", await NodeAsync(tool, "link", "Third page")));
        Assert.Equal(Home + "third", Text(third, "url"));
        Assert.Contains("section h1 Third page", Lines(await CallAsync(tool, "snapshot")));
    }

    [Fact]
    public async Task Should_DismissTheDialogOfAPage_AndSayWhatItAsked()
    {
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");
        await CallAsync(tool, "navigate", ("url", Home));

        var asked = await CallAsync(tool, "click", ("node_id", await NodeAsync(tool, "control", "Ask")));

        Assert.Equal(["alert: Are you sure?"], asked["dialogs"]!.AsArray().Select(dialog => dialog!.GetValue<string>()));
        Assert.Contains("Asked.", Text(await CallAsync(tool, "read"), "text"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_EvaluateAScript_SearchThePage_AndSaveAScreenshot()
    {
        _search.Scores["asks before it answers"] = 0.8;
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");
        await CallAsync(tool, "navigate", ("url", Home));

        var value = await CallAsync(tool, "evaluate", ("script", "document.querySelectorAll('h2').length"));
        Assert.Equal("2", Text(value, "value"));

        var hit = Assert.Single((await CallAsync(tool, "search", ("query", "who asks?")))["hits"]!.AsArray());
        Assert.Equal("Questions", Text(hit!.AsObject(), "name"));

        var shot = await CallAsync(tool, "screenshot", ("save_to_path", "/output/page.png"));
        Assert.Equal("/output/page.png", Text(shot, "saved_path"));
        var png = await _files.TryReadAllBytesAsync("/output/page.png", Ct);
        Assert.NotNull(png);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);

        var closed = await CallAsync(tool, "close");
        Assert.Equal("The browser was closed.", Text(closed, "value"));
    }

    [Fact]
    public async Task Should_OpenListSwitchAndCloseTabsOfItsOwn()
    {
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");
        var home = await CallAsync(tool, "navigate", ("url", Home));
        Assert.Equal("t1", Text(home, "tab"));

        var opened = await CallAsync(tool, "new_tab", ("url", Home + "second"));
        Assert.Equal("t2", Text(opened, "tab"));
        Assert.Equal("Second page", Text(opened, "title"));

        var listed = (await CallAsync(tool, "tabs"))["tabs"]!.AsArray();
        Assert.Equal(["t1", "t2"], listed.Select(tab => Text(tab!.AsObject(), "id")));
        Assert.Equal([false, true], listed.Select(tab => tab!["current"]!.GetValue<bool>()));

        var switched = await CallAsync(tool, "switch_tab", ("tab", "t1"));
        Assert.Equal(Home, Text(switched, "url"));
        Assert.Contains("section h1 Welcome", Lines(await CallAsync(tool, "snapshot")));

        var closed = await CallAsync(tool, "close_tab", ("tab", "t2"));
        Assert.Equal("t1", Text(closed, "tab"));
        Assert.Single((await CallAsync(tool, "tabs"))["tabs"]!.AsArray());

        var refused = await CallRawAsync(tool, "close_tab");
        Assert.False(refused["success"]!.GetValue<bool>());
        Assert.Contains("last tab", Text(refused, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_StartOnTheProfileFolderNamed_AndLeaveItInPlace()
    {
        var folder = NamedProfileFolder();
        try
        {
            _options.AllowedProfiles.Add(folder);
            using var tool = Tool();
            await using var run = AgentRunScope.Begin("agent-1");

            var page = await CallAsync(tool, "navigate", ("url", Home), ("profile", folder));
            Assert.Equal(folder, Text(page, "profile"));
            Assert.Equal("Orkeon test page", Text(page, "title"));

            var other = await CallRawAsync(tool, "snapshot", ("profile", "disposable"));
            Assert.False(other["success"]!.GetValue<bool>());
            Assert.Contains("close it before", Text(other, "error"), StringComparison.Ordinal);

            await CallAsync(tool, "close");
            Assert.True(Directory.Exists(folder));
            Assert.True(File.Exists(Path.Combine(folder, ProfileFile)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Should_ShareOneBrowserOnTheProfileBetweenRuns_EachOnItsOwnTabs()
    {
        // A browser locks its profile: two runs on one named profile succeed together only in one browser.
        var folder = NamedProfileFolder();
        try
        {
            _options.Profile = folder;
            _options.SharedInstance = true;
            using var tool = Tool();

            var ready = new TaskCompletionSource();
            var first = Task.Run(async () =>
            {
                await using var run = AgentRunScope.Begin("agent-1");
                var page = await CallAsync(tool, "navigate", ("url", Home));
                Assert.Equal(folder, Text(page, "profile"));
                await CallAsync(tool, "new_tab", ("url", Home + "third"));
                ready.SetResult();
                return (await CallAsync(tool, "tabs"))["tabs"]!.AsArray().Count;
            });
            var second = Task.Run(async () =>
            {
                await using var run = AgentRunScope.Begin("agent-2");
                var page = await CallAsync(tool, "navigate", ("url", Home + "second"));
                Assert.Equal(folder, Text(page, "profile"));
                await ready.Task.WaitAsync(Ct);
                var tabs = (await CallAsync(tool, "tabs"))["tabs"]!.AsArray();
                Assert.Equal(Home + "second", Text(Assert.Single(tabs)!.AsObject(), "url"));
                return tabs.Count;
            });

            Assert.Equal(2, await first);
            Assert.Equal(1, await second);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Should_KeepTheSecretOfTheLaunchOutOfEveryLogAndAnswer()
    {
        Assert.SkipWhen(Secret is null, $"The engine '{_options.Engine}' hands its browser no secret.");
        using var tool = Tool();
        await using var run = AgentRunScope.Begin("agent-1");

        List<JsonObject> answers =
        [
            await CallRawAsync(tool, "navigate", ("url", Home)),
            await CallRawAsync(tool, "evaluate", ("script", "document.title")),
            await CallRawAsync(tool, "snapshot"),
            await CallRawAsync(tool, "navigate", ("url", "http://127.0.0.1:1/")),
            await CallRawAsync(tool, "tabs"),
            await CallRawAsync(tool, "close"),
        ];

        Assert.True(answers[0]["success"]!.GetValue<bool>(), Text(answers[0], "error"));
        Assert.False(answers[3]["success"]!.GetValue<bool>());
        Assert.All(answers, answer => Assert.DoesNotContain(Secret!, answer.ToJsonString(), StringComparison.Ordinal));
        Assert.All(_logger.Entries, entry => Assert.DoesNotContain(Secret!, entry.Message + entry.Exception, StringComparison.Ordinal));
    }

    /// <summary>A profile folder of its own, with the preferences of a quiet first run, where the snap can read it.</summary>
    private string NamedProfileFolder()
    {
        Assert.SkipUnless(NamedProfiles && IsInstalled(_options), $"The engine '{_options.Engine}' has no named profile here.");
        var folder = Path.Combine(ProfileRoot, "named-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Prepare(folder);
        return folder;
    }

    private static async Task<JsonObject> CallRawAsync(FirefoxTool tool, string action, params (string Name, object? Value)[] arguments)
    {
        var parameters = new Dictionary<string, object?> { ["action"] = action };
        foreach (var (name, value) in arguments)
            parameters[name] = value;

        var response = await tool.CallAsync(new ToolCallRequest(ToolName: "browser", Parameters: parameters), Ct);
        return Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(response.Result));
    }

    /// <summary>Three pages on a loopback port: the home page, and two that only carry a heading.</summary>
    private sealed class PageServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _pump;

        public PageServer()
        {
            (_listener, BaseAddress) = LoopbackPorts.StartListener();
            _pump = PumpAsync();
        }

        /// <summary>The address of the home page, with a final slash.</summary>
        public Uri BaseAddress { get; }

        public void Dispose()
        {
            // Close() alone: after Stop(), it would bind the port again for an instant.
            _listener.Close();
            _pump.GetAwaiter().GetResult();
        }

        private static string PageOf(string path) => path switch
        {
            "/" => HomePage,
            "/second" => "<!doctype html><html><head><title>Second page</title></head><body><h1>Second page</h1><p>Reached by a link.</p></body></html>",
            "/third" => "<!doctype html><html><head><title>Third page</title></head><body><h1>Third page</h1><p>Opened in a tab of its own.</p></body></html>",
            _ => string.Empty,
        };

        private async Task PumpAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var page = PageOf(context.Request.Url?.AbsolutePath ?? string.Empty);
                try
                {
                    context.Response.StatusCode = page.Length == 0 ? 404 : 200;
                    context.Response.ContentType = "text/html; charset=utf-8";
                    var bytes = Encoding.UTF8.GetBytes(page);
                    await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
                {
                    // The browser left before the answer: nothing to serve it.
                }
            }
        }
    }
}

[Trait("Category", "Integration")]
public sealed class FirefoxToolIntegrationTests() : BrowserToolIntegrationTests(FirefoxEngine.EngineId)
{
    private protected override string ProfileRoot => FirefoxProfile.ResolveRoot(null);

    private protected override string ProfileFile => "prefs.js";

    private protected override bool IsInstalled(FirefoxToolOptions options) => new FirefoxEngine(options).LocateOnHost() is not null;

    private protected override void Prepare(string folder) =>
        File.WriteAllText(Path.Combine(folder, "user.js"), FirefoxProfile.Preferences);
}

/// <summary>Opens windows on the Mac, once remote automation is allowed: runs only where <c>ORKEON_TEST_BROWSER_SAFARI</c> names safaridriver.</summary>
[Trait("Category", "Integration")]
public sealed class SafariToolIntegrationTests() : BrowserToolIntegrationTests(SafariEngine.EngineId, headless: false)
{
    private protected override string ProfileRoot => string.Empty;

    private protected override string ProfileFile => string.Empty;

    private protected override bool NamedProfiles => false;

    private protected override bool IsInstalled(FirefoxToolOptions options) =>
        options.ExecutablePath is not null && new SafariEngine(options).LocateOnHost() is not null;
}

/// <summary>
/// Runs where <c>obscura</c> is on the PATH or <c>ORKEON_TEST_BROWSER_OBSCURA</c> names it, on the default
/// configuration (<c>Headless</c> unset: Obscura has no window), with a token of the test's own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ObscuraToolIntegrationTests() : BrowserToolIntegrationTests(ObscuraEngine.EngineId, headless: false)
{
    private readonly string _token = ObscuraEngine.NewToken();

    private protected override string ProfileRoot => string.Empty;

    private protected override string ProfileFile => string.Empty;

    private protected override bool NamedProfiles => false;

    private protected override string? Secret => _token;

    private protected override bool IsInstalled(FirefoxToolOptions options) => new ObscuraEngine(options).LocateOnHost() is not null;

    private protected override IBrowserEngine CreateEngine(FirefoxToolOptions options, ILogger logger) =>
        new ObscuraEngine(options, logger, newToken: () => _token);
}

[Trait("Category", "Integration")]
public sealed class ChromeToolIntegrationTests() : ChromiumToolIntegrationTests(ChromiumVariant.Chrome);

[Trait("Category", "Integration")]
public sealed class EdgeToolIntegrationTests() : ChromiumToolIntegrationTests(ChromiumVariant.Edge);

[Trait("Category", "Integration")]
public sealed class BraveToolIntegrationTests() : ChromiumToolIntegrationTests(ChromiumVariant.Brave);

public abstract class ChromiumToolIntegrationTests : BrowserToolIntegrationTests
{
    private readonly ChromiumVariant _variant;

    private protected ChromiumToolIntegrationTests(ChromiumVariant variant)
        : base(variant.Id) => _variant = variant;

    private protected override string ProfileRoot => ChromiumProfile.ResolveRoot(_variant, null);

    private protected override string ProfileFile => "Local State";

    private protected override bool IsInstalled(FirefoxToolOptions options) => new ChromiumEngine(_variant, options).LocateOnHost() is not null;
}
