using Jint;
using Jint.Native;
using Orkeon.Scripting.Exceptions;
using DomainAgent = Orkeon.Domain.Agent.Agent;
using DomainAgentRole = Orkeon.Domain.Agent.ValueObjects.AgentRole;
using DomainAgentGoal = Orkeon.Domain.Agent.ValueObjects.AgentGoal;
using DomainAgentBackstory = Orkeon.Domain.Agent.ValueObjects.AgentBackstory;
using Orkeon.Scripting.Internal;

namespace Orkeon.Scripting.Builders;

/// <summary>
/// Fluent builder exposed to JS as <c>agentBuilder()</c>. Captures the configuration
/// supplied by the script and produces a <see cref="JsAgent"/> on <see cref="build"/>.
/// </summary>
/// <remarks>
/// SCR-03 minimum: captures and validates the builder surface. Body execution lands in
/// SCR-08, error policy in SCR-15, state mutation in SCR-12.
/// Method names are <c>camelCase</c> on purpose so they line up with the JS surface.
/// XML doc is intentionally light here — the canonical reference is the generated
/// <c>orkeon.d.ts</c> roll-up.
/// </remarks>
#pragma warning disable IDE1006 // Naming style aligned with the JS surface
#pragma warning disable CS1591 // JS-interop mirror of AgentBuilder in Typings/agent.d.ts; that declaration is the contract scripts read.
public sealed class JsAgentBuilder
{
    private readonly Engine? _engine;

    /// <summary>
    /// A builder no script holds: its refusals are the raw CLR exceptions a CLR caller catches.
    /// </summary>
    public JsAgentBuilder()
    {
    }

    /// <summary>
    /// A builder for <paramref name="engine"/>'s scripts (<c>agentBuilder()</c>): every refusal of
    /// a member a script calls is an <c>Error</c> the script catches
    /// (<see cref="JsHostError.Guard{T}"/>, #364).
    /// </summary>
    internal JsAgentBuilder(Engine engine) => _engine = engine;

    // Every member a script calls goes through Guard (SCR-25): a CLR throw from a wrapped object
    // would cross the script's try ... catch and end the command.
    private TResult Guarded<TResult>(Func<TResult> body)
        => _engine is null ? body() : JsHostError.Guard(_engine, body);

    internal string? AgentName { get; private set; }
    internal string? AgentRole { get; private set; }
    internal string? AgentGoal { get; private set; }
    internal string? AgentBackstoryText { get; private set; }
    /// <summary>Tool names resolved by <c>IToolRegistry</c> at runtime — the YAML-parity
    /// surface populated by <c>agentBuilder().tools(["file_read", ...])</c>.</summary>
    internal List<string> BuiltInToolNames { get; } = new();
    /// <summary>The <c>toolBuilder()</c> instances of <c>withAutonomousTool(s)</c>: offered to the
    /// model by the declarative shape and by <c>ctx.llm.act</c> alike.</summary>
    internal List<Orkeon.Scripting.Runtime.JsTool> AutonomousTools { get; } = new();
    /// <summary>The configuration <c>.llm(...)</c> received; <c>null</c> keeps the host provider's own.</summary>
    internal Orkeon.Scripting.Runtime.JsLlmConfig? LlmConfig { get; private set; }
    /// <summary>Captured <c>response_format</c> hint (e.g. <c>"json_object"</c>); merged onto LlmConfig by the adapter.</summary>
    internal string? ResponseFormatValue { get; private set; }
    internal string? EffortValue { get; private set; }

    /// <summary>
    /// The prompt-cache request <c>.cache(...)</c> received, which wins over the LlmConfig's; null
    /// when <c>.cache(...)</c> was not called, <see cref="Orkeon.Domain.SharedKernel.ValueObjects.LlmCacheConfig.Off"/>
    /// when it marks nothing cacheable.
    /// </summary>
    internal Orkeon.Domain.SharedKernel.ValueObjects.LlmCacheConfig? CacheValue { get; private set; }

    /// <summary>
    /// <paramref name="config"/> with the agent's own <c>.effort(...)</c> and <c>.cache(...)</c>
    /// applied over it: what the crew's agent configuration and the procedural <c>ctx.llm</c> calls
    /// both run with (#254).
    /// </summary>
    /// <param name="config">The configuration <c>.llm(...)</c> received; null for the host's own.</param>
    /// <returns>The configuration, null when neither it nor the agent sets anything.</returns>
    internal Orkeon.Domain.SharedKernel.ValueObjects.LlmConfig? WithEffortAndCache(
        Orkeon.Domain.SharedKernel.ValueObjects.LlmConfig? config)
    {
        if (EffortValue is not null)
            config = (config ?? Orkeon.Domain.SharedKernel.ValueObjects.LlmConfig.OnProfile()) with
            {
                Thinking = Orkeon.Scripting.Runtime.JsLlmConfig.ThinkingAt(EffortValue),
            };
        if (CacheValue is not null)
            config = (config ?? Orkeon.Domain.SharedKernel.ValueObjects.LlmConfig.OnProfile()) with { Cache = CacheValue };
        return config;
    }

    /// <summary>Schema name captured by <c>withResponseSchema</c>; <c>null</c> when unset.</summary>
    internal string? ResponseSchemaName { get; private set; }

    /// <summary>Schema document captured by <c>withResponseSchema</c>, serialized by the adapter.</summary>
    internal JsValue? ResponseSchemaValue { get; private set; }

    /// <summary>Whether the captured schema is strict. Defaults to true.</summary>
    internal bool ResponseSchemaStrict { get; private set; } = true;
    internal bool AllowDelegationFlag { get; private set; }
    internal int MaxIterationsValue { get; private set; } = Orkeon.Domain.Constants.Agent.AgentDefaults.MaxIterations;
    /// <summary>The <c>.maxRpm(n)</c> received — YAML parity <c>maxRpm:</c> (GAP-38); null sets no limit of its own.</summary>
    internal int? MaxRpmValue { get; private set; }
    /// <summary>The <c>.maxExecutionTime(seconds)</c> received; null sets no limit of its own.</summary>
    internal double? MaxExecutionTimeSeconds { get; private set; }
    /// <summary>The validated limit, once <see cref="build"/> accepted it.</summary>
    internal TimeSpan? MaxExecutionTimeValue { get; private set; }
    internal bool VerboseFlag { get; private set; }
    /// <summary>The <c>.workingRoot(path)</c> received — YAML parity <c>working_root:</c> (RT-06); null leaves the run unrooted.</summary>
    internal string? WorkingRootValue { get; private set; }
    /// <summary>The <c>.filesystem([...])</c> received — YAML parity <c>filesystem:</c> (#349); empty leaves the agent the run's mounts.</summary>
    internal IReadOnlyList<Orkeon.Domain.FileSystem.FileSystemScopeEntry> FileSystemValue { get; private set; } = [];
    /// <summary>The <c>.announceMounts(value)</c> received — YAML parity <c>announce_mounts:</c> (#348).</summary>
    internal bool AnnounceMountsValue { get; private set; } = true;
    internal int ConcurrencyValue { get; private set; } = 1;
    /// <summary>Whether <c>.readOnly()</c> was declared (#500).</summary>
    internal bool IsReadOnly { get; private set; }
    internal JsValue? StateFactory { get; private set; }
    internal JsValue? BodyFunction { get; private set; }
    internal JsValue? OnErrorHandler { get; private set; }
    internal JsValue? OnAgentStartHandler { get; private set; }
    internal JsValue? OnAgentStopHandler { get; private set; }

    /// <summary>Declared <c>onCommand</c> handlers — the seam through which an agent answers dispatched commands (design §8 item 9).</summary>
    internal List<AgentCommandHandler> OnCommandHandlers { get; } = new();

    public JsAgentBuilder name(string value) => Guarded(() => { AgentName = value; return this; });
    public JsAgentBuilder role(string value) => Guarded(() => { AgentRole = value; return this; });
    public JsAgentBuilder goal(string value) => Guarded(() => { AgentGoal = value; return this; });
    public JsAgentBuilder backstory(string value) => Guarded(() => { AgentBackstoryText = value; return this; });

    /// <summary>
    /// Registers built-in tool names to resolve via <c>IToolRegistry</c> at runtime —
    /// exact mirror of YAML's <c>tools: [...]</c> on an agent definition. Accepts a
    /// single string, a JS array of strings, or a comma-separated list (rejected: tool
    /// instances belong to <see cref="withAutonomousTool"/>).
    /// </summary>
    public JsAgentBuilder tools(JsValue names) => Guarded(() =>
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.IsString())
        {
            AddBuiltInToolName(names.AsString());
            return this;
        }
        if (names is Jint.Native.Array.ArrayInstance arr)
        {
            AddBuiltInToolNames(arr);
            return this;
        }
        throw new InvalidScriptException(
            ".tools(...) expects a string or a string[] (built-in tool names).");
    });

    private void AddBuiltInToolName(string name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            BuiltInToolNames.Add(name);
    }

    private void AddBuiltInToolNames(Jint.Native.Array.ArrayInstance arr)
    {
        var len = (uint)Jint.Runtime.TypeConverter.ToInteger(arr.Get("length"));
        for (uint i = 0; i < len; i++)
        {
            var entry = arr.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!entry.IsString())
            {
                throw new InvalidScriptException(
                    ".tools(...) entries must be strings (built-in tool names). " +
                    "Use .withAutonomousTool(toolBuilder()…build()) for in-script tool instances.");
            }
            AddBuiltInToolName(entry.AsString());
        }
    }

    // Tool INSTANCES only. A name belongs to `.tools([...])`; a plain object was stored here
    // and then read by nothing — the declarative adapter took names and JsTool instances, so
    // `{ name: "t" }` vanished without a word (GAP-12).
    public JsAgentBuilder withAutonomousTool(JsValue tool) => Guarded(() =>
    {
        AutonomousTools.Add(RequireTool(tool, ".withAutonomousTool(tool)"));
        return this;
    });

    public JsAgentBuilder withAutonomousTools(JsValue tools) => Guarded(() =>
    {
        if (tools is not Jint.Native.Array.ArrayInstance arr)
            throw new InvalidScriptException(".withAutonomousTools(tools) expects an array of toolBuilder()…build() values.");
        var len = (uint)Jint.Runtime.TypeConverter.ToInteger(arr.Get("length"));
        for (uint i = 0; i < len; i++)
            AutonomousTools.Add(RequireTool(arr.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture)), ".withAutonomousTools(tools)"));
        return this;
    });

    private static Orkeon.Scripting.Runtime.JsTool RequireTool(JsValue? value, string where)
        => value?.ToObject() as Orkeon.Scripting.Runtime.JsTool
           ?? throw new InvalidScriptException(
               $"{where} takes what toolBuilder()…build() returns. Built-in tools are named with .tools([...]).");

    /// <summary>
    /// The model settings of this agent: an <c>LlmConfig</c> from <c>llm.default_</c>,
    /// <c>llm.model(...)</c> or <c>.with(...)</c> on either. Anything else — a model name, a
    /// <c>{ provider, model }</c> literal — is refused here: the runtime used to drop it without
    /// a word, and the agent ran on the host's model while the script said otherwise (GAP-12).
    /// </summary>
    public JsAgentBuilder llm(JsValue config) => Guarded(() =>
    {
        if (config?.ToObject() is not Orkeon.Scripting.Runtime.JsLlmConfig resolved)
        {
            throw new InvalidScriptException(
                $".llm(...) takes an LlmConfig, not {DescribeLlmArgument(config)}. The provider is the host's; set the model with " +
                "llm.default_.with({ model: \"...\" }) or llm.model(\"...\").");
        }
        LlmConfig = resolved;
        return this;
    });

    /// <summary>What <c>.llm(...)</c> was given instead of an LlmConfig, for the refusal.</summary>
    private static string DescribeLlmArgument(JsValue? config)
    {
        if (config is null || config.IsUndefined())
            return "undefined";
        if (config.IsString())
            return $"the string \"{config.AsString()}\"";
        if (config.IsNull())
            return "null";
        return "a plain object";
    }
    public JsAgentBuilder withResponseFormat(string type) => Guarded(() =>
    {
        if (string.IsNullOrWhiteSpace(type))
            throw new InvalidScriptException(".withResponseFormat(type) requires a non-empty string.");
        ResponseFormatValue = type;
        return this;
    });

    /// <summary>
    /// Constrains this agent's output to a JSON Schema, on the providers whose API validates
    /// one server-side. Implies <c>response_format: json_schema</c>, so calling
    /// <c>withResponseFormat</c> as well is unnecessary.
    /// </summary>
    /// <param name="name">Schema name, required by the OpenAI dialect.</param>
    /// <param name="schema">The JSON Schema, as an object literal or a JSON string.</param>
    /// <param name="strict">Whether the provider must reject any deviation. Defaults to true.</param>
    public JsAgentBuilder withResponseSchema(string name, JsValue schema, JsValue? strict = null) => Guarded(() =>
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidScriptException(".withResponseSchema(name, schema) requires a non-empty name.");
        if (schema is null || schema.IsUndefined() || schema.IsNull())
            throw new InvalidScriptException(".withResponseSchema(name, schema) requires a schema object or JSON string.");

        ResponseSchemaName = name;
        ResponseSchemaValue = schema;
        ResponseSchemaStrict = strict is null || strict.IsUndefined() || strict.IsNull() || strict.AsBoolean();
        return this;
    });

    /// <summary>
    /// Turns the provider's thinking on at <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>
    /// effort. A provider whose field does not know the level sends the nearest it knows, and warns. <c>"auto"</c>
    /// (#439) leaves the level to System One, picked at each task's start among the host's levels.
    /// </summary>
    public JsAgentBuilder effort(string level) => Guarded(() =>
    {
        EffortValue = Orkeon.Scripting.Runtime.JsLlmConfig.RequireEffortOrAuto(level);
        return this;
    });

    /// <summary>
    /// YAML parity <c>cache:</c> (#254): asks the provider's prompt cache to keep the system prompt
    /// and/or the tool definitions, for <c>ttl</c> <c>5m</c> or <c>1h</c>. Only providers whose cache
    /// is explicit (Anthropic) need it; the others cache by their own rules. Anything else is refused.
    /// </summary>
    public JsAgentBuilder cache(JsValue options) => Guarded(() =>
    {
        CacheValue = Orkeon.Scripting.Runtime.JsLlmConfig.CacheFrom(options, ".cache(...)");
        return this;
    });
    public JsAgentBuilder allowDelegation(bool value) => Guarded(() => { AllowDelegationFlag = value; return this; });
    public JsAgentBuilder maxIterations(int value) => Guarded(() => { MaxIterationsValue = value; return this; });

    /// <summary>
    /// YAML parity <c>maxRpm:</c> (GAP-38): the model requests this agent may make per minute on the
    /// declarative shape — each of its turns; the request of too many waits its turn. Left out, no
    /// limit of its own. Zero or less is refused at <see cref="build"/>.
    /// </summary>
    public JsAgentBuilder maxRpm(int value) => Guarded(() => { MaxRpmValue = value; return this; });

    /// <summary>
    /// YAML parity <c>maxExecutionTime:</c> (CH-02): the seconds this agent may spend on a task of the
    /// declarative shape. Left out, no limit of its own. Zero, negative, decimal or above the ceiling
    /// is refused at <see cref="build"/>.
    /// </summary>
    public JsAgentBuilder maxExecutionTime(double seconds) => Guarded(() => { MaxExecutionTimeSeconds = seconds; return this; });
    public JsAgentBuilder verbose() => Guarded(() => { VerboseFlag = true; return this; });
    public JsAgentBuilder verbose(bool value) => Guarded(() => { VerboseFlag = value; return this; });

    /// <summary>
    /// YAML parity <c>working_root:</c> (RT-06): the virtual directory the agent's file and shell tools
    /// stay inside. An absolute VFS path under a mount, with no <c>..</c>; one that is not is refused
    /// when the agent's run starts, never at build. Left out, the run is unrooted.
    /// </summary>
    public JsAgentBuilder workingRoot(string path) => Guarded(() =>
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidScriptException(".workingRoot(path) requires a non-empty virtual path.");
        WorkingRootValue = path;
        return this;
    });

    /// <summary>
    /// YAML parity <c>filesystem:</c> (#349): the only virtual paths the agent's tools may touch, each a
    /// path string or <c>{ path, access }</c> with <c>access</c> one of <c>ro</c>, <c>rw</c>, <c>rwnd</c>. An
    /// entry narrows the mount that holds it, never widens it; a path under no mount, or an access the
    /// mount does not grant, refuses the agent's run when it starts. Left out, the run's mounts apply.
    /// </summary>
    public JsAgentBuilder filesystem(JsValue entries) => Guarded(() =>
    {
        if (entries is not JsArray array || array.Length == 0)
            throw new InvalidScriptException(".filesystem([...]) requires a non-empty array of paths or { path, access } objects.");
        var parsed = new List<Orkeon.Domain.FileSystem.FileSystemScopeEntry>();
        foreach (var item in array)
            parsed.Add(FileSystemEntry(item));
        FileSystemValue = parsed;
        return this;
    });

    private static Orkeon.Domain.FileSystem.FileSystemScopeEntry FileSystemEntry(JsValue item)
    {
        if (item.IsString())
            return string.IsNullOrWhiteSpace(item.AsString())
                ? throw new InvalidScriptException(".filesystem([...]): a path must not be empty.")
                : new(item.AsString());
        if (!item.IsObject() || item.IsArray())
            throw new InvalidScriptException($".filesystem([...]): an entry is a path or {{ path, access }}; got {item}.");
        var entry = item.AsObject();
        foreach (var key in entry.GetOwnPropertyKeys())
        {
            var name = key.ToString();
            if (name is not ("path" or "access"))
                throw new InvalidScriptException($".filesystem([...]): unknown key '{name}'. Valid keys: path, access.");
        }
        var path = entry.Get("path");
        if (!path.IsString() || string.IsNullOrWhiteSpace(path.AsString()))
            throw new InvalidScriptException(".filesystem([...]): an entry needs a non-empty path.");
        var access = entry.Get("access");
        if (access.IsUndefined() || access.IsNull())
            return new(path.AsString());
        if (!access.IsString())
            throw new InvalidScriptException($".filesystem([...]): access of '{path.AsString()}' must be ro, rw or rwnd.");
        try
        {
            return new(path.AsString(), Orkeon.Domain.FileSystem.FileSystemScopeEntry.ParseAccess(access.AsString()));
        }
        catch (FormatException ex)
        {
            throw new InvalidScriptException($".filesystem([...]): '{path.AsString()}': {ex.Message}");
        }
    }

    /// <summary>
    /// YAML parity <c>announce_mounts:</c> (#348): whether the declarative turns of this agent list its
    /// virtual paths in the system prompt, and whether a body's <c>ctx.fileSystem.prompt</c> holds that
    /// section (#378). On by default.
    /// </summary>
    public JsAgentBuilder announceMounts(bool value) => Guarded(() => { AnnounceMountsValue = value; return this; });
    /// <summary>
    /// Declares that the agent only reads (#500): every act of its runs is held to <c>plan</c> whatever
    /// mode it asks and denies a non-read call itself, its body's <c>ctx.tools.*</c> calls are refused
    /// unless the tool declares a read for the call, its run never starts or adds an agent that is not
    /// read-only, and <c>spawn_agent</c> of it declares a read, so an act in <c>plan</c> can spawn it.
    /// </summary>
    public JsAgentBuilder readOnly() => Guarded(() => { IsReadOnly = true; return this; });
    public JsAgentBuilder withState(JsValue factoryOrSeed) => Guarded(() => { StateFactory = factoryOrSeed; return this; });
    public JsAgentBuilder concurrency(int value) => Guarded(() => { ConcurrencyValue = value; return this; });
    public JsAgentBuilder body(JsValue fn) => Guarded(() => { BodyFunction = fn; return this; });
    public JsAgentBuilder onError(JsValue handler) => Guarded(() => { OnErrorHandler = handler; return this; });
    public JsAgentBuilder onAgentStart(JsValue handler) => Guarded(() => { OnAgentStartHandler = handler; return this; });
    public JsAgentBuilder onAgentStop(JsValue handler) => Guarded(() => { OnAgentStopHandler = handler; return this; });

    /// <summary>
    /// Declares that this agent answers dispatched commands (design §8 item 9). With one
    /// argument the handler answers any intent; with two, the first is the intent it answers.
    /// The handler receives the command envelope and returns the response payload (string) or
    /// <c>{ success?, payload, error? }</c>.
    /// </summary>
    public JsAgentBuilder onCommand(JsValue handler) => Guarded(() =>
    {
        RequireFunction(handler, ".onCommand(handler)");
        OnCommandHandlers.Add(new AgentCommandHandler(null, handler));
        return this;
    });

    public JsAgentBuilder onCommand(string intent, JsValue handler) => Guarded(() =>
    {
        if (string.IsNullOrWhiteSpace(intent))
            throw new InvalidScriptException(".onCommand(intent, handler) requires a non-empty intent.");
        RequireFunction(handler, ".onCommand(intent, handler)");
        OnCommandHandlers.Add(new AgentCommandHandler(intent, handler));
        return this;
    });

    private static void RequireFunction(JsValue handler, string where)
    {
        if (handler is null || handler.IsUndefined() || handler.IsNull() || handler is not Jint.Native.Function.Function)
            throw new InvalidScriptException($"{where} requires a function.");
    }

    private void ValidateMaxRpm()
    {
        if (MaxRpmValue is <= 0)
        {
            throw new InvalidScriptException(
                $"agentBuilder() '{AgentName}': .maxRpm({MaxRpmValue}) — the model requests the agent may make per minute " +
                "must be 1 or more. Leave .maxRpm(...) out for no limit of its own.");
        }
    }

    private void ValidateMaxExecutionTime()
    {
        if (MaxExecutionTimeSeconds is not { } seconds)
            return;
        var ceiling = Orkeon.Domain.Constants.Agent.AgentDefaults.MaxExecutionTimeCeiling.TotalSeconds;
        if (seconds <= 0 || seconds != Math.Floor(seconds) || seconds > ceiling)
        {
            throw new InvalidScriptException(
                $"agentBuilder() '{AgentName}': .maxExecutionTime({seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}) — " +
                $"the seconds the agent may spend on a task must be a whole number from 1 to {(long)ceiling}. " +
                "Leave .maxExecutionTime(...) out for no limit.");
        }
        MaxExecutionTimeValue = TimeSpan.FromSeconds(seconds);
    }

    public JsAgent build() => Guarded(() =>
    {
        if (string.IsNullOrWhiteSpace(AgentName))
            throw new InvalidScriptException("agentBuilder() requires .name(...).");
        if (string.IsNullOrWhiteSpace(AgentRole))
            throw new InvalidScriptException("agentBuilder() requires .role(...).");
        if (string.IsNullOrWhiteSpace(AgentGoal))
            throw new InvalidScriptException("agentBuilder() requires .goal(...).");
        if (MaxIterationsValue <= 0)
            throw new InvalidScriptException(".maxIterations must be positive.");
        ValidateMaxRpm();
        ValidateMaxExecutionTime();
        if (ConcurrencyValue <= 0)
            throw new InvalidScriptException(".concurrency must be positive.");
        if (ConcurrencyValue > 1)
            throw new InvalidScriptException(
                ".concurrency(1) is the only value accepted: an agent's concurrency is a mutex.");

        var domain = DomainAgent.Create(
            role: DomainAgentRole.From(AgentRole!),
            goal: DomainAgentGoal.From(AgentGoal!),
            backstory: string.IsNullOrWhiteSpace(AgentBackstoryText) ? null : DomainAgentBackstory.From(AgentBackstoryText!),
            allowDelegation: AllowDelegationFlag,
            maxIterations: MaxIterationsValue,
            maxRpm: MaxRpmValue,
            verbose: VerboseFlag);

        return new JsAgent(AgentName!, domain, this);
    });
}
#pragma warning restore CS1591
#pragma warning restore IDE1006
