using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Interfaces.Security;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.Tools;
using Orkeon.Scripting;
using Orkeon.Scripting.Configuration;
using Orkeon.Scripting.Toolchain;

namespace Orkeon.Forge;

/// <summary>Extracts the embedded assistant pack into the session (SPEC-ORKEON-FORGE §7.5).</summary>
internal static class ForgePack
{
    /// <summary>The assistant crew's file name, inside the pack directory.</summary>
    public const string AssistantFileName = "forge-assistant.ork.js";

    /// <summary>The pack directory inside a session.</summary>
    public const string PackDirectoryName = "pack";

    /// <summary>
    /// Materializes the pack under <c>&lt;session&gt;/pack/</c> and returns the assistant's
    /// physical path. <paramref name="overrideDirectory"/> (<c>--pack</c>) substitutes any
    /// file it holds for the embedded one — the extension point for a domain or a rewrite.
    /// </summary>
    public static string Ensure(string sessionDirectory, string? overrideDirectory = null, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        files ??= ForgeFiles.Default;

        var packDirectory = Path.Combine(sessionDirectory, PackDirectoryName);
        files.CreateDirectory(packDirectory);
        var target = Path.Combine(packDirectory, AssistantFileName);

        var overridePath = overrideDirectory is null ? null : Path.Combine(overrideDirectory, AssistantFileName);
        if (overridePath is not null && files.FileExists(overridePath))
        {
            files.CopyFile(overridePath, target, overwrite: true);
            return target;
        }

        var assembly = typeof(ForgePack).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(AssistantFileName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"The embedded pack '{AssistantFileName}' is missing from this build.");

        using var resource = assembly.GetManifestResourceStream(resourceName)!;
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        files.WriteAllBytes(target, bytes.ToArray());
        return target;
    }
}

/// <summary>
/// The production <see cref="IForgeAssistant"/> (SPEC-ORKEON-FORGE §7.1): each turn runs
/// the pack crew once through <see cref="ScriptHost"/>, in-process. The script gets the
/// whole turn as <c>inputs</c> (phase, message, history, brief, errors, catalogue, reference) and is
/// stateless; the transcript persisted here is what makes a resumed interview remember.
/// Submissions come back through the <see cref="ForgeSubmissionBox"/> the injected tools
/// write into — never through the script's return value, which is only conversation.
/// </summary>
internal sealed class ForgeCrewAssistant : IForgeAssistant
{
    /// <summary>Read-only tools offered to the assistant, spec §7.1 — grounding, never writing.</summary>
    private static readonly string[] ReadToolAllowlist = ["directory_read", "directory_search", "file_read"];

    private static readonly JsonSerializerOptions InputsOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ForgeSession _session;
    private readonly ForgeSubmissionBox _box;
    private readonly ForgeUsageTally _tally;
    private readonly ScriptHost _scriptHost;
    private readonly IReadOnlyList<string> _readTools;
    private readonly IReadOnlyList<ForgeToolInfo> _crewTools;
    /// <summary>The interface's language (<c>--lang</c>), until the brief records one.</summary>
    private readonly string? _language;

    private readonly ForgeReference? _reference;
    private readonly string? _referenceOutline;
    private readonly string _packPhysicalPath;
    private readonly string _packVirtualPath;

    /// <summary>
    /// Builds the assistant over the engine host's services. The pack must already be
    /// materialized (<see cref="ForgePack.Ensure"/>) and the session directory mounted at
    /// <paramref name="sessionVirtualRoot"/>. <paramref name="reference"/> is the use case the
    /// composition starts from, when there is one. <paramref name="crewTools"/> is the sandbox catalogue the caller
    /// built once for the session (<see cref="ForgeSandbox.SelectCrewTools"/>), which its validation also enforces;
    /// null builds it here from the host's tools and decision circuit. <paramref name="scopeServices"/> is the scope the
    /// caller keeps open for the session, which the scoped ports (the pruning an act's <c>prune</c> asks for, #461) come
    /// from; null wires none.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Internal composition constructor: the five trailing parameters are optional and named at its call sites; a parameter object would only move them.")]
    public ForgeCrewAssistant(
        IServiceProvider services,
        ForgeSession session,
        string packPhysicalPath,
        string sessionVirtualRoot = "/forge",
        ForgeReference? reference = null,
        string? language = null,
        IReadOnlyList<ForgeToolInfo>? crewTools = null,
        IServiceProvider? scopeServices = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _packPhysicalPath = packPhysicalPath ?? throw new ArgumentNullException(nameof(packPhysicalPath));
        _packVirtualPath = $"{sessionVirtualRoot}/{ForgePack.PackDirectoryName}/{ForgePack.AssistantFileName}";

        _box = services.GetRequiredService<ForgeSubmissionBox>();
        _tally = services.GetRequiredService<ForgeUsageTally>();

        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
        var tools = services.GetServices<IBaseTool>().OfType<IBaseTool>().ToList();
        _readTools = [.. ReadToolAllowlist.Where(name => tools.Any(t => t.Name == name))];
        // What the designed team may use (SPEC §7.3): the sandbox catalogue with
        // descriptions — a closed list the blueprint prompt shows and validation enforces.
        _crewTools = crewTools ?? ForgeSandbox.SelectCrewTools(
            tools, session.Document.CrewDecision, Orkeon.Application.Crew.Execution.DecisionCircuit.Of(services));

        // The reference's structure, cut down to that very catalogue: read
        // once, since neither the crew file nor the catalogue changes during a session.
        _reference = reference;
        _language = language;
        _referenceOutline = reference?.Outline([.. _crewTools.Select(tool => tool.Name)]);

        var configuration = services.GetRequiredService<IConfiguration>();
        var engineFactory = new JsEngineFactory(
            limits: ResolveLimits(configuration),
            loggerFactory: loggerFactory,
            builtInTools: tools,
            llmProvider: services.GetService<ILlmProvider>(),
            hostPorts: new ScriptingHostPorts
            {
                PermissionGate = services.GetService<IPermissionGate>(),
                DeltaSink = services.GetService<ILlmDeltaSink>(),
                ToolCallDlp = Orkeon.Application.Crew.ToolCallDeltaDlp.From(services),
                // The forge's own calls are the operator's: the permission gate does not stop them.
                ToolInvocation = services.GetService<IToolInvocationPipeline>() is { } pipeline
                    ? new GateExemptToolInvocationPipeline(pipeline)
                    : null,
                LlmProfiles = services.GetService<Orkeon.Application.Interfaces.Ports.ILlmProfileRegistry>(),
                ToolLimits = configuration.GetSection(Orkeon.Domain.Tools.ToolResultLimitsOptions.SectionName).Get<Orkeon.Domain.Tools.ToolResultLimitsOptions>(),
                // #461: what an act's prune option asks for, the pruning stage of the crew loops: scoped, so the
                // session's scope (scopeServices); none without one, since a scoped service is never resolved from the root.
                ConversationPruner = scopeServices?.GetService<Orkeon.Application.Crew.Compaction.IConversationPruner>(),
                AgentInstances = configuration.GetSection(Orkeon.Scripting.Configuration.ScriptAgentInstanceOptions.SectionName).Get<Orkeon.Scripting.Configuration.ScriptAgentInstanceOptions>(),
                FileSystem = services.GetService<IFileSystemService>(),
            });

        // The pack ships pre-built JS: pass-through, no esbuild required for the interview
        // (SPEC §7.1 — esbuild only matters to a `--format script` render).
        _scriptHost = new ScriptHost(
            services.GetRequiredService<IFileSystemService>(),
            PassThroughTranspiler.Instance,
            engineFactory,
            loggerFactory.CreateLogger<ScriptHost>());
    }

    /// <summary>
    /// The interview's default wall-clock ceiling per assistant turn, matching the
    /// <c>wallTime: 600</c> the pack declares for itself.
    /// </summary>
    private static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromSeconds(600);

    /// <summary>
    /// The engine limits for one assistant turn.
    /// <para>
    /// This used to be omitted entirely, which silently discarded
    /// <c>Orkeon:Scripting:Limits</c> and pinned every turn to the 30 s untrusted-script
    /// default. The engine's time limit is WALL CLOCK, not JS CPU time: the clock keeps
    /// running while the host awaits the LLM. So a single slow model reply, or one wasted
    /// round trip on a refused tool call, killed the session mid-interview with a bare
    /// "The operation has timed out." — and the pack's own 600 s budget was unreachable.
    /// </para>
    /// <para>
    /// A configured value always wins. Absence is read from the key itself rather than by
    /// comparing against <see cref="ScriptingLimitsOptions.ExecutionTimeout"/>'s default,
    /// which would be indistinguishable from someone deliberately asking for 30 s.
    /// </para>
    /// </summary>
    internal static ScriptingLimitsOptions ResolveLimits(IConfiguration configuration)
    {
        var limits = configuration.GetSection(ScriptingLimitsOptions.SectionName)
            .Get<ScriptingLimitsOptions>() ?? new ScriptingLimitsOptions();

        var configured = configuration[$"{ScriptingLimitsOptions.SectionName}:ExecutionTimeout"];
        return string.IsNullOrWhiteSpace(configured)
            ? limits with { ExecutionTimeout = DefaultTurnTimeout }
            : limits;
    }

    /// <inheritdoc />
    public async Task<ForgeAssistantReply> NextAsync(
        ForgeAssistantRequest request,
        Action<ForgeUsageSnapshot>? spent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.UserMessage is { Length: > 0 } userMessage)
            _session.AppendTranscript("user", userMessage);

        _box.Reset();
        _box.ExistingPaths = ForgeFolders.ExistingPaths(request.Brief?.Folders);
        _box.CrewDecision = _session.Document.CrewDecision;
        var before = _tally.Snapshot;

        // Every model call — and every streamed chunk — reports the turn's running total.
        // One turn is several calls (the assistant reads the workspace before answering),
        // so a meter that waits for the turn to end is frozen exactly while the user waits.
        //
        // Throttled, because a chunk arrives every few milliseconds and one protocol event
        // per chunk would drown the NDJSON stream the client also reads for everything else.
        // TickCount64 is monotonic and needs no clock: this is a rate limit, not a decision.
        var lastEmitted = Environment.TickCount64 - MeterIntervalMs;
        void OnChanged(ForgeUsageSnapshot total)
        {
            var now = Environment.TickCount64;
            if (now - lastEmitted < MeterIntervalMs)
                return;

            lastEmitted = now;
            spent!(total.Since(before));
        }

        if (spent is not null)
            _tally.Changed += OnChanged;

        try
        {
            var result = await _scriptHost.RunFromFileAsync(
                _packPhysicalPath, _packVirtualPath, cancellationToken, BuildInputsJson(request))
                .ConfigureAwait(false);

            var usage = _tally.Snapshot.Since(before);
            // The closing reading is never throttled: whatever the rate limit swallowed,
            // the turn's true total must reach the client before the turn is over.
            spent?.Invoke(usage);
            return Read(result, usage);
        }
        finally
        {
            if (spent is not null)
                _tally.Changed -= OnChanged;
        }
    }

    /// <summary>
    /// How often the meter may reach the protocol stream while a turn is running. Fast
    /// enough to read as live, slow enough that the stream stays a log and not a firehose.
    /// </summary>
    private const long MeterIntervalMs = 250;

    /// <summary>Turns the script's handoff into the reply the stage reads.</summary>
    private ForgeAssistantReply Read(object? result, ForgeUsageSnapshot usage)
    {
        var (briefJson, blueprintJson) = _box.Take();

        if (briefJson is not null)
            return new ForgeAssistantReply { BriefJson = briefJson, Usage = usage };
        if (blueprintJson is not null)
            return new ForgeAssistantReply { BlueprintJson = blueprintJson, Usage = usage };

        var message = ReadFinalOutput(result);
        if (message is { Length: > 0 })
            _session.AppendTranscript("assistant", message);

        return new ForgeAssistantReply { Message = message, Usage = usage };
    }

    private string BuildInputsJson(ForgeAssistantRequest request) =>
        BuildInputsJson(request, _session, _readTools, _crewTools, LanguageOf(request), _reference, _referenceOutline);

    /// <summary>
    /// The inputs the assistant's script reads for one turn, as JSON: a null field is left out, so a key the forge did
    /// not fill (<c>processHint</c> on an off circuit, #435) is absent rather than null.
    /// </summary>
    internal static string BuildInputsJson(
        ForgeAssistantRequest request,
        ForgeSession session,
        IReadOnlyList<string> readTools,
        IReadOnlyList<ForgeToolInfo> crewTools,
        string language,
        ForgeReference? reference = null,
        string? referenceOutline = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(session);
        var history = session.LoadTranscript()
            .Select(turn => new { role = turn.Role, text = turn.Text })
            .ToArray();

        var isBrief = request.Phase == ForgeAssistantPhase.Brief;
        return JsonSerializer.Serialize(new
        {
            phase = isBrief ? "brief" : "blueprint",
            language,
            message = request.UserMessage,
            history,
            brief = request.Brief is { } sent ? sent with { Folders = sent.Folders?.Select(static f => f with { Existing = [] }).ToList() } : null,
            previousBlueprint = request.PreviousBlueprint,
            errors = request.Errors,
            readTools,
            crewTools = isBrief
                ? null
                : crewTools.Select(tool => new { name = tool.Name, description = tool.Description }),
            // The use case the composition starts from: its structure, for the
            // blueprint phase only — the interview's brief is the user's need, not the example's.
            reference = isBrief || reference is null
                ? null
                : new
                {
                    id = reference.Id,
                    title = reference.TitleIn(request.Brief?.Language),
                    outline = referenceOutline,
                },
            submitTool = isBrief ? "brief_submit" : "blueprint_submit",
            // The decision mode of the crew (#431): what the plan may hold, for the blueprint phase only.
            crewDecision = isBrief ? null : ForgeCrewDecision.Normalize(session.Document.CrewDecision),
            // System One's suggestion of a process (#435): present only when the forge asked and p reached 0.6.
            processHint = request.ProcessHint is { } hint ? new { process = hint.Process, p = hint.P } : null,
        }, InputsOptions);
    }

    /// <summary>
    /// The language the assistant converses and writes in (#119): the brief's once it records
    /// one — the user's choice when they wrote in or asked for another — else the interface's
    /// (<c>--lang</c>), else English.
    /// </summary>
    private string LanguageOf(ForgeAssistantRequest request) =>
        request.Brief?.Language ?? _language ?? ForgeBrief.DefaultLanguage;

    /// <summary>
    /// Reads <c>finalOutput</c> from <see cref="ScriptHost.RunFromFileAsync"/>'s handoff
    /// result (an anonymous object — reflection is the honest access, not a contract).
    /// </summary>
    private static string? ReadFinalOutput(object? result)
    {
        var text = result?.GetType()
            .GetProperty("finalOutput", BindingFlags.Public | BindingFlags.Instance)?
            .GetValue(result) as string;

        return string.IsNullOrWhiteSpace(text) || text == "(no aggregated output)" ? null : text;
    }
}
