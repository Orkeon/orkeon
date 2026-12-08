using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>An <see cref="IForgeUserChannel"/> whose person never answers: every read reports a closed channel.</summary>
internal sealed class StubForgeUserChannel : IForgeUserChannel
{
    /// <inheritdoc />
    public Task<string?> ReadUserMessageAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<string?> ReadDecisionAsync(IReadOnlyList<string> options, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<string?> ReadBlueprintAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<IReadOnlyList<ForgeFolder>?> ReadFoldersAsync(IReadOnlyList<ForgeFolder> proposed, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ForgeFolder>?>(null);

    /// <inheritdoc />
    public Task<bool> ReadFolderFillAsync(IReadOnlyList<ForgeFolder> held, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
