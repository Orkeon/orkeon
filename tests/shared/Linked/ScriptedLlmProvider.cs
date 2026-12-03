using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools;
using Orkeon.Infrastructure.CostTracking;
using Orkeon.Forge;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Infrastructure.DependencyInjection;

namespace Orkeon.Tests.Shared.Doubles;

/// <summary>
/// Scripted <see cref="ILlmProvider"/>: a queue of canned responses, calls recorded.
/// <para>
/// It streams, like every provider the forge actually talks to. That is not decoration:
/// registering a delta sink is what puts the assistant on the SSE path, so a double that
/// only answers in one buffered piece exercises a branch production never takes.
/// </para>
/// </summary>
internal sealed class ScriptedLlmProvider : ILlmProvider, IStreamingLlmProvider
{
    /// <summary>Characters per streamed fragment — an SSE chunk is a few characters, not a line.</summary>
    private const int ChunkSize = 5;

    private readonly Queue<LlmResponse> _responses = new();

    /// <summary>Every chat call's messages, in call order.</summary>
    public List<LlmMessage[]> Chats { get; } = [];

    /// <summary>Every chat call's configuration, in call order.</summary>
    public List<LlmConfig?> ChatConfigs { get; } = [];

    /// <summary>Queues a plain text answer (no tool call).</summary>
    public ScriptedLlmProvider Answers(string content) =>
        Enqueue(new LlmResponse { Content = content, PromptTokens = 100, CompletionTokens = 20, TokensUsed = 120 });

    /// <summary>Queues a tool call in the OpenAI wire shape <c>JsLlmFacade.TryParseToolCall</c> reads.</summary>
    public ScriptedLlmProvider CallsTool(string name, object arguments)
    {
        var raw = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "",
                        tool_calls = new[]
                        {
                            new { function = new { name, arguments = JsonSerializer.Serialize(arguments) } },
                        },
                    },
                },
            },
        });

        return Enqueue(new LlmResponse
        {
            Content = "",
            RawResponseBody = raw,
            PromptTokens = 100,
            CompletionTokens = 30,
            TokensUsed = 130,
        });
    }

    private ScriptedLlmProvider Enqueue(LlmResponse response)
    {
        _responses.Enqueue(response);
        return this;
    }

    /// <inheritdoc />
    public string Name => "scripted";

    /// <inheritdoc />
    public Task<LlmResponse> GenerateAsync(string prompt, LlmConfig? config = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Next());

    /// <inheritdoc />
    public Task<LlmResponse> ChatAsync(LlmMessage[] messages, LlmConfig? config = null, CancellationToken cancellationToken = default)
    {
        Chats.Add(messages);
        ChatConfigs.Add(config);
        return Task.FromResult(Next());
    }

    private LlmResponse Next() =>
        _responses.Count > 0 ? _responses.Dequeue() : new LlmResponse { Content = "(out of script)" };

    /// <inheritdoc />
    public bool SupportsStreaming => true;

    /// <inheritdoc />
    public async IAsyncEnumerable<string> GenerateStreamingAsync(
        string prompt, LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return Next().Content;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LlmStreamEvent> ChatStreamingAsync(
        LlmMessage[] messages, LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        Chats.Add(messages);
        var response = Next();

        for (var at = 0; at < response.Content.Length; at += ChunkSize)
        {
            yield return LlmStreamEvent.Content(
                response.Content.Substring(at, Math.Min(ChunkSize, response.Content.Length - at)));
        }

        yield return LlmStreamEvent.Complete(response);
    }
}
