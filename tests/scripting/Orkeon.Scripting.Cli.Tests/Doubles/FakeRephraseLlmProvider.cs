using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;

namespace Orkeon.Scripting.Cli.Tests.Doubles;

/// <summary>An <see cref="ILlmProvider"/> that answers every call with one canned text and keeps the last chat prompt.</summary>
internal sealed class FakeRephraseLlmProvider(string answer) : ILlmProvider
{
    public string Name => "scripted";

    public LlmMessage[]? Prompt { get; private set; }

    public Task<LlmResponse> GenerateAsync(string prompt, LlmConfig? config = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LlmResponse { Content = answer });

    public Task<LlmResponse> ChatAsync(LlmMessage[] messages, LlmConfig? config = null, CancellationToken cancellationToken = default)
    {
        Prompt = messages;
        return Task.FromResult(new LlmResponse { Content = answer });
    }
}
