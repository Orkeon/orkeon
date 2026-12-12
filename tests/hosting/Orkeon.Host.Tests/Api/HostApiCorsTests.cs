using System.Net;
using Orkeon.Host.Tests.Doubles;
using Orkeon.Tests.Shared.Network;

namespace Orkeon.Host.Tests.Api;

/// <summary>
/// Issue #547: CORS on the host API, over the listener. Closed by default (no header, no preflight); one origin allowed
/// under an <c>ApiKey</c> scheme, the preflight is answered without a credential and every answer to that origin carries
/// <c>Access-Control-Allow-Origin</c>, errors and the event stream included.
/// </summary>
public sealed class HostApiCorsTests : IDisposable
{
    private const string Allowed = "https://mobile.example.org";
    private const string Foreign = "https://evil.example.org";
    private static readonly string[] s_apiKey = ["ApiKey"];
    private static readonly string[] s_apiKeyName = ["API_KEY"];
    private static readonly string[] s_allowed = [Allowed];

    private readonly HostApiHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void ApiKey(Dictionary<string, object?> root, Dictionary<string, object?> api)
    {
        api["Security"] = new { AllowedAuthSchemes = s_apiKey, ApiKeySecretNames = s_apiKeyName };
        root["Secrets"] = new { API_KEY = "secret" };
    }

    private static void Cors(Dictionary<string, object?> root, Dictionary<string, object?> api, bool privateNetwork = false)
    {
        ApiKey(root, api);
        api["Cors"] = new { AllowedOrigins = s_allowed, AllowPrivateNetwork = privateNetwork };
    }

    private static Action<HttpRequestMessage> From(string origin, params (string Name, string Value)[] more) => request =>
    {
        request.Headers.TryAddWithoutValidation("Origin", origin);
        foreach (var (name, value) in more)
            request.Headers.TryAddWithoutValidation(name, value);
    };

    private static Action<HttpRequestMessage> Preflight(string origin, string method, params (string Name, string Value)[] more) =>
        From(origin, [("Access-Control-Request-Method", method), ("Access-Control-Request-Headers", "authorization,content-type"), .. more]);

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values)
        : response.Content.Headers.TryGetValues(name, out var content) ? string.Join(", ", content) : null;

    private static string[] AccessControlHeaders(HttpResponseMessage response) =>
        [.. response.Headers.Concat(response.Content.Headers)
            .Select(h => h.Key)
            .Where(k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase))];

    private async Task<HostApiHarness.Daemon> StartAsync(bool privateNetwork = false) =>
        await _harness.StartAsync(new HeldLlmProvider("the answer"), configure: (root, api) => Cors(root, api, privateNetwork));

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldAnswerThePreflightWithoutACredential_AndStartNothing_WhenTheOriginIsAllowed()
    {
        await using var daemon = await StartAsync();

        using var runs = await daemon.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Allowed, "POST"));
        using var events = await daemon.SendAsync(HttpMethod.Options, "/runs/r-1/events", null, configure: Preflight(Allowed, "GET"));
        using var hostEvents = await daemon.SendAsync(HttpMethod.Options, "/events", null, configure: Preflight(Allowed, "GET"));

        foreach (var response in new[] { runs, events, hostEvents })
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
            Assert.Equal("GET, POST", Header(response, "Access-Control-Allow-Methods"));
            Assert.Equal("Authorization, Content-Type, Last-Event-ID, Accept", Header(response, "Access-Control-Allow-Headers"));
            Assert.Equal("600", Header(response, "Access-Control-Max-Age"));
            Assert.Equal("Origin", Header(response, "Vary"));
            Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
            Assert.Null(Header(response, "Access-Control-Allow-Private-Network"));
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        }

        Assert.Equal(0, await daemon.RunCountAsync());
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldCarryTheOriginOnTheCall_OnA401_AndOnTheProbes_WhenTheOriginIsAllowed()
    {
        await using var daemon = await StartAsync();

        using var accepted = await daemon.SendAsync(HttpMethod.Post, "/runs", new { crew = "support", prompt = "What changed?" }, "ApiKey secret", From(Allowed));
        using var refused = await daemon.SendAsync(HttpMethod.Get, "/runs", null, "ApiKey nope", From(Allowed));
        using var anonymous = await daemon.SendAsync(HttpMethod.Get, "/runs", null, configure: From(Allowed));
        using var unknown = await daemon.SendAsync(HttpMethod.Get, "/nowhere", null, configure: From(Allowed));
        using var health = await daemon.SendAsync(HttpMethod.Get, "/healthz", null, configure: From(Allowed));
        using var ready = await daemon.SendAsync(HttpMethod.Get, "/readyz", null, configure: From(Allowed));

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        foreach (var response in new[] { accepted, refused, anonymous, unknown, health, ready })
        {
            Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
            Assert.Equal("Retry-After", Header(response, "Access-Control-Expose-Headers"));
            Assert.Equal("Origin", Header(response, "Vary"));
            Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
        }
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldCarryTheOriginOnTheEventStream_WhenTheOriginIsAllowed()
    {
        await using var daemon = await StartAsync();
        using var started = await daemon.StartRunAsync(authorization: "ApiKey secret");
        var runId = (await HostApiHarness.Daemon.JsonAsync(started))["run_id"]!.GetValue<string>();

        using var sse = await daemon.SendAsync(HttpMethod.Get, $"/runs/{runId}/events", null, "ApiKey secret",
            From(Allowed, ("Accept", "text/event-stream")));
        using var ndjson = await daemon.SendAsync(HttpMethod.Get, $"/runs/{runId}/events", null, "ApiKey secret", From(Allowed));
        using var hostWide = await daemon.SendAsync(HttpMethod.Get, "/events", null, "ApiKey secret", From(Allowed, ("Accept", "text/event-stream")));

        foreach (var response in new[] { sse, ndjson, hostWide })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
            Assert.Equal("Origin", Header(response, "Vary"));
        }
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldGiveAnotherOriginNoCorsHeader_AndLeaveARequestWithoutOriginUnchanged()
    {
        await using var daemon = await StartAsync();

        using var preflight = await daemon.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Foreign, "POST"));
        using var call = await daemon.SendAsync(HttpMethod.Get, "/runs", null, "ApiKey secret", From(Foreign));
        using var native = await daemon.GetAsync("/runs", "ApiKey secret");
        using var nativeRefused = await daemon.GetAsync("/runs");

        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Empty(AccessControlHeaders(preflight));
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        Assert.Empty(AccessControlHeaders(call));
        Assert.Equal("Origin", Header(call, "Vary"));
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, nativeRefused.StatusCode);
        foreach (var response in new[] { native, nativeRefused })
        {
            Assert.Empty(AccessControlHeaders(response));
            Assert.Null(Header(response, "Vary"));
        }
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldSendAPlainOptionsThroughTheRoutes_WhenItIsNotAPreflight()
    {
        await using var daemon = await StartAsync();

        using var plain = await daemon.SendAsync(HttpMethod.Options, "/runs", null, configure: From(Allowed));

        Assert.Equal(HttpStatusCode.Unauthorized, plain.StatusCode);
        Assert.Equal(Allowed, Header(plain, "Access-Control-Allow-Origin"));
        Assert.Null(Header(plain, "Access-Control-Allow-Methods"));
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldAllowThePrivateNetwork_OnlyWhenTheSettingIsOn()
    {
        var ask = ("Access-Control-Request-Private-Network", "true");
        await using (var off = await StartAsync())
        {
            using var response = await off.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Allowed, "POST", ask));
            Assert.Null(Header(response, "Access-Control-Allow-Private-Network"));
        }

        await using var on = await StartAsync(privateNetwork: true);
        using var allowed = await on.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Allowed, "POST", ask));
        using var foreign = await on.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Foreign, "POST", ask));

        Assert.Equal("true", Header(allowed, "Access-Control-Allow-Private-Network"));
        Assert.Empty(AccessControlHeaders(foreign));
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldBehaveAsBefore_WhenNoOriginIsListed()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("the answer"), configure: (root, api) =>
        {
            ApiKey(root, api);
            api["Cors"] = new { AllowedOrigins = Array.Empty<string>() };
        });

        using var preflight = await daemon.SendAsync(HttpMethod.Options, "/runs", null, configure: Preflight(Allowed, "POST"));
        using var outside = await daemon.SendAsync(HttpMethod.Options, "/nowhere", null, configure: Preflight(Allowed, "POST"));
        using var call = await daemon.SendAsync(HttpMethod.Get, "/runs", null, "ApiKey secret", From(Allowed));
        using var probe = await daemon.SendAsync(HttpMethod.Get, "/healthz", null, configure: From(Allowed));

        Assert.Equal(HttpStatusCode.Unauthorized, preflight.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        foreach (var response in new[] { preflight, outside, call, probe })
        {
            Assert.Empty(AccessControlHeaders(response));
            Assert.Null(Header(response, "Vary"));
        }
    }

    [Theory]
    [Trait("BR", "547")]
    [InlineData("*", false)]
    [InlineData("https://mobile.example.org/", false)]
    [InlineData("mobile.example.org", false)]
    [InlineData(Allowed, true)]
    public async Task ShouldRefuseTheStart_NamingTheKey(string origin, bool mutualTlsOnly)
    {
        string[] origins = [origin];
        using var host = _harness.Build(new HeldLlmProvider("unused"), LoopbackPorts.Probe(), configure: (root, api) =>
        {
            if (mutualTlsOnly)
                api["Security"] = new { RequireMutualTls = true };
            else
                ApiKey(root, api);
            api["Cors"] = new { AllowedOrigins = origins };
        });

        var error = await Assert.ThrowsAsync<HostConfigurationException>(() => host.StartAsync(Ct));

        Assert.Contains("Orkeon:Host:Api:Cors:AllowedOrigins", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "547")]
    public async Task ShouldRefuseTheStart_WhenCorsHasNoHeaderScheme()
    {
        using var host = _harness.Build(new HeldLlmProvider("unused"), LoopbackPorts.Probe(),
            configure: (_, api) => api["Cors"] = new { AllowedOrigins = s_allowed });

        var error = await Assert.ThrowsAsync<HostConfigurationException>(() => host.StartAsync(Ct));

        Assert.Contains("Orkeon:Host:Api:Cors:AllowedOrigins", error.Message, StringComparison.Ordinal);
        Assert.Contains("ApiKey", error.Message, StringComparison.Ordinal);
    }
}
