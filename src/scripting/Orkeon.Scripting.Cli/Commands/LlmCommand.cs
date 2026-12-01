using Orkeon.Hosting;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommandLine;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.LLM;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Infrastructure.Constants.Llm;
using Orkeon.Infrastructure.Decision.SystemOne;
using Microsoft.Extensions.Options;
using Orkeon.Infrastructure.LLMs;
using Orkeon.Infrastructure.LLMs.ToolCalling;
using Orkeon.Constants.Configuration;

namespace Orkeon.Scripting.Cli.Commands;

/// <summary>Options for <c>orkeon llm probe</c>.</summary>
[Verb("probe", HelpText = "Exercise the LLM test protocol against a live provider and archive the trace.")]
internal sealed class LlmProbeCommandOptions : CliOptions
{
    /// <summary>Provider key, as accepted by <c>LlmProviderFactory</c>.</summary>
    [Option('p', "provider", Required = true,
        HelpText = "Provider: openai | anthropic | ollama | azure | together | qwen | deepseek | kimi | mistral | huggingface | zai | gemini | grok | minimax | openrouter | mammouth; decision providers: typesafe | liquid | kev.")]
    public string Provider { get; set; } = "";

    /// <summary>Model identifier; defaults to the provider's own default when omitted.</summary>
    [Option('m', "model", Required = false, HelpText = "Model identifier. Defaults to the provider's default model.")]
    public string? Model { get; set; }

    /// <summary>Base URL override (required for Azure, optional elsewhere).</summary>
    [Option('u', "base-url", Required = false, HelpText = "Base URL override. Required for Azure OpenAI.")]
    public string? BaseUrl { get; set; }

    /// <summary>Azure <c>api-version</c>, for the deployment-mode URL. Omitted in v1 GA mode.</summary>
    [Option("api-version", Required = false,
        HelpText = "Azure OpenAI api-version (deployment mode). Omit to exercise the v1 GA surface.")]
    public string? ApiVersion { get; set; }

    /// <summary>
    /// Workspace the requests act in. Anthropic's identity-linked API keys refuse every
    /// request without it (2026-08-30); classic keys need none. An identifier, not a secret.
    /// </summary>
    [Option("workspace-id", Required = false,
        HelpText = "Workspace id for workspace-scoped keys (Anthropic identity-linked keys require it).")]
    public string? WorkspaceId { get; set; }

    /// <summary>
    /// Base thinking-effort hint, for models that demand one. <c>gpt-5.6-sol</c> refuses
    /// function tools on chat/completions unless reasoning is explicitly off (2026-08-30) —
    /// same shape as the pinned temperature, same remedy: the catalogue declares it, the
    /// report prints it. M7 keeps probing thinking with its own explicit effort.
    /// </summary>
    [Option("thinking-effort", Required = false,
        HelpText = "Base reasoning-effort hint (e.g. none). For models that refuse tools while reasoning; M7 still probes thinking explicitly.")]
    public string? ThinkingEffort { get; set; }

    /// <summary>
    /// Effort value M7 probes with, for models whose supported set excludes the default
    /// "low" (mistral-medium-2604 accepts only high or none, 2026-08-30).
    /// </summary>
    [Option("m7-effort", Required = false,
        HelpText = "Reasoning effort M7 probes with (default low). For models whose supported set excludes low.")]
    public string? M7Effort { get; set; }

    /// <summary>Effort values M16 sweeps, comma-separated; vendor values such as none or minimal are allowed.</summary>
    [Option("sweep-efforts", Required = false,
        HelpText = "Comma-separated effort values M16 sweeps (default low,medium,high,xhigh,max, then every value of an effort:* fragment of --raw-reasoning). May hold vendor values such as none or minimal.")]
    public string? SweepEfforts { get; set; }

    /// <summary>JSON file of raw reasoning fragments M18 sends to the vendor unchanged.</summary>
    [Option("raw-reasoning", Required = false,
        HelpText = "JSON file holding [{\"label\":\"effort:xhigh\",\"body\":{\"reasoning_effort\":\"xhigh\"}}, ...]: the reasoning fields M18 sends to the vendor in place of Orkeon's own.")]
    public string? RawReasoning { get; set; }

    /// <summary>Environment variable holding the API key. Never the key itself.</summary>
    [Option('k', "api-key-env", Required = false, Default = EnvironmentVariableNames.LlmCommandApiKey,
        HelpText = "Name of the environment variable holding the API key. The key itself is never accepted on the command line.")]
    public string ApiKeyEnv { get; set; } = EnvironmentVariableNames.LlmCommandApiKey;

    /// <summary>Modes to exercise, comma-separated. Defaults to every supported mode.</summary>
    [Option("modes", Required = false,
        HelpText = "Comma-separated protocol modes (e.g. M1,M2,M8; D1–D8 for a decision provider). Defaults to every mode the provider's family supports, except the paid D8.")]
    public string? Modes { get; set; }

    /// <summary>Directory receiving the archived campaign report.</summary>
    [Option("archive", Required = false,
        HelpText = "Directory to write the campaign report to. Nothing is archived when omitted.")]
    public string? Archive { get; set; }

    /// <summary>Report shape written to standard output.</summary>
    [Option("format", Required = false, Default = "md",
        HelpText = "Output format: md (default, human-readable) or json (for the campaign scripts).")]
    public string Format { get; set; } = "md";

    /// <summary>Short commit of the tree under test, supplied by the caller.</summary>
    [Option("commit", Required = false,
        HelpText = "Short commit of the tree under test, recorded in the report. The harness does not shell out to git.")]
    public string? Commit { get; set; }

    /// <summary>Per-request timeout. Generous by default — a cold local model has to load first.</summary>
    [Option("timeout", Required = false, Default = 180,
        HelpText = "Per-request timeout in seconds (default 180). The first call to a local model pays for loading it into memory.")]
    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>Sampling temperature. Zero by default: a conformance probe measures plumbing, not creativity.</summary>
    /// <remarks>
    /// Overridable because a handful of reasoning models reject any value but their own default,
    /// and refusing the whole campaign over a sampling knob would be absurd.
    /// </remarks>
    [Option("temperature", Required = false, Default = 0.0d,
        HelpText = "Sampling temperature (default 0). Raise it only for a model that rejects a pinned temperature.")]
    public double Temperature { get; set; }
}

/// <summary>Options for <c>orkeon llm models</c>.</summary>
[Verb("models", HelpText = "List the models a provider currently serves, optionally filtered by a glob.")]
internal sealed class LlmModelsCommandOptions : CliOptions
{
    /// <summary>Provider key, as accepted by <c>LlmProviderFactory</c>.</summary>
    [Option('p', "provider", Required = true, HelpText = "Provider key.")]
    public string Provider { get; set; } = "";

    /// <summary>Base URL override; defaults to the provider's own endpoint.</summary>
    [Option('u', "base-url", Required = false, HelpText = "Base URL override.")]
    public string? BaseUrl { get; set; }

    /// <summary>Environment variable holding the API key. Never the key itself.</summary>
    [Option('k', "api-key-env", Required = false, Default = EnvironmentVariableNames.LlmCommandApiKey,
        HelpText = "Name of the environment variable holding the API key.")]
    public string ApiKeyEnv { get; set; } = EnvironmentVariableNames.LlmCommandApiKey;

    /// <summary>
    /// Workspace the listing acts in: Anthropic's identity-linked keys are refused <c>/v1/models</c> without it
    /// (#468). An identifier, not a secret; no other provider is sent it, and the command warns.
    /// </summary>
    [Option("workspace-id", Required = false,
        HelpText = "Workspace id for workspace-scoped keys (Anthropic identity-linked keys require it).")]
    public string? WorkspaceId { get; set; }

    /// <summary>Shell-style glob restricting the listing.</summary>
    [Option('f', "filter", Required = false, HelpText = "Shell-style glob, e.g. 'gpt-5.6-*'.")]
    public string? Filter { get; set; }

    /// <summary>Emit a JSON array instead of one identifier per line.</summary>
    [Option("json", Required = false, HelpText = "Emit a JSON array instead of one identifier per line.")]
    public bool Json { get; set; }
}

/// <summary>
/// The <c>orkeon llm</c> verb group: campaign harness for the provider test protocol (LLM-08).
/// </summary>
/// <remarks>
/// The campaigns themselves consume real credits on real accounts, so this command is the
/// harness, not the campaign: it makes a run reproducible, archivable and comparable, and
/// leaves the decision to spend to whoever owns the account.
/// </remarks>
internal static class LlmCommand
{
    /// <summary>Dispatches an <c>orkeon llm …</c> invocation.</summary>
    public static async Task<int> DispatchAsync(IRunnerConsole console, string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        return await CliGrammar.DispatchAsync(console, "llm", args, [typeof(LlmProbeCommandOptions), typeof(LlmModelsCommandOptions)], (console, options) => options switch
        {
            LlmProbeCommandOptions o => ExecuteProbeAsync(console, o),
            LlmModelsCommandOptions o => ExecuteModelsAsync(console, o),
            _ => Task.FromResult(Program.ExitScriptError),
        }).ConfigureAwait(false);
    }

    // ── orkeon llm models ───────────────────────────────────────────────────

    private static async Task<int> ExecuteModelsAsync(IRunnerConsole console, LlmModelsCommandOptions options)
    {
        var apiKey = Environment.GetEnvironmentVariable(options.ApiKeyEnv);

        using var cts = new CancellationTokenSource();
        using var interrupt = CancelOnInterrupt(console, cts);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // An option the provider cannot honour is reported, never dropped (LLM-02): the probe's provider logs
        // event 110 for it; the listing builds no provider, so it says the same here (#468).
        if (!string.IsNullOrWhiteSpace(options.WorkspaceId) && !LlmCatalogClient.SendsWorkspaceId(options.Provider))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm models: warning: option '--workspace-id' was declared but {options.Provider} does not support it — " +
                "it was not sent. Only Anthropic scopes a key to a workspace; drop --workspace-id for this provider.").ConfigureAwait(false);
        }

        IReadOnlyList<string> models;
        try
        {
            var baseUrl = LlmCatalogClient.ResolveBaseUrl(options.Provider, options.BaseUrl);
            var all = await LlmCatalogClient
                .ListAsync(client, options.Provider, baseUrl, apiKey, options.WorkspaceId, cts.Token).ConfigureAwait(false);
            models = LlmCatalogClient.Filter(all, options.Filter);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return Program.ExitCancelled;
        }
        catch (Exception ex) when (
            ex is NotSupportedException or HttpRequestException or System.Text.Json.JsonException
            // A structurally unexpected body (an array where an object was assumed) surfaces
            // from JsonElement accessors as InvalidOperationException - Together's bare-array
            // catalogue crashed the command through this gap on 2026-08-30.
            or InvalidOperationException
            // An HttpClient timeout surfaces as a TaskCanceledException nobody asked for.
            // Reporting it as "cancelled" would tell the operator they pressed Ctrl+C.
            or TaskCanceledException)
        {
            // A missing catalogue is a documented, recoverable case: the campaign scripts fall
            // back to the model list declared in their JSON. Say so instead of just failing.
            await console.ErrorOutput.WriteLineAsync($"orkeon llm models: {ex.Message}").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        if (options.Json)
            await console.Output.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(models)).ConfigureAwait(false);
        else
            foreach (var model in models)
                await console.Output.WriteLineAsync(model).ConfigureAwait(false);

        return models.Count > 0 ? Program.ExitOk : Program.ExitScriptError;
    }

    // ── orkeon llm probe ────────────────────────────────────────────────────

    // The --raw-reasoning file's labelled bodies: none without the option; Failed when the file is unreadable or invalid
    // (the reason already written to the error output).
    private static async Task<(IReadOnlyList<(string Label, JsonObject Body)> Fragments, bool Failed)> ReadRawReasoningAsync(
        IRunnerConsole console, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return ([], false);

        string text;
        try
        {
            // EXCEPTION-BOOTSTRAP. The probe runs outside a host, so no IFileSystemService exists  -
            // the file is a path the operator passed explicitly.
            text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: cannot read --raw-reasoning file: {ex.Message}").ConfigureAwait(false);
            return ([], true);
        }

        if (TryParseRawReasoning(text, out var fragments, out var rawError))
            return (fragments, false);

        await console.ErrorOutput.WriteLineAsync(
            $"orkeon llm probe: invalid --raw-reasoning file: {rawError}").ConfigureAwait(false);
        return ([], true);
    }

    private static async Task<int> ExecuteProbeAsync(IRunnerConsole console, LlmProbeCommandOptions options)
    {
        if (DecisionProviderDescriptor.Find(options.Provider) is { } decisionProvider)
            return await ExecuteDecisionProbeAsync(console, options, decisionProvider).ConfigureAwait(false);

        var apiKey = Environment.GetEnvironmentVariable(options.ApiKeyEnv);
        // Ollama runs keyless, and a provider module (agent-cli) signs in its own way.
        var needsKey = !string.Equals(options.Provider, "ollama", StringComparison.OrdinalIgnoreCase)
            && !CliLlmProviderModules.All.Any(module => string.Equals(module.Key, options.Provider, StringComparison.OrdinalIgnoreCase));
        if (needsKey && string.IsNullOrWhiteSpace(apiKey))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: no API key found in ${options.ApiKeyEnv}. " +
                "Export it, or point --api-key-env at the variable that holds it. " +
                "Keys are never accepted as a command-line argument.").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        if (!TryParseModes(options.Modes, LlmProbeRunner.SupportedModes, LlmProbeRunner.SupportedModes, out var modes, out var badMode))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: unknown mode '{badMode}'. Supported: " +
                string.Join(", ", LlmProbeRunner.SupportedModes)).ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        var wantsJson = string.Equals(options.Format, "json", StringComparison.OrdinalIgnoreCase);
        if (!wantsJson && !string.Equals(options.Format, "md", StringComparison.OrdinalIgnoreCase))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: unknown format '{options.Format}'. Supported: md, json.").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        var (rawReasoning, rawFailed) = await ReadRawReasoningAsync(console, options.RawReasoning).ConfigureAwait(false);
        if (rawFailed)
            return Program.ExitScriptError;

        using var cts = new CancellationTokenSource();
        using var interrupt = CancelOnInterrupt(console, cts);
        var config = BuildConfig(options, apiKey);

        // The probe alone records what the provider sends and warns, so M15-M17 can report it.
        var wireProbe = new ReasoningWireProbe();
        using var httpClientFactory = new CliHttpClientFactory(wireProbe);
        var factory = LlmProviderFactory.WithoutMounts(httpClientFactory, wireProbe.LoggerFactory, CliLlmProviderModules.All);
        var adapter = factory.Create(options.Provider, config);
        if (adapter is not LlmProviderAdapter typed)
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon llm probe: the factory returned a provider the probe cannot unwrap.").ConfigureAwait(false);
            return Program.ExitRuntimeError;
        }

        var runner = new LlmProbeRunner(typed.UnderlyingProvider, ResolveToolCallParser(options.Provider))
        {
            M7ThinkingEffort = string.IsNullOrWhiteSpace(options.M7Effort) ? "low" : options.M7Effort!,
            SweepEfforts = ParseSweepEfforts(options.SweepEfforts),
            WireProbe = wireProbe,
            RawReasoning = rawReasoning,
        };

        IReadOnlyList<LlmProbeResult> results;
        try
        {
            results = await runner.RunAsync(config, modes, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Program.ExitCancelled;
        }
        catch (NotSupportedException ex)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon llm probe: {ex.Message}").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        var context = BuildContext(options, config);
        var report = wantsJson
            ? LlmProbeReport.ToJson(context, results)
            : LlmProbeReport.ToMarkdown(context, results);

        await console.Output.WriteLineAsync(report).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.Archive))
        {
            await ArchiveAsync(console.ErrorOutput, options.Archive!, options.Provider, config.Model, report, wantsJson, cts.Token)
                .ConfigureAwait(false);
        }

        // A campaign that reports a failed mode must fail the command: the point is to learn
        // what does not work, and a green exit code would bury it. A not-applicable mode is
        // not a failure — nothing was exercised, so there is nothing to act on.
        return results.All(r => r.Outcome != LlmProbeOutcome.Failed) ? Program.ExitOk : Program.ExitScriptError;
    }

    /// <summary>
    /// Runs the decision modes against TypeSafe, Liquid or Kev. A decision model takes typed
    /// questions, not a chat, so it gets its own runner (D1–D8) and no temperature; the report
    /// is the chat probe's own JSON, which the campaign kit archives unchanged.
    /// </summary>
    private static async Task<int> ExecuteDecisionProbeAsync(
        IRunnerConsole console, LlmProbeCommandOptions options, DecisionProviderDescriptor provider)
    {
        // The probe's default variable names no vendor: a decision provider reads its own.
        var keyVariable = string.Equals(options.ApiKeyEnv, EnvironmentVariableNames.LlmCommandApiKey, StringComparison.Ordinal)
            ? provider.DefaultApiKeyVariable
            : options.ApiKeyEnv;
        if (provider.KeyRequired && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(keyVariable)))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: no API key found in ${keyVariable}. " +
                "Export it, or point --api-key-env at the variable that holds it. " +
                "Keys are never accepted as a command-line argument.").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        if (!TryParseModes(options.Modes, DecisionProbeRunner.SupportedModes, DecisionProbeRunner.DefaultModes, out var modes, out var badMode))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: unknown mode '{badMode}' for the decision provider {provider.Key}. Supported: " +
                string.Join(", ", DecisionProbeRunner.SupportedModes)).ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        var wantsJson = string.Equals(options.Format, "json", StringComparison.OrdinalIgnoreCase);
        if (!wantsJson && !string.Equals(options.Format, "md", StringComparison.OrdinalIgnoreCase))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon llm probe: unknown format '{options.Format}'. Supported: md, json.").ConfigureAwait(false);
            return Program.ExitScriptError;
        }

        var settings = BuildDecisionOptions(options, provider, keyVariable);
        using var cts = new CancellationTokenSource();
        using var interrupt = CancelOnInterrupt(console, cts);
        using var httpClientFactory = new CliHttpClientFactory();
        var model = new SystemOneDecisionModel(
            provider, httpClientFactory, Options.Create(settings), NullLogger<SystemOneDecisionModel>.Instance);

        IReadOnlyList<LlmProbeResult> results;
        try
        {
            var runner = new DecisionProbeRunner(model)
            {
                SupportsBox = provider != DecisionProviderDescriptor.Kev,
                SupportsLongContext = provider == DecisionProviderDescriptor.TypeSafe,
            };
            results = await runner.RunAsync(modes, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Program.ExitCancelled;
        }

        var context = new LlmProbeContext(
            Provider: provider.Key,
            Model: settings.Model,
            EndpointHost: settings.BaseUrl.Host,
            OrkeonVersion: LlmProbeReport.ResolveVersion(),
            Commit: options.Commit ?? "",
            TimestampUtc: DateTimeOffset.UtcNow,
            Temperature: null);
        var report = wantsJson ? LlmProbeReport.ToJson(context, results) : LlmProbeReport.ToMarkdown(context, results);
        await console.Output.WriteLineAsync(report).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.Archive))
        {
            await ArchiveAsync(console.ErrorOutput, options.Archive!, provider.Key, settings.Model, report, wantsJson, cts.Token)
                .ConfigureAwait(false);
        }

        return results.All(r => r.Outcome != LlmProbeOutcome.Failed) ? Program.ExitOk : Program.ExitScriptError;
    }

    /// <summary>
    /// The decision client's options from the probe's: the provider's defaults, then the model,
    /// base URL and timeout the command line names. The key stays in the environment: the client
    /// reads the variable itself, so the value never reaches these options.
    /// </summary>
    internal static SystemOneProviderOptions BuildDecisionOptions(
        LlmProbeCommandOptions options, DecisionProviderDescriptor provider, string keyVariable)
    {
        var settings = new SystemOneProviderOptions();
        provider.ApplyDefaults(settings);
        settings.ApiKeyEnvVar = keyVariable;
        settings.TimeoutSeconds = options.TimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(options.Model))
            settings.Model = options.Model!;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            settings.BaseUrl = new Uri(options.BaseUrl!);
        return settings;
    }

    /// <summary>Splits <c>--sweep-efforts</c>: trimmed, non-empty entries; null when the option is absent or empty.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1168:Empty collections should be returned instead of null", Justification = "Null means the option was not given, which the probe reads as 'no sweep' (its own default levels); an empty list would mean a sweep of nothing.")]
    internal static IReadOnlyList<string>? ParseSweepEfforts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var entries = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Length == 0 ? null : entries;
    }

    /// <summary>Parses the <c>--raw-reasoning</c> file: an array of objects with a non-empty string <c>label</c> and an object <c>body</c>.</summary>
    /// <param name="json">The file content.</param>
    /// <param name="fragments">The labelled bodies, empty on error.</param>
    /// <param name="error">What is wrong, when the content is invalid.</param>
    /// <returns>True when the content is valid.</returns>
    internal static bool TryParseRawReasoning(
        string json, out IReadOnlyList<(string Label, JsonObject Body)> fragments, out string? error)
    {
        fragments = [];
        error = null;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"not valid JSON ({ex.Message})";
            return false;
        }

        if (root is not JsonArray array)
        {
            error = "expected a JSON array of {\"label\", \"body\"} items";
            return false;
        }

        var parsed = new List<(string, JsonObject)>();
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject item
                || item["label"] is not JsonValue labelNode
                || !labelNode.TryGetValue<string>(out var label)
                || string.IsNullOrWhiteSpace(label))
            {
                error = $"item {i} needs a non-empty string \"label\"";
                return false;
            }

            if (item["body"] is not JsonObject body)
            {
                error = $"item {i} (\"{label}\") needs an object \"body\"";
                return false;
            }

            parsed.Add((label, (JsonObject)body.DeepClone()));
        }

        fragments = parsed;
        return true;
    }

    private static LlmProbeContext BuildContext(LlmProbeCommandOptions options, LlmConfig config) =>
        new(
            Provider: options.Provider,
            Model: config.Model,
            EndpointHost: ResolveEndpointHost(options, config),
            OrkeonVersion: LlmProbeReport.ResolveVersion(),
            Commit: options.Commit ?? "",
            TimestampUtc: DateTimeOffset.UtcNow,
            // The probe pins its own temperature (BuildConfig): the one the report states.
            Temperature: options.Temperature,
            ThinkingEffort: config.Thinking?.Effort,
            M7ThinkingEffort: string.IsNullOrWhiteSpace(options.M7Effort) || options.M7Effort == "low"
                ? null
                : options.M7Effort,
            SweepEfforts: ParseSweepEfforts(options.SweepEfforts) is { } sweep ? string.Join(",", sweep) : null);

    /// <summary>
    /// The host, never the full URL: a base URL can carry a resource name, a workspace or a
    /// query string, and none of that belongs in an archived, versioned report.
    /// </summary>
    private static string ResolveEndpointHost(LlmProbeCommandOptions options, LlmConfig config)
    {
        if (config.BaseUrl is { } explicitUrl)
            return explicitUrl.Host;

        try
        {
            return new Uri(LlmCatalogClient.ResolveBaseUrl(options.Provider, options.BaseUrl)).Host;
        }
        catch (Exception ex) when (ex is NotSupportedException or UriFormatException)
        {
            return "unknown";
        }
    }

    /// <summary>
    /// Picks the parser matching the provider's wire dialect, exactly as the factory picks the
    /// strategy it hands the provider: Anthropic speaks its own, and so does agent-cli, whose answers take
    /// the Anthropic shape (ADR-020); everything else speaks OpenAI.
    /// </summary>
    private static IToolCallParser ResolveToolCallParser(string provider) =>
        string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase)
        || string.Equals(provider, Orkeon.Interop.AgentCli.AgentCliDiagnostics.ProviderKey, StringComparison.OrdinalIgnoreCase)
            ? new AnthropicToolCallingStrategy().Parser
            : new OpenAIToolCallingStrategy(NullLogger<OpenAIToolCallParser>.Instance).Parser;

    /// <summary>Cancels <paramref name="cts"/> on the console's interrupt key until disposed.</summary>
    private static IDisposable CancelOnInterrupt(IRunnerConsole console, CancellationTokenSource cts) =>
        console.OnInterrupt(() =>
        {
            cts.Cancel();
            return true;
        });

    internal static LlmConfig BuildConfig(LlmProbeCommandOptions options, string? apiKey)
    {
        // The provider's own default when --model is absent: OpenAI's would be sent to whichever
        // provider was named — a campaign against Kimi would silently measure "gpt-5.6-sol". A
        // provider with no default of its own (Azure's deployments) names none, and runs on the
        // one its configuration names (GAP-18).
        var model = string.IsNullOrWhiteSpace(options.Model)
            ? ProviderDefaults.ForProvider(options.Provider)
            : options.Model;

        var config = string.IsNullOrWhiteSpace(model)
            ? LlmConfig.OnProfile()
            : LlmConfig.Create(model!);

        config = config with { ApiKey = apiKey };

        // LlmConfig defaults to 30 seconds and the provider hands that straight to HttpClient,
        // overriding whatever the factory set. A cold Ollama model spends longer than that just
        // loading, so M1 failed on a timeout and reported it as a provider fault (2026-08-01).
        config = config with { TimeoutSeconds = options.TimeoutSeconds };

        // Left unset, the temperature is the model's own (GAP-36) — it was the engine's 0.7 —, so
        // the harness would measure conformance through creative sampling: three consecutive M2
        // runs against the same llama3.2 returned ❌ ✅ ❌ at 0.7 (2026-08-01). A flickering
        // verdict is worse than a red one — it invites reading noise as a defect. LlmConfig.Seed
        // would pin this further, but only Ollama puts it on the wire — every other dialect
        // answers it with a warning (decision 8) —, so the probe pins the temperature alone.
        config = config with { Temperature = options.Temperature };

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            config = config with { BaseUrl = new Uri(options.BaseUrl!) };

        if (!string.IsNullOrWhiteSpace(options.ApiVersion))
            config = config with { ApiVersion = options.ApiVersion };

        // Anthropic's identity-linked keys are refused without their workspace id — the
        // 2026-08-30 campaign could not place a single call until this existed.
        if (!string.IsNullOrWhiteSpace(options.WorkspaceId))
            config = config with { WorkspaceId = options.WorkspaceId };

        // Some models demand an explicit reasoning effort before they accept function tools
        // (gpt-5.6-sol, 2026-08-30). Base config only: M7 overrides with its own effort.
        if (!string.IsNullOrWhiteSpace(options.ThinkingEffort))
            config = config with { Thinking = new LlmThinkingConfig { Effort = options.ThinkingEffort } };

        return config;
    }

    private static bool TryParseModes(
        string? raw,
        IReadOnlyList<LlmProbeMode> supported,
        IReadOnlyList<LlmProbeMode> defaults,
        out IReadOnlyList<LlmProbeMode> modes,
        out string? invalid)
    {
        invalid = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            modes = defaults;
            return true;
        }

        var parsed = new List<LlmProbeMode>();
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<LlmProbeMode>(token, ignoreCase: true, out var mode)
                || !supported.Contains(mode))
            {
                invalid = token;
                modes = [];
                return false;
            }

            parsed.Add(mode);
        }

        modes = parsed;
        return true;
    }

    /// <summary>
    /// Writes the report next to the other campaign traces. The report is built from observed
    /// behaviour only — it never contains the key, which exists solely in the environment and
    /// in the in-memory config.
    /// </summary>
    private static async Task ArchiveAsync(
        TextWriter error, string directory, string provider, string model, string report, bool json,
        CancellationToken cancellationToken)
    {
        // EXCEPTION-BOOTSTRAP. The probe runs outside a host, so no IFileSystemService exists  —
        // the destination is a path the operator passed explicitly.
        Directory.CreateDirectory(directory);

        var safeModel = string.Concat(model.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_'));
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"probe-{provider}-{safeModel}-{stamp}.{(json ? "json" : "md")}");

        await File.WriteAllTextAsync(path, report, cancellationToken).ConfigureAwait(false);
        await error.WriteLineAsync($"Archived: {path}").ConfigureAwait(false);
    }
}
