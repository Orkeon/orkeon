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
/// #546: <c>POST /runs/{id}/resume</c>. A run the API started, suspended on a question and answered, is resumed by the
/// daemon under its own id, admitted as any run; every refusal of the route has its test.
/// </summary>
public sealed class HostApiResumeTests : IDisposable
{
    private static readonly string[] s_apiKey = ["ApiKey"];
    private static readonly string[] s_apiKeyName = ["API_KEY"];

    private readonly HostApiHarness _harness = new();
    private readonly FormGate _gate = new();

    public void Dispose() => _harness.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Suspending(Dictionary<string, object?> root, string store = "Jsonl", bool checkpoints = true)
    {
        var orkeon = (Dictionary<string, object?>)root["Orkeon"]!;
        if (checkpoints)
            orkeon["Checkpointing"] = new { Enabled = true, Store = "memory" };
        orkeon["HumanInput"] = new { Pause = "Suspend" };
        orkeon["RunHistory"] = new { Store = store };
    }

    private Action<IServiceCollection> Form(params string[] prompts) =>
        services => services.AddScoped<IAgentExecutionService>(sp => new FormAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), _gate, prompts));

    private static async Task<string> RunIdAsync(HttpResponseMessage accepted) =>
        (await HostApiHarness.Daemon.JsonAsync(accepted))["run_id"]!.GetValue<string>();

    private static async Task<string> ErrorAsync(HttpResponseMessage response) =>
        (await HostApiHarness.Daemon.JsonAsync(response))["error"]!.GetValue<string>();

    /// <summary>Starts a run over the API and waits until it is suspended on its first question.</summary>
    private static async Task<string> SuspendedRunAsync(HostApiHarness.Daemon daemon, object? variables = null)
    {
        using var accepted = await daemon.StartRunAsync(variables: variables);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var runId = await RunIdAsync(accepted);
        await daemon.WaitForStatusAsync(runId, "waiting_for_input");
        await LeftItsSlotAsync(daemon, runId);
        return runId;
    }

    /// <summary>
    /// Waits until the run released its slot. The history reads waiting_for_input from the run's run.finished on, but the run
    /// closes its folders and frees its slot after it: a resume asked in between is told to retry (run_settling), which a
    /// loaded machine makes likely.
    /// </summary>
    private static Task LeftItsSlotAsync(HostApiHarness.Daemon daemon, string runId) =>
        Polling.WaitUntilAsync(() => daemon.Registry.Running.All(r => r.Id != runId), TimeSpan.FromSeconds(60));

    private static async Task AnswerAsync(HostApiHarness.Daemon daemon, string runId, string answer)
    {
        using var posted = await daemon.PostAsync($"/runs/{runId}/input", new { answer });
        Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        Assert.Equal("recorded", (await HostApiHarness.Daemon.JsonAsync(posted))["status"]!.GetValue<string>());
    }

    private static async Task<IReadOnlyList<RunEvent>> EventsAsync(HostApiHarness.Daemon daemon, string runId) =>
        await daemon.Host.Services.GetRequiredService<IRunHistoryReader>().ReadEventsAsync(runId, 1, Ct);

    [Theory]
    [InlineData("Jsonl")]
    [InlineData("Sqlite")]
    [Trait("BR", "546")]
    public async Task A_suspended_and_answered_run_is_resumed_under_its_id_and_succeeds(string store)
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root, store), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        var body = await HostApiHarness.Daemon.JsonAsync(resumed);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
        Assert.Equal(runId, body["run_id"]!.GetValue<string>());
        Assert.Equal("running", body["status"]!.GetValue<string>());
        var events = await EventsAsync(daemon, runId);
        var seqs = events.Select(e => e.Seq).ToList();
        Assert.Equal(seqs.Order().Distinct(), seqs);
        var starts = events.Where(e => e.Kind == RunEventKinds.RunStarted).ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal("api", starts[0].Payload?["origin"]?.GetValue<string>());
        Assert.True(starts[1].Payload?["resumed"]?.GetValue<bool>());
        var finishes = events.Where(e => e.Kind == RunEventKinds.RunFinished).ToList();
        Assert.Equal(2, finishes.Count);
        Assert.Equal("waiting_for_input", finishes[0].Payload?["status"]?.GetValue<string>());
        Assert.True(finishes[1].Payload?["success"]?.GetValue<bool>());
        Assert.True(finishes[0].Seq < starts[1].Seq);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_form_is_resumed_once_per_question_and_an_answered_question_is_not_asked_again()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?", "Which size?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        using (var first = await daemon.PostAsync($"/runs/{runId}/resume", null))
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        await Polling.WaitUntilAsync(
            async () => (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunFinished) == 2, TimeSpan.FromSeconds(60));
        await daemon.WaitForStatusAsync(runId, "waiting_for_input");
        await LeftItsSlotAsync(daemon, runId);
        await AnswerAsync(daemon, runId, "large");

        using var second = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var events = await EventsAsync(daemon, runId);
        Assert.Equal(2, events.Count(e => e.Kind == RunEventKinds.InputNeeded));
        Assert.Equal(3, events.Count(e => e.Kind == RunEventKinds.RunStarted));
        var session = await daemon.Host.Services.GetRequiredService<Orkeon.Application.Interfaces.Checkpointing.IStateStore>().GetAsync(runId, Ct);
        Assert.Equal(["green", "large"], session!.AnsweredInputs.Values.Select(a => a.Answer).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resumed_run_reads_running_takes_a_slot_refuses_a_second_resume_and_can_be_cancelled()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), maxRuns: 1, configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var first = await SuspendedRunAsync(daemon);
        var second = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, first, "green");
        await AnswerAsync(daemon, second, "red");
        _gate.Holds = true;

        using var resumed = await daemon.PostAsync($"/runs/{first}/resume", null);
        await daemon.WaitForStatusAsync(first, "running");
        using var again = await daemon.PostAsync($"/runs/{first}/resume", null);
        using var other = await daemon.PostAsync($"/runs/{second}/resume", null);
        using var fresh = await daemon.StartRunAsync();
        using var cancelled = await daemon.PostAsync($"/runs/{first}/cancel", null);
        await daemon.WaitForStatusAsync(first, "failed");

        Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("run_not_suspended", await ErrorAsync(again));
        Assert.Equal((HttpStatusCode)429, other.StatusCode);
        Assert.Equal("at_limit", await ErrorAsync(other));
        Assert.True(other.Headers.Contains("Retry-After"));
        Assert.Equal((HttpStatusCode)429, fresh.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, cancelled.StatusCode);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task An_unknown_run_is_refused()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root));

        using var resumed = await daemon.PostAsync("/runs/01HZZZZZZZZZZZZZZZZZZZZZZZ/resume", null);

        Assert.Equal(HttpStatusCode.NotFound, resumed.StatusCode);
        Assert.Equal("unknown_run", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_that_succeeded_is_not_suspended()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("done"), configure: (root, _) => Suspending(root));
        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_suspended", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_whose_question_has_no_answer_yet_is_refused_and_named()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        using var run = await daemon.GetAsync($"/runs/{runId}");
        var requestId = (await HostApiHarness.Daemon.JsonAsync(run))["pending_input"]!["request_id"]!.GetValue<string>();

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        var body = await HostApiHarness.Daemon.JsonAsync(resumed);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("input_required", body["error"]!.GetValue<string>());
        Assert.Contains(requestId, body["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(1, (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunStarted));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_whose_crew_is_no_longer_hosted_is_refused()
    {
        string runId;
        await using (var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?")))
        {
            runId = await SuspendedRunAsync(daemon);
        }

        await using var restarted = await _harness.StartAsync(new HeldLlmProvider("unused"), configure: (root, _) =>
        {
            Suspending(root);
            var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
            host["Crews"] = new object[] { new { Name = "other", Path = _harness.CrewPath } };
        });

        using var resumed = await restarted.PostAsync($"/runs/{runId}/resume", null);

        Assert.Equal(HttpStatusCode.NotFound, resumed.StatusCode);
        Assert.Equal("unknown_crew", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_a_chat_channel_started_is_not_resumable()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var ran = await daemon.Host.Services.GetRequiredService<ICrewRunner>().RunAsync("support", "What changed?", "discord:thread");
        Assert.Equal(HostedRunOutcome.WaitingForInput, ran.Outcome);
        await AnswerAsync(daemon, ran.RunId!, "green");

        using var resumed = await daemon.PostAsync($"/runs/{ran.RunId}/resume", null);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_resumable", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_whose_input_the_history_masked_is_not_resumable()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon, new { token = "abc" });
        await AnswerAsync(daemon, runId, "green");

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_resumable", await ErrorAsync(resumed));
        var started = (await EventsAsync(daemon, runId)).First(e => e.Kind == RunEventKinds.RunStarted);
        var payload = started.Payload;
        Assert.NotNull(payload);
        Assert.False(payload["inputKept"]?.GetValue<bool>());
        Assert.DoesNotContain("abc", payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_whose_crew_key_changed_is_not_resumable_and_its_history_is_left_as_it_was()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        await File.WriteAllTextAsync(_harness.CrewPath, (await File.ReadAllTextAsync(_harness.CrewPath, Ct)).Replace("name: support", "name: renamed", StringComparison.Ordinal), Ct);

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        using var run = await daemon.GetAsync($"/runs/{runId}");

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_resumable", await ErrorAsync(resumed));
        Assert.Equal("waiting_for_input", (await HostApiHarness.Daemon.JsonAsync(run))["status"]!.GetValue<string>());
        Assert.Equal(1, (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunStarted));
        Assert.Empty(daemon.Registry.Running);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_is_refused_while_the_host_stops()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        daemon.Registry.CloseAdmission();

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resumed.StatusCode);
        Assert.Equal("host_stopping", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_is_refused_as_input_unavailable_when_the_host_keeps_no_checkpoints()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("done"), configure: (root, _) => Suspending(root, checkpoints: false));

        using var resumed = await daemon.PostAsync("/runs/01HZZZZZZZZZZZZZZZZZZZZZZZ/resume", null);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("input_unavailable", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task The_resume_route_needs_the_same_authorization_as_the_other_run_routes()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, api) =>
            {
                Suspending(root);
                api["Security"] = new { AllowedAuthSchemes = s_apiKey, ApiKeySecretNames = s_apiKeyName };
                root["Secrets"] = new { API_KEY = "secret" };
            });

        using var anonymous = await daemon.PostAsync("/runs/01HZZZZZZZZZZZZZZZZZZZZZZZ/resume", null);
        using var authorised = await daemon.PostAsync("/runs/01HZZZZZZZZZZZZZZZZZZZZZZZ/resume", null, authorization: "ApiKey secret");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, authorised.StatusCode);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_run_a_chat_channel_started_whose_crew_is_no_longer_hosted_is_not_resumable_rather_than_unknown()
    {
        string runId;
        await using (var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => Suspending(root), services: Form("Which colour?")))
        {
            var ran = await daemon.Host.Services.GetRequiredService<ICrewRunner>().RunAsync("support", "What changed?", "discord:thread");
            Assert.Equal(HostedRunOutcome.WaitingForInput, ran.Outcome);
            runId = ran.RunId!;
        }

        await using var restarted = await _harness.StartAsync(new HeldLlmProvider("unused"), configure: (root, _) =>
        {
            Suspending(root);
            var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
            host["Crews"] = new object[] { new { Name = "other", Path = _harness.CrewPath } };
        });

        using var resumed = await restarted.PostAsync($"/runs/{runId}/resume", null);

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_resumable", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_whose_folders_cannot_be_reopened_is_refused_before_its_202_and_the_run_still_waits()
    {
        var conversations = Path.Combine(_harness.Root, "conversations");
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                Suspending(root);
                var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
                host["Files"] = new Dictionary<string, object?> { ["Enabled"] = true, ["Root"] = conversations };
            },
            services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        // A file where the run's folder belongs: reopening it fails.
        var folder = Path.Combine(conversations, "run-" + runId);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        await File.WriteAllTextAsync(folder, "not a folder", Ct);

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await Polling.WaitUntilAsync(() => daemon.Registry.Running.Count == 0, TimeSpan.FromSeconds(60));
        using var run = await daemon.GetAsync($"/runs/{runId}");

        Assert.NotEqual(HttpStatusCode.Accepted, resumed.StatusCode);
        Assert.Equal("internal_error", await ErrorAsync(resumed));
        Assert.Equal("waiting_for_input", (await HostApiHarness.Daemon.JsonAsync(run))["status"]!.GetValue<string>());
        Assert.Equal(1, (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunStarted));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_whose_check_hangs_ends_at_the_run_timeout_and_frees_its_slot()
    {
        var clock = new ManualTimeProvider();
        StubHangingStateStore? store = null;
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                Suspending(root);
                ((Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!)["RunTimeout"] = "00:05:00";
            },
            services: s =>
            {
                Form("Which colour?")(s);
                s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton<Orkeon.Infrastructure.Checkpointing.InMemoryStateStore>();
                s.AddSingleton<Orkeon.Application.Interfaces.Checkpointing.IStateStore>(sp =>
                    store = new StubHangingStateStore(sp.GetRequiredService<Orkeon.Infrastructure.Checkpointing.InMemoryStateStore>()));
            });
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        store!.HangsReads = true;

        var resuming = daemon.PostAsync($"/runs/{runId}/resume", null);
        // The deadline is armed on the injected clock once the resume holds its slot: moving the clock past it ends the check.
        await Polling.WaitUntilAsync(() =>
        {
            if (daemon.Registry.Running.Any(r => r.Id == runId))
                clock.Advance(TimeSpan.FromMinutes(6));
            return resuming.IsCompleted;
        }, TimeSpan.FromSeconds(60));
        using var resumed = await resuming;
        var body = await HostApiHarness.Daemon.JsonAsync(resumed);

        // The run never resumed and still waits: a retry may succeed, which a 409 run_not_suspended would deny.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resumed.StatusCode);
        Assert.Equal("resume_check_timed_out", body["error"]!.GetValue<string>());
        Assert.True(resumed.Headers.Contains("Retry-After"));
        Assert.Contains("timed out", body["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(daemon.Registry.Running);
        Assert.Equal(1, (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunStarted));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_asked_after_run_finished_but_before_the_run_freed_its_slot_is_told_to_retry()
    {
        using var settling = new SettlingGate { Holds = true };
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) => Suspending(root),
            services: s => s.AddScoped<IAgentExecutionService>(sp => new StubSettlingAgentExecutionService(
                new FormAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), _gate, "Which colour?"), settling)));
        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        var history = daemon.Host.Services.GetRequiredService<IRunHistoryReader>();
        // The run recorded run.finished and holds its slot: its scope is disposed after the one and before the other.
        await settling.Reached.WaitAsync(Ct);
        await Polling.WaitUntilAsync(async () => (await history.GetAsync(runId, Ct))?.Status == RunStatus.WaitingForInput, TimeSpan.FromSeconds(60));
        await AnswerAsync(daemon, runId, "green");

        using var early = await daemon.PostAsync($"/runs/{runId}/resume", null);
        var stillRunning = daemon.Registry.Running.Any(r => r.Id == runId);
        settling.Release();
        await LeftItsSlotAsync(daemon, runId);
        using var retried = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.True(stillRunning);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("run_settling", await ErrorAsync(early));
        Assert.Equal("1", Assert.Single(early.Headers.GetValues("Retry-After")));
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_whose_kept_folders_are_gone_is_not_resumable_and_the_run_still_waits()
    {
        var conversations = Path.Combine(_harness.Root, "conversations");
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                Suspending(root);
                var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
                host["Files"] = new Dictionary<string, object?> { ["Enabled"] = true, ["Root"] = conversations };
            },
            services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        // What retention or an operator did: the folders the run kept are gone.
        Directory.Delete(Path.Combine(conversations, "run-" + runId), recursive: true);

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await Polling.WaitUntilAsync(() => daemon.Registry.Running.Count == 0, TimeSpan.FromSeconds(60));
        using var run = await daemon.GetAsync($"/runs/{runId}");

        Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
        Assert.Equal("run_not_resumable", await ErrorAsync(resumed));
        Assert.Equal("waiting_for_input", (await HostApiHarness.Daemon.JsonAsync(run))["status"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(conversations, "run-" + runId)));
        Assert.Equal(1, (await EventsAsync(daemon, runId)).Count(e => e.Kind == RunEventKinds.RunStarted));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resume_is_refused_as_run_history_disabled_when_the_host_keeps_no_history()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("done"),
            configure: (root, _) =>
            {
                Suspending(root);
                ((Dictionary<string, object?>)root["Orkeon"]!)["RunHistory"] = new { Enabled = false };
            });

        using var resumed = await daemon.PostAsync("/runs/01HZZZZZZZZZZZZZZZZZZZZZZZ/resume", null);

        Assert.Equal(HttpStatusCode.NotImplemented, resumed.StatusCode);
        Assert.Equal("run_history_disabled", await ErrorAsync(resumed));
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resumed_run_in_flight_at_shutdown_is_stopped_by_the_drain()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                Suspending(root);
                ((Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!)["ShutdownGracePeriod"] = "00:00:00.050";
            },
            services: Form("Which colour?"));
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        _gate.Holds = true;
        using (var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null))
            Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
        await daemon.WaitForStatusAsync(runId, "running");
        var run = Assert.Single(daemon.Registry.Running, r => r.Id == runId);

        await daemon.Host.StopAsync(CancellationToken.None);
        await Polling.WaitUntilAsync(() => daemon.Registry.Running.Count == 0, TimeSpan.FromSeconds(60));

        Assert.True(run.StopRequested);
        Assert.True(run.Cancellation.IsCancellationRequested);
    }

    [Fact]
    [Trait("BR", "546")]
    public async Task A_resumed_run_runs_with_its_crews_own_mounts()
    {
        var granted = Path.Combine(_harness.Root, "granted");
        Directory.CreateDirectory(granted);
        var spy = new SpyFileSystemScope();
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) =>
            {
                Suspending(root);
                var host = (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;
                host["Crews"] = new object[]
                {
                    new { Name = "support", Path = _harness.CrewPath, Mounts = new[] { $"{Orkeon.Domain.FileSystem.FileSystemMount.Quote(granted)}:/output:rw" } },
                };
            },
            services: s =>
            {
                Form("Which colour?")(s);
                s.AddSingleton<Orkeon.Domain.FileSystem.IFileSystemScope>(spy);
            });
        var runId = await SuspendedRunAsync(daemon);
        await AnswerAsync(daemon, runId, "green");
        var before = spy.Entered.Count;

        using var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
        // The resume's check loads the crew in its namespace, then the run runs in its own: both carry the crew's folders.
        var entered = spy.Entered.Skip(before).ToList();
        Assert.Equal(2, entered.Count);
        Assert.All(entered, paths => Assert.Contains("/output", paths, StringComparer.Ordinal));
    }
}
