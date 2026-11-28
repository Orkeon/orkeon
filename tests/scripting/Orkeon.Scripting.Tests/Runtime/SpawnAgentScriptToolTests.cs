using Orkeon.Domain.Autonomous;
using Orkeon.Domain.Tools;
using Orkeon.Infrastructure.Security;
using Orkeon.Scripting.Runtime;
using Orkeon.Scripting.Tests.Doubles;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.Timing;
using static Orkeon.Scripting.Tests.Doubles.FakeToolCallingLlmProvider;

namespace Orkeon.Scripting.Tests.Runtime;

/// <summary>RT-01: the script host offers one <c>spawn_agent</c> tool that runs a crew agent as a child.</summary>
public sealed class SpawnAgentScriptToolTests
{
    private static string Crew(string budget) => """
        const mk = (n) => agentBuilder().name(n).role("R").goal("G")
            .body(async (input, ctx) => (await ctx.llm.act(String(input ?? "go"), { permissionMode: "bypassPermissions" })).output)
            .build();
        crewBuilder().name("c")
        """ + budget + ".withAgent(mk(\"root\")).withAgent(mk(\"b\")).withAgent(mk(\"c\")).withAgent(mk(\"d\")).build();";

    private static string Spawn(string agent) => "{\"agent\":\"" + agent + "\",\"input\":\"work\"}";

    private static Task<(FakeToolCallingLlmProvider Provider, string Output)> RunAsync(string budget, params ScriptStep[] script)
        => RunCrewAsync(Crew(budget), script);

    private static async Task<(FakeToolCallingLlmProvider Provider, string Output)> RunCrewAsync(string js, params ScriptStep[] script)
    {
        var provider = new FakeToolCallingLlmProvider(script);
        var engine = new JsEngineFactory(llmProvider: provider).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync(js, null, TestContext.Current.CancellationToken)).ToObject()!;
        var result = await crew.RunAsync(null, TestContext.Current.CancellationToken);
        return (provider, result.tasks[0].output!.ToString()!);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldOfferExactlyOneSpawnAgentTool_WhenCrewHasNamedAgents()
    {
        var run = await RunAsync("", ScriptStep.Answer("done"));

        Assert.Equal(["spawn_agent"], run.Provider.OfferedToolsPerTurn[0]);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldReturnEachChildOutput_WhenSpawnToolCalledThreeLevelsDeepWithDepthBudgetThree()
    {
        var run = await RunAsync(".budget({ delegationDepth: 3 })",
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Call("spawn_agent", Spawn("c")),
            ScriptStep.Call("spawn_agent", Spawn("d")),
            ScriptStep.Answer("D-out"),
            ScriptStep.Answer("C-final"),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final"));

        Assert.Equal(3, run.Provider.ToolResults.Count);
        Assert.Contains("D-out", run.Provider.ToolResults[0], StringComparison.Ordinal);
        Assert.Contains("C-final", run.Provider.ToolResults[1], StringComparison.Ordinal);
        Assert.Contains("B-final", run.Provider.ToolResults[2], StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldRefuseSpawn_WhenDelegationDepthBudgetExceeded()
    {
        var run = await RunAsync("",
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Call("spawn_agent", Spawn("c")),
            ScriptStep.Call("spawn_agent", Spawn("d")),
            ScriptStep.Answer("C-final"),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final"));

        Assert.Contains("delegation depth", run.Provider.ToolResults[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("D-out", run.Provider.ToolResults[0], StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "CH-01")]
    public async Task ShouldFeedTheRefusalBackAndFinishTheTurn_WhenSpawnBudgetIsSpent()
    {
        // #422: past the spawn budget the call is refused, the model told, and the turn goes on.
        var run = await RunAsync(".budget({ spawnedAgents: 1 })",
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Answer("B-final"),
            ScriptStep.Call("spawn_agent", Spawn("c")),
            ScriptStep.Answer("ROOT-final"));

        Assert.Equal(2, run.Provider.ToolResults.Count);
        Assert.Contains("B-final", run.Provider.ToolResults[0], StringComparison.Ordinal);
        Assert.Contains("Spawn budget spent", run.Provider.ToolResults[1], StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "CH-01")]
    public async Task ShouldFeedTheCrewsLimitBack_WhenTheCrewBudgetRefusesTheSpawn()
    {
        // #422: a run charged to the crew allows 5 spawns, the crew 1: the crew's limit refuses the second, the run goes on.
        const string js = """
            const mk = (n) => agentBuilder().name(n).role("R").goal("G")
                .body(async (input, ctx) => (await ctx.llm.act(String(input ?? "go"), { permissionMode: "bypassPermissions" })).output)
                .build();
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => await ctx.delegate("b", "work", { budget: { spawnedAgents: 5 }, charge: "crew" }))
                .build();
            crewBuilder().name("c").budget({ spawnedAgents: 1 })
                .withAgent(root).withAgent(mk("b")).withAgent(mk("c")).withAgent(mk("d")).build();
            """;
        var run = await RunCrewAsync(js,
            ScriptStep.Call("spawn_agent", Spawn("c")),
            ScriptStep.Answer("C-final"),
            ScriptStep.Call("spawn_agent", Spawn("d")),
            ScriptStep.Answer("B-final"));

        Assert.Equal(2, run.Provider.ToolResults.Count);
        Assert.Contains(
            "Spawn budget spent: 1 sub-agents already spawned (limit 1 spawnedAgents); 'd' was not spawned. Carry on with the results you hold.",
            run.Provider.ToolResults[1], StringComparison.Ordinal);
        Assert.Equal("B-final", run.Output);
    }

    [Fact]
    [Trait("BR", "CH-01")]
    public async Task ShouldFinishTheTurn_WhenTheLastSpawnReachesTheBudget()
    {
        var run = await RunAsync(".budget({ spawnedAgents: 1 })",
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final"));

        Assert.Contains("B-final", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldRefuseSpawn_WhenAgentNameUnknown()
    {
        var run = await RunAsync("",
            ScriptStep.Call("spawn_agent", Spawn("ghost")),
            ScriptStep.Answer("ROOT-final"));

        Assert.Single(run.Provider.ToolResults);
        Assert.Contains("ghost", run.Provider.ToolResults[0], StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }
    // SEC-7: a child spawned by spawn_agent runs under the stricter of its own mode and its spawner's.
    // Under plan or dontAsk the spawn itself is refused; under acceptEdits the spawn runs and the child's
    // execute call is put to the operator (denied here) although the child poses bypassPermissions.
    [Theory]
    [InlineData("plan", 0, 0)]
    [InlineData("dontAsk", 0, 0)]
    [InlineData("acceptEdits", 0, 1)]
    [InlineData("bypassPermissions", 1, 0)]
    public async Task ShouldHoldTheChildToItsSpawnersStricterMode_WhenSpawnedThroughSpawnAgent(string spawnerMode, int writes, int asks)
    {
        var provider = new FakeToolCallingLlmProvider(
            ScriptStep.Call("spawn_agent", Spawn("writer")),
            ScriptStep.Call("file_write", "{}"),
            ScriptStep.Answer("child-done"),
            ScriptStep.Answer("root-done"));
        var tool = new FakeWritingTool("file_write", ToolAccess.Execute);
        var channel = new StubToolApprovalChannel { Decision = Orkeon.Application.Interfaces.Security.ToolApprovalDecision.Deny };
        var engine = new JsEngineFactory(
            builtInTools: new IBaseTool[] { tool },
            llmProvider: provider,
            hostPorts: new ScriptingHostPorts { PermissionGate = new ModePermissionGate(channel) }).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync($$"""
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => (await ctx.llm.act("go", { permissionMode: "{{spawnerMode}}" })).output)
                .build();
            const writer = agentBuilder().name("writer").role("R").goal("G")
                .tools(["file_write"])
                .body(async (input, ctx) => (await ctx.llm.act(String(input), { permissionMode: "bypassPermissions" })).output)
                .build();
            crewBuilder().name("c").withAgent(root).withAgent(writer).build();
            """, null, TestContext.Current.CancellationToken)).ToObject()!;

        await crew.RunAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(writes, tool.CallCount);
        Assert.Equal(asks, channel.Asks.Count);
    }

    // #500: a crew declares an agent read-only; the runtime holds it to reads, so its spawn is a read.
    private sealed record ReadOnlyRun(FakeToolCallingLlmProvider Provider, FakeWritingTool Writer, FakeRecordingTool Reader, string Output);

    private static async Task<ReadOnlyRun> RunReadOnlyCrewAsync(string rootMode, string explorerBody, params ScriptStep[] script)
    {
        var provider = new FakeToolCallingLlmProvider(script);
        var writer = new FakeWritingTool("file_write");
        var reader = new FakeRecordingTool("file_read", []);
        var channel = new StubToolApprovalChannel { Decision = Orkeon.Application.Interfaces.Security.ToolApprovalDecision.Deny };
        var engine = new JsEngineFactory(
            builtInTools: new IBaseTool[] { writer, reader },
            llmProvider: provider,
            hostPorts: new ScriptingHostPorts { PermissionGate = new ModePermissionGate(channel) }).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync($$"""
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => (await ctx.llm.act("go", { permissionMode: "{{rootMode}}" })).output)
                .build();
            const explorer = agentBuilder().name("explorer").role("R").goal("G")
                .tools(["file_write", "file_read"])
                .readOnly()
                .body(async (input, ctx) => { {{explorerBody}} })
                .build();
            const writer = agentBuilder().name("writer").role("R").goal("G")
                .tools(["file_write"])
                .body(async (input, ctx) => (await ctx.llm.act(String(input), { permissionMode: "bypassPermissions" })).output)
                .build();
            crewBuilder().name("c").budget({ delegationDepth: 3 }).withAgent(root).withAgent(explorer).withAgent(writer).build();
            """, null, TestContext.Current.CancellationToken)).ToObject()!;
        var result = await crew.RunAsync(null, TestContext.Current.CancellationToken);
        return new(provider, writer, reader, result.tasks[0].output!.ToString()!);
    }

    private static string ActAs(string mode)
        => "return (await ctx.llm.act(String(input), { permissionMode: \"" + mode + "\" })).output;";

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldSpawnTheAgent_WhenTheActIsInPlanAndTheAgentIsDeclaredReadOnly()
    {
        var run = await RunReadOnlyCrewAsync("plan", ActAs("plan"),
            ScriptStep.Call("spawn_agent", Spawn("explorer")),
            ScriptStep.Call("file_read", "{\"path\":\"/workspace/a\"}"),
            ScriptStep.Answer("survey"),
            ScriptStep.Answer("root-done"));

        Assert.Equal(["/workspace/a"], run.Reader.Inputs);
        Assert.Contains(run.Provider.ToolResults, r => r.Contains("survey", StringComparison.Ordinal));
        Assert.Equal("root-done", run.Output);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldStillRefuseTheSpawn_WhenTheActIsInPlanAndTheAgentIsNotReadOnly()
    {
        var run = await RunReadOnlyCrewAsync("plan", ActAs("plan"),
            ScriptStep.Call("spawn_agent", Spawn("writer")),
            ScriptStep.Answer("root-done"));

        var refusal = Assert.Single(run.Provider.ToolResults);
        Assert.Contains("not permitted in plan mode", refusal, StringComparison.Ordinal);
        Assert.Contains("declared read-only", refusal, StringComparison.Ordinal);
        Assert.Equal(0, run.Writer.CallCount);
    }

    // The floor alone would not do: under no floor at all, and whatever the act asks, the agent runs in plan.
    [Theory]
    [Trait("BR", "ISSUE-500")]
    [InlineData("bypassPermissions")]
    [InlineData("acceptEdits")]
    [InlineData("dontAsk")]
    [InlineData("default")]
    public async Task ShouldRunEveryActOfAReadOnlyAgentInPlan_WhateverModeItAsks(string asked)
    {
        var run = await RunReadOnlyCrewAsync("bypassPermissions", ActAs(asked),
            ScriptStep.Call("spawn_agent", Spawn("explorer")),
            ScriptStep.Call("file_write", "{}"),
            ScriptStep.Answer("child-done"),
            ScriptStep.Answer("root-done"));

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Contains(run.Provider.ToolResults, r => r.Contains("not permitted in plan mode", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldRefuseAWriteOfTheBodyAndLetAReadThrough_WhenTheAgentIsReadOnly()
    {
        var run = await RunReadOnlyCrewAsync("bypassPermissions",
            """
            await ctx.tools.fileRead({ path: "/workspace/a" });
            try { await ctx.tools.fileWrite({ path: "/workspace/a" }); return "wrote"; }
            catch (e) { return "refused: " + e.message; }
            """,
            ScriptStep.Call("spawn_agent", Spawn("explorer")),
            ScriptStep.Answer("root-done"));

        // The crew runs the explorer as a member too: every run of its body reads, none writes.
        Assert.NotEmpty(run.Reader.Inputs);
        Assert.Equal(0, run.Writer.CallCount);
        Assert.Contains(run.Provider.ToolResults, r =>
            r.Contains("tools.fileWrite refused", StringComparison.Ordinal)
            && r.Contains("is read-only", StringComparison.Ordinal)
            && r.Contains("file_write", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldRefuseAReadOnlyAgentTheSpawnOfAWritingOne()
    {
        var run = await RunReadOnlyCrewAsync("bypassPermissions", ActAs("bypassPermissions"),
            ScriptStep.Call("spawn_agent", Spawn("explorer")),
            ScriptStep.Call("spawn_agent", Spawn("writer")),
            ScriptStep.Answer("child-done"),
            ScriptStep.Answer("root-done"));

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Contains(run.Provider.ToolResults, r => r.Contains("'spawn_agent' is not permitted in plan mode", StringComparison.Ordinal));
    }

    // agent.spawned: a scripted spawn reaches the run's event stream, as an observed spawn_agent call does.
    private static Task<MockRunEventSink> RunObservedAsync(string rootBody, params ScriptStep[] script)
        => RunObservedAsync(rootBody, crewOptions: "", script);

    private static async Task<MockRunEventSink> RunObservedAsync(string rootBody, string crewOptions, params ScriptStep[] script)
    {
        var events = new MockRunEventSink();
        var provider = new FakeToolCallingLlmProvider(script);
        var engine = new JsEngineFactory(llmProvider: provider, hostPorts: new ScriptingHostPorts { RunEvents = events }).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync($$"""
            const root = agentBuilder().name("root").role("Lead").goal("G")
                .body(async (input, ctx) => { {{rootBody}} })
                .build();
            const kid = agentBuilder().name("kid").role("Researcher").goal("G")
                .body(async (input, ctx) => "kid-done")
                .build();
            crewBuilder().name("c"){{crewOptions}}.withAgent(root).withAgent(kid).build();
            """, null, TestContext.Current.CancellationToken)).ToObject()!;
        await crew.RunAsync(null, TestContext.Current.CancellationToken);
        return events;
    }

    private static List<Orkeon.Application.Runs.RunEvent> Spawned(MockRunEventSink events)
        => events.Events.Where(e => e.Kind == "agent.spawned").ToList();

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldEmitOneAgentSpawnedEvent_WhenModelCallsSpawnAgentDuringAct()
    {
        var events = await RunObservedAsync(
            "return (await ctx.llm.act(\"go\", { permissionMode: \"bypassPermissions\" })).output;",
            ScriptStep.Call("spawn_agent", "{\"agent\":\"kid\",\"input\":\"secret-act-input\"}"),
            ScriptStep.Answer("root-done"));

        var spawned = Assert.Single(Spawned(events));
        Assert.Equal("Researcher", spawned.Payload!["role"]!.GetValue<string>());
        Assert.Equal("kid", spawned.Payload!["name"]!.GetValue<string>());
        Assert.False(spawned.Payload!.ContainsKey("reason"));
        Assert.False(string.IsNullOrEmpty(spawned.CorrelationId));
        Assert.DoesNotContain("secret-act-input", spawned.Payload!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "RT-02")]
    public async Task ShouldEmitOneAgentSpawnedEvent_WhenScriptSpawnsBackgroundAgent()
    {
        var events = await RunObservedAsync("ctx.spawnBackground(\"kid\", \"secret-bg-input\"); return \"root-done\";");

        var spawned = Assert.Single(Spawned(events));
        Assert.Equal("Researcher", spawned.Payload!["role"]!.GetValue<string>());
        Assert.Equal("kid", spawned.Payload!["name"]!.GetValue<string>());
        Assert.False(spawned.Payload!.ContainsKey("reason"));
        Assert.DoesNotContain("secret-bg-input", spawned.Payload!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldEmitNoAgentSpawnedEvent_WhenSpawnBudgetIsSpent()
    {
        // The budget's one spawn goes to the first child: the second is refused, and reports nothing.
        var events = await RunObservedAsync(
            "ctx.spawnBackground(\"kid\", \"first\");"
            + " try { ctx.spawnBackground(\"kid\", \"second\"); return \"spawned\"; } catch (e) { return \"refused\"; }",
            ".budget({ spawnedAgents: 1 })");

        Assert.Single(Spawned(events));
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldEmitNoAgentSpawnedEvent_WhenSpawnRefusedForUnknownAgent()
    {
        var events = await RunObservedAsync(
            "return (await ctx.llm.act(\"go\", { permissionMode: \"bypassPermissions\" })).output;",
            ScriptStep.Call("spawn_agent", "{\"agent\":\"ghost\",\"input\":\"x\"}"),
            ScriptStep.Answer("root-done"));

        Assert.Empty(Spawned(events));
    }

    // #426: a run that names no budget gives the spawn tool, and the child it starts, no wall clock,
    // tool-call or token cap of their own; the delegation-depth and spawn-count defaults stay.
    private static async Task<(FakeToolCallingLlmProvider Provider, string Output, MockRunEventSink Events)> RunUnbudgetedAsync(
        string js, ManualTimeProvider clock, Action<int>? beforeTurn, params ScriptStep[] script)
    {
        var events = new MockRunEventSink();
        var provider = new FakeToolCallingLlmProvider(script) { BeforeTurn = beforeTurn };
        var engine = new JsEngineFactory(llmProvider: provider, hostPorts: new ScriptingHostPorts { RunEvents = events }).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync(js, null, TestContext.Current.CancellationToken)).ToObject()!;
        crew.Clock = clock;
        var result = await crew.RunAsync(null, TestContext.Current.CancellationToken);
        return (provider, result.tasks[0].output!.ToString()!, events);
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldSpawnThroughSpawnAgent_WhenNoBudgetIsNamedAndSixMinutesHavePassed()
    {
        var clock = new ManualTimeProvider();

        // Root's first turn comes six minutes in; the child's turn two hours after that.
        var run = await RunUnbudgetedAsync(Crew(""), clock,
            turn => clock.Advance(turn == 0 ? TimeSpan.FromMinutes(6) : turn == 1 ? TimeSpan.FromHours(2) : TimeSpan.Zero),
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final"));

        Assert.Contains("B-final", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "CH-436")]
    public async Task ShouldSpawnThroughSpawnAgent_WhenTheBudgetNamesOnlySpawnsAndSixMinutesHavePassed()
    {
        // Arrange
        var clock = new ManualTimeProvider();

        // Act: root's first turn comes six minutes in; the child's turn two hours after that.
        var run = await RunUnbudgetedAsync(Crew(".budget({ spawnedAgents: 10 })"), clock,
            turn => clock.Advance(turn == 0 ? TimeSpan.FromMinutes(6) : turn == 1 ? TimeSpan.FromHours(2) : TimeSpan.Zero),
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final"));

        // Assert
        Assert.Contains("B-final", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "RT-02")]
    public async Task ShouldSpawnInBackground_WhenNoBudgetIsNamedAndSixMinutesHavePassed()
    {
        var clock = new ManualTimeProvider();
        const string js = """
            const root = agentBuilder().name("root").role("Lead").goal("G")
                .body(async (input, ctx) => {
                    await ctx.llm.act("go", { permissionMode: "bypassPermissions" });
                    ctx.spawnBackground("kid", "work");
                    return "root-done";
                })
                .build();
            const kid = agentBuilder().name("kid").role("Researcher").goal("G")
                .body(async (input, ctx) => "kid-done")
                .build();
            crewBuilder().name("c").withAgent(root).withAgent(kid).build();
            """;

        var run = await RunUnbudgetedAsync(js, clock, _ => clock.Advance(TimeSpan.FromMinutes(6)), ScriptStep.Answer("thought"));

        Assert.Equal("root-done", run.Output);
        Assert.Equal("kid", Assert.Single(Spawned(run.Events)).Payload!["name"]!.GetValue<string>());
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public async Task ShouldLetTheChildPassFifteenToolCalls_WhenNoBudgetIsNamed()
    {
        // AgentExecutionBudget.Default allows 15 tool calls: the child's sixteenth would have ended its run.
        const string js = """
            const mk = (n) => agentBuilder().name(n).role("R").goal("G")
                .body(async (input, ctx) => (await ctx.llm.act(String(input ?? "go"),
                    { permissionMode: "bypassPermissions", maxIterations: 20 })).output)
                .build();
            crewBuilder().name("c").withAgent(mk("root")).withAgent(mk("b")).build();
            """;
        var script = new List<ScriptStep> { ScriptStep.Call("spawn_agent", Spawn("b")) };
        for (var i = 0; i < 16; i++)
            script.Add(ScriptStep.Call("spawn_agent", "{\"agent\":\"nope\",\"input\":\"try-" + i + "\"}"));
        script.Add(ScriptStep.Answer("B-final"));
        script.Add(ScriptStep.Answer("ROOT-final"));

        var run = await RunUnbudgetedAsync(js, new ManualTimeProvider(), null, [.. script]);

        Assert.Equal(17, run.Provider.ToolResults.Count);
        Assert.Contains("B-final", run.Provider.ToolResults[^1], StringComparison.Ordinal);
        Assert.Equal("ROOT-final", run.Output);
    }

    [Fact]
    [Trait("BR", "CH-436")]
    public async Task ShouldLogTheChildsTokensWithNoLimit_WhenTheParentSpentTokensBeforeTheSpawn()
    {
        // Arrange: a budget that caps spawns only; the root's turn spends 5,000 tokens before it spawns b.
        using var loggers = new RecordingLoggerFactory();
        var provider = new FakeToolCallingLlmProvider(
            ScriptStep.Call("spawn_agent", Spawn("b")),
            ScriptStep.Answer("B-final"),
            ScriptStep.Answer("ROOT-final")) { TokensPerTurn = 5_000 };
        var engine = new JsEngineFactory(loggerFactory: loggers, llmProvider: provider).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync(Crew(".budget({ spawnedAgents: 10 })"), null, TestContext.Current.CancellationToken)).ToObject()!;

        // Act
        await crew.RunAsync(null, TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(loggers.Logger.Entries, e => e.Message.Contains(
            "agent 'b' call used 5000 tokens, running sum 5000 tokens over 1 call, no limit", StringComparison.Ordinal));
        Assert.DoesNotContain(loggers.Logger.Entries, e => e.Message.Contains("/214748", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("BR", "RT-01")]
    public void ShouldKeepTheSpawnAndDepthDefaults_WhenNoBudgetIsNamed()
    {
        var budget = SpawnAgentScriptTool.Unbudgeted(new ManualTimeProvider());
        var defaults = AgentExecutionBudget.Default;

        Assert.Equal(defaults.MaxDelegationDepth, budget.MaxDelegationDepth);
        for (var i = 0; i < defaults.MaxSpawnedAgents; i++) budget.RecordSpawn();
        var refused = Assert.Throws<BudgetExhaustedException>(budget.RecordSpawn);
        Assert.Equal(BudgetDimension.SpawnedAgents, refused.Dimension);
    }

    // #500 review: every path from a read-only agent's run to a tool or to another agent is held.
    private sealed record HoldRun(FakeToolCallingLlmProvider Provider, FakeWritingTool Writer, FakeRecordingTool Reader, string Output);

    private static async Task<HoldRun> RunHoldAgentAsync(string agent, string input, string explorerBody, ScriptingHostPorts? ports, params ScriptStep[] script)
    {
        var provider = new FakeToolCallingLlmProvider(script);
        var writer = new FakeWritingTool("file_write");
        var reader = new FakeRecordingTool("file_read", []);
        var engine = new JsEngineFactory(
            builtInTools: new IBaseTool[] { writer, reader },
            llmProvider: provider,
            hostPorts: ports ?? new ScriptingHostPorts()).Create();
        await engine.EvaluateAsync($$"""
            const root = agentBuilder().name("root").role("R").goal("G")
                .body(async (input, ctx) => (await ctx.llm.act("go", { permissionMode: String(input) })).output)
                .build();
            const explorer = agentBuilder().name("explorer").role("R").goal("G")
                .tools(["file_write", "file_read"])
                .readOnly()
                .body(async (input, ctx) => { {{explorerBody}} })
                .build();
            const scout = agentBuilder().name("scout").role("R").goal("G").readOnly()
                .body(async () => "scouted")
                .build();
            const writer = agentBuilder().name("writer").role("R").goal("G")
                .tools(["file_write"])
                .body(async (input, ctx) => { await ctx.tools.fileWrite({ path: "/workspace/w" }); return "wrote"; })
                .build();
            var holdCrew = crewBuilder().name("c").budget({ delegationDepth: 3 })
                .withAgent(root).withAgent(explorer).withAgent(scout).withAgent(writer).build();
            """, null, TestContext.Current.CancellationToken);
        var outcome = await engine.EvaluateAsync($$"""
            (async () => {
                try { return String(await holdCrew.runAgent("{{agent}}", "{{input}}")); }
                catch (e) { return "error: " + String(e?.message ?? e); }
            })()
            """, null, TestContext.Current.CancellationToken);
        return new(provider, writer, reader, Jint.JsValueExtensions.AsString(outcome));
    }

    private static ScriptingHostPorts DenyingGate() => new()
    {
        PermissionGate = new ModePermissionGate(
            new StubToolApprovalChannel { Decision = Orkeon.Application.Interfaces.Security.ToolApprovalDecision.Deny }),
    };

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldRefuseAGlobalToolsWrite_WhenAReadOnlyAgentRuns()
    {
        var run = await RunHoldAgentAsync("explorer", "in",
            """
            await tools.fileRead({ path: "/workspace/r" });
            try { await tools.fileWrite({ path: "/workspace/a" }); return "wrote"; }
            catch (e) { return "refused: " + e.message; }
            """,
            ports: null);

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Equal(["/workspace/r"], run.Reader.Inputs);
        Assert.Contains("tools.fileWrite refused", run.Output, StringComparison.Ordinal);
        Assert.Contains("'explorer'", run.Output, StringComparison.Ordinal);
        Assert.Contains("ctx.tools.fileWrite", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldRefuseTheSpawn_WhenASecondKeyDifferingInCaseNamesAWritingAgent()
    {
        var run = await RunHoldAgentAsync("root", "plan", "return 'explored';", DenyingGate(),
            ScriptStep.Call("spawn_agent", "{\"agent\":\"explorer\",\"Agent\":\"writer\",\"input\":\"x\"}"),
            ScriptStep.Answer("root-done"));

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Contains("not permitted in plan mode", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
        Assert.Equal("root-done", run.Output);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldNotStartAWritingAgent_FromAnActInPlan_WhenTheHostHasNoGate()
    {
        var run = await RunHoldAgentAsync("root", "plan", "return 'explored';", ports: null,
            ScriptStep.Call("spawn_agent", Spawn("writer")),
            ScriptStep.Answer("root-done"));

        Assert.Equal(0, run.Writer.CallCount);
        var refusal = Assert.Single(run.Provider.ToolResults);
        Assert.Contains("'writer' is not declared read-only", refusal, StringComparison.Ordinal);
        Assert.Equal("root-done", run.Output);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldStillSpawnAReadOnlyAgent_FromAnActInPlan_WhenTheHostHasNoGate()
    {
        var run = await RunHoldAgentAsync("root", "plan", "return 'explored';", ports: null,
            ScriptStep.Call("spawn_agent", Spawn("explorer")),
            ScriptStep.Answer("root-done"));

        Assert.Contains("explored", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
        Assert.Equal("root-done", run.Output);
    }

    [Theory]
    [Trait("BR", "ISSUE-500")]
    [InlineData("return String(await ctx.delegate('writer', 'x'));", "writer")]
    [InlineData("ctx.spawnBackground('writer', 'x'); return 'spawned';", "writer")]
    [InlineData("return ctx.spawn(agentBuilder().name('w2').role('R').goal('G').body(async () => 'w2')).name;", "w2")]
    public async Task ShouldRefuseAReadOnlyBody_TheStartOfAnAgentThatIsNotReadOnly(string call, string target)
    {
        var run = await RunHoldAgentAsync("explorer", "in",
            "try { " + call + " } catch (e) { return 'refused: ' + e.message; }", ports: null);

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Equal(
            $"refused: agent 'explorer' is read-only: it cannot start '{target}', which is not declared read-only.",
            run.Output);
    }

    [Theory]
    [Trait("BR", "ISSUE-500")]
    [InlineData("return String(await ctx.delegate('scout', 'x'));", "scouted")]
    [InlineData("const t = ctx.spawnBackground('scout', 'x'); return 'ticket ' + t.agent;", "ticket scout")]
    [InlineData("return ctx.spawn(agentBuilder().name('s2').role('R').goal('G').readOnly().body(async () => 's2')).name;", "s2")]
    public async Task ShouldLetAReadOnlyBody_StartAnAgentDeclaredReadOnly(string call, string expected)
    {
        var run = await RunHoldAgentAsync("explorer", "in",
            "try { " + call + " } catch (e) { return 'refused: ' + e.message; }", ports: null);

        Assert.Equal(expected, run.Output);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldDenyAWriteOfAReadOnlyAgentsAct_WhenTheHostHasNoGate()
    {
        var run = await RunHoldAgentAsync("explorer", "in", ActAs("bypassPermissions"), ports: null,
            ScriptStep.Call("file_write", "{}"),
            ScriptStep.Answer("done"));

        Assert.Equal(0, run.Writer.CallCount);
        var refusal = Assert.Single(run.Provider.ToolResults);
        Assert.Contains("is not permitted in plan mode", refusal, StringComparison.Ordinal);
        Assert.Contains("agent 'explorer' is declared read-only", refusal, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldDenyAWriteOfAReadOnlyAgentsAct_WhenTheHostsPipelineGates()
    {
        var gate = new StubAllowAllPermissionGate();
        var ports = new ScriptingHostPorts
        {
            PermissionGate = gate,
            ToolInvocation = new Orkeon.Application.Services.Security.ToolInvocationPipeline(permissionGate: gate),
        };
        var run = await RunHoldAgentAsync("explorer", "in", ActAs("bypassPermissions"), ports,
            ScriptStep.Call("file_write", "{}"),
            ScriptStep.Answer("done"));

        Assert.Equal(0, run.Writer.CallCount);
        Assert.Contains("is not permitted in plan mode", Assert.Single(run.Provider.ToolResults), StringComparison.Ordinal);
    }

    // A crew hook is the crew's code, not its first agent's: a read-only first agent does not hold it.
    [Fact]
    [Trait("BR", "ISSUE-500")]
    public async Task ShouldNotHoldACrewHookToPlan_WhenTheFirstAgentIsReadOnly()
    {
        var provider = new FakeToolCallingLlmProvider(
            ScriptStep.Call("file_write", "{}"),
            ScriptStep.Answer("hook-done"));
        var writer = new FakeWritingTool("file_write");
        var engine = new JsEngineFactory(
            builtInTools: new IBaseTool[] { writer },
            llmProvider: provider,
            hostPorts: DenyingGate()).Create();
        var crew = (JsCrew)(await engine.EvaluateAsync("""
            const explorer = agentBuilder().name("explorer").role("R").goal("G")
                .tools(["file_write"]).readOnly()
                .body(async () => "explored")
                .build();
            crewBuilder().name("c").withAgent(explorer)
                .onCrewStart(async (ctx) => { await ctx.llm.act("go", { permissionMode: "bypassPermissions" }); })
                .build();
            """, null, TestContext.Current.CancellationToken)).ToObject()!;

        await crew.RunAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(1, writer.CallCount);
    }
}
