using Jint;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools;
using Orkeon.Scripting.Runtime;
using Orkeon.Scripting.Tests.Doubles;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.Scripting.Tests.Runtime;

/// <summary>
/// #498: an act's <c>onContextPressure</c> that rewrites an older tool result drops the signed thinking of every
/// later message, and keeps the thinking before it, so Anthropic's prefix check never sees a block whose prefix changed.
/// </summary>
public sealed class ActThinkingBindingTests
{
    private static LlmMessage[] Assistants(LlmMessage[] turn) => turn.Where(m => m.Role == "assistant").ToArray();

    private static async Task<FakeToolCallingLlmProvider> RunAsync(string onContextPressureJs)
    {
        using var engine = new Engine(options => options.Constraints.PromiseTimeout = HangGuards.EnginePromise);
        var tool = new StubLargeResultTool("file_read", 8_000, ToolAccess.Read);
        var provider = new FakeToolCallingLlmProvider(
            FakeToolCallingLlmProvider.ScriptStep.Call("file_read", "{\"path\":\"/a\"}"),
            FakeToolCallingLlmProvider.ScriptStep.Call("file_read", "{\"path\":\"/b\"}"),
            FakeToolCallingLlmProvider.ScriptStep.Answer("done"))
        { Thinks = true };
        var facade = new JsLlmFacade(engine, provider, CancellationToken.None, new IBaseTool[] { tool }, new JsLlmActGuards());

        var options = await engine.EvaluateAsync(
            "({ onContextPressure: " + onContextPressureJs + ", contextPressure: { thresholdTokens: 0, keepRecent: 0 } })",
            null, TestContext.Current.CancellationToken);
        var result = await facade.ActAsync(engine, "read both", options);
        Assert.Equal("done", result.Get("output").AsString());
        return provider;
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldDropTheLaterThinkingAndKeepTheEarlier_WhenOnContextPressureCutsAnOlderResult()
    {
        // Act: call-1 is dropped at the second pressure, once a thinking turn follows it.
        var provider = await RunAsync(
            "(p) => { globalThis.n = (globalThis.n ?? 0) + 1; return globalThis.n >= 2 ? { 'call-1': 'drop' } : {}; }");

        // Assert: before the cut both turns carry their thinking; after it only the turn before the result does.
        var turn3 = Assistants(provider.Turns[2]);
        Assert.Equal(2, turn3.Length);
        Assert.Contains("sig-1", turn3[0].RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Null(turn3[1].RawThinkingBlocks);
        Assert.StartsWith("[pruned to save context", provider.Turns[2].First(m => m.Role == "tool").Content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldKeepEveryThinkingBlock_WhenOnContextPressureRewritesNothing()
    {
        // Act
        var provider = await RunAsync("(p) => ({})");

        // Assert
        var turn3 = Assistants(provider.Turns[2]);
        Assert.Contains("sig-1", turn3[0].RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Contains("sig-2", turn3[1].RawThinkingBlocks, StringComparison.Ordinal);
    }

    private static async Task<FakeToolCallingLlmProvider> RunRecoveringAsync(int droppedOnTurn)
    {
        using var engine = new Engine(options => options.Constraints.PromiseTimeout = HangGuards.EnginePromise);
        var tool = new StubLargeResultTool("file_read", 100, ToolAccess.Read);
        var provider = new FakeToolCallingLlmProvider(
            FakeToolCallingLlmProvider.ScriptStep.Call("file_read", "{\"path\":\"/a\"}"),
            FakeToolCallingLlmProvider.ScriptStep.Call("file_read", "{\"path\":\"/b\"}"),
            FakeToolCallingLlmProvider.ScriptStep.Call("file_read", "{\"path\":\"/c\"}"),
            FakeToolCallingLlmProvider.ScriptStep.Answer("done"))
        { Thinks = true, ThinkingDroppedOnTurn = droppedOnTurn };
        var facade = new JsLlmFacade(engine, provider, CancellationToken.None, new IBaseTool[] { tool }, new JsLlmActGuards());
        var options = await engine.EvaluateAsync("({})", null, TestContext.Current.CancellationToken);
        var result = await facade.ActAsync(engine, "read all", options);
        Assert.Equal("done", result.Get("output").AsString());
        return provider;
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldDropTheHistorysThinkingOnce_WhenTheProviderSaysItResentWithoutThinking()
    {
        // Act: the second call's answer came from a resend without thinking.
        var provider = await RunRecoveringAsync(droppedOnTurn: 2);

        // Assert: from the third call on, the turn before the recovery carries no thinking, the turns after it keep theirs.
        var turn3 = Assistants(provider.Turns[2]);
        Assert.Null(turn3[0].RawThinkingBlocks);
        Assert.Contains("sig-2", turn3[1].RawThinkingBlocks, StringComparison.Ordinal);
        var turn4 = Assistants(provider.Turns[3]);
        Assert.Null(turn4[0].RawThinkingBlocks);
        Assert.Contains("sig-2", turn4[1].RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Contains("sig-3", turn4[2].RawThinkingBlocks, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldKeepEveryThinkingBlock_WhenNoAnswerSaysItWasResent()
    {
        // Act
        var provider = await RunRecoveringAsync(droppedOnTurn: 0);

        // Assert
        var turn4 = Assistants(provider.Turns[3]);
        Assert.All(turn4, m => Assert.NotNull(m.RawThinkingBlocks));
    }

    private static LlmMessage[] SeededTranscript() =>
    [
        LlmMessage.User("first"),
        new LlmMessage
        {
            Role = "assistant",
            RawToolCalls = "[{\"type\":\"tool_use\",\"id\":\"s1\",\"name\":\"file_read\",\"input\":{}}]",
            RawThinkingBlocks = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"seed-sig\"}]",
        },
        new LlmMessage { Role = "tool", Content = "r", ToolCallId = "s1" },
        new LlmMessage { Role = "assistant", Content = "answered" },
    ];

    private static async Task<LlmMessage> SeededThinkingSentAsync(Func<string, string?> seedPrefix)
    {
        using var engine = new Engine(options => options.Constraints.PromiseTimeout = HangGuards.EnginePromise);
        var tool = new StubLargeResultTool("file_read", 100, ToolAccess.Read);
        var provider = new FakeToolCallingLlmProvider(FakeToolCallingLlmProvider.ScriptStep.Answer("done"));
        var registry = new AgentInstanceRegistry(maxInstances: 8);

        // A first act learns the prefix this agent's act records: system prompt and tools.
        var probeRegistry = new AgentInstanceRegistry(maxInstances: 8);
        using var probeEngine = new JsEngineFactory().Create();
        var agent = (Orkeon.Scripting.Builders.JsAgent)(await probeEngine
            .EvaluateAsync("agentBuilder().name(\"a\").role(\"R\").goal(\"G\").body(async () => \"x\").build()", null,
                TestContext.Current.CancellationToken)).ToObject()!;
        using var cancellation = new CancellationTokenSource();
        var probeId = probeRegistry.Register(agent, new Orkeon.Domain.Autonomous.AgentExecutionBudget { MaxSpawnedAgents = 3 }, cancellation);
        var probe = new JsLlmFacade(engine, new FakeToolCallingLlmProvider(FakeToolCallingLlmProvider.ScriptStep.Answer("p")),
            CancellationToken.None, new IBaseTool[] { tool }, new JsLlmActGuards { Instance = new AgentInstanceRun(probeRegistry, probeId, []) });
        var options = await engine.EvaluateAsync("({ system: 'S' })", null, TestContext.Current.CancellationToken);
        await probe.ActAsync(engine, "probe", options);
        probeRegistry.Finish(probeId, succeeded: true);
        var recorded = probeRegistry.BeginSend(probeId).Run.SeedPrefix;
        Assert.NotNull(recorded);

        var id = registry.Register(agent, new Orkeon.Domain.Autonomous.AgentExecutionBudget { MaxSpawnedAgents = 3 }, cancellation);
        var facade = new JsLlmFacade(engine, provider, CancellationToken.None, new IBaseTool[] { tool },
            new JsLlmActGuards { Instance = new AgentInstanceRun(registry, id, SeededTranscript(), seedPrefix(recorded)) });
        await facade.ActAsync(engine, "again", options);
        return provider.Turns[0].First(m => m.Role == "assistant" && m.RawToolCalls is not null);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldReplayTheSeedsThinking_WhenTheSendKeepsTheSystemPromptAndTools()
    {
        // Act
        var seeded = await SeededThinkingSentAsync(recorded => recorded);

        // Assert
        Assert.Contains("seed-sig", seeded.RawThinkingBlocks, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async Task ShouldDropTheSeedsThinking_WhenTheSendChangesTheSystemPromptOrTools()
    {
        // Act
        var seeded = await SeededThinkingSentAsync(recorded => recorded + "-changed");

        // Assert
        Assert.Null(seeded.RawThinkingBlocks);
    }

    private static AgentInstanceRun KeptRun(int maxTranscriptMessages, bool interrupted, LlmMessage[] transcript)
    {
        var agent = (Orkeon.Scripting.Builders.JsAgent)new JsEngineFactory().Create()
            .Evaluate("agentBuilder().name(\"a\").role(\"R\").goal(\"G\").body(async () => \"x\").build()").ToObject()!;
        var registry = new AgentInstanceRegistry(maxInstances: 8,
            new Orkeon.Scripting.Configuration.ScriptAgentInstanceOptions { MaxTranscriptMessages = maxTranscriptMessages });
        using var cancellation = new CancellationTokenSource();
        var id = registry.Register(agent, new Orkeon.Domain.Autonomous.AgentExecutionBudget { MaxSpawnedAgents = 3 }, cancellation);
        registry.Keep(id, transcript, interrupted, "prefix");
        registry.Finish(id, succeeded: true);
        return registry.BeginSend(id).Run;
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldKeepNoThinking_WhenTheInstanceTranscriptIsCut()
    {
        // Act: four messages kept under a cap of three: the first goes.
        var run = KeptRun(3, interrupted: false, SeededTranscript());

        // Assert
        Assert.Equal(3, run.Seed.Count);
        Assert.All(run.Seed, m => Assert.Null(m.RawThinkingBlocks));
        Assert.Equal("prefix", run.SeedPrefix);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldKeepTheThinking_WhenTheInstanceTranscriptFitsOrLosesOnlyItsInterruptedTurn()
    {
        // Arrange: an interrupt removes the newest turn only, whose calls have no results.
        LlmMessage[] interrupted =
        [
            .. SeededTranscript()[..3],
            new LlmMessage { Role = "assistant", RawToolCalls = "[{\"type\":\"tool_use\",\"id\":\"s2\",\"name\":\"file_read\",\"input\":{}}]",
                RawThinkingBlocks = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"open-sig\"}]" },
        ];

        // Act
        var whole = KeptRun(40, interrupted: false, SeededTranscript());
        var cutShort = KeptRun(40, interrupted: true, interrupted);

        // Assert
        Assert.Contains("seed-sig", whole.Seed[1].RawThinkingBlocks, StringComparison.Ordinal);
        Assert.Equal(3, cutShort.Seed.Count);
        Assert.Contains("seed-sig", cutShort.Seed[1].RawThinkingBlocks, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public void ShouldCountTheTextOnce_WhenTheThinkingArrayHoldsTheTurnInOrder()
    {
        // Arrange
        const string ordered = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"s\"},{\"type\":\"text\",\"text\":\"Hello.\"}]";
        const string thinkingOnly = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"s\"}]";
        var interleaved = new LlmMessage { Role = "assistant", Content = "Hello.", RawToolCalls = "[]", RawThinkingBlocks = ordered };
        var plain = new LlmMessage { Role = "assistant", Content = "Hello.", RawToolCalls = "[]", RawThinkingBlocks = thinkingOnly };

        // Act
        var interleavedChars = JsLlmFacade.MessageChars(interleaved);
        var plainChars = JsLlmFacade.MessageChars(plain);

        // Assert: the array's text is counted, the content repeating it is not.
        Assert.Equal(ordered.Length + 2, interleavedChars);
        Assert.Equal("Hello.".Length + thinkingOnly.Length + 2, plainChars);
    }
}
