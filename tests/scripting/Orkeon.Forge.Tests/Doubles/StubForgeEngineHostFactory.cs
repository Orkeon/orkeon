using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// An <see cref="IForgeEngineHostFactory"/> for the workshop's verbs: <see cref="Create"/> builds a host when
/// <see cref="BuildsHost"/> is set, else throws <see cref="Refusal"/> - by default a refusal, since the offline verbs
/// build no host - and <see cref="CreateCalls"/> says whether one was asked for.
/// </summary>
internal sealed class StubForgeEngineHostFactory : IForgeEngineHostFactory
{
    /// <summary>How many engine hosts were asked for.</summary>
    public int CreateCalls;

    /// <summary>Whether <see cref="Create"/> builds a <see cref="StubForgeEngineHost"/> holding the forge's services.</summary>
    public bool BuildsHost;

    /// <summary>The host application's own services, added to a built host before the forge's.</summary>
    public Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? HostServices;

    /// <summary>Whether a built host says it has a language model.</summary>
    public bool LanguageModel = true;

    /// <summary>The hosts built, in order.</summary>
    public readonly List<StubForgeEngineHost> Built = [];

    /// <summary>What <see cref="Create"/> throws when no <see cref="Host"/> is set.</summary>
    public Exception Refusal = new ForgeEngineHostRefusedException("no engine host in this test");

    /// <inheritdoc />
    public string? LauncherSettingsPath => null;

    /// <inheritdoc />
    public IForgeEngineHost Create(ForgeEngineHostRequest request)
    {
        CreateCalls++;
        if (BuildsHost)
        {
            var built = new StubForgeEngineHost(services =>
            {
                HostServices?.Invoke(services);
                request.AddForgeServices(services);
            })
            {
                LanguageModel = LanguageModel,
            };
            Built.Add(built);
            return built;
        }

        throw Refusal;
    }

    /// <inheritdoc />
    public bool IsScriptToolchainAvailable() => false;
}
