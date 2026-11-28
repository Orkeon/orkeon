using DomainAgent = Orkeon.Domain.Agent.Agent;
using DomainTask = Orkeon.Domain.Task.CrewTask;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.Services.Security;
using Orkeon.Application.Tests.Doubles;
using Orkeon.Domain.Agent;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Task.ValueObjects;

namespace Orkeon.Application.Tests.Crew.Execution;

/// <summary>
/// #498: an answer the provider obtained by resending without thinking makes the native loop drop the thinking of its
/// own history once, so its next calls replay no refused block; the thinking produced after it is kept.
/// </summary>
public sealed class NativeLoopThinkingRecoveryTests
{
    private const string ToolName = "read_page";

    // An OpenAI-shaped call the test parser reads, with the Anthropic thinking block the transcript keeps.
    private static LlmResponse ThinkingCall(int turn, bool dropped) => new()
    {
        Content = "",
        RawResponseBody = "{\"content\":[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"sig-" + turn + "\"}],"
            + "\"choices\":[{\"message\":{\"tool_calls\":[{\"id\":\"call-" + turn + "\",\"type\":\"function\","
            + "\"function\":{\"name\":\"" + ToolName + "\",\"arguments\":\"{}\"}}]}}]}",
        Metadata = dropped
            ? new Dictionary<string, object> { [LlmResponseMetadataKeys.ThinkingDropped] = true }
            : new Dictionary<string, object>(),
    };

    private static async System.Threading.Tasks.Task<ScriptedFullLlmProvider> RunAsync(int droppedOnTurn)
    {
        var logger = new SpyExecutionLogger();
        var provider = new ScriptedFullLlmProvider();
        for (var turn = 1; turn <= 3; turn++)
            provider.Enqueue(ThinkingCall(turn, turn == droppedOnTurn));
        provider.EnqueueText("done");
        var tool = new SpyTool(ToolName, result: "page");
        var loop = new NativeToolCallingAgentLoop(logger, provider,
            new FakeToolCallingStrategy(new OpenAiShapedToolCallParser()), [tool],
            new LlmCallGate(logger, new ScriptedBasicLlmProvider()), ToolInvocationPipeline.Unguarded,
            new NativeToolCallingAgentLoop.NativeToolCallingLoopOptions());
        DomainAgent agent = new AgentBuilder().Role("Reader").Goal("Read the pages").MaxIterations(10).WithTool(tool).Build();
        var task = DomainTask.Create(TaskDescription.From("Read every page"), ExpectedOutput.From("A digest"));
        await loop.ExecuteAsync(
            new ExecutionInvocationContext(agent, task, "sys", "user", Context: null, ToolsUsed: [],
                Stopwatch: System.Diagnostics.Stopwatch.StartNew()),
            TestContext.Current.CancellationToken);
        return provider;
    }

    private static string?[] ThinkingOf(LlmMessage[] turn) =>
        [.. turn.Where(m => m.Role == "assistant").Select(m => m.RawThinkingBlocks)];

    [Fact]
    [Trait("BR", "CH-498")]
    public async System.Threading.Tasks.Task ShouldDropTheHistorysThinkingOnce_WhenAnAnswerSaysTheProviderResentWithoutIt()
    {
        // Act: the second answer came from a resend without thinking.
        var provider = await RunAsync(droppedOnTurn: 2);

        // Assert: the turn before the recovery has lost its thinking on every later call; the newer ones keep theirs.
        var third = ThinkingOf(provider.ReceivedTurns[2]);
        Assert.Null(third[0]);
        Assert.Contains("sig-2", third[1], StringComparison.Ordinal);
        var fourth = ThinkingOf(provider.ReceivedTurns[3]);
        Assert.Null(fourth[0]);
        Assert.Contains("sig-2", fourth[1], StringComparison.Ordinal);
        Assert.Contains("sig-3", fourth[2], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-498")]
    public async System.Threading.Tasks.Task ShouldKeepEveryThinkingBlock_WhenNoAnswerSaysItWasResent()
    {
        // Act
        var provider = await RunAsync(droppedOnTurn: 0);

        // Assert
        Assert.All(ThinkingOf(provider.ReceivedTurns[3]), Assert.NotNull);
    }
}
