using Orkeon.Constants.FileSystem;
using System.Collections.Immutable;
using System.Globalization;
using CommandLine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orkeon.Domain.FileSystem;
using Orkeon.Hosting;
using Orkeon.Rag.Abstractions;
using Orkeon.Rag.Abstractions.Interfaces;
using Orkeon.Rag.Abstractions.Models;
using Orkeon.Rag.DependencyInjection;
using Orkeon.Rag.Evaluation;
using Orkeon.Rag.Ingestion;
using Orkeon.Tools.Rag;

namespace Orkeon.Scripting.Cli.Commands;

/// <summary>Options shared by the <c>orkeon rag</c> verbs (host bootstrap surface).</summary>
internal abstract class RagCommandOptionsBase : CliOptions
{
    /// <summary>Path to appsettings.json (provides Llm/Embedding sections).</summary>
    [Option('s', "settings", Required = false,
        HelpText = "Path to appsettings.json (defaults to the current directory's resolution chain).")]
    public string? SettingsPath { get; set; }

    /// <summary>Mount strings in Docker-style format; several go space-separated after ONE flag.</summary>
    [Option('m', "mount", Required = false,
        HelpText = "File system mount(s) in Docker-style format: <physical>:<virtual>:<rights>. " +
                   "Several mounts go space-separated after ONE --mount (the flag cannot be repeated). " +
                   "The current directory is auto-mounted at /workspace (ro) and ./.orkeon at /output (rw) unless overridden.")]
    public IEnumerable<string> Mounts { get; set; } = [];

    /// <summary>Allow mounts whose base path is outside the cwd.</summary>
    [Option("allow-external-mounts", Required = false, Default = false,
        HelpText = "Allow mounts from directories outside the workspace root.")]
    public bool AllowExternalMounts { get; set; }

    /// <summary>Verbosity level 0-2 (aligned with the run verb).</summary>
    [Option('v', "verbose", Required = false, Default = 0,
        HelpText = "Verbosity level: 0=quiet, 1=info, 2=full debug.")]
    public int Verbose { get; set; }

    /// <summary>Effective opt-in: the flag OR the ORKEON_ALLOW_EXTERNAL_MOUNTS env variable.</summary>
    internal bool EffectiveAllowExternalMounts
        => AllowExternalMounts || RunnerEnvironment.AllowExternalMounts;

    /// <summary>Test seam: overrides <see cref="Directory.GetCurrentDirectory"/> for source resolution and default mounts.</summary>
    internal string? WorkingDirectoryOverride { get; set; }

    /// <summary>
    /// Test seam: services registered AFTER the RAG subsystem the runner host carries
    /// (<c>AddOrkeonRag</c>/<c>AddOrkeonRagTools</c>), so hand-written doubles are the last
    /// registration and win over the real pipelines.
    /// </summary>
    internal Action<HostBuilderContext, IServiceCollection>? ConfigureTestServices { get; set; }
}

/// <summary>Parsed CLI options for <c>orkeon rag ingest</c>.</summary>
[Verb("ingest", HelpText = "Ingest documents into a RAG collection (incremental: unchanged sources are skipped).")]
internal sealed class RagIngestCommandOptions : RagCommandOptionsBase
{
    /// <summary>Target collection.</summary>
    [Option('c', "collection", Required = true, HelpText = "Target collection in the document store.")]
    public string Collection { get; set; } = string.Empty;

    /// <summary>Source paths and/or glob patterns; several go space-separated after ONE flag.</summary>
    [Option("source", Required = true,
        HelpText = "Source path, glob pattern (e.g. \"./docs/**/*.md\") or http(s) address. Several sources go space-separated " +
                   "after ONE --source (the flag cannot be repeated). Globs are resolved through the virtual file system; " +
                   "an address reaches the web loader as written.")]
    public IEnumerable<string> Sources { get; set; } = [];

    /// <summary>Optional chunking strategy name.</summary>
    [Option("chunking", Required = false,
        HelpText = "Chunking strategy (recursive, sentence, structural, semantic). Pipeline default when omitted.")]
    public string? Chunking { get; set; }

    /// <summary>Force a full reindex of the collection.</summary>
    [Option("reindex", Required = false, Default = false,
        HelpText = "Force a full reindex of the collection (the only way past an embedding model/dimension change).")]
    public bool Reindex { get; set; }
}

/// <summary>Parsed CLI options for <c>orkeon rag search</c>.</summary>
[Verb("search", HelpText = "Ask a question against a RAG collection; prints the grounded answer with citations and scores.")]
internal sealed class RagSearchCommandOptions : RagCommandOptionsBase
{
    /// <summary>The question to ask.</summary>
    [Value(0, Required = true, MetaName = "question", HelpText = "The question to ask against the collection.")]
    public string Question { get; set; } = string.Empty;

    /// <summary>Collection to query.</summary>
    [Option('c', "collection", Required = true, HelpText = "Collection to query in the document store.")]
    public string Collection { get; set; } = string.Empty;

    /// <summary>Number of chunks kept for context assembly.</summary>
    [Option("top-n", Required = false, Default = 5,
        HelpText = "Number of relevant chunks kept for context assembly (default 5).")]
    public int TopN { get; set; } = 5;
}

/// <summary>Parsed CLI options for <c>orkeon eval rag</c>.</summary>
[Verb("rag", HelpText = "Evaluate a RAG collection against a golden dataset (recall@k, MRR, groundedness; judge mode labelled); writes markdown/JSON reports.")]
internal sealed class RagEvalCommandOptions : RagCommandOptionsBase
{
    /// <summary>Path to the golden dataset YAML file.</summary>
    [Option('d', "dataset", Required = true,
        HelpText = "Golden dataset YAML (e.g. examples/rag/eval/golden.yaml). Its 'corpus' directory is ingested first (incremental).")]
    public string Dataset { get; set; } = string.Empty;

    /// <summary>Collection override.</summary>
    [Option('c', "collection", Required = false,
        HelpText = "Collection to evaluate (default: the dataset's collection, else 'rag-eval-{dataset name}').")]
    public string? Collection { get; set; }

    /// <summary>Single profile to evaluate.</summary>
    [Option("profile", Required = false,
        HelpText = "Profile to evaluate: fast, balanced, quality, adaptive, corrective, or default (the configured Orkeon:Rag:Profile). Default: 'default'.")]
    public string? Profile { get; set; }

    /// <summary>Comma-separated list of profiles to compare.</summary>
    [Option("compare", Required = false,
        HelpText = "Comma-separated profiles to compare (e.g. fast,balanced,quality) — one report per profile plus a comparison table. Overrides --profile.")]
    public string? Compare { get; set; }

    /// <summary>Metric cutoff.</summary>
    [Option('k', Required = false, Default = 5,
        HelpText = "Cutoff of recall@k / precision@k (default 5).")]
    public int K { get; set; } = 5;

    /// <summary>Requests the LLM judge for generation metrics.</summary>
    [Option("llm-judge", Required = false, Default = false,
        HelpText = "Judge generation with the configured LLM; falls back to the deterministic heuristic (mode always labelled in the report).")]
    public bool LlmJudge { get; set; }

    /// <summary>Replaces generation with the deterministic extractive stub (CI/offline).</summary>
    [Option("offline", Required = false, Default = false,
        HelpText = "Zero-network run: generation is replaced by a deterministic extractive stub (retrieved passages verbatim), so no LLM key is needed.")]
    public bool Offline { get; set; }

    /// <summary>Skips the corpus ingestion pre-pass.</summary>
    [Option("no-ingest", Required = false, Default = false,
        HelpText = "Skip the corpus ingestion pre-pass (the collection must already be ingested).")]
    public bool NoIngest { get; set; }

    /// <summary>Forces a full corpus reindex before evaluating.</summary>
    [Option("reindex", Required = false, Default = false,
        HelpText = "Force a full corpus reindex. Required with the default in-memory store when ./.orkeon manifests survived a previous process, and after an embedding model change.")]
    public bool Reindex { get; set; }

    /// <summary>Anti-regression gate on recall@k.</summary>
    [Option("min-recall", Required = false,
        HelpText = "Anti-regression gate: exit 1 when the aggregate recall@k (cases tagged 'correctif' excluded) drops below this threshold.")]
    public double? MinRecall { get; set; }

    /// <summary>Anti-regression gate on MRR.</summary>
    [Option("min-mrr", Required = false,
        HelpText = "Anti-regression gate: exit 1 when the aggregate MRR (cases tagged 'correctif' excluded) drops below this threshold.")]
    public double? MinMrr { get; set; }

    /// <summary>Virtual output directory of the reports.</summary>
    [Option("output", Required = false, Default = "/output/rag/eval",
        HelpText = "Virtual directory receiving the markdown/JSON reports (default /output/rag/eval → ./.orkeon/rag/eval).")]
    public string Output { get; set; } = "/output/rag/eval";
}

/// <summary>
/// <c>orkeon rag ingest | search</c> and <c>orkeon eval rag</c> — ingestion, retrieval and evaluation
/// surfaces of the RAG subsystem (RAG-03/C3, RAG-04/C1). Builds the same
/// shared host as the <c>run</c> verb (<see cref="RunnerHost.Build"/>: settings, VFS
/// mounts, LLM/embedding wiring, and — like every runner host since GAP-02 — the RAG
/// subsystem and its agent tools) plus the ONNX reranker the CLI adds. Relative
/// source paths resolve against an automatic <c>{cwd} → /workspace:ro</c> mount;
/// ingestion state (manifests, default <c>/output/rag/manifests</c>) lands in an
/// automatic <c>{cwd}/.orkeon → /output:rw</c> mount.
/// </summary>
internal static class RagCommand
{
    /// <summary>Parses <paramref name="args"/> (already stripped of the leading <c>rag</c>) and dispatches to a verb.</summary>
    public static async Task<int> DispatchAsync(IRunnerConsole console, string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        return await CliGrammar.DispatchAsync(console, "rag", args, [typeof(RagIngestCommandOptions), typeof(RagSearchCommandOptions)], (console, options) => options switch
        {
            RagIngestCommandOptions o => ExecuteIngestAsync(console, o),
            RagSearchCommandOptions o => ExecuteSearchAsync(console, o),
            _ => Task.FromResult(Program.ExitScriptError),
        }).ConfigureAwait(false);
    }

    /// <summary>Runs the ingestion described by <paramref name="options"/>; returns the CLI exit code.</summary>
    public static Task<int> ExecuteIngestAsync(IRunnerConsole console, RagIngestCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);
        return GuardedAsync(console, "rag ingest", async ct =>
        {
            var cwd = ResolveCwd(options);
            using var host = BuildHost(console, options, cwd);
            if (host is null)
                return Program.ExitScriptError;

            var fileSystem = host.Services.GetRequiredService<IFileSystemService>();
            var mounts = fileSystem.GetAvailableMounts();
            var patterns = options.Sources
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => ToVirtualSource(s, cwd, mounts))
                .ToList();
            if (patterns.Count == 0)
            {
                await console.ErrorOutput.WriteLineAsync("orkeon rag ingest: at least one --source is required.").ConfigureAwait(false);
                return Program.ExitScriptError;
            }

            var sources = await SourceGlobExpander.ExpandAsync(fileSystem, patterns, ct).ConfigureAwait(false);
            if (sources.Count == 0)
            {
                await console.ErrorOutput.WriteLineAsync(
                    $"orkeon rag ingest: no source matched: {string.Join(", ", options.Sources)}").ConfigureAwait(false);
                return Program.ExitScriptError;
            }

            if (!options.Reindex)
            {
                var drift = await CheckEmbeddingDriftAsync(host, options.Collection, console, ct).ConfigureAwait(false);
                if (drift is not null)
                    return drift.Value;
            }

            var pipeline = host.Services.GetRequiredService<IIngestionPipeline>();
            var report = await pipeline.IngestAsync(new IngestionRequest
            {
                Collection = options.Collection,
                Sources = [.. sources],
                ChunkingStrategy = string.IsNullOrWhiteSpace(options.Chunking) ? null : options.Chunking,
                Reindex = options.Reindex,
            }, ct).ConfigureAwait(false);

            // Same report text as the rag_ingest agent tool — one format for both surfaces.
            await console.Output.WriteLineAsync(RagIngestTool.FormatReport(report)).ConfigureAwait(false);
            return Program.ExitOk;
        });
    }

    /// <summary>Runs the query described by <paramref name="options"/>; returns the CLI exit code.</summary>
    public static Task<int> ExecuteSearchAsync(IRunnerConsole console, RagSearchCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);
        return GuardedAsync(console, "rag search", async ct =>
        {
            if (string.IsNullOrWhiteSpace(options.Question))
            {
                await console.ErrorOutput.WriteLineAsync("orkeon rag search: a question is required.").ConfigureAwait(false);
                return Program.ExitScriptError;
            }

            var cwd = ResolveCwd(options);
            using var host = BuildHost(console, options, cwd);
            if (host is null)
                return Program.ExitScriptError;

            var drift = await CheckEmbeddingDriftAsync(host, options.Collection, console, ct).ConfigureAwait(false);
            if (drift is not null)
                return drift.Value;

            var pipeline = host.Services.GetRequiredService<IRagPipeline>();
            var answer = await pipeline.QueryAsync(new RagQuery
            {
                Text = options.Question,
                Collection = options.Collection,
                TopN = options.TopN,
            }, ct).ConfigureAwait(false);

            await console.Output.WriteLineAsync(answer.Text).ConfigureAwait(false);
            if (answer.Citations.Count > 0)
            {
                await console.Output.WriteLineAsync().ConfigureAwait(false);
                await console.Output.WriteLineAsync("Sources:").ConfigureAwait(false);
                foreach (var citation in answer.Citations)
                {
                    var snippet = citation.Snippet ?? string.Empty;
                    var preview = snippet.Length > 100 ? snippet[..100] + "..." : snippet;
                    await console.Output.WriteLineAsync(string.Create(
                        CultureInfo.InvariantCulture,
                        $"- [{citation.Marker}] {citation.SourceId} (score: {citation.Score:F2}): {preview}")).ConfigureAwait(false);
                }
            }

            return Program.ExitOk;
        });
    }

    /// <summary>
    /// Runs the evaluation described by <paramref name="options"/>; returns the CLI
    /// exit code. The harness ingests the dataset's corpus first (incremental),
    /// evaluates each requested profile, prints the same summary as the
    /// <c>rag_eval</c> agent tool, then applies the optional anti-regression gates
    /// (<c>--min-recall</c>/<c>--min-mrr</c>, cases tagged
    /// '<see cref="Orkeon.Rag.Abstractions.Models.RagEvalCase.CorrectiveTag"/>' excluded).
    /// </summary>
    public static Task<int> ExecuteEvalAsync(IRunnerConsole console, RagEvalCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(options);
        return GuardedAsync(console, "eval rag", async ct =>
        {
            if (string.IsNullOrWhiteSpace(options.Dataset))
            {
                await console.ErrorOutput.WriteLineAsync("orkeon eval rag: --dataset is required.").ConfigureAwait(false);
                return Program.ExitScriptError;
            }

            if (options.Offline)
                UseOfflineChatClient(options);

            var cwd = ResolveCwd(options);
            using var host = BuildHost(console, options, cwd);
            if (host is null)
                return Program.ExitScriptError;

            var fileSystem = host.Services.GetRequiredService<IFileSystemService>();
            var datasetPath = ToVirtualSource(options.Dataset, cwd, fileSystem.GetAvailableMounts());

            var profiles = ProfilesOf(options);

            // Same drift check as `rag ingest`, for a named collection: --no-ingest reads the stored vectors,
            // an ingest without --reindex adds to them. Without -c the collection is only known to the
            // harness (dataset name), so nothing is read.
            if ((options.NoIngest || !options.Reindex) && !string.IsNullOrWhiteSpace(options.Collection))
            {
                var drift = await CheckEmbeddingDriftAsync(host, options.Collection, console, ct).ConfigureAwait(false);
                if (drift is not null)
                    return drift.Value;
            }

            var harness = host.Services.GetRequiredService<IRagEvalHarness>();
            var result = await harness.RunAsync(new RagEvalRunRequest
            {
                DatasetPath = datasetPath,
                Profiles = profiles,
                Collection = string.IsNullOrWhiteSpace(options.Collection) ? null : options.Collection,
                K = options.K,
                UseLlmJudge = options.LlmJudge,
                IngestCorpus = !options.NoIngest,
                ReindexCorpus = options.Reindex,
                OutputDirectory = options.Output,
            }, ct).ConfigureAwait(false);

            // Same summary text as the rag_eval agent tool — one format for both surfaces.
            await console.Output.WriteLineAsync(RagEvalTool.FormatResult(result)).ConfigureAwait(false);

            return await ApplyGatesAsync(console.ErrorOutput, options, result).ConfigureAwait(false);
        });
    }

    // Offline mode: a deterministic extractive IChatClient wins over the
    // TryAdd/last-wins defaults so the whole run needs zero network. It is
    // registered before the caller's test seam so hand-written doubles keep
    // the last word.
    private static void UseOfflineChatClient(RagEvalCommandOptions options)
    {
        var userSeam = options.ConfigureTestServices;
        options.ConfigureTestServices = (ctx, services) =>
        {
            services.AddSingleton<Microsoft.Extensions.AI.IChatClient>(
                new Orkeon.Rag.Evaluation.ExtractiveOfflineChatClient());
            userSeam?.Invoke(ctx, services);
        };
    }

    // --compare wins over --profile; neither given means "the default pipeline".
    private static ImmutableList<string> ProfilesOf(RagEvalCommandOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Compare))
        {
            return options.Compare.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToImmutableList();
        }

        return string.IsNullOrWhiteSpace(options.Profile) ? ImmutableList<string>.Empty : ImmutableList.Create(options.Profile);
    }

    /// <summary>
    /// Applies the anti-regression gates to every evaluated profile: aggregate
    /// recall@k / MRR computed WITHOUT the cases tagged
    /// '<see cref="Orkeon.Rag.Abstractions.Models.RagEvalCase.CorrectiveTag"/>'
    /// (those are seeded to fail plain retrieval — RAG-06 material). Any profile
    /// below a threshold fails the run with exit code 1.
    /// </summary>
    private static async Task<int> ApplyGatesAsync(TextWriter error, RagEvalCommandOptions options, RagEvalRunResult result)
    {
        if (options.MinRecall is null && options.MinMrr is null)
            return Program.ExitOk;

        var failed = false;
        foreach (var report in result.Reports)
        {
            var gatedRecall = RagEvalGate.MeanRecallExcluding(report, RagEvalCase.CorrectiveTag);
            var gatedMrr = RagEvalGate.MeanReciprocalRankExcluding(report, RagEvalCase.CorrectiveTag);

            if (options.MinRecall is { } minRecall && (gatedRecall is null || gatedRecall < minRecall))
            {
                failed = true;
                await error.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"orkeon eval rag: REGRESSION — profile '{report.Profile}' recall@{report.K} = {gatedRecall ?? 0:F3} < threshold {minRecall:F3} (cases tagged '{RagEvalCase.CorrectiveTag}' excluded).")).ConfigureAwait(false);
            }

            if (options.MinMrr is { } minMrr && (gatedMrr is null || gatedMrr < minMrr))
            {
                failed = true;
                await error.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"orkeon eval rag: REGRESSION — profile '{report.Profile}' MRR = {gatedMrr ?? 0:F3} < threshold {minMrr:F3} (cases tagged '{RagEvalCase.CorrectiveTag}' excluded).")).ConfigureAwait(false);
            }
        }

        return failed ? Program.ExitScriptError : Program.ExitOk;
    }

    /// <summary>
    /// Top-level fault barrier shared by both verbs: Ctrl+C → 130, configuration /
    /// input errors (missing files, unknown chunker, embedding-profile drift) → 1,
    /// anything unexpected → 2. Mirrors the exit-code contract of the run verb.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Top-level CLI fault barrier: unexpected failures are converted to a runtime-error exit code so the tool reports cleanly instead of crashing with a stack trace.")]
    internal static async Task<int> GuardedAsync(IRunnerConsole console, string command, Func<CancellationToken, Task<int>> body)
    {
        using var cts = new CancellationTokenSource();
        using var interrupt = console.OnInterrupt(() =>
        {
            cts.Cancel();
            return true;
        });

        try
        {
            return await body(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Program.ExitCancelled;
        }
        catch (Exception ex) when (ex is ArgumentException
            or InvalidOperationException
            or FileNotFoundException
            or DirectoryNotFoundException
            or FileAccessDeniedException)
        {
            var root = Orkeon.Scripting.Internal.JsExceptionUnwrap.UnwrapToInnermost(ex);
            await console.ErrorOutput.WriteLineAsync($"orkeon {command}: {root.Message}").ConfigureAwait(false);
            return Program.ExitScriptError;
        }
        catch (Exception ex)
        {
            var root = Orkeon.Scripting.Internal.JsExceptionUnwrap.UnwrapToInnermost(ex);
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon {command}: unexpected error [{root.GetType().FullName}]: {root.Message}").ConfigureAwait(false);
            if (RunnerEnvironment.DebugDiagnostics)
                await console.ErrorOutput.WriteLineAsync(ex.ToString()).ConfigureAwait(false);
            return Program.ExitRuntimeError;
        }
    }

    internal static string ResolveCwd(RagCommandOptionsBase options)
        => Path.GetFullPath(options.WorkingDirectoryOverride ?? Directory.GetCurrentDirectory());

    /// <summary>
    /// Builds the shared runner host with the RAG subsystem on top, or <see langword="null"/>
    /// when the mount configuration was refused (the guard has already said why): default mounts
    /// (<c>{cwd} → /workspace:ro</c> for corpus reads, <c>{cwd}/.orkeon → /output:rw</c>
    /// for ingestion manifests) are injected unless the caller already claimed those
    /// virtual roots via <c>--mount</c>.
    /// </summary>
    internal static IHost? BuildHost(IRunnerConsole console, RagCommandOptionsBase options, string cwd, Action<IHostBuilder>? configureBuilder = null)
    {
        var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, cwd, console.ErrorOutput);
        if (settingsPath != null)
            console.ErrorOutput.WriteLine($"Using settings: {settingsPath}");

        var cliMounts = options.Mounts.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();

        // The settings declare mounts too - the file and the environment, prefixed or not (GAP-49,
        // decision 2) - and RunnerHost places ours against them by root: a declared /workspace or
        // /output met an injected twin and the host died on "Duplicate virtual paths", or, declared
        // by a variable, was silently replaced by it. Yielding to whoever already claimed the root
        // is this command's existing policy for --mount; it just never saw the other half of the
        // list it was reasoning about.
        var claimed = cliMounts.Concat(RunnerSettings.ReadDeclaredMounts(settingsPath)).ToList();

        // /workspace and /output are YIELDED, not reserved: this command injects them only when
        // nobody claimed them. /sandbox is different - AddOrkeonFileSystem mounts it
        // unconditionally, so claiming it is always a collision, and rag was the one verb that
        // never asked the guard about anything. `--mount x:/sandbox:rw` reached the registry and
        // came back as the raw duplicate-path exception this guard exists to replace.
        if (!RunnerExecution.EnsureReservedRootsAreFree(cliMounts, settingsPath, console.ErrorOutput, RunnerVirtualRoots.Sandbox))
            return null;

        // Two settings entries of one root (VFS-90) have no crew here to pick one and this verb
        // takes no --mount-id: a --mount on the root replaces them both, otherwise the guard
        // refuses in one line - naming --mount, the one way this verb has (GAP-49, decision 3) -
        // instead of the host throwing out of its configuration.
        if (!RunnerExecution.EnsureMountSelectionIsResolvable(
                cliMounts, [], CrewMountDeclarations.None, settingsPath, OfferedMountSelectors.MountOption, console.ErrorOutput, out _))
        {
            return null;
        }

        if (!claimed.Any(m => ClaimsVirtualRoot(m, "/workspace")))
            cliMounts.Insert(0, $"{FileSystemMount.Quote(cwd)}:/workspace:ro");

        if (!claimed.Any(m => ClaimsVirtualRoot(m, "/output")))
        {
            var stateDir = Path.Combine(cwd, ConventionalNames.StateDirectory);
            // EXCEPTION-BOOTSTRAP: provisions the manifest mount's physical directory
            // before the DI container (and thus IFileSystemService) exists.
            Directory.CreateDirectory(stateDir);
            cliMounts.Add($"{FileSystemMount.Quote(stateDir)}:/output:rw");
        }

        var verbosity = Math.Clamp(options.Verbose, 0, 2);

        return RunnerHost.Build(
            settingsPath,
            new RunnerMountPlan
            {
                CliMounts = cliMounts,
                // The corpus root is the verb's input: read without the flag.
                InputDirectories = [cwd],
                AllowExternalMounts = options.EffectiveAllowExternalMounts,
            },
            configureLogging: verbosity > 0
                ? (ctx, b) => RunnerExecution.ConfigureVerboseLogging(b, verbosity, ctx.Configuration)
                : null,
            configureServices: (ctx, services) =>
            {
                services.AddSingleton(console);
                // The RAG subsystem and its tools come with every runner host (GAP-02), and
                // test doubles registered here are the last registration, so they win.
                options.ConfigureTestServices?.Invoke(ctx, services);
                // ONNX cross-encoder (embedded weights via Orkeon.Rag.Onnx.Model):
                // required by the balanced/quality profiles, loaded lazily at
                // first use — profiles that never rerank pay nothing. The same call as
                // `orkeon run`, so the tool's provider modules come with it (#472).
                RunCommand.AddCliRagServices(services);
            },
            // --offline: the extractive stub answers in place of every model — the profile
            // Orkeon:Rag:LlmProfile names included, which is then neither checked nor
            // resolved (GAP-19). The override comes last, so it wins over the settings.
            configureBuilder: builder =>
            {
                // No host guard: the verb has no ingest-time home for a fingerprint it could trust, so the
                // default is empty (guard off, silently); an explicit Orkeon:Embeddings:FingerprintPath wins.
                EmbeddingFingerprintDefault.Apply(builder, string.Empty);
                if (options is RagEvalCommandOptions { Offline: true })
                {
                    builder.ConfigureAppConfiguration((_, configuration) =>
                        configuration.AddInMemoryCollection([new KeyValuePair<string, string?>(RagLlm.ProfileKey, string.Empty)]));
                }

                configureBuilder?.Invoke(builder);
            });
    }

    /// <summary>
    /// Refuses a collection whose manifest was written under another embedding model: the pipeline's own
    /// check is skipped when the (in-memory) store is empty, so the CLI compares the persisted manifest itself.
    /// Returns the exit code to stop with, or null when there is no manifest or no drift.
    /// </summary>
    private static async Task<int?> CheckEmbeddingDriftAsync(
        IHost host, string collection, IRunnerConsole console, CancellationToken ct)
    {
        var manifest = await host.Services.GetRequiredService<IIngestionManifestStore>()
            .LoadAsync(collection, ct).ConfigureAwait(false);
        if (manifest is null)
            return null;

        var provider = host.Services.GetRequiredService<Orkeon.Application.Interfaces.Ports.IEmbeddingProvider>();
        var stored = manifest.Embedding;
        if (string.Equals(stored.Provider, provider.Name, StringComparison.Ordinal)
            && string.Equals(stored.Model, provider.Model, StringComparison.Ordinal)
            && stored.Dimensions == provider.Dimensions)
        {
            return null;
        }

        await console.ErrorOutput.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"orkeon rag: collection '{collection}' was indexed with embedding '{stored.Provider}/{stored.Model}' ({stored.Dimensions} dimensions), but the current provider is '{provider.Name}/{provider.Model}' ({provider.Dimensions} dimensions); run 'orkeon rag ingest --reindex' to rebuild it."))
            .ConfigureAwait(false);
        return Program.ExitScriptError;
    }

    /// <summary>True when the Docker-style mount string claims <paramref name="virtualRoot"/>.</summary>
    internal static bool ClaimsVirtualRoot(string mount, string virtualRoot)
    {
        // Ask the grammar, never the substring: a physical path may legally carry ':' when
        // quoted ("/mnt/x:/output:y":/corpus:ro), and reading the spec by hand would see an
        // /output claim that is not there. A malformed spec claims nothing — the parser
        // reports it, with its own message, when the host is built.
        try
        {
            return string.Equals(
                FileSystemMount.Parse(mount).VirtualPath.TrimEnd('/'),
                virtualRoot.TrimEnd('/'),
                StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Maps a user-supplied source (relative path, absolute path under the cwd, or an
    /// already-virtual path) onto a virtual path/glob resolvable by the VFS. Anything
    /// outside every mount is refused with an actionable message; an http(s) address is
    /// handed over as written.
    /// </summary>
    internal static string ToVirtualSource(string raw, string cwd, IReadOnlyList<MountInfo> mounts)
    {
        // An http(s) address is no path: it reaches the web loader as written (GAP-19). It used
        // to come out as "/workspace/https://…", a path no loader reads.
        if (SourceGlobExpander.IsWebAddress(raw))
            return raw.Trim();

        var pattern = raw.Replace('\\', '/');
        if (pattern.StartsWith("./", StringComparison.Ordinal))
            pattern = pattern[2..];

        // Already virtual: matches one of the active mounts' virtual prefixes.
        foreach (var mount in mounts)
        {
            var root = mount.VirtualPath.TrimEnd('/');
            if (pattern.Equals(root, StringComparison.Ordinal)
                || pattern.StartsWith(root + "/", StringComparison.Ordinal))
            {
                return pattern;
            }
        }

        // Absolute physical path under the cwd → rebase onto the /workspace mount.
        var cwdNorm = cwd.Replace('\\', '/').TrimEnd('/');
        if (pattern.StartsWith(cwdNorm + "/", StringComparison.Ordinal))
            return "/workspace/" + pattern[(cwdNorm.Length + 1)..];

        if (Path.IsPathRooted(raw))
        {
            throw new ArgumentException(
                $"source '{raw}' is outside the current directory. Run from the corpus root, " +
                "or mount it explicitly (--mount <dir>:<virtual>:ro --allow-external-mounts) and pass its virtual path.");
        }

        return "/workspace/" + pattern.TrimStart('/');
    }
}
