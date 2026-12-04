using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Orkeon.Hosting;

namespace Orkeon.Forge;

/// <summary>What a forge operation needs an engine host for (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public enum ForgeEngineHostPurpose
{
    /// <summary>
    /// A design cycle: the interview, the composition and the trial. The host mounts the request's plan and its
    /// language model is the one the cycle needs a configured <c>Llm</c> section for.
    /// </summary>
    Cycle = 0,

    /// <summary>One call that rewrites a need as a brief: no mount, and a default model or nothing.</summary>
    Rephrase = 1,
}

/// <summary>
/// The engine host one forge operation runs on (#526): the services of the host application — its LLM providers and
/// profiles, secrets, RAG, logging, outbound policy — with the forge's own on top
/// (<see cref="AddForgeServices"/>), and the file system of <see cref="MountPlan"/>.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeEngineHostRequest
{
    /// <summary>What the host is for.</summary>
    public required ForgeEngineHostPurpose Purpose { get; init; }

    /// <summary>
    /// The mounts a crew of the cycle sees: <c>/workspace</c> (the folder the forge reads, read-only),
    /// <c>/forge</c> (the session) and <c>/output</c> (the trial's write folder), plus the folders the user
    /// confirmed; empty for <see cref="ForgeEngineHostPurpose.Rephrase"/>. Physical paths, resolved by the forge
    /// through its own file system.
    /// </summary>
    public required RunnerMountPlan MountPlan { get; init; }

    /// <summary>
    /// Adds the forge's services to the host's collection: the submission tools, the usage tally, the run observer
    /// and the model-call observer. A host calls it once, while it builds its container.
    /// </summary>
    public required Action<IServiceCollection> AddForgeServices { get; init; }
}

/// <summary>An engine host built for one forge operation, disposed by the forge when the operation ends.</summary>
/// <remarks>
/// <see cref="IDisposable.Dispose"/> must be idempotent (#532): the forge may dispose a host twice, releasing it before
/// it deletes a session refused on it, then again as it leaves the operation.
/// </remarks>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public interface IForgeEngineHost : IDisposable
{
    /// <summary>The host's services, the forge's included.</summary>
    /// <remarks>
    /// For a cycle the forge requires <c>ILoggerFactory</c>, <c>IConfiguration</c>, <c>IFileSystemService</c>,
    /// <c>ICrewFactory</c>, <c>ICrewOrchestrationService</c>, <c>ICrewDefinitionLoader</c>, <c>IPathValidator</c> (a
    /// cycle that runs its trial), <c>IDecisionModel</c> (the decision circuit on) and what
    /// <see cref="ForgeEngineHostRequest.AddForgeServices"/> registers; it uses <c>ILlmProvider</c>,
    /// <c>ILlmProfileRegistry</c>, <c>IPermissionGate</c>, <c>ILlmDeltaSink</c>, <c>IToolInvocationPipeline</c>,
    /// <c>IConversationPruner</c>, <c>ISystemOnePicker</c>, <c>IFileSystemScope</c> and <c>FileSystemRegistry</c> when
    /// present. A rephrase uses <c>ILlmProvider</c> alone. The supported way to get them all is
    /// <c>Orkeon.Hosting.RunnerHost.Build</c> on the request's <see cref="ForgeEngineHostRequest.MountPlan"/>, with
    /// <see cref="ForgeEngineHostRequest.AddForgeServices"/> applied, as the <c>orkeon</c> tool's factory does; it also
    /// adds the provider modules, the RAG services, the embedding fingerprint's default home and the reserved-root and
    /// mount-selection guards, which a host should mirror.
    /// </remarks>
    IServiceProvider Services { get; }

    /// <summary>
    /// Whether a language model is configured for the request's purpose. The forge refuses without one
    /// (<c>FORGE-LLM-UNAVAILABLE</c>) rather than interview a fallback model.
    /// </summary>
    bool HasLanguageModel { get; }

    /// <summary>What the host withdrew or replaced while it placed the mounts, said to the user as warnings.</summary>
    IReadOnlyList<string> MountWarnings { get; }
}

/// <summary>
/// Builds the engine hosts the forge runs on (#526): the seam through which a host application gives the forge its
/// own services instead of a settings file on disk. The <c>orkeon</c> tool builds them from its settings file.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public interface IForgeEngineHostFactory
{
    /// <summary>
    /// Builds a host for <paramref name="request"/>. A configuration the host refuses throws
    /// <see cref="ForgeEngineHostRefusedException"/>.
    /// </summary>
    /// <param name="request">What the host is for, what it mounts and the forge's services.</param>
    IForgeEngineHost Create(ForgeEngineHostRequest request);

    /// <summary>Whether a script crew (<c>.ork.ts</c>) can be rendered: the esbuild toolchain resolves.</summary>
    bool IsScriptToolchainAvailable();

    /// <summary>The settings file a promoted team's launcher passes to <c>orkeon run</c>; null when there is none.</summary>
    string? LauncherSettingsPath { get; }
}

/// <summary>A configuration the engine host refuses (<c>FORGE-SETTINGS-REFUSED</c>).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed class ForgeEngineHostRefusedException : InvalidOperationException
{
    /// <summary>Creates the refusal.</summary>
    public ForgeEngineHostRefusedException()
    {
    }

    /// <summary>Creates the refusal with the host's own sentence.</summary>
    /// <param name="message">The sentence, said to the user as it is.</param>
    public ForgeEngineHostRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the refusal with the host's own sentence and its cause.</summary>
    /// <param name="message">The sentence, said to the user as it is.</param>
    /// <param name="innerException">The cause.</param>
    public ForgeEngineHostRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Whether the host already told the user why (a mount plan its settings cannot place): the forge then ends the
    /// operation with exit 1 and says the refusal no second time on a terminal (a stream still gets its <c>error</c>
    /// and its close); <see cref="MountWarnings"/> are said either way.
    /// </summary>
    public bool Reported { get; init; }

    /// <summary>
    /// What the host withdrew or replaced while it placed the mounts before it refused the settings: the forge says them
    /// as warnings (<c>FORGE-MOUNT-AMBIGUOUS</c>) before the refusal, as a host it built would have.
    /// </summary>
    public IReadOnlyList<string> MountWarnings { get; init; } = [];
}
