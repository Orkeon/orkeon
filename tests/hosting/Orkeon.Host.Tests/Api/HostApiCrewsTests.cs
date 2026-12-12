using System.Net;
using System.Text.Json.Nodes;
using Orkeon.Host.Tests.Doubles;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.Host.Tests.Api;

/// <summary>Issue #544: <c>GET /crews</c> lists the hosted crews, their limit and the runs of each in flight.</summary>
public sealed class HostApiCrewsTests : IDisposable
{
    private static readonly string[] s_apiKey = ["ApiKey"];
    private static readonly string[] s_apiKeyName = ["API_KEY"];

    private readonly HostApiHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static void ApiKey(Dictionary<string, object?> root, Dictionary<string, object?> api)
    {
        api["Security"] = new { AllowedAuthSchemes = s_apiKey, ApiKeySecretNames = s_apiKeyName };
        root["Secrets"] = new { API_KEY = "secret" };
    }

    private static async Task<JsonArray> CrewsAsync(HostApiHarness.Daemon daemon, string? authorization = null)
    {
        using var response = await daemon.GetAsync("/crews", authorization);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await HostApiHarness.Daemon.JsonAsync(response))["crews"]!.AsArray();
    }

    [Fact]
    [Trait("BR", "544")]
    public async Task ShouldListTheConfiguredCrewsInOrder_WithoutTheirPathOrMounts()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
                host["Crews"] = new object[]
                {
                    new { Name = "support", Path = _harness.CrewPath, Description = "Answers support questions", Profile = new { MaxConcurrentRuns = 3 } },
                    new { Name = "billing", Path = _harness.CrewPath },
                };
            });

        var crews = await CrewsAsync(daemon);

        Assert.Equal(2, crews.Count);
        var support = crews[0]!.AsObject();
        var billing = crews[1]!.AsObject();
        Assert.Equal("support", support["name"]!.GetValue<string>());
        Assert.Equal("Answers support questions", support["description"]!.GetValue<string>());
        Assert.Equal(3, support["max_concurrent_runs"]!.GetValue<int>());
        Assert.Equal(0, support["running"]!.GetValue<int>());
        Assert.Equal("billing", billing["name"]!.GetValue<string>());
        Assert.False(billing.ContainsKey("description"));
        Assert.Equal(4, billing["max_concurrent_runs"]!.GetValue<int>());
        Assert.Equal(["name", "description", "max_concurrent_runs", "running"], support.Select(p => p.Key));
        Assert.Equal(["name", "max_concurrent_runs", "running"], billing.Select(p => p.Key));
    }

    [Fact]
    [Trait("BR", "544")]
    public async Task ShouldCountTheRunInFlight_AndDropItWhenTheRunEnds()
    {
        var llm = new HeldLlmProvider("the answer", held: true);
        await using var daemon = await _harness.StartAsync(llm, maxRuns: 1);

        using var accepted = await daemon.StartRunAsync();
        var runId = (await HostApiHarness.Daemon.JsonAsync(accepted))["run_id"]!.GetValue<string>();
        await llm.Started.Task.WaitAsync(HostApiHarness.Ct);
        var during = Assert.Single(await CrewsAsync(daemon))!;
        llm.Release();
        await daemon.WaitForStatusAsync(runId, "succeeded");
        await Polling.WaitUntilAsync(
            async () => (await CrewsAsync(daemon))[0]!["running"]!.GetValue<int>() == 0, TimeSpan.FromSeconds(60));

        Assert.Equal(1, during["running"]!.GetValue<int>());
        Assert.Equal(1, during["max_concurrent_runs"]!.GetValue<int>());
    }

    [Fact]
    [Trait("BR", "544")]
    public async Task ShouldRequireTheApiKey_AndLeaveUnknownPathsA404WithoutCredential()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("unused"), configure: ApiKey);

        using var anonymous = await daemon.GetAsync("/crews");
        using var wrong = await daemon.GetAsync("/crews", "ApiKey nope");
        using var unknown = await daemon.GetAsync("/nowhere");
        var crews = await CrewsAsync(daemon, "ApiKey secret");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.DoesNotContain("support", await anonymous.Content.ReadAsStringAsync(HostApiHarness.Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("support", Assert.Single(crews)!["name"]!.GetValue<string>());
    }

    [Fact]
    [Trait("BR", "544")]
    public async Task ShouldAnswer405_ToAnotherMethodOrToACrewPath()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("unused"));

        using var posted = await daemon.PostAsync("/crews", new { name = "x" });
        using var put = await daemon.SendAsync(HttpMethod.Put, "/crews", null);
        using var one = await daemon.GetAsync("/crews/support");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, posted.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, one.StatusCode);
    }

    [Fact]
    [Trait("BR", "544")]
    public async Task ShouldAnswer_WhenTheRunHistoryIsOff()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) => ((Dictionary<string, object?>)root["Orkeon"]!)["RunHistory"] = new { Enabled = false });

        var crews = await CrewsAsync(daemon);

        Assert.Equal("support", Assert.Single(crews)!["name"]!.GetValue<string>());
    }
}
