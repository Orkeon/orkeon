using System.Text.Json;
using Jint;
using Jint.Native;
using Orkeon.Domain.Common;
using Orkeon.Domain.Configuration;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Task;
using Orkeon.Domain.Task.ValueObjects;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Exceptions;
using Orkeon.Scripting.Runtime;

namespace Orkeon.Scripting.Adapters;

/// <summary>
/// Converts a <see cref="JsCrew"/> (the value handed off via
/// <c>(globalThis as any).crew = crewBuilder()…build()</c> by a <c>.ork.ts</c> script)
/// into a <see cref="CrewConfiguration"/>, so the script-authored crew can be executed
/// through the same <c>ICrewOrchestrationService</c> pipeline as YAML crews — getting
/// deliverable resolvers, AutoSummaryWriter, per-task telemetry, and per-tool logging
/// for free.
/// </summary>
/// <remarks>
/// Before this adapter, the only way to execute a <c>.ork.ts</c> crew was
/// <see cref="ScriptHost.RunFromFileAsync"/> which invokes <c>JsCrew.RunAsync</c> — the
/// lean script-runtime path that does NOT honor task deliverables or AUTO_SUMMARY.md.
/// </remarks>
public static class JsCrewConfigurationAdapter
{
    /// <summary>
    /// Converts <paramref name="crew"/> into a <see cref="CrewConfiguration"/>.
    /// <see cref="JsAgent"/> identity is preserved by reference: every <c>JsAgent</c>
    /// in the crew gets a freshly minted <see cref="AgentId"/>; every <c>JsTask</c>
    /// gets a freshly minted <see cref="TaskId"/>. Cross-references (task agent
    /// assignment, task→task <c>withContext</c> chains, manager) are resolved through
    /// those reference maps, so the resulting DAG matches the script-side topology.
    /// </summary>
    public static CrewConfiguration ToConfiguration(JsCrew crew)
    {
        ArgumentNullException.ThrowIfNull(crew);

        var process = ParseProcessType(crew.Process);
        RefuseAsyncExecutionTheModeIgnores(process, crew);
        RefuseManagerTheModeHasNoneOf(process, crew);
        RefuseBudgetTheModeNeverSpends(process, crew);
        RefuseReadOnlyTheShapeCannotHold(crew);

        var agentMap = new Dictionary<JsAgent, AgentId>(ReferenceEqualityComparer.Instance);
        var agentConfigs = new List<AgentConfiguration>();
        foreach (var jsAgent in crew.agents)
        {
            var agentId = AgentId.Create();
            agentMap[jsAgent] = agentId;
            agentConfigs.Add(BuildAgentConfiguration(agentId, jsAgent));
        }

        // First pass: mint TaskIds so dependencies in the second pass can reference them.
        var jsTasks = crew.Tasks.OfType<JsTask>().ToList();
        var taskMap = new Dictionary<JsTask, TaskId>(ReferenceEqualityComparer.Instance);
        foreach (var jsTask in jsTasks)
            taskMap[jsTask] = TaskId.Create();

        RefuseReferencesOutsideTheCrew(crew, jsTasks, agentMap, taskMap);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (jsTasks.FirstOrDefault(t => !seen.Add(t.Key!)) is { } duplicate)
            throw new InvalidOperationException($"Task '{duplicate.name}' is declared twice: a task name is unique in a crew.");

        var decisions = new Dictionary<string, TaskDecision>(StringComparer.Ordinal);
        foreach (var jsTask in jsTasks.Where(t => t.DecisionSpec is not null))
            decisions[jsTask.name] = JsDecisionMapper.MapDecision(jsTask.name, jsTask.DecisionSpec!);

        var taskConfigs = new List<TaskConfiguration>();
        foreach (var jsTask in jsTasks)
            taskConfigs.Add(BuildTaskConfiguration(taskMap[jsTask], jsTask, agentMap, taskMap, jsTasks, decisions));

        var refusals = DecisionTaskRules.Check(process, new CrewConfiguration { Name = crew.name, Tasks = taskConfigs }.DecisionDeclarations());
        if (refusals.Count > 0)
            throw new InvalidOperationException("Invalid decision or when declaration: " + string.Join(" ", refusals));

        AgentId? managerId = null;
        if (crew.Manager is { } mgr)
        {
            // The manager joins its crew at build — unless it already belongs to another one. Kept,
            // a manager outside the crew was erased here without a word (GAP-33).
            if (!agentMap.TryGetValue(mgr, out var mid))
            {
                throw new InvalidOperationException(
                    $".manager({mgr.name}) names an agent that is not in crew '{crew.name}': an agent belongs to one crew, " +
                    "and this one is held by another crew or was removed from this one. " +
                    $"Its agents: {Names(crew.agents.Select(a => a.name))}. A crew's manager is one of its own agents.");
            }

            managerId = mid;
        }

        var configuration = new CrewConfiguration
        {
            Name = crew.name,
            Goal = ResolveCrewGoal(crew),
            Process = process,
            Verbose = crew.Verbose,
            Memory = crew.Memory,
            Planning = crew.Planning,
            MaxRpm = crew.MaxRpm,
            // The budget bounds an autonomous run (#218); any other process refused it above.
            Budget = JsBudgetBridge.ToCrewBudget(crew.Budget),
            ManagerAgentId = managerId,
            Agents = agentConfigs,
            Tasks = taskConfigs,
            DecisionMode = crew.DecisionMode,
        };

        // The rules of the crew's decision.mode a loader can check (#429): the host's decision profiles are
        // checked by the crew factory.
        var modeFindings = DecisionTaskRules.CheckMode(
            configuration.DecisionMode,
            process,
            configuration.DecisionDeclarations(),
            configuration.SystemOneUses(),
            crew.agents.Select(a => a.name).ToList());
        if (modeFindings.Refusals.Count > 0)
            throw new InvalidOperationException(DecisionTaskRules.ModeRefusal(modeFindings.Refusals));
        return configuration;
    }

    private static AgentConfiguration BuildAgentConfiguration(AgentId id, JsAgent jsAgent)
    {
        var builder = jsAgent.Builder;
        var llmConfig = ExtractLlmConfig(builder.LlmConfig);

        // Merge agentBuilder().withResponseFormat("json_object") / .withResponseSchema(...)
        // onto the LlmConfig. Seed an empty LlmConfig if the script didn't call .llm({...})
        // — otherwise the constraint gets dropped silently.
        if (!string.IsNullOrWhiteSpace(builder.ResponseFormatValue) || builder.ResponseSchemaValue is not null)
        {
            // On the default profile's own model: the framework default model would pin a
            // vendor's model name on whatever provider the host runs (GAP-17).
            llmConfig ??= LlmConfig.OnProfile();
            llmConfig = llmConfig with
            {
                ResponseFormat = BuildResponseFormat(
                    builder.ResponseFormatValue,
                    builder.ResponseSchemaName,
                    builder.ResponseSchemaValue,
                    builder.ResponseSchemaStrict),
            };
        }

        // agentBuilder().effort(...) and .cache({ ... }) win over the LlmConfig it was given (#254).
        llmConfig = builder.WithEffortAndCache(llmConfig);

        return new AgentConfiguration
        {
            Id = id,
            // The name every reference of the script uses: a decision task's without.agent names it (#430).
            Key = jsAgent.name,
            Role = builder.AgentRole ?? jsAgent.name,
            Goal = builder.AgentGoal ?? string.Empty,
            Backstory = builder.AgentBackstoryText ?? string.Empty,
            // .tools(["file_read", ...]) is the canonical YAML-parity surface —
            // names resolve through IToolRegistry at runtime. .withAutonomousTool(...)
            // takes tool INSTANCES only, and they contribute their names too: the loader hands
            // the instances to the crew factory with the configuration
            // (WithScriptTools), so the names resolve like any built-in (EX-01).
            Tools = CollectAgentToolNames(builder),
            AllowDelegation = builder.AllowDelegationFlag,
            MaxIterations = builder.MaxIterationsValue,
            MaxRpm = builder.MaxRpmValue,
            MaxExecutionTime = builder.MaxExecutionTimeValue,
            Verbose = builder.VerboseFlag,
            LlmConfig = llmConfig,
            // RT-06: checked against the mounts when the agent's task starts (AgentExecutionService).
            WorkingRoot = builder.WorkingRootValue,
            // #349: resolved against the mounts when the agent's task starts, as the root is.
            FileSystem = builder.FileSystemValue,
            AnnounceMounts = builder.AnnounceMountsValue,
        };
    }

    private static TaskCondition? BuildCondition(JsTask jsTask, Dictionary<string, TaskDecision> decisions)
    {
        if (jsTask.WhenTask is not { } whenTask)
            return null;

        if (!decisions.TryGetValue(whenTask, out var target))
            throw new InvalidOperationException($"Task '{jsTask.name}' when: '{whenTask}' is not a decision task of the crew.");
        return JsDecisionMapper.MapCondition(jsTask.name, whenTask, jsTask.WhenSpec!, target);
    }

    /// <summary>The context tasks, then the decision task and the tasks the decision reads its state from: they run before this task.</summary>
    private static List<TaskId> BuildDependencies(
        JsTask jsTask,
        Dictionary<JsTask, TaskId> taskMap,
        IReadOnlyList<JsTask> jsTasks,
        TaskCondition? condition,
        IEnumerable<string> stateFrom)
    {
        var deps = new List<TaskId>();
        foreach (var ctxTask in jsTask.Context)
        {
            if (taskMap.TryGetValue(ctxTask, out var depId))
                deps.Add(depId);
        }

        var needed = (condition is null ? [] : new[] { condition.DecisionTask }).Concat(stateFrom);
        foreach (var other in needed.SelectMany(n => jsTasks.Where(t => t.Key == n)))
        {
            if (taskMap.TryGetValue(other, out var neededId) && !deps.Contains(neededId))
                deps.Add(neededId);
        }

        return deps;
    }

    private static TaskConfiguration BuildTaskConfiguration(
        TaskId id,
        JsTask jsTask,
        Dictionary<JsAgent, AgentId> agentMap,
        Dictionary<JsTask, TaskId> taskMap,
        IReadOnlyList<JsTask> jsTasks,
        Dictionary<string, TaskDecision> decisions)
    {
        AgentId? assigned = null;
        if (jsTask.AssignedAgent is { } a && agentMap.TryGetValue(a, out var aid))
            assigned = aid;

        var condition = BuildCondition(jsTask, decisions);

        // The state a decision reads names tasks of the crew, as the YAML loader holds it to.
        var stateFrom = decisions.TryGetValue(jsTask.name, out var own) && jsTask.DecisionSpec is not null ? own.StateFrom : [];
        if (stateFrom.FirstOrDefault(name => jsTasks.All(t => t.Key != name)) is { } unknown)
            throw new InvalidOperationException($"Task '{jsTask.name}' decision.state names '{unknown}', which is no task of the crew.");

        var deps = BuildDependencies(jsTask, taskMap, jsTasks, condition, stateFrom);

        return new TaskConfiguration
        {
            Id = id,
            Key = jsTask.Key,
            Decision = jsTask.DecisionSpec is null ? null : decisions[jsTask.name],
            Condition = condition,
            Description = jsTask.description,
            ExpectedOutput = jsTask.expectedOutput,
            AssignedAgentId = assigned,
            Dependencies = deps,
            // .deliverable({...}) is the YAML-parity surface — produces a full
            // TaskDeliverable contract (path + source + format + schema). When absent,
            // the .expect({...}) JSON-schema is captured in Context["expect_schema"]; the
            // hierarchical manager puts it in its prompt (the orchestrator does not validate
            // against it, matching the YAML "no deliverable block" behavior).
            Deliverable = MapDeliverable(jsTask.DeliverableSpec),
            Context = ExtractTaskContext(jsTask),
            LlmOverride = BuildTaskLlmOverride(jsTask),
            HumanInput = jsTask.HumanInputFlag,
            AsyncExecution = jsTask.AsyncExecutionFlag,
            Retry = jsTask.RetryPolicy,
            Tools = CollectToolNames(jsTask.Tools, seed: null),
        };
    }

    /// <summary>
    /// Materialises <c>taskBuilder().withResponseFormat(...)</c> / <c>.withResponseSchema(...)</c>
    /// <c>.withProfile(name)</c> (GAP-19) and <c>.withEffort(level)</c> (#439) into a <see cref="LlmConfigOverride"/> — the
    /// <c>llm_override</c> a YAML task writes. Returns <c>null</c> when the task sets neither (a
    /// format of <c>"text"</c> is the provider default, and sets nothing).
    /// </summary>
    private static LlmConfigOverride? BuildTaskLlmOverride(JsTask jsTask)
    {
        var format = BuildResponseFormat(
            jsTask.ResponseFormatValue,
            jsTask.ResponseSchemaName,
            jsTask.ResponseSchema,
            jsTask.ResponseSchemaStrict);

        if (format is null && jsTask.ProfileValue is null && jsTask.EffortValue is null)
            return null;

        return new LlmConfigOverride
        {
            ResponseFormat = format,
            Profile = jsTask.ProfileValue,
            // .withEffort(level | 'auto') (#439): the task's own thinking, as a YAML llm_override writes it.
            Thinking = jsTask.EffortValue is null ? null : Orkeon.Scripting.Runtime.JsLlmConfig.ThinkingAt(jsTask.EffortValue),
        };
    }

    /// <summary>
    /// Builds the domain response-format constraint from the two DSL entry points. A schema
    /// implies <c>json_schema</c>, so a script only needs <c>withResponseSchema</c>; an
    /// explicit <c>"text"</c> clears the constraint back to the provider default.
    /// </summary>
    private static LlmResponseFormat? BuildResponseFormat(
        string? type, string? schemaName, JsValue? schema, bool strict)
    {
        var schemaJson = schema is null ? null : SerializeJsValueToJson(schema);
        if (!string.IsNullOrWhiteSpace(schemaJson))
        {
            return LlmResponseFormat.JsonSchema(
                string.IsNullOrWhiteSpace(schemaName) ? "response" : schemaName!, schemaJson!, strict);
        }

        if (string.IsNullOrWhiteSpace(type)) return null;
        if (string.Equals(type, "text", StringComparison.OrdinalIgnoreCase)) return null;
        return new LlmResponseFormat { Type = type! };
    }

    private static Dictionary<string, object> ExtractTaskContext(JsTask jsTask)
    {
        var ctx = new Dictionary<string, object>();
        // .expect() only flows to Context when no .deliverable() block consumed it.
        if (jsTask.DeliverableSpec is not null) return ctx;
        if (jsTask.ExpectSchema is null || jsTask.ExpectSchema.IsUndefined() || jsTask.ExpectSchema.IsNull())
            return ctx;

        var schemaJson = SerializeJsValueToJson(jsTask.ExpectSchema);
        if (!string.IsNullOrWhiteSpace(schemaJson))
            ctx["expect_schema"] = schemaJson;
        return ctx;
    }

    private static TaskDeliverable? MapDeliverable(JsValue? spec)
    {
        if (spec is null || spec.IsUndefined() || spec.IsNull() || !spec.IsObject())
            return null;

        var pathRaw = spec.Get("path");
        if (!pathRaw.IsString() || string.IsNullOrWhiteSpace(pathRaw.AsString()))
            // YAML-parity: an empty/missing path means "no deliverable block".
            return null;

        var sourceRaw = spec.Get("source");
        var source = ParseDeliverableSource(sourceRaw.IsString() ? sourceRaw.AsString() : null);

        var formatRaw = spec.Get("format");
        var format = formatRaw.IsString() && !string.IsNullOrWhiteSpace(formatRaw.AsString())
            ? formatRaw.AsString() : "markdown";

        var sanitizeRaw = spec.Get("sanitize");
        var sanitize = !sanitizeRaw.IsBoolean() || sanitizeRaw.AsBoolean();

        var schemaPathRaw = spec.Get("schemaPath");
        var schemaPath = schemaPathRaw.IsString() ? schemaPathRaw.AsString() : null;

        // schema (inline object) wins over schemaInline (pre-stringified).
        string? schemaInline = null;
        var schemaObj = spec.Get("schema");
        if (!schemaObj.IsUndefined() && !schemaObj.IsNull())
            schemaInline = SerializeJsValueToJson(schemaObj);
        if (string.IsNullOrWhiteSpace(schemaInline))
        {
            var schemaInlineRaw = spec.Get("schemaInline");
            if (schemaInlineRaw.IsString())
                schemaInline = schemaInlineRaw.AsString();
        }

        var deliverable = new TaskDeliverable
        {
            Path = pathRaw.AsString(),
            Source = source,
            Format = format,
            Sanitize = sanitize,
            SchemaPath = schemaPath,
            SchemaInline = schemaInline,
        };
        deliverable.Validate();
        return deliverable;
    }

    private static DeliverableSource ParseDeliverableSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DeliverableSource.ToolCall;
#pragma warning disable CA1308 // normalized key for a switch; lowercase is the required form, not a comparison normalization
        return raw.Trim().ToLowerInvariant() switch
        {
            "none" => DeliverableSource.None,
            "tool_call" or "toolcall" => DeliverableSource.ToolCall,
            "final_message" or "finalmessage" => DeliverableSource.FinalMessage,
            "structured_output" or "structuredoutput" => DeliverableSource.StructuredOutput,
            _ => throw new InvalidOperationException(
                $"Unknown deliverable source '{raw}'. Expected: final_message, structured_output, tool_call, none."),
        };
#pragma warning restore CA1308
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Best-effort schema flattening: the JSON schema is optional for the orchestrator, so any failure of Jint's ToObject() or JsonSerializer.Serialize is swallowed and the schema is dropped (null) rather than aborting crew configuration.")]
    private static string? SerializeJsValueToJson(JsValue value)
    {
        try
        {
            var clr = value.ToObject();
            return JsonSerializer.Serialize(clr);
        }
        catch (Exception)
        {
            // The schema isn't required for the orchestrator to run; drop it silently
            // when it can't be flattened to JSON (rare — Jint's ToObject() handles
            // plain object trees natively).
            return null;
        }
    }

    // `.llm(...)` refuses anything but a JsLlmConfig at the call (JsAgentBuilder.llm), so there is
    // nothing left to drop here: a string or a plain object used to reach this method and come
    // out as null, the agent running on the host's model while the script named another (GAP-12).
    private static LlmConfig? ExtractLlmConfig(JsLlmConfig? jsLlm)
    {
        if (jsLlm is null)
            return null;

        return jsLlm.Domain with
        {
            // JsLlmConfig stores temperature/maxTokens overrides separately from Domain
            // (Domain.Create only takes a model name). Apply the overrides here so the
            // orchestrator sees the values the script set.
            Temperature = jsLlm.temperature ?? jsLlm.Domain.Temperature,
            MaxTokens = jsLlm.maxTokens ?? jsLlm.Domain.MaxTokens,
        };
    }

    private static IReadOnlyList<string> CollectAgentToolNames(JsAgentBuilder builder)
    {
        var names = new List<string>();
        // 1. Canonical YAML-parity surface — agentBuilder().tools(["file_read", ...]).
        foreach (var name in builder.BuiltInToolNames)
        {
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name);
        }

        // 2. The JsTool instances of .withAutonomousTool* contribute their names — the
        //    instances themselves travel with the configuration (WithScriptTools).
        foreach (var toolName in builder.AutonomousTools.Select(tool => tool.Name))
        {
            if (!names.Contains(toolName, StringComparer.Ordinal))
                names.Add(toolName);
        }
        return names.Count > 0 ? names : Array.Empty<string>();
    }

    private static IReadOnlyList<string> CollectToolNames(IReadOnlyList<JsValue> values, List<string>? seed)
    {
        var names = seed ?? new List<string>();
        foreach (var tool in values)
        {
            if (tool is null || tool.IsUndefined() || tool.IsNull()) continue;
            string? name = null;
            if (tool.IsString()) name = tool.AsString();
            else if (tool.ToObject() is JsTool jsTool) name = jsTool.Name;
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name!, StringComparer.Ordinal))
                names.Add(name!);
        }
        return names.Count > 0 ? names : Array.Empty<string>();
    }

    /// <summary>
    /// Every <c>toolBuilder()</c> instance the crew references — through
    /// <c>agentBuilder().withAutonomousTool(...)</c> or <c>taskBuilder().tools([...])</c> —
    /// deduplicated by reference. The loader hands them to
    /// <c>ICrewFactory.CreateFromConfigAsync</c> with the configuration, so the names emitted by
    /// <see cref="ToConfiguration"/> resolve under strict tool resolution exactly like built-ins
    /// (EX-01), for this crew alone: the host's <c>IToolRegistry</c> never holds them.
    /// </summary>
    public static IReadOnlyList<JsTool> CollectScriptTools(JsCrew crew)
    {
        ArgumentNullException.ThrowIfNull(crew);
        var tools = new List<JsTool>();

        void AddValue(JsValue? value)
        {
            if (value is null || value.IsUndefined() || value.IsNull()) return;
            if (value.ToObject() is JsTool tool && !tools.Any(t => ReferenceEquals(t, tool)))
                tools.Add(tool);
        }

        foreach (var agent in crew.agents)
            foreach (var tool in agent.Builder.AutonomousTools)
                if (!tools.Any(t => ReferenceEquals(t, tool)))
                    tools.Add(tool);

        foreach (var jsTask in crew.Tasks.OfType<JsTask>())
            foreach (var raw in jsTask.Tools)
                AddValue(raw);

        return tools;
    }

    /// <summary>The configuration carrying <paramref name="scriptTools"/>, the tools its names resolve to first.</summary>
    internal static CrewConfiguration WithScriptTools(CrewConfiguration configuration, IReadOnlyList<JsTool> scriptTools) =>
        configuration with { ScriptTools = scriptTools };

    /// <summary>
    /// Lists, one actionable sentence each, the script-side declarations this adapter
    /// cannot carry — so the caller warns instead of dropping them in silence.
    /// </summary>
    /// <remarks>
    /// The declarative shape and the procedural shape are two engines, and each honours
    /// what the other ignores. Every member below is read by <c>JsCrew.RunAsync</c> and by
    /// nothing on this path: a script that declares one gets no error, no output, and no
    /// clue — <c>.body()</c> in particular is the whole point of an agent on the procedural
    /// shape and is simply never invoked here.
    ///
    /// <c>.concurrency(n &gt; 1)</c> is deliberately absent: <c>JsAgentBuilder.build()</c>
    /// already throws on it, so no crew reaching this method can carry one. Listing it
    /// would be a warning for a state that cannot exist.
    /// </remarks>
    public static IReadOnlyList<string> CollectIgnoredFeatures(JsCrew crew)
    {
        ArgumentNullException.ThrowIfNull(crew);
        var ignored = new List<string>();

        if (IsSet(crew._onCrewStart) || IsSet(crew._onCrewComplete) || IsSet(crew._onCrewError))
        {
            ignored.Add(
                "crewBuilder().onCrewStart/onCrewComplete/onCrewError are ignored: crew hooks are "
                + "invoked by JsCrew.RunAsync, which this path does not use.");
        }

        foreach (var agent in crew.agents)
        {
            var builder = agent.Builder;

            if (IsSet(builder.BodyFunction))
            {
                ignored.Add(
                    $"agent '{agent.name}': .body() is NEVER invoked here — the task descriptions "
                    + "drive the run, not the body. Either move the body's work into a task "
                    + "description, or drop the `globalThis.crew = crew` handoff and end the "
                    + "script with `await crew.run()` to get the procedural engine.");
            }

            if (IsSet(builder.StateFactory))
            {
                ignored.Add(
                    $"agent '{agent.name}': .withState(...) is ignored — ctx.state only exists "
                    + "inside .body(), which this path never calls.");
            }

            if (IsSet(builder.OnErrorHandler))
            {
                ignored.Add(
                    $"agent '{agent.name}': .onError(...) is ignored — error policy on this path "
                    + "is the crew's, not the script's.");
            }

            if (IsSet(builder.OnAgentStartHandler) || IsSet(builder.OnAgentStopHandler))
            {
                ignored.Add(
                    $"agent '{agent.name}': .onAgentStart/.onAgentStop are ignored during the run — a "
                    + "lifecycle hook fires when the script adds or removes the agent (onAgentStart ran once, "
                    + "at load), and this path adds or removes none.");
            }
        }

        return ignored;
    }

    /// <summary>A hook slot the script actually filled: null, JS null and undefined all mean "absent".</summary>
    private static bool IsSet(JsValue? value)
        => value is not null && !value.IsUndefined() && !value.IsNull();

    private static string ResolveCrewGoal(JsCrew crew)
    {
        // YamlCrewDefinitionLoader.Validate rejects empty Goal; synthesize one from the
        // crew name when the script didn't call .goal(...). Keeps the validator happy
        // without forcing every existing .ork.ts to declare a goal.
        if (!string.IsNullOrWhiteSpace(crew.Goal))
            return crew.Goal!;
        return $"Execute crew '{crew.name}'";
    }

    /// <summary>
    /// The YAML rule (GAP-22), in the script's own words: <c>taskBuilder().asyncExecution()</c> is
    /// honoured by <c>.process("sequential")</c> — the task runs alongside the tasks after it — and
    /// accepted by <c>.process("parallel")</c>, a wave running at once anyway. The four other modes
    /// order their tasks themselves, so the crew is refused, naming every task that asks for it:
    /// carried to them, the flag would be ignored in silence.
    /// </summary>
    private static void RefuseAsyncExecutionTheModeIgnores(ProcessType process, JsCrew crew)
    {
        if (process.AcceptsAsyncExecution)
            return;

        var asking = crew.Tasks.OfType<JsTask>().Where(t => t.AsyncExecutionFlag).Select(t => $"'{t.name}'").ToList();
        if (asking.Count == 0)
            return;

        throw new InvalidOperationException(
            (asking.Count == 1 ? $"Task {asking[0]} calls" : $"Tasks {string.Join(", ", asking)} call") +
            $" .asyncExecution(), which .process(\"{crew.Process}\") does not honour: that mode orders its tasks itself. " +
            "Remove .asyncExecution(), or use .process(\"sequential\") (an async task runs alongside the tasks after it) " +
            "or .process(\"parallel\") (the tasks whose context is ready already run at once).");
    }

    /// <summary>
    /// The YAML and C# rule (#218, GAP-33), in the script's own words: <c>crewBuilder().budget({...})</c>
    /// bounds a run of <c>.process("autonomous")</c> alone. On another process it would bound nothing, so
    /// the crew is refused rather than run with a budget that bounds nothing.
    /// </summary>
    private static void RefuseBudgetTheModeNeverSpends(ProcessType process, JsCrew crew)
    {
        if (crew.Budget.Count == 0 || process == ProcessType.Autonomous)
            return;

        throw new InvalidScriptException(
            $"Crew '{crew.name}': crewBuilder().budget({{...}}) - the {(string.IsNullOrWhiteSpace(crew.Process) ? "sequential" : crew.Process.Trim())} process spends no budget: its limits "
            + "would bound nothing. Remove .budget(...), or use .process(\"autonomous\") - its manager, the agents it "
            + "delegates to and the agents they spawn spend it together.");
    }

    /// <summary>
    /// #500: a safety declaration is never dropped. <c>agentBuilder().readOnly()</c> is held by the procedural
    /// runtime (its acts in <c>plan</c>, its body's tool calls and the agents it starts held to reads); the
    /// declarative shape runs the agent's tool calls in the crew's mode, through a gate a host may not have,
    /// and exempts delegation from it, so it cannot hold the agent to reads: the crew is refused.
    /// </summary>
    private static void RefuseReadOnlyTheShapeCannotHold(JsCrew crew)
    {
        var readOnly = crew.agents.Where(a => a.Builder.IsReadOnly).Select(a => $"'{a.name}'").ToList();
        if (readOnly.Count == 0)
            return;

        throw new InvalidOperationException(
            (readOnly.Count == 1 ? $"Agent {readOnly[0]} declares" : $"Agents {string.Join(", ", readOnly)} declare")
            + " .readOnly(), which the declarative shape (`globalThis.crew = crew`, tasks driving the run) cannot hold: "
            + "its tool calls would run in the crew's mode and could write. Run the crew on the procedural shape "
            + "(.body() on each agent and `await crew.run()` at the end of the script), or drop .readOnly().");
    }

    /// <summary>
    /// The YAML rule (GAP-33), in the script's own words: <c>crewBuilder().manager(agent)</c> means
    /// something in <c>.process("hierarchical")</c> — the manager assigns each task and reviews its
    /// output — and <c>.process("consensual")</c> — it arbitrates the vote under the ManagerDecision
    /// fallback. The four other modes have none: carried to them, the agent ran tasks like any other.
    /// </summary>
    private static void RefuseManagerTheModeHasNoneOf(ProcessType process, JsCrew crew)
    {
        if (crew.Manager is null || process.AcceptsManagerAgent)
            return;

        throw new InvalidOperationException(
            $".manager({crew.Manager.name}) is set, but .process(\"{crew.Process}\") has no manager: the agent would only be one " +
            "more worker. Remove .manager(...), or use .process(\"hierarchical\") (the manager assigns each task and reviews " +
            "its output) or .process(\"consensual\") (it arbitrates the vote when it fails, under the host's " +
            "Orkeon:Consensus:FallbackStrategy: ManagerDecision)." +
            (process == ProcessType.Autonomous
                ? " An autonomous crew's manager is an LLM: the host's default profile."
                : string.Empty));
    }

    /// <summary>
    /// A task's <c>.agent(...)</c> and the tasks of its <c>.withContext(...)</c> must be in the crew
    /// (GAP-33, decision 6): erased, the task ran on another agent, or without waiting for — and
    /// reading — what it cited. Every faulty reference is named at once, with what the crew has.
    /// </summary>
    private static void RefuseReferencesOutsideTheCrew(
        JsCrew crew,
        IReadOnlyList<JsTask> tasks,
        Dictionary<JsAgent, AgentId> agentMap,
        Dictionary<JsTask, TaskId> taskMap)
    {
        var unknownAgents = new List<string>();
        var unknownContexts = new List<string>();
        foreach (var task in tasks)
        {
            if (task.AssignedAgent is { } agent && !agentMap.ContainsKey(agent))
                unknownAgents.Add($"task '{task.name}' calls .agent({agent.name}), an agent that is not in the crew");

            foreach (var context in task.Context.Where(context => !taskMap.ContainsKey(context)))
                unknownContexts.Add($"task '{task.name}' calls .withContext({context.name}), a task that is not in the crew");
        }

        if (unknownAgents.Count == 0 && unknownContexts.Count == 0)
            return;

        throw new InvalidOperationException(
            $"Crew '{crew.name}': {string.Join("; ", unknownAgents.Concat(unknownContexts))}." +
            (unknownAgents.Count > 0 ? $" Its agents: {Names(crew.agents.Select(a => a.name))} — add the agent with .withAgent(...)." : string.Empty) +
            (unknownContexts.Count > 0 ? $" Its tasks: {Names(tasks.Select(t => t.name))} — add the task with .withTask(...)." : string.Empty));
    }

    /// <summary>Names for a message, in the crew's order: <c>none</c> when there are none.</summary>
    private static string Names(IEnumerable<string> names)
    {
        var list = string.Join(", ", names);
        return list.Length == 0 ? "none" : list;
    }

    /// <summary>
    /// Absent means <see cref="ProcessType.Sequential"/>; anything the domain does not know is
    /// an error naming what it does. One list, in the value object — a second copy here is how
    /// a sixth mode gets added to the domain and silently ignored by a script.
    /// </summary>
    private static ProcessType ParseProcessType(string? processStr)
    {
        if (string.IsNullOrWhiteSpace(processStr))
            return ProcessType.Sequential;

        if (ProcessType.TryFrom(processStr.Trim(), out var process))
            return process!;

        throw new InvalidOperationException(
            $"Unknown crew process '{processStr}'. Expected one of: "
            + string.Join(", ", ProcessType.All.Select(p => p.Value)) + ".");
    }
}
