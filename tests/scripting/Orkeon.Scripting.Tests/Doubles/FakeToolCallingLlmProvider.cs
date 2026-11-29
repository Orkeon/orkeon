using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;

namespace Orkeon.Scripting.Tests.Doubles;

/// <summary>
/// A provider whose first chat turn asks for one tool call and whose second answers with the
/// text the tool fed back — the minimal shape of an <c>act</c> loop. It suspends before
/// answering (<c>Task.Delay</c>), so the loop resumes on a thread-pool continuation as it does
/// against a real HTTP provider. Records every conversation it was handed.
/// </summary>
internal sealed class FakeToolCallingLlmProvider : ILlmProvider
{
    private readonly string _toolName;
    private readonly string _argumentsJson;
    private int _turn;

    public FakeToolCallingLlmProvider(string toolName, string argumentsJson)
    {
        _toolName = toolName;
        _argumentsJson = argumentsJson;
    }

    private readonly IReadOnlyList<ScriptStep>? _script;

    /// <summary>
    /// Plays one step per chat turn, in call order across every agent sharing this instance
    /// (nested runs consume the script depth-first). A turn past the script answers "script exhausted".
    /// </summary>
    public FakeToolCallingLlmProvider(params ScriptStep[] script)
    {
        _toolName = "";
        _argumentsJson = "";
        _script = script;
    }

    /// <summary>One scripted turn: a tool call, or a final text answer.</summary>
    public sealed record ScriptStep(string? ToolName, string? ArgumentsJson, string? Text)
    {
        public static ScriptStep Call(string toolName, string argumentsJson) => new(toolName, argumentsJson, null);
        public static ScriptStep Answer(string text) => new(null, null, text);

        /// <summary>A turn whose chat call throws.</summary>
        public static ScriptStep Fail() => new(null, null, null);

        /// <summary>One turn answering several tool calls at once, in this order (#504).</summary>
        public static ScriptStep Calls(params (string ToolName, string ArgumentsJson)[] calls)
            => new(calls[0].ToolName, calls[0].ArgumentsJson, null) { Batch = calls };

        /// <summary>The calls of a <see cref="Calls"/> turn; null for a single call.</summary>
        public IReadOnlyList<(string ToolName, string ArgumentsJson)>? Batch { get; init; }
    }

    /// <summary>Called with the turn's index (from 0, in call order) before each scripted turn answers.</summary>
    public Action<int>? BeforeTurn { get; set; }

    /// <summary>The tokens each scripted turn reports as used (<see cref="LlmResponse.TokensUsed"/>); 0 reports none.</summary>
    public int TokensPerTurn { get; set; }

    /// <summary>The content of every tool-result message received, in order.</summary>
    public List<string> ToolResults { get; } = new();

    private static LlmResponse ToolCalls(IReadOnlyList<(string ToolName, string ArgumentsJson)> calls) => new()
    {
        Content = "",
        RawResponseBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[" +
            string.Join(",", calls.Select((c, i) => "{\"id\":\"c" + (i + 1) + "\",\"type\":\"function\",\"function\":{\"name\":\"" +
                c.ToolName + "\",\"arguments\":" + System.Text.Json.JsonSerializer.Serialize(c.ArgumentsJson) + "}}")) + "]}}]}",
    };

    private static LlmResponse ToolCall(string toolName, string argumentsJson)
    {
        var args = System.Text.Json.JsonSerializer.Serialize(argumentsJson);
        return new LlmResponse
        {
            Content = "",
            RawResponseBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[" +
                "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"" + toolName + "\",\"arguments\":" + args + "}}]}}]}",
        };
    }

    /// <summary>
    /// When set, a scripted call is answered in the Anthropic shape with a signed thinking block first (#498), its
    /// signature <c>sig-N</c> for the N-th turn, so the act keeps the block on its assistant turn.
    /// </summary>
    public bool Thinks { get; init; }

    /// <summary>
    /// The 1-based scripted turn whose answer says the provider resent the request without thinking
    /// (<see cref="LlmResponseMetadataKeys.ThinkingDropped"/>, #498); 0 for none.
    /// </summary>
    public int ThinkingDroppedOnTurn { get; init; }

    private static LlmResponse ThinkingToolCall(string toolName, string argumentsJson, int turn) => new()
    {
        Content = "",
        RawResponseBody = "{\"content\":[{\"type\":\"thinking\",\"thinking\":\"t\",\"signature\":\"sig-" + turn + "\"},"
            + "{\"type\":\"tool_use\",\"id\":\"c" + turn + "\",\"name\":\"" + toolName + "\",\"input\":" + argumentsJson + "}],\"stop_reason\":\"tool_use\"}",
    };

    public string Name => "fake-tools";
    public LlmConfig? BaseConfig => LlmConfig.Create("fake-tools-model");

    /// <summary>The messages of each chat turn, in order.</summary>
    public List<LlmMessage[]> Turns { get; } = new();

    /// <summary>The tool names offered with each chat request, in order.</summary>
    public List<IReadOnlyList<string>> OfferedToolsPerTurn { get; } = new();

    /// <summary>The thinking setting (enabled, effort) seen on each chat request, in order.</summary>
    public List<(bool? Enabled, string? Effort)> ThinkingPerTurn { get; } = new();

    /// <summary>The tool names the first turn offered the model.</summary>
    public IReadOnlyList<string> OfferedTools { get; private set; } = [];

    public Task<LlmResponse> GenerateAsync(string prompt, LlmConfig? config = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new LlmResponse { Content = prompt });

    public async Task<LlmResponse> ChatAsync(LlmMessage[] messages, LlmConfig? config = null, CancellationToken cancellationToken = default)
    {
        await Task.Delay(3, cancellationToken).ConfigureAwait(false);
        Turns.Add(messages);
        OfferedToolsPerTurn.Add(config?.Tools?.Select(t => t.Name).ToList() ?? []);
        ThinkingPerTurn.Add((config?.Thinking?.Enabled, config?.Thinking?.Effort));
        if (messages.Length > 0 && messages[^1].Role == "tool") ToolResults.Add(messages[^1].Content);
        if (_script is not null)
        {
            BeforeTurn?.Invoke(_turn);
            var step = _turn < _script.Count ? _script[_turn] : ScriptStep.Answer("script exhausted");
            _turn++;
            if (step is { ToolName: null, Text: null }) throw new InvalidOperationException("scripted provider failure");
            var response = step.ToolName is null ? new LlmResponse { Content = step.Text! }
                : step.Batch is { } batch ? ToolCalls(batch)
                : Thinks ? ThinkingToolCall(step.ToolName, step.ArgumentsJson!, _turn) : ToolCall(step.ToolName, step.ArgumentsJson!);
            if (ThinkingDroppedOnTurn == _turn)
                response = response with { Metadata = new Dictionary<string, object> { [LlmResponseMetadataKeys.ThinkingDropped] = true } };
            return TokensPerTurn > 0 ? response with { TokensUsed = TokensPerTurn } : response;
        }
        if (_turn++ == 0)
        {
            OfferedTools = config?.Tools?.Select(t => t.Name).ToList() ?? [];
            var args = System.Text.Json.JsonSerializer.Serialize(_argumentsJson);
            return new LlmResponse
            {
                Content = "",
                RawResponseBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[" +
                    "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"" + _toolName + "\",\"arguments\":" + args + "}}]}}]}",
            };
        }
        return new LlmResponse { Content = "final: " + messages[^1].Content };
    }
}
