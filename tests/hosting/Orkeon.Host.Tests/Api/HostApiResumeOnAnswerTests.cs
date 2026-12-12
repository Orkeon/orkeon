using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;
using Orkeon.Host.Tests.Doubles;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.Host.Tests.Api;

/// <summary>
/// #551: under <c>Orkeon:Host:Api:ResumeOnAnswer</c>, <c>POST /runs/{id}/input</c> resumes the suspended run whose answer it
/// records and says what came of it; a refused resume leaves the answer recorded, for <c>POST /runs/{id}/resume</c>.
/// </summary>
public sealed class HostApiResumeOnAnswerTests : IDisposable
{
    private readonly HostApiHarness _harness = new();
    private readonly FormGate _gate = new();

    public void Dispose() => _harness.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Suspending(Dictionary<string, object?> root, Dictionary<string, object?> api, bool resumeOnAnswer = true)
    {
        var orkeon = (Dictionary<string, object?>)root["Orkeon"]!;
        orkeon["Checkpointing"] = new { Enabled = true, Store = "memory" };
        orkeon["HumanInput"] = new { Pause = "Suspend" };
        orkeon["RunHistory"] = new { Store = "Jsonl" };
        if (resumeOnAnswer)
            api["ResumeOnAnswer"] = true;
    }

    private Action<IServiceCollection> Form(params string[] prompts) =>
        services => services.AddScoped<IAgentExecutionService>(sp => new FormAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), _gate, prompts));

    /// <summary>Starts a run over the API and waits until it is suspended on its first question and left its slot.</summary>
    private static async Task<string> SuspendedRunAsync(HostApiHarness.Daemon daemon)
    {
        using var accepted = await daemon.StartRunAsync();
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var runId = (await HostApiHarness.Daemon.JsonAsync(accepted))["run_id"]!.GetValue<string>();
        await daemon.WaitForStatusAsync(runId, "waiting_for_input");
        await LeftItsSlotAsync(daemon, runId);
        return runId;
    }

    private static Task LeftItsSlotAsync(HostApiHarness.Daemon daemon, string runId) =>
        Polling.WaitUntilAsync(() => daemon.Registry.Running.All(r => r.Id != runId), TimeSpan.FromSeconds(60));

    /// <summary>Answers the run's question and returns the body of the 202.</summary>
    private static async Task<JsonNode> AnswerAsync(HostApiHarness.Daemon daemon, string runId, string answer)
    {
        using var posted = await daemon.PostAsync($"/runs/{runId}/input", new { answer });
        Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        return await HostApiHarness.Daemon.JsonAsync(posted);
    }

    private static async Task<IReadOnlyList<RunEvent>> EventsAsync(HostApiHarness.Daemon daemon, string runId) =>
        await daemon.Host.Services.GetRequiredService<IRunHistoryReader>().ReadEventsAsync(runId, 1, Ct);

    [Fact]
    [Trait("BR", "551")]
    public async Task With_the_setting_off_an_answer_is_recorded_and_nothing_is_resumed()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, api) => Suspending(root, api, resumeOnAnswer: false), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);

        var body = await AnswerAsync(daemon, runId, "green");

        using var again = await daemon.PostAsync($"/runs/{runId}/input", new { answer = "green" });
        var repeated = await HostApiHarness.Daemon.JsonAsync(again);

        Assert.Equal("recorded", body["status"]!.GetValue<string>());
        Assert.Null(body["resume"]);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("already_answered", repeated["status"]!.GetValue<string>());
        Assert.Null(repeated["resume"]);
        Assert.Single(await EventsAsync(daemon, runId), e => e.Kind == RunEventKinds.RunStarted);
        Assert.DoesNotContain(daemon.Registry.Running, r => r.Id == runId);
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_resumes_the_suspended_run_under_its_id()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, api) => Suspending(root, api), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);

        var body = await AnswerAsync(daemon, runId, "green");
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal("resuming", body["status"]!.GetValue<string>());
        Assert.Equal(runId, body["run_id"]!.GetValue<string>());
        Assert.NotNull(body["request_id"]);
        Assert.Null(body["resume"]);
        var starts = (await EventsAsync(daemon, runId)).Where(e => e.Kind == RunEventKinds.RunStarted).ToList();
        Assert.Equal(2, starts.Count);
        Assert.True(starts[1].Payload?["resumed"]?.GetValue<bool>());
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task A_form_is_resumed_on_each_answer_even_one_given_as_the_run_suspends()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, api) => Suspending(root, api), services: Form("Which colour?", "Which size?"));
        var runId = await SuspendedRunAsync(daemon);

        var first = await AnswerAsync(daemon, runId, "green");
        // The second answer is given as soon as the history shows the second suspension, without waiting for the slot.
        await Polling.WaitUntilAsync(
            async () => (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunFinished) == 2, TimeSpan.FromSeconds(60));
        var second = await AnswerAsync(daemon, runId, "large");
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal("resuming", first["status"]!.GetValue<string>());
        Assert.Equal("resuming", second["status"]!.GetValue<string>());
        var events = await EventsAsync(daemon, runId);
        Assert.Equal(3, events.Count(e => e.Kind == RunEventKinds.RunStarted));
        Assert.Equal(2, events.Count(e => e.Kind == RunEventKinds.InputNeeded));
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_to_a_run_a_chat_channel_started_is_recorded_with_the_refusal_of_its_resume()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, api) => Suspending(root, api), services: Form("Which colour?"));
        var ran = await daemon.Host.Services.GetRequiredService<ICrewRunner>().RunAsync("support", "What changed?", "discord:thread");
        Assert.Equal(HostedRunOutcome.WaitingForInput, ran.Outcome);

        var body = await AnswerAsync(daemon, ran.RunId!, "green");

        Assert.Equal("recorded", body["status"]!.GetValue<string>());
        Assert.Equal("run_not_resumable", body["resume"]?["error"]?.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(body["resume"]?["message"]?.GetValue<string>()));
        Assert.Null(body["resume"]?["retry_after"]);
        Assert.Single(await EventsAsync(daemon, ran.RunId!), e => e.Kind == RunEventKinds.RunStarted);
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_given_while_the_crew_is_at_its_limit_is_recorded_and_the_same_answer_resumes_it_later()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), maxRuns: 1, configure: (root, api) => Suspending(root, api), services: Form("Which colour?"));
        var first = await SuspendedRunAsync(daemon);
        var second = await SuspendedRunAsync(daemon);
        _gate.Holds = true;
        var resumed = await AnswerAsync(daemon, first, "green");
        await daemon.WaitForStatusAsync(first, "running");

        var refused = await AnswerAsync(daemon, second, "red");
        using var again = await daemon.PostAsync($"/runs/{second}/input", new { answer = "red" });
        _gate.Release();
        await daemon.WaitForStatusAsync(first, "succeeded");
        await LeftItsSlotAsync(daemon, first);
        using var later = await daemon.PostAsync($"/runs/{second}/input", new { answer = "red" });
        var admitted = await HostApiHarness.Daemon.JsonAsync(later);
        await daemon.WaitForStatusAsync(second, "succeeded");

        Assert.Equal("resuming", resumed["status"]!.GetValue<string>());
        Assert.Equal("recorded", refused["status"]!.GetValue<string>());
        Assert.Equal("at_limit", refused["resume"]?["error"]?.GetValue<string>());
        Assert.True(refused["resume"]?["retry_after"]?.GetValue<int>() > 0);
        // The same answer again is the same fact and asks for the resume again: refused while the limit holds, admitted after.
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var repeated = await HostApiHarness.Daemon.JsonAsync(again);
        Assert.Equal("already_answered", repeated["status"]!.GetValue<string>());
        Assert.Equal("at_limit", repeated["resume"]?["error"]?.GetValue<string>());
        Assert.Equal(HttpStatusCode.Accepted, later.StatusCode);
        Assert.Equal("resuming", admitted["status"]!.GetValue<string>());
        Assert.Equal(2, (await EventsAsync(daemon, second)).Count(e => e.Kind == RunEventKinds.RunStarted));
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_given_while_the_run_still_holds_its_slot_waits_for_it_and_resumes()
    {
        using var settling = new SettlingGate { Holds = true };
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, api) => Suspending(root, api),
            services: s => s.AddScoped<IAgentExecutionService>(sp => new StubSettlingAgentExecutionService(
                new FormAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), _gate, "Which colour?"), settling)));
        using var accepted = await daemon.StartRunAsync();
        var runId = (await HostApiHarness.Daemon.JsonAsync(accepted))["run_id"]!.GetValue<string>();
        var history = daemon.Host.Services.GetRequiredService<IRunHistoryReader>();
        // The run recorded run.finished and holds its slot: a resume asked now is told run_settling.
        await settling.Reached.WaitAsync(Ct);
        await Polling.WaitUntilAsync(async () => (await history.GetAsync(runId, Ct))?.Status == RunStatus.WaitingForInput, TimeSpan.FromSeconds(60));

        var answering = AnswerAsync(daemon, runId, "green");
        // Without the wait the answer would come back at once with run_settling: it is given time to, and must not have.
        await Task.WhenAny(answering, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
        var answeredWhileSettling = answering.IsCompleted;
        settling.Release();
        var body = await answering;
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.False(answeredWhileSettling);
        Assert.Equal("resuming", body["status"]!.GetValue<string>());
        Assert.Null(body["resume"]);
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_given_while_the_host_stops_is_recorded_with_host_stopping()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, api) => Suspending(root, api), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        daemon.Registry.CloseAdmission();

        var body = await AnswerAsync(daemon, runId, "green");

        Assert.Equal("recorded", body["status"]!.GetValue<string>());
        Assert.Equal("host_stopping", body["resume"]?["error"]?.GetValue<string>());
        Assert.Single(await EventsAsync(daemon, runId), e => e.Kind == RunEventKinds.RunStarted);
    }

    [Fact]
    [Trait("BR", "551")]
    public async Task An_answer_whose_resume_throws_is_still_recorded_and_the_route_resumes_it_later()
    {
        StubThrowingCrewRunner? runner = null;
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, api) => Suspending(root, api),
            services: s =>
            {
                Form("Which colour?")(s);
                s.AddSingleton<ICrewRunner>(sp => runner = new StubThrowingCrewRunner(sp.GetRequiredService<CrewRunner>()));
            });
        var runId = await SuspendedRunAsync(daemon);
        runner!.ThrowsOnResume = true;

        var body = await AnswerAsync(daemon, runId, "green");
        runner.ThrowsOnResume = false;
        using var later = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal("recorded", body["status"]!.GetValue<string>());
        Assert.Equal("internal_error", body["resume"]?["error"]?.GetValue<string>());
        Assert.DoesNotContain("broke", body["resume"]?["message"]?.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, later.StatusCode);
    }
}
