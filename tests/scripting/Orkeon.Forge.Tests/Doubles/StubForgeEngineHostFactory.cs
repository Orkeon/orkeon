using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// An <see cref="IForgeEngineHostFactory"/> for the workshop's offline verbs: none of them builds an engine host, so
/// <see cref="Create"/> refuses, and <see cref="CreateCalls"/> says whether one was asked for.
/// </summary>
internal sealed class StubForgeEngineHostFactory : IForgeEngineHostFactory
{
    /// <summary>How many engine hosts were asked for.</summary>
    public int CreateCalls;

    /// <inheritdoc />
    public string? LauncherSettingsPath => null;

    /// <inheritdoc />
    public IForgeEngineHost Create(ForgeEngineHostRequest request)
    {
        CreateCalls++;
        throw new ForgeEngineHostRefusedException("no engine host in this test");
    }

    /// <inheritdoc />
    public bool IsScriptToolchainAvailable() => false;
}
