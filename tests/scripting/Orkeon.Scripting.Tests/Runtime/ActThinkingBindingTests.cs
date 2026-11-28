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
}
