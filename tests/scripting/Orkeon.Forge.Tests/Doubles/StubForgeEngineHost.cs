using Microsoft.Extensions.DependencyInjection;
using Orkeon.Forge;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>An <see cref="IForgeEngineHost"/> over a container of the forge's own services, with the model and the warnings a test sets.</summary>
internal sealed class StubForgeEngineHost : IForgeEngineHost
{
    private readonly ServiceProvider _services;

    /// <summary>Creates the host, its container holding what <paramref name="addServices"/> adds.</summary>
    public StubForgeEngineHost(Action<IServiceCollection>? addServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        addServices?.Invoke(services);
        _services = services.BuildServiceProvider();
    }

    /// <summary>Whether the host says it has a language model.</summary>
    public bool LanguageModel = true;

    /// <summary>The mount warnings the host reports.</summary>
    public List<string> Warnings = [];

    /// <summary>Whether the forge disposed the host.</summary>
    public bool Disposed;

    /// <inheritdoc />
    public IServiceProvider Services => _services;

    /// <inheritdoc />
    public bool HasLanguageModel => LanguageModel;

    /// <inheritdoc />
    public IReadOnlyList<string> MountWarnings => Warnings;

    /// <inheritdoc />
    public void Dispose()
    {
        Disposed = true;
        _services.Dispose();
    }
}
