using Microsoft.Extensions.DependencyInjection;
using Orkeon.Domain.SharedKernel;
using Orkeon.Forge;

namespace Orkeon.Scripting.Cli.Tests.Doubles;

/// <summary>
/// An <see cref="IForgeEngineHostFactory"/> whose hosts hold the <see cref="Provider"/> a test sets, or no model at all:
/// what <c>forge rephrase</c> runs on without a settings file. <see cref="Failure"/> makes the build itself fail.
/// </summary>
internal sealed class StubForgeEngineHostFactory : IForgeEngineHostFactory
{
    /// <summary>The model the hosts hold; null builds hosts without one.</summary>
    public ILlmProvider? Provider;

    /// <summary>What <see cref="Create"/> throws instead of building a host; null builds one.</summary>
    public Exception? Failure;

    /// <summary>How many engine hosts were asked for.</summary>
    public int CreateCalls;

    /// <inheritdoc />
    public string? LauncherSettingsPath => null;

    /// <inheritdoc />
    public IForgeEngineHost Create(ForgeEngineHostRequest request)
    {
        CreateCalls++;
        if (Failure is not null)
            throw Failure;

        var services = new ServiceCollection();
        services.AddLogging();
        if (Provider is not null)
            services.AddSingleton(Provider);
        request.AddForgeServices(services);
        return new Host(services.BuildServiceProvider(), Provider is not null);
    }

    /// <inheritdoc />
    public bool IsScriptToolchainAvailable() => false;

    private sealed class Host(ServiceProvider services, bool hasLanguageModel) : IForgeEngineHost
    {
        public IServiceProvider Services => services;

        public bool HasLanguageModel => hasLanguageModel;

        public IReadOnlyList<string> MountWarnings => [];

        public void Dispose() => services.Dispose();
    }
}
