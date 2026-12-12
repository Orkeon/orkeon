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
/// #545: <c>GET /events</c>, the host-wide stream of the runs' status events (<c>run.started</c>, <c>input.needed</c>,
/// <c>input.given</c>, <c>run.finished</c>), each frame naming its run and crew, and <c>GET /runs?status=</c>.
/// </summary>
public sealed class HostApiHostEventsTests : IDisposable
{
    private static readonly string[] s_apiKey = ["ApiKey"];
    private static readonly string[] s_apiKeyName = ["API_KEY"];

    private readonly HostApiHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Sse(HttpRequestMessage request) => request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

    private static Dictionary<string, object?> HostSection(Dictionary<string, object?> root) =>
        (Dictionary<string, object?>)((Dictionary<string, object?>)root["Orkeon"]!)["Host"]!;

    private static void LongRunTimeout(Dictionary<string, object?> root) => HostSection(root)["RunTimeout"] = "20.00:00:00";

    private static async Task<string> RunIdAsync(HttpResponseMessage accepted) =>
        (await HostApiHarness.Daemon.JsonAsync(accepted))["run_id"]!.GetValue<string>();

    /// <summary>A host-wide stream being read: its frames, keep-alives left out, one at a time.</summary>
    private sealed class HostStream(HttpResponseMessage response, StreamReader reader, bool sse) : IDisposable
    {
        public HttpResponseMessage Response => response;

        public static async Task<HostStream> OpenAsync(HostApiHarness.Daemon daemon, string path = "/events", bool sse = false)
        {
            var response = await daemon.SendAsync(HttpMethod.Get, path, null, configure: sse ? Sse : null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
#pragma warning disable CA2000 // The HostStream owns the reader and disposes it.
            var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
#pragma warning restore CA2000
            return new HostStream(response, reader, sse);
        }

        /// <summary>The next frame: the SSE event name (null in NDJSON) and its data.</summary>
        public async Task<(string? Event, JsonObject Data)> NextAsync()
        {
            string? kind = null;
            while (await reader.ReadLineAsync(Ct) is { } line)
            {
                if (line.Length == 0 || line.StartsWith(':'))
                    continue;
                if (!sse)
                    return (null, JsonNode.Parse(line)!.AsObject());
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                    kind = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                    return (kind, JsonNode.Parse(line[6..])!.AsObject());
            }

            throw new InvalidOperationException("The host-wide stream ended.");
        }

        /// <summary>Frames up to and including the first one <paramref name="last"/> accepts.</summary>
        public async Task<List<JsonObject>> UntilAsync(Func<JsonObject, bool> last)
        {
            var frames = new List<JsonObject>();
            while (true)
            {
                var (_, data) = await NextAsync();
                frames.Add(data);
                if (last(data))
                    return frames;
            }
        }

        public void Dispose()
        {
            reader.Dispose();
            response.Dispose();
        }
    }

    private static string Kind(JsonObject frame) => frame["event"]!["kind"]!.GetValue<string>();

    private static string Run(JsonObject frame) => frame["run_id"]!.GetValue<string>();

    private static bool Is(JsonObject frame, string runId, string kind) => Run(frame) == runId && Kind(frame) == kind;

    [Fact]
    [Trait("BR", "#545")]
    public async Task A_run_started_after_the_client_connected_streams_its_status_events_redacted_and_nothing_else()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) => ((Dictionary<string, object?>)root["Orkeon"]!)["Checkpointing"] = new { Enabled = true, Store = "memory" },
            services: s => s.AddScoped<IAgentExecutionService>(sp => new AskingAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), "Which colour? Use password=hunter2hunter2")));
        using var stream = await HostStream.OpenAsync(daemon, sse: true);

        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        var (startedName, started) = await stream.NextAsync();
        var (neededName, needed) = await stream.NextAsync();
        using var posted = await daemon.PostAsync($"/runs/{runId}/input", new { answer = "green" });
        var rest = await stream.UntilAsync(f => Is(f, runId, RunEventKinds.RunFinished));

        Assert.StartsWith("text/event-stream", stream.Response.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
        Assert.Equal(RunEventKinds.RunStarted, startedName);
        Assert.Equal(RunEventKinds.InputNeeded, neededName);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        var frames = new List<JsonObject> { started, needed };
        frames.AddRange(rest);
        Assert.Equal(
            [RunEventKinds.RunStarted, RunEventKinds.InputNeeded, RunEventKinds.InputGiven, RunEventKinds.RunFinished],
            frames.Select(Kind));
        Assert.All(frames, f =>
        {
            Assert.Equal(runId, Run(f));
            Assert.Equal("support", f["crew"]!.GetValue<string>());
            Assert.NotNull(f["event"]!["seq"]);
        });
        // The payload is redacted as the history records it.
        var prompt = needed["event"]!["prompt"]!.GetValue<string>();
        Assert.StartsWith("Which colour?", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2hunter2", prompt, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task Two_runs_interleave_on_one_stream_and_crew_keeps_only_its_crew()
    {
        var llm = new HeldLlmProvider("the answer", held: true);
        await using var daemon = await _harness.StartAsync(llm, configure: (root, _) =>
        {
            // A second hosted name over the same crew file: its runs carry "triage" as their crew key.
            HostSection(root)["Crews"] = new object[]
            {
                new { Name = "support", Path = _harness.CrewPath, Profile = new { MaxConcurrentRuns = 4 } },
                new { Name = "triage", Path = _harness.CrewPath, Profile = new { MaxConcurrentRuns = 4 } },
            };
        });
        using var all = await HostStream.OpenAsync(daemon);
        using var triageOnly = await HostStream.OpenAsync(daemon, "/events?crew=triage");

        using var first = await daemon.StartRunAsync(crew: "support");
        var supportRun = await RunIdAsync(first);
        await all.UntilAsync(f => Is(f, supportRun, RunEventKinds.RunStarted));
        using var second = await daemon.StartRunAsync(crew: "triage");
        var triageRun = await RunIdAsync(second);
        var interleaved = await all.UntilAsync(f => Is(f, triageRun, RunEventKinds.RunStarted));
        llm.Release();
        var finished = new HashSet<string>();
        var tail = await all.UntilAsync(f =>
        {
            if (Kind(f) == RunEventKinds.RunFinished)
                finished.Add(Run(f));
            return finished.Count == 2;
        });

        // Every support event was published before the next run starts: on the filtered stream it would come first.
        using var third = await daemon.StartRunAsync(crew: "triage");
        var lastRun = await RunIdAsync(third);
        var filtered = await triageOnly.UntilAsync(f => Is(f, lastRun, RunEventKinds.RunStarted));

        Assert.Contains(interleaved, f => Is(f, triageRun, RunEventKinds.RunStarted));
        Assert.Contains(tail, f => Is(f, supportRun, RunEventKinds.RunFinished));
        Assert.Contains(tail, f => Is(f, triageRun, RunEventKinds.RunFinished));
        Assert.All(tail.Concat(interleaved).Where(f => Run(f) == triageRun), f => Assert.Equal("triage", f["crew"]!.GetValue<string>()));
        Assert.All(filtered, f => Assert.Equal("triage", f["crew"]!.GetValue<string>()));
        Assert.DoesNotContain(filtered, f => Run(f) == supportRun);
        Assert.Contains(filtered, f => Is(f, triageRun, RunEventKinds.RunFinished));
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task A_quiet_stream_gets_a_keep_alive_each_interval_of_the_clock()
    {
        var clock = new ManualTimeProvider();
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"), configure: (root, _) => LongRunTimeout(root), services: s => s.AddSingleton<TimeProvider>(clock));

        using var response = await daemon.SendAsync(HttpMethod.Get, "/events", null, configure: Sse);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        var keepAlives = Task.Run(async () =>
        {
            var count = 0;
            while (await reader.ReadLineAsync(Ct) is { } line)
            {
                if (line == ": keep-alive" && ++count == 2)
                    return true;
            }

            return false;
        }, Ct);

        while (!keepAlives.IsCompleted)
        {
            await Polling.WaitUntilAsync(() => clock.PendingTimers > 0 || keepAlives.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(16));
        }

        Assert.True(await keepAlives);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task The_host_wide_stream_counts_in_max_event_streams_and_a_client_that_left_frees_its_slot()
    {
        var clock = new ManualTimeProvider();
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, api) =>
            {
                LongRunTimeout(root);
                api["MaxEventStreams"] = 1;
            },
            services: s => s.AddSingleton<TimeProvider>(clock));

        var held = await HostStream.OpenAsync(daemon);
        using (var refused = await daemon.GetAsync("/events"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("too_many_streams", (await HostApiHarness.Daemon.JsonAsync(refused))["error"]!.GetValue<string>());
        }

        held.Dispose();

        // The server learns the client left at its next keep-alive write, on the injected clock.
        HttpResponseMessage? again = null;
        await Polling.WaitUntilAsync(async () =>
        {
            if (clock.PendingTimers > 0)
                clock.Advance(TimeSpan.FromSeconds(16));
            var response = await daemon.GetAsync("/events");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                again = response;
                return true;
            }

            response.Dispose();
            return false;
        }, TimeSpan.FromSeconds(60));

        using (again)
            Assert.Equal(HttpStatusCode.OK, again!.StatusCode);
    }

    [Fact]
    [Trait("BR", "548")]
    public async Task Another_method_on_the_stream_or_a_path_under_it_is_a_405()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("unused"));

        using var posted = await daemon.PostAsync("/events", new { crew = "support" });
        using var under = await daemon.GetAsync("/events/x");

        foreach (var response in new[] { posted, under })
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            Assert.Equal("method_not_allowed", (await HostApiHarness.Daemon.JsonAsync(response))["error"]!.GetValue<string>());
        }
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task The_stream_needs_the_credential_an_unknown_path_is_a_404_without_one_and_the_probes_stay_open()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("unused"), configure: (root, api) =>
        {
            api["Security"] = new { AllowedAuthSchemes = s_apiKey, ApiKeySecretNames = s_apiKeyName };
            root["Secrets"] = new { API_KEY = "secret" };
        });

        using var anonymous = await daemon.GetAsync("/events");
        using var unknown = await daemon.GetAsync("/nowhere");
        using var probe = await daemon.GetAsync("/healthz");
        using var allowed = await daemon.GetAsync("/events", "ApiKey secret");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.StartsWith("application/x-ndjson", allowed.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task Get_runs_filters_on_status_and_refuses_an_unknown_one()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("the answer"));
        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        await daemon.WaitForStatusAsync(runId, "succeeded");

        using var succeeded = await daemon.GetAsync("/runs?status=succeeded");
        using var running = await daemon.GetAsync("/runs?status=running");
        using var unknown = await daemon.GetAsync("/runs?status=sleeping");

        var listed = (await HostApiHarness.Daemon.JsonAsync(succeeded))["runs"]!.AsArray();
        Assert.Contains(listed, r => r!["run_id"]!.GetValue<string>() == runId);
        Assert.Empty((await HostApiHarness.Daemon.JsonAsync(running))["runs"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("invalid_request", (await HostApiHarness.Daemon.JsonAsync(unknown))["error"]!.GetValue<string>());
    }

    private static void Suspending(Dictionary<string, object?> root, string store = "Jsonl")
    {
        var orkeon = (Dictionary<string, object?>)root["Orkeon"]!;
        orkeon["Checkpointing"] = new { Enabled = true, Store = "memory" };
        orkeon["HumanInput"] = new { Pause = "Suspend" };
        orkeon["RunHistory"] = new { Store = store };
    }

    [Theory]
    [InlineData("Jsonl")]
    [InlineData("Sqlite")]
    [Trait("BR", "#545")]
    public async Task A_resumed_run_streams_the_seq_and_the_resumed_flag_the_history_stores(string store)
    {
        var gate = new FormGate();
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, _) => Suspending(root, store),
            services: s => s.AddScoped<IAgentExecutionService>(sp => new FormAgentExecutionService(sp.GetRequiredService<IHumanInputProvider>(), gate, ["Which colour?"])));
        using var stream = await HostStream.OpenAsync(daemon);

        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        var first = await stream.UntilAsync(f => Is(f, runId, RunEventKinds.RunFinished));
        await Polling.WaitUntilAsync(() => daemon.Registry.Running.All(r => r.Id != runId), TimeSpan.FromSeconds(60));
        using (var posted = await daemon.PostAsync($"/runs/{runId}/input", new { answer = "green" }))
            Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        using (var resumed = await daemon.PostAsync($"/runs/{runId}/resume", null))
            Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
        var second = await stream.UntilAsync(f => Is(f, runId, RunEventKinds.RunFinished));
        await daemon.WaitForStatusAsync(runId, "succeeded");
        var stored = await daemon.Host.Services.GetRequiredService<IRunHistoryReader>().ReadEventsAsync(runId, 1, Ct);

        var frames = first.Concat(second).Where(f => Run(f) == runId).ToList();
        var seqs = frames.Select(f => f["event"]!["seq"]!.GetValue<int>()).ToList();
        Assert.Equal(seqs.Order().Distinct(), seqs);
        var starts = frames.Where(f => Kind(f) == RunEventKinds.RunStarted).ToList();
        Assert.Equal(2, starts.Count);
        Assert.Null(starts[0]["event"]!["resumed"]);
        Assert.True(starts[1]["event"]!["resumed"]!.GetValue<bool>());
        // Each frame carries the seq the history stored for the same event.
        Assert.All(frames, f =>
        {
            var seq = f["event"]!["seq"]!.GetValue<int>();
            Assert.Contains(stored, e => e.Seq == seq && e.Kind == Kind(f));
        });
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task The_streams_run_started_carries_the_status_and_not_the_callers_input_nor_its_idempotency()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("the answer"));
        using var stream = await HostStream.OpenAsync(daemon);

        using var accepted = await daemon.StartRunAsync(prompt: "The secret plan", idempotencyKey: "key-1", variables: new { city = "Lyon" });
        var runId = await RunIdAsync(accepted);
        var frames = await stream.UntilAsync(f => Is(f, runId, RunEventKinds.RunFinished));
        await daemon.WaitForStatusAsync(runId, "succeeded");
        var stored = (await daemon.Host.Services.GetRequiredService<IRunHistoryReader>().ReadEventsAsync(runId, 1, Ct))
            .First(e => e.Kind == RunEventKinds.RunStarted);

        var started = frames.First(f => Is(f, runId, RunEventKinds.RunStarted))["event"]!.AsObject();
        Assert.Equal("support", started["target"]!.GetValue<string>());
        Assert.Equal("api", started["origin"]!.GetValue<string>());
        Assert.Equal(runId, started["hostRunId"]!.GetValue<string>());
        foreach (var hidden in new[] { "input", "inputKept", "idempotencyKey", "requestHash" })
            Assert.False(started.ContainsKey(hidden), hidden);
        Assert.DoesNotContain("Lyon", started.ToJsonString(), StringComparison.Ordinal);
        // The history keeps the whole event.
        Assert.NotNull(stored.Payload?["input"]);
        Assert.Equal("key-1", stored.Payload?["idempotencyKey"]?.GetValue<string>());
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task Crew_is_matched_ignoring_case_on_events_and_runs_and_an_unknown_one_is_refused_on_events()
    {
        await using var daemon = await _harness.StartAsync(new HeldLlmProvider("the answer"));
        using var stream = await HostStream.OpenAsync(daemon, "/events?crew=SUPPORT");
        using var unknown = await daemon.GetAsync("/events?crew=nobody");

        using var accepted = await daemon.StartRunAsync();
        var runId = await RunIdAsync(accepted);
        var frames = await stream.UntilAsync(f => Is(f, runId, RunEventKinds.RunFinished));
        await daemon.WaitForStatusAsync(runId, "succeeded");
        using var listed = await daemon.GetAsync("/runs?crew=Support");
        using var elsewhere = await daemon.GetAsync("/runs?crew=nobody");

        Assert.All(frames, f => Assert.Equal("support", f["crew"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_crew", (await HostApiHarness.Daemon.JsonAsync(unknown))["error"]!.GetValue<string>());
        Assert.Contains((await HostApiHarness.Daemon.JsonAsync(listed))["runs"]!.AsArray(), r => r!["run_id"]!.GetValue<string>() == runId);
        Assert.Equal(HttpStatusCode.OK, elsewhere.StatusCode);
        Assert.Empty((await HostApiHarness.Daemon.JsonAsync(elsewhere))["runs"]!.AsArray());
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task A_client_that_stops_reading_without_closing_has_its_stream_ended_and_its_slot_freed()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("unused"),
            configure: (root, api) =>
            {
                LongRunTimeout(root);
                api["MaxEventStreams"] = 1;
            });
        // Opened and never read: once the socket buffers are full, the server's write blocks.
        using var stalled = await daemon.SendAsync(HttpMethod.Get, "/events", null);
        Assert.Equal(HttpStatusCode.OK, stalled.StatusCode);
        var hub = daemon.Host.Services.GetRequiredService<HostEventHub>();
        await Polling.WaitUntilAsync(() => hub.SubscriberCount == 1, TimeSpan.FromSeconds(60));
        var bulky = new JsonObject { ["prompt"] = new string('x', 16 * 1024) };

        // Far more than the socket buffers and the stream's queue hold together.
        for (var seq = 1; seq <= 2 * HostEventHub.SubscriberCapacity; seq++)
            hub.Publish(new HostRunEvent("run-1", "support", new RunEvent { Kind = RunEventKinds.InputNeeded, Seq = seq, Payload = (JsonObject)bulky.DeepClone() }));

        HttpResponseMessage? again = null;
        await Polling.WaitUntilAsync(async () =>
        {
            var response = await daemon.GetAsync("/events");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                again = response;
                return true;
            }

            response.Dispose();
            return false;
        }, TimeSpan.FromSeconds(60));

        using (again)
            Assert.Equal(HttpStatusCode.OK, again!.StatusCode);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task With_the_history_off_a_run_still_reports_its_progress_and_streams_its_status_numbered_from_one()
    {
        await using var daemon = await _harness.StartAsync(
            new HeldLlmProvider("the answer"),
            configure: (root, _) => ((Dictionary<string, object?>)root["Orkeon"]!)["RunHistory"] = new { Enabled = false });
        using var stream = await HostStream.OpenAsync(daemon);
        var progress = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var ran = await daemon.Host.Services.GetRequiredService<ICrewRunner>().RunAsync("support", "What changed?", "test", onProgress: progress.Enqueue);
        var frames = await stream.UntilAsync(f => Is(f, ran.RunId!, RunEventKinds.RunFinished));

        Assert.Equal(HostedRunOutcome.Completed, ran.Outcome);
        Assert.Contains(progress, p => p.Contains("step 1 done", StringComparison.Ordinal));
        Assert.Equal([RunEventKinds.RunStarted, RunEventKinds.RunFinished], frames.Select(Kind));
        Assert.Equal(1, frames[0]["event"]!["seq"]!.GetValue<int>());
    }
}
