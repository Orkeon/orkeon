using System.Text.Json;
using Orkeon.Scripting.Runtime;
using Orkeon.Scripting.Tests.Doubles;
using Orkeon.Tests.Shared.Timing;
using static Orkeon.Scripting.Tests.Doubles.FakeToolCallingLlmProvider;

namespace Orkeon.Scripting.Tests.Runtime;

/// <summary>#504: the read-only <c>spawn_agent</c> calls of one model response run together.</summary>
public sealed class SpawnAgentParallelTests
{
    // A read-only agent logs its start, waits until `wait` agents have arrived, then logs its end; a
    // writer only logs its run. The root's output is the log. `arrived()` tells the test the last one came.
    private static string Crew(int wait, string crewOptions, string extraAgents = "", string rootMode = "bypassPermissions") => $$"""
        const log = [];
        let arrived = 0, open;
        const all = new Promise(r => open = r);
        const ro = (n) => agentBuilder().name(n).role("R").goal("G").readOnly()
            .body(async () => {
                log.push("start " + n);
                if (++arrived >= {{wait}}) { open(); __arrived(); }
                await all;
                log.push("end " + n);
                return "out-" + n;
            }).build();
        const rw = (n) => agentBuilder().name(n).role("R").goal("G")
            .body(async () => { log.push("run " + n); return "out-" + n; }).build();
        const root = agentBuilder().name("root").role("R").goal("G")
            .body(async (input, ctx) => { await ctx.llm.act("go", { permissionMode: "{{rootMode}}" }); return JSON.stringify(log); })
            .build();
        crewBuilder().name("c"){{crewOptions}}.withAgent(root)
            .withAgent(ro("e1")).withAgent(ro("e2")).withAgent(ro("e3")).withAgent(rw("w")){{extraAgents}}.build();
        """;

    private static (string, string) Spawn(string agent) => ("spawn_agent", "{\"agent\":\"" + agent + "\",\"input\":\"go\"}");

    private sealed record Run(FakeToolCallingLlmProvider Provider, JsCrew Crew, List<string> Log);

    private static async Task<Run> RunAsync(string js, CancellationToken ct, Action? onArrived = null, params ScriptStep[] script)
    {
        var provider = new FakeToolCallingLlmProvider(script);
        var engine = new JsEngineFactory(llmProvider: provider).Create();
        engine.SetValue("__arrived", new Action(() => onArrived?.Invoke()));
        var crew = (JsCrew)(await engine.EvaluateAsync(js, null, ct)).ToObject()!;
        var result = await crew.RunAsync(null, ct);
        var log = JsonSerializer.Deserialize<List<string>>(result.tasks[0].output!.ToString()!)!;
        return new(provider, crew, log);
    }

    // A sequential run never lets the first child end: the bound turns that hang into a failure.
    private static CancellationTokenSource HangGuard()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(HangGuards.EnginePromise);
        return cts;
    }

    private static List<string> ToolResults(FakeToolCallingLlmProvider provider, int turn)
        => [.. provider.Turns[turn].Where(m => m.Role == "tool").Select(m => m.Content)];

    [Fact]
    [Trait("BR", "ISSUE-504")]
    public async Task ShouldOverlapTheChildren_WhenOneResponseSpawnsThreeReadOnlyAgents()
    {
        using var guard = HangGuard();
        var run = await RunAsync(Crew(3, ""), guard.Token, null,
            ScriptStep.Calls(Spawn("e1"), Spawn("e2"), Spawn("e3")),
            ScriptStep.Answer("root-done"));

        Assert.Equal(["start e1", "start e2", "start e3"], run.Log.Take(3));
        Assert.Equal(6, run.Log.Count);
    }

    // The children end in the order e2, e3, e1, unlike the call order e1, e2, e3.
    [Fact]
    [Trait("BR", "ISSUE-504")]
    public async Task ShouldReturnTheResultsInCallOrder_WhenTheChildrenEndInAnotherOrder()
    {
        const string js = """
            const log = [];
            let arrived = 0, open;
            const all = new Promise(r => open = r);
            const ended = {};
            const ends = (n) => new Promise(r => ended[n] = r);
            const after = { e1: ends("e3"), e2: Promise.resolve(), e3: ends("e2") };
            const ro = (n) => agentBuilder().name(n).role("R").goal("G").readOnly()
                .body(async () => {
                    if (++arrived >= 3) open();
                    await all;
                    await after[n];
                    log.push("end " + n);
                    if (ended[n]) ended[n]();
                    return "out-" + n;
                }).build();
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => { await ctx.llm.act("go", { permissionMode: "plan" }); return JSON.stringify(log); })
                .build();
            crewBuilder().name("c").withAgent(root).withAgent(ro("e1")).withAgent(ro("e2")).withAgent(ro("e3")).build();
            """;
        using var guard = HangGuard();
        var run = await RunAsync(js, guard.Token, null,
            ScriptStep.Calls(Spawn("e1"), Spawn("e2"), Spawn("e3")),
            ScriptStep.Answer("root-done"));

        Assert.Equal(["end e2", "end e3", "end e1"], run.Log);
        var results = ToolResults(run.Provider, 1);
        Assert.Equal(3, results.Count);
        Assert.Contains("out-e1", results[0], StringComparison.Ordinal);
        Assert.Contains("out-e2", results[1], StringComparison.Ordinal);
        Assert.Contains("out-e3", results[2], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-504")]
    public async Task ShouldKeepAnEditSpawnABarrier_WhenItSitsBetweenReadOnlySpawns()
    {
        using var guard = HangGuard();
        var run = await RunAsync(Crew(2, ".budget({ spawnedAgents: 8 })"), guard.Token, null,
            ScriptStep.Calls(Spawn("e1"), Spawn("e2"), Spawn("w"), Spawn("e3")),
            ScriptStep.Answer("root-done"));

        var log = run.Log;
        Assert.True(log.IndexOf("start e2") < log.IndexOf("end e1"), string.Join(", ", log));
        Assert.True(log.IndexOf("run w") > Math.Max(log.IndexOf("end e1"), log.IndexOf("end e2")), string.Join(", ", log));
        Assert.True(log.IndexOf("start e3") > log.IndexOf("run w"), string.Join(", ", log));
        Assert.Equal(4, ToolResults(run.Provider, 1).Count);
    }

    // #512: two spawns of one read-only agent in one response are siblings, not a recursion: the second waits for
    // the agent's instance and both results come back.
    [Fact]
    [Trait("BR", "ISSUE-512")]
    public async Task ShouldRunBothSpawns_WhenOneResponseSpawnsTheSameReadOnlyAgentTwice()
    {
        using var guard = HangGuard();
        var run = await RunAsync(Crew(1, ""), guard.Token, null,
            ScriptStep.Calls(Spawn("e1"), Spawn("e1")),
            ScriptStep.Answer("root-done"));

        var results = ToolResults(run.Provider, 1);
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Contains("out-e1", r, StringComparison.Ordinal));
        Assert.DoesNotContain(results, r => r.Contains("Recursive", StringComparison.Ordinal));
    }

    // #512: e1 already runs in the background, held on `gate`, when the root's response spawns e1 and e2: the
    // crew's most recent attempt is e1's, yet the spawn of e1 waits for its instance instead of being refused.
    // e2 opens the gate, so the background run ends and the spawned e1 runs.
    [Fact]
    [Trait("BR", "ISSUE-512")]
    public async Task ShouldWaitForTheAgent_WhenASpawnTargetsAnAgentRunningOutsideTheCallersChain()
    {
        const string js = """
            let open, started;
            const gate = new Promise(r => open = r);
            const begun = new Promise(r => started = r);
            const e1 = agentBuilder().name("e1").role("R").goal("G").readOnly()
                .body(async (input) => { if (input === "bg") { started(); await gate; } return "out-e1-" + input; }).build();
            const e2 = agentBuilder().name("e2").role("R").goal("G").readOnly()
                .body(async () => { open(); return "out-e2"; }).build();
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => {
                    ctx.spawnBackground("e1", "bg");
                    await begun;
                    await ctx.llm.act("go", { permissionMode: "plan" });
                    await ctx.waitForChildren();
                    return "[]";
                }).build();
            crewBuilder().name("c").withAgent(root).withAgent(e1).withAgent(e2).build();
            """;
        using var guard = HangGuard();
        var run = await RunAsync(js, guard.Token, null,
            ScriptStep.Calls(Spawn("e1"), Spawn("e2")),
            ScriptStep.Answer("root-done"));

        var results = ToolResults(run.Provider, 1);
        Assert.Equal(2, results.Count);
        Assert.Contains("out-e1-go", results[0], StringComparison.Ordinal);
        Assert.Contains("out-e2", results[1], StringComparison.Ordinal);
    }

    // #512: a child that spawns its own agent is still a recursion.
    [Fact]
    [Trait("BR", "ISSUE-512")]
    public async Task ShouldRefuseTheSpawn_WhenAChildSpawnsItsOwnAgent()
    {
        const string js = """
            const self = agentBuilder().name("self").role("R").goal("G").readOnly()
                .body(async (input, ctx) => {
                    if (input !== "go") return "plain";
                    await ctx.llm.act("again", { permissionMode: "plan" });
                    return "child-done";
                }).build();
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => { await ctx.llm.act("go", { permissionMode: "plan" }); return "[]"; })
                .build();
            crewBuilder().name("c").withAgent(root).withAgent(self).build();
            """;
        using var guard = HangGuard();
        var run = await RunAsync(js, guard.Token, null,
            ScriptStep.Calls(Spawn("self")),
            ScriptStep.Calls(Spawn("self")),
            ScriptStep.Answer("child-answer"),
            ScriptStep.Answer("root-done"));

        var childResults = ToolResults(run.Provider, 2);
        Assert.Single(childResults);
        Assert.Contains("Recursive invocation of agent 'self'", childResults[0], StringComparison.Ordinal);
    }

    // x takes the only permit of the gate, then spawns two read-only children at once: it hands its
    // permit back for them, or they would wait for it forever.
    [Fact]
    [Trait("BR", "ISSUE-504")]
    public async Task ShouldNotHang_WhenTheCrewGateHoldsOnePermitAndAChildFansOut()
    {
        const string x = """
            .withAgent(agentBuilder().name("x").role("R").goal("G").readOnly()
                .body(async (input, ctx) => (await ctx.llm.act("fan out", { permissionMode: "plan" })).output).build())
            """;
        using var guard = HangGuard();
        var run = await RunAsync(Crew(1, ".concurrency(1)", x), guard.Token, null,
            ScriptStep.Calls(Spawn("x"), Spawn("e1")),
            ScriptStep.Calls(Spawn("e2"), Spawn("e3")),
            ScriptStep.Answer("x-done"),
            ScriptStep.Answer("root-done"));

        Assert.Equal(6, run.Log.Count);
        Assert.Equal(1, run.Crew.ConcurrencyGate.CurrentCount);
        var rootResults = ToolResults(run.Provider, 3);
        Assert.Contains("x-done", rootResults[0], StringComparison.Ordinal);
        Assert.Contains("out-e1", rootResults[1], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-504")]
    public async Task ShouldStopEveryChild_WhenTheParentIsCancelledDuringTheGroup()
    {
        using var guard = HangGuard();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        JsCrew? crew = null;
        var provider = new FakeToolCallingLlmProvider(
            ScriptStep.Calls(Spawn("e1"), Spawn("e2"), Spawn("e3")),
            ScriptStep.Answer("root-done"));
        var engine = new JsEngineFactory(llmProvider: provider).Create();
        // The children wait for a fourth that never comes: the run is cancelled once all three are in.
        var started = 0;
        engine.SetValue("__arrived", new Action(() => { }));
        engine.SetValue("__started", new Action(() => { if (Interlocked.Increment(ref started) == 3) cancel.Cancel(); }));
        var js = Crew(99, "").Replace("log.push(\"start \" + n);", "log.push(\"start \" + n); __started();", StringComparison.Ordinal);
        crew = (JsCrew)(await engine.EvaluateAsync(js, null, guard.Token)).ToObject()!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => crew.RunAsync(null, cancel.Token));

        Assert.Equal(3, started);
        Assert.DoesNotContain(crew.Instances.List(), i => i.State == "running");
    }
}
