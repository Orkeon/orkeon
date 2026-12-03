using Microsoft.Extensions.DependencyInjection;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Constants.FileSystem;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Hosting;

namespace Orkeon.Forge;

/// <summary>What the forge asks of the engine host a cycle runs on: its mounts and its own services.</summary>
internal static class ForgeEngineServices
{
    /// <summary>Where the trial bench writes <c>/output</c>: inside the session, snapshotted per run.</summary>
    public static string OutputDirectoryOf(ForgeSession session) =>
        Path.Combine(session.Directory, TestStage.OutputDirectoryName);

    /// <summary>
    /// The VFS surface of a cycle: the read folder as <c>/workspace</c> (read-only), the session as <c>/forge</c> and
    /// the session's output folder as <c>/output</c> (both writable) — the assistant's view — plus, once the session has
    /// them, the confirmed folders where the trial mounts them (<see cref="ForgeFolders.TrialMounts"/>); a confirmed
    /// folder on <c>/workspace</c> or <c>/output</c> replaces the default one. <paramref name="readRoot"/> null reads the
    /// workspace itself. The workspace keeps every other role whatever is read: the session stays under
    /// <see cref="ForgeSession.RootFor"/> of the workspace — reading elsewhere moves the documents, not the workshop.
    /// <para>
    /// The folders the forge reads are inputs of the plan, as the script directory of <c>orkeon run</c> and the corpus
    /// of <c>orkeon rag</c> are: the path validator behind every file tool opens them without the external-mounts flag.
    /// </para>
    /// </summary>
    public static RunnerMountPlan BuildMountPlan(string workspace, string? readRoot, ForgeSession session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(session);

        // The confirmed folders, when the session already has them — a resume, the trial a client launches after the
        // composition: mounted at the host's build, so a directory the user bound outside the working directory is
        // allowed like the read folder. A list confirmed later in this same run reaches the trial through its scope
        // instead (ForgeTrialScope).
        var folders = ForgeFolders.Confirmed(session) is { Count: > 0 } confirmed
            ? ForgeFolders.TrialMounts(session, confirmed, workspace, readRoot)
            : [];
        var claimed = folders.Select(m => m.Folder.Path).ToHashSet(StringComparer.Ordinal);

        // Quoted, like every other spec the framework builds: a path carrying a ':' or ';' would otherwise split into
        // the wrong segments and the host would die at build with a grammar error about a path the user never typed.
        var mounts = new List<string>();
        if (!claimed.Contains(RunnerVirtualRoots.Workspace))
            mounts.Add($"{FileSystemMount.Quote(readRoot ?? workspace)}:{RunnerVirtualRoots.Workspace}:ro");
        mounts.Add($"{FileSystemMount.Quote(session.Directory)}:{RunnerVirtualRoots.Forge}:rw");
        if (!claimed.Contains(RunnerVirtualRoots.Output))
            mounts.Add($"{FileSystemMount.Quote(OutputDirectoryOf(session))}:{RunnerVirtualRoots.Output}:rw");
        mounts.AddRange(folders.Select(m => m.Spec));

        return new RunnerMountPlan
        {
            CliMounts = mounts,
            WithdrawsAmbiguousRoots = true,
            // The folders the forge reads and writes are its own inputs: open without the flag.
            InputDirectories =
            [
                readRoot ?? workspace,
                session.Directory,
                OutputDirectoryOf(session),
                .. folders.Select(m => m.PhysicalPath),
            ],
        };
    }

    /// <summary>
    /// What the forge adds to the engine host of a cycle: the submission box and the usage tally the assistant reports
    /// through, the run observer the test stage reads, and the two submission tools.
    /// </summary>
    public static void Add(IServiceCollection services, ForgeSubmissionBox box, ForgeUsageTally tally, ForgeRunObserver observer)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(tally);
        ArgumentNullException.ThrowIfNull(observer);

        services.AddSingleton(box);
        services.AddSingleton(tally);
        services.AddSingleton<ILlmUsageSink>(tally);
        services.AddSingleton<ILlmCallObserver>(observer);
        // Registering a delta sink is what puts the assistant on the provider's streaming path, and that is the point:
        // the meter then moves with each chunk instead of once a whole response has been written. The
        // OpenAI-compatible base reassembles tool_calls from stream fragments for exactly this loop, so brief_submit /
        // blueprint_submit are unaffected.
        services.AddSingleton<ILlmDeltaSink>(tally);
        services.AddSingleton<Orkeon.Application.Crew.ICrewExecutionHook>(observer);
        services.AddSingleton<IBaseTool>(new BriefSubmitTool(box));
        services.AddSingleton<IBaseTool>(new BlueprintSubmitTool(box));
    }
}
