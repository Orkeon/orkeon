using Orkeon.Forge.UseCases;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// Hand-written <see cref="IUseCaseFileSource"/> over <c>inner</c> that throws <c>failure</c> when
/// <c>failingPath</c> is opened: an export stopped halfway by an error of any type.
/// </summary>
internal sealed class StubThrowingUseCaseFileSource(IUseCaseFileSource inner, string failingPath, Exception failure) : IUseCaseFileSource
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> Paths => inner.Paths;

    /// <inheritdoc />
    public Stream? Open(string path) => path == failingPath ? throw failure : inner.Open(path);
}
