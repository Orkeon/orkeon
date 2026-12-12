using Orkeon.Tools.Web.Browser;
using Orkeon.Tools.Web.Firefox;
using Orkeon.Tools.Web.Obscura;

namespace Orkeon.Tools.Web.Tests.Obscura;

public sealed class ObscuraEngineTests
{
    private const string NoObscuraOnPath = "/orkeon-tests-no-such-folder";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A file that exists, which stands for the obscura binary: the version is read by a stub, nothing is run.
    private static string ExistingFile => typeof(ObscuraEngineTests).Assembly.Location;

    [Fact]
    public void Should_DescribeAnEngineWithoutAWindowOrProfiles()
    {
        var engine = new ObscuraEngine(new FirefoxToolOptions());

        Assert.Equal("obscura", engine.Id);
        Assert.Equal("Obscura", engine.DisplayName);
        Assert.True(engine.Capabilities.Headless);
        Assert.True(engine.Capabilities.HeadlessOnly);
        Assert.False(engine.Capabilities.NamedProfiles);
    }

    [Fact]
    public async Task Should_NameObscuraAndExecutablePath_When_TheConfiguredBinaryIsMissing()
    {
        var engine = new ObscuraEngine(
            new FirefoxToolOptions { ExecutablePath = "/orkeon-tests-no-such-folder/obscura" },
            readVersion: (_, _) => throw new InvalidOperationException("The version must not be read."));

        var refused = await Assert.ThrowsAsync<FirefoxException>(() => engine.LaunchAsync(BrowserProfileChoice.Disposable, Ct));

        Assert.Contains("Obscura", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ExecutablePath", refused.Message, StringComparison.Ordinal);
        Assert.Contains("/orkeon-tests-no-such-folder/obscura", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_NameObscuraAndExecutablePath_When_NoObscuraIsOnThePath()
    {
        var engine = new ObscuraEngine(
            new FirefoxToolOptions(),
            readEnvironment: name => name == "PATH" ? NoObscuraOnPath : null,
            readVersion: (_, _) => throw new InvalidOperationException("The version must not be read."));

        Assert.Null(engine.LocateOnHost());
        var refused = await Assert.ThrowsAsync<FirefoxException>(() => engine.LaunchAsync(BrowserProfileChoice.Disposable, Ct));

        Assert.Contains("Obscura", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ExecutablePath", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Should_LocateTheConfiguredBinary_When_ItExists()
    {
        var engine = new ObscuraEngine(new FirefoxToolOptions { ExecutablePath = ExistingFile });

        Assert.Equal(ExistingFile, engine.LocateOnHost());
    }

    [Fact]
    public async Task Should_RefuseAnObscuraBelowTheMinimum_NamingBothVersions()
    {
        var asked = new List<string>();
        var engine = new ObscuraEngine(
            new FirefoxToolOptions { ExecutablePath = ExistingFile },
            readVersion: (executable, _) =>
            {
                asked.Add(executable);
                return Task.FromResult<string?>("obscura 0.2.8");
            });

        var refused = await Assert.ThrowsAsync<FirefoxException>(() => engine.LaunchAsync(BrowserProfileChoice.Disposable, Ct));

        Assert.Equal([ExistingFile], asked);
        Assert.Contains("0.2.8", refused.Message, StringComparison.Ordinal);
        Assert.Contains("0.2.9", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something else 1.2.3")]
    public async Task Should_RefuseAnObscura_When_ItDoesNotSayItsVersion(string? said)
    {
        var engine = new ObscuraEngine(
            new FirefoxToolOptions { ExecutablePath = ExistingFile },
            readVersion: (_, _) => Task.FromResult(said));

        var refused = await Assert.ThrowsAsync<FirefoxException>(() => engine.LaunchAsync(BrowserProfileChoice.Disposable, Ct));

        Assert.Contains("did not say its version", refused.Message, StringComparison.Ordinal);
        Assert.Contains("0.2.9", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("obscura 0.2.9")]
    [InlineData("obscura 0.3.0")]
    [InlineData("obscura 1.0.0")]
    public async Task Should_AcceptTheMinimumVersionAndNewer(string said)
    {
        var engine = new ObscuraEngine(new FirefoxToolOptions(), readVersion: (_, _) => Task.FromResult<string?>(said));

        await engine.CheckVersionAsync(ExistingFile, Ct);
    }

    [Theory]
    [InlineData("obscura 0.2.9", "0.2.9")]
    [InlineData("obscura v0.3.1\n", "0.3.1")]
    [InlineData("  OBSCURA 1.0.0 (abc1234)", "1.0.0")]
    [InlineData("warning: x\nobscura 0.4.2\n", "0.4.2")]
    public void Should_ParseTheVersionObscuraPrints(string output, string expected) =>
        Assert.Equal(Version.Parse(expected), ObscuraEngine.ParseVersion(output));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("obscura")]
    [InlineData("obscura 1.2")]
    [InlineData("chrome 1.2.3")]
    public void Should_ParseNoVersion_When_TheOutputIsNotObscuras(string? output) =>
        Assert.Null(ObscuraEngine.ParseVersion(output));

    [Fact]
    public void Should_ReadTheEndpointOfAReadyFile()
    {
        var endpoint = ObscuraEngine.ReadEndpoint("""{"pid":1,"host":"127.0.0.1","port":33283,"websocket_path":"/devtools/browser"}""");

        Assert.Equal(new Uri("ws://127.0.0.1:33283/devtools/browser"), endpoint);
    }

    [Theory]
    [InlineData("""{"host":"192.168.1.5","port":33283,"websocket_path":"/devtools/browser"}""")]
    [InlineData("""{"host":"example.com","port":33283,"websocket_path":"/devtools/browser"}""")]
    [InlineData("""{"host":"127.0.0.1","port":0,"websocket_path":"/devtools/browser"}""")]
    [InlineData("""{"host":"127.0.0.1","port":70000,"websocket_path":"/devtools/browser"}""")]
    [InlineData("""{"host":"127.0.0.1","port":"33283","websocket_path":"/devtools/browser"}""")]
    [InlineData("""{"host":"127.0.0.1","port":33283}""")]
    [InlineData("""{"host":"127.0.0.1","port":33283,"websocket_path":"devtools"}""")]
    [InlineData("""{"port":33283,"websocket_path":"/devtools/browser"}""")]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void Should_ReadNoEndpoint_When_TheReadyFileNamesNoLoopbackAddress(string? json) =>
        Assert.Null(ObscuraEngine.ReadEndpoint(json));

    [Fact]
    public void Should_ServeOnTheLoopbackOnAFreePortWithOneWorker()
    {
        var arguments = ObscuraEngine.BuildArguments("/folder/ready.json", allowPrivateNetwork: false);

        Assert.Equal(
            ["serve", "--host", "127.0.0.1", "--port", "0", "--workers", "1", "--ready-file", "/folder/ready.json"],
            arguments);
        Assert.DoesNotContain("--stealth", arguments);
        Assert.DoesNotContain("--allow-private-network", arguments);
    }

    [Fact]
    public void Should_AllowPrivateNetwork_OnlyWhenTheToolAllowsIt()
    {
        var arguments = ObscuraEngine.BuildArguments("/folder/ready.json", allowPrivateNetwork: true);

        Assert.Equal("serve", arguments[0]);
        Assert.Contains("--allow-private-network", arguments);
        Assert.DoesNotContain("--stealth", arguments);
    }

    [Fact]
    public void Should_RefuseAnEmptyReadyFile_AndAnEmptyAccessValue()
    {
        Assert.Throws<ArgumentException>(() => ObscuraEngine.BuildArguments(string.Empty, false));
        Assert.Throws<ArgumentException>(() => ObscuraEngine.BuildEnvironment(string.Empty, false));
    }

    [Fact]
    public void Should_GiveTheAccessValueInTheEnvironment_AndKeepPrivateAddressesRefused()
    {
        var issued = ObscuraEngine.NewToken();

        var environment = ObscuraEngine.BuildEnvironment(issued, allowPrivateNetwork: false);

        Assert.Equal(issued, environment[ObscuraEngine.TokenVariable]);
        Assert.Equal("OBSCURA_CDP_TOKEN", ObscuraEngine.TokenVariable);
        Assert.Equal("0", environment["OBSCURA_ALLOW_PRIVATE_NETWORK"]);
    }

    [Fact]
    public void Should_NotSetThePrivateNetworkVariable_When_TheToolAllowsPrivateAddresses()
    {
        var issued = ObscuraEngine.NewToken();

        var environment = ObscuraEngine.BuildEnvironment(issued, allowPrivateNetwork: true);

        Assert.Equal(issued, environment[ObscuraEngine.TokenVariable]);
        Assert.False(environment.ContainsKey("OBSCURA_ALLOW_PRIVATE_NETWORK"));
    }

    [Fact]
    public void Should_NeverPutTheAccessValueInTheArguments()
    {
        var issued = ObscuraEngine.NewToken();

        var arguments = ObscuraEngine.BuildArguments("/folder/ready.json", allowPrivateNetwork: true);

        Assert.DoesNotContain(arguments, argument => argument.Contains(issued, StringComparison.Ordinal));
    }

    [Fact]
    public void Should_MakeALongBase64UrlValueEachTime()
    {
        var first = ObscuraEngine.NewToken();
        var second = ObscuraEngine.NewToken();

        Assert.True(first.Length >= 43);
        Assert.True(second.Length >= 43);
        Assert.NotEqual(first, second);
        Assert.All(first, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }
}
