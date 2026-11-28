using System.Text.Json;
using Jint;
using Microsoft.Extensions.AI;
using Orkeon.Domain.Configuration;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Infrastructure.LLMs;
using Orkeon.Infrastructure.LLMs.Adapters;
using Orkeon.Infrastructure.LLMs.ToolCalling;
using Orkeon.Scripting.Adapters;
using Orkeon.Scripting.Runtime;
using Orkeon.Scripting.Tests.Doubles;

namespace Orkeon.Scripting.Tests.Adapters;

/// <summary>
/// Verifies that <see cref="JsCrewConfigurationAdapter"/> reproduces the topology
/// declared in a <c>.ork.ts</c>-style script: agents, tasks, dependencies,
/// assignments, LLM overrides, process type, and manager all survive the round-trip
/// to <c>CrewConfiguration</c> with stable shape that the YAML-side orchestrator can
/// consume.
/// </summary>
public sealed class JsCrewConfigurationAdapterTests
{
    private static readonly string[] ExpectedBuiltinTools = ["file_read", "count_pattern"];
    private static readonly string[] ExpectedSingleTool = ["web_scrape"];
    private static readonly string[] ExpectedTaskTools = ["json_tool", "script_tool"];

    private static Engine NewEngine() => new JsEngineFactory().Create();

    private static JsCrew BuildCrew(Engine engine, string script)
        => (JsCrew)engine.Evaluate(script).ToObject()!;

    [Fact]
    public void Adapt_simple_sequential_crew_preserves_agents_tasks_and_dag()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const planner = agentBuilder()
                .name("planner")
                .role("Planner")
                .goal("Draft a plan")
                .backstory("Strategic")
                .maxIterations(15)
                .verbose(true)
                .allowDelegation(false)
                .build();

            const writer = agentBuilder()
                .name("writer")
                .role("Writer")
                .goal("Write the doc")
                .build();

            const plan = taskBuilder()
                .name("plan")
                .agent(planner)
                .description("Plan the work")
                .expectedOutput("A plan")
                .build();

            const write = taskBuilder()
                .name("write")
                .agent(writer)
                .description("Write the doc")
                .expectedOutput("A doc")
                .withContext(plan)
                .build();

            crewBuilder()
                .name("two-step")
                .goal("Plan and write")
                .process("sequential")
                .verbose(true)
                .withAgent(planner)
                .withAgent(writer)
                .withTask(plan)
                .withTask(write)
                .build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.Equal("two-step", config.Name);
        Assert.Equal("Plan and write", config.Goal);
        Assert.Equal(ProcessType.Sequential, config.Process);
        Assert.True(config.Verbose);
        Assert.Null(config.ManagerAgentId);

        // Agents
        Assert.Equal(2, config.Agents.Count);
        var plannerCfg = config.Agents.Single(a => a.Role == "Planner");
        var writerCfg = config.Agents.Single(a => a.Role == "Writer");
        Assert.Equal("Draft a plan", plannerCfg.Goal);
        Assert.Equal("Strategic", plannerCfg.Backstory);
        Assert.Equal(15, plannerCfg.MaxIterations);
        Assert.True(plannerCfg.Verbose);
        Assert.False(plannerCfg.AllowDelegation);
        Assert.Equal("Write the doc", writerCfg.Goal);

        // Tasks
        Assert.Equal(2, config.Tasks.Count);
        var planCfg = config.Tasks.Single(t => t.Description == "Plan the work");
        var writeCfg = config.Tasks.Single(t => t.Description == "Write the doc");
        Assert.Equal(plannerCfg.Id, planCfg.AssignedAgentId);
        Assert.Equal(writerCfg.Id, writeCfg.AssignedAgentId);
        Assert.Equal("A plan", planCfg.ExpectedOutput);
        Assert.Equal("A doc", writeCfg.ExpectedOutput);

        // Dependency: `write` was wired with `.withContext(plan)`.
        Assert.Empty(planCfg.Dependencies);
        Assert.Single(writeCfg.Dependencies);
        Assert.Equal(planCfg.Id, writeCfg.Dependencies[0]);
    }

    [Fact]
    public void Adapt_hierarchical_crew_surfaces_manager_id()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const mgr = agentBuilder().name("mgr").role("Manager").goal("Coordinate").build();
            const w = agentBuilder().name("w").role("Worker").goal("Execute").build();
            const t = taskBuilder().name("t").agent(w).description("do it").expectedOutput("done").build();
            crewBuilder()
                .name("h")
                .process("hierarchical")
                .manager(mgr)
                .withAgent(w)
                .withTask(t)
                .build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.Equal(ProcessType.Hierarchical, config.Process);
        Assert.NotNull(config.ManagerAgentId);
        var managerCfg = config.Agents.Single(a => a.Role == "Manager");
        Assert.Equal(managerCfg.Id, config.ManagerAgentId);
    }

    [Fact]
    public void Adapt_carries_llm_overrides_from_with_into_LlmConfig()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const tunedLlm = llm.model("gpt-4o").with({
                temperature: 0.3,
                maxTokens: 5000,
            });
            const a = agentBuilder()
                .name("a")
                .role("R")
                .goal("G")
                .llm(tunedLlm)
                .build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var agent = Assert.Single(config.Agents);
        Assert.NotNull(agent.LlmConfig);
        Assert.Equal("gpt-4o", agent.LlmConfig!.Model);
        Assert.Equal(0.3, agent.LlmConfig.Temperature);
        Assert.Equal(5000, agent.LlmConfig.MaxTokens);
    }

    [Fact]
    public void Adapt_leaves_the_temperature_and_top_p_unset_on_llm_default_()
    {
        // GAP-36: llm.default_ sets no sampling — the profile's applies, else the model's own.
        // The domain's 0.7 and 1.0 used to fill the gap.
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").llm(llm.default_).build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var agent = Assert.Single(config.Agents);
        Assert.NotNull(agent.LlmConfig);
        Assert.Null(agent.LlmConfig!.Temperature);
        Assert.Null(agent.LlmConfig.TopP);
    }

    [Fact]
    public void Adapt_synthesizes_goal_when_script_did_not_call_goal()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("synth").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        // Validator rejects empty Goal; the adapter falls back to a name-derived synthesis
        // rather than forcing every script to declare one.
        Assert.False(string.IsNullOrWhiteSpace(config.Goal));
        Assert.Contains("synth", config.Goal);
    }

    [Fact]
    public void Adapt_expect_schema_is_captured_into_task_Context()
    {
        // The DSL's .expect({...}) supplies a JSON schema for downstream validation,
        // but TaskDeliverable.Validate() rejects a Path-less deliverable. Until the
        // DSL gains a proper .deliverable(...) builder we surface the schema as a
        // serialized string under TaskConfiguration.Context so it stays observable
        // (validator + tooling can read it) without tripping the deliverable contract.
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder()
                .name("t")
                .agent(a)
                .description("d")
                .expectedOutput("o")
                .expect({
                    type: "object",
                    required: ["status"],
                    properties: { status: { type: "string" } },
                })
                .build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var taskCfg = Assert.Single(config.Tasks);
        // No deliverable emitted (no Path → YAML-loader-equivalent behavior).
        Assert.Null(taskCfg.Deliverable);
        Assert.True(taskCfg.Context.TryGetValue("expect_schema", out var schemaRaw));
        var schema = Assert.IsType<string>(schemaRaw);
        Assert.Contains("status", schema);
    }

    [Fact]
    public void Adapt_tools_method_collects_builtin_names_into_AgentConfiguration_Tools()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder()
                .name("a")
                .role("R")
                .goal("G")
                .tools(["file_read", "count_pattern"])
                .build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var agent = Assert.Single(config.Agents);
        Assert.Equal(ExpectedBuiltinTools, agent.Tools);
    }

    [Fact]
    [Trait("BR", "RT-15")]
    public void ShouldCarryEffortToAgentConfig_WhenAgentBuilderEffortCalled()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").effort("high").build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var thinking = config.Agents[0].LlmConfig?.Thinking;
        Assert.NotNull(thinking);
        Assert.True(thinking!.Enabled);
        Assert.Equal("high", thinking.Effort);
    }

    [Fact]
    [Trait("BR", "RT-15")]
    public void ShouldRefuseEffort_WhenValueUnknown()
    {
        var engine = NewEngine();

        var ex = Assert.ThrowsAny<Exception>(() => BuildCrew(engine, """
            agentBuilder().name("a").role("R").goal("G").effort("extreme").build();
            """));

        Assert.Contains("low|medium|high|xhigh|max", ex.Message);
    }

    [Theory]
    [Trait("BR", "RT-15")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public void ShouldCarryEffortAboveHighToAgentConfig_WhenAgentBuilderEffortCalled(string level)
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, $$"""
            const a = agentBuilder().name("a").role("R").goal("G").effort("{{level}}").build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        var thinking = config.Agents[0].LlmConfig?.Thinking;
        Assert.NotNull(thinking);
        Assert.True(thinking!.Enabled);
        Assert.Equal(level, thinking.Effort);
    }

    private static CrewConfiguration CacheCrew(string cacheCall)
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, $$"""
            const a = agentBuilder().name("a").role("R").goal("G"){{cacheCall}}.build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);
        return JsCrewConfigurationAdapter.ToConfiguration(crew);
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public void ShouldCarryCacheToAgentConfig_WhenAgentBuilderCacheCalled()
    {
        var config = CacheCrew(""".cache({ systemPrompt: true, tools: true, ttl: "1h" })""");

        var cache = config.Agents[0].LlmConfig?.Cache;
        Assert.Equal(new LlmCacheConfig { CacheSystemPrompt = true, CacheTools = true, Ttl = "1h" }, cache);
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public void ShouldCarryCacheFromLlmWith_WhenAgentRunsOnIt()
    {
        var config = CacheCrew(""".llm(llm.default_.with({ cache: { systemPrompt: true } }))""");

        var cache = config.Agents[0].LlmConfig?.Cache;
        Assert.Equal(new LlmCacheConfig { CacheSystemPrompt = true }, cache);
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public void ShouldTurnInheritedCacheOff_WhenAgentBuilderCacheMarksNothing()
    {
        var config = CacheCrew(""".llm(llm.default_.with({ cache: { tools: true } })).cache({})""");

        Assert.Same(LlmCacheConfig.Off, config.Agents[0].LlmConfig?.Cache);
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public void ShouldCarryAnExplicitOff_WhenAgentBuilderCacheMarksNothingWithoutAnLlmConfig()
    {
        // Off reaches the agent's config so that it wins over the host default Llm:Cache.
        var config = CacheCrew(""".cache({})""");

        Assert.Same(LlmCacheConfig.Off, config.Agents[0].LlmConfig?.Cache);
    }

    [Theory]
    [Trait("BR", "CH-254")]
    [InlineData("""{ systemPrompt: true, ttl: "2h" }""", "5m or 1h")]
    [InlineData("""{ systemPrompt: true, ttl: 60 }""", "5m or 1h")]
    [InlineData("""{ system: true }""", "does not apply 'system'")]
    [InlineData("""{ tools: "yes" }""", "tools must be true or false")]
    [InlineData("""{ ttl: "1h" }""", "caches nothing on its own")]
    [InlineData("true", "an object")]
    public void ShouldRefuseCache_WhenOptionsInvalid(string options, string expected)
    {
        var engine = NewEngine();

        var ex = Assert.ThrowsAny<Exception>(() => BuildCrew(engine, $$"""
            agentBuilder().name("a").role("R").goal("G").cache({{options}}).build();
            """));

        Assert.Contains(".cache(...)", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public async Task ShouldSendCacheControlToAnthropic_WhenScriptAgentRequestsCache()
    {
        var config = CacheCrew(""".cache({ systemPrompt: true, tools: true, ttl: "1h" })""");
        var llm = config.Agents[0].LlmConfig! with
        {
            Model = "claude-sonnet-5",
            ApiKey = "sk-ant-test",
            SystemMessage = "You are a careful assistant.",
            Tools = [new ToolSchema("echo", "Echoes the text.", [])],
        };
        using var handler = new CapturingHttpMessageHandler(
            """{"content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var provider = new AnthropicLlmProvider(llm, new SingleHandlerHttpClientFactory(handler), new AnthropicToolCallingStrategy());
        using var adapter = new LlmProviderToChatClientAdapter(provider, llm);

        await adapter.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")], new ChatOptions(), TestContext.Current.CancellationToken);

        using var sent = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var system = sent.RootElement.GetProperty("system").EnumerateArray().Single();
        Assert.Equal("1h", system.GetProperty("cache_control").GetProperty("ttl").GetString());
        var lastTool = sent.RootElement.GetProperty("tools").EnumerateArray().Last();
        Assert.Equal("1h", lastTool.GetProperty("cache_control").GetProperty("ttl").GetString());
    }

    [Fact]
    public void Adapt_tools_single_string_overload_works()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").tools("web_scrape").build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);
        Assert.Equal(ExpectedSingleTool, config.Agents[0].Tools);
    }

    [Fact]
    public void Adapt_deliverable_block_produces_TaskDeliverable_with_inline_schema()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder()
                .name("t")
                .agent(a)
                .description("d")
                .expectedOutput("o")
                .deliverable({
                    path: "/output/report.json",
                    source: "structured_output",
                    format: "json",
                    sanitize: false,
                    schema: {
                        type: "object",
                        required: ["status"],
                        properties: { status: { type: "string" } },
                    },
                })
                .build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);
        var task = Assert.Single(config.Tasks);

        Assert.NotNull(task.Deliverable);
        Assert.Equal("/output/report.json", task.Deliverable!.Path);
        Assert.Equal(Domain.Task.ValueObjects.DeliverableSource.StructuredOutput, task.Deliverable.Source);
        Assert.Equal("json", task.Deliverable.Format);
        Assert.False(task.Deliverable.Sanitize);
        Assert.False(string.IsNullOrWhiteSpace(task.Deliverable.SchemaInline));
        Assert.Contains("status", task.Deliverable.SchemaInline!);
    }

    [Fact]
    public void Adapt_deliverable_block_supercedes_expect_schema_for_Context()
    {
        // When both .expect() and .deliverable() are present, the deliverable
        // owns the schema and Context stays clean (no expect_schema entry).
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder()
                .name("t")
                .agent(a)
                .description("d")
                .expectedOutput("o")
                .expect({ type: "object" })
                .deliverable({
                    path: "/output/r.md",
                    source: "final_message",
                })
                .build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);
        var task = Assert.Single(config.Tasks);

        Assert.NotNull(task.Deliverable);
        Assert.Equal("/output/r.md", task.Deliverable!.Path);
        Assert.False(task.Context.ContainsKey("expect_schema"));
    }

    [Fact]
    public void Adapt_deliverable_rejects_unknown_source_string()
    {
        var engine = NewEngine();
        // Build succeeds (script-side) — adapter rejects at materialisation time.
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder()
                .name("t")
                .agent(a)
                .description("d")
                .expectedOutput("o")
                .deliverable({ path: "/output/x", source: "telegraph" })
                .build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var ex = Assert.Throws<InvalidOperationException>(
            () => JsCrewConfigurationAdapter.ToConfiguration(crew));
        Assert.Contains("telegraph", ex.Message);
    }

    [Fact]
    public void Adapt_emits_fresh_AgentIds_and_TaskIds_per_call()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("R").goal("G").build();
            const t = taskBuilder().name("t").agent(a).description("d").expectedOutput("o").build();
            crewBuilder().name("c").withAgent(a).withTask(t).build();
            """);

        var c1 = JsCrewConfigurationAdapter.ToConfiguration(crew);
        var c2 = JsCrewConfigurationAdapter.ToConfiguration(crew);

        // The adapter is meant to be a pure transformation, so two invocations must produce
        // independent identifier sets (no shared state). This guards against accidental
        // reuse of AgentIds across orchestrator runs (which would collide in repositories).
        Assert.NotEqual(c1.Agents[0].Id, c2.Agents[0].Id);
        Assert.NotEqual(c1.Tasks[0].Id, c2.Tasks[0].Id);
    }

    [Fact]
    public void Adapt_passes_validation_from_YamlCrewDefinitionLoader_validator()
    {
        // The CrewFactory pipeline calls ICrewDefinitionLoader.Validate on whatever
        // CrewConfiguration the adapter produces (in the .ork.ts dispatch path the
        // YAML loader is the one registered in DI, so it gets to vet our output).
        // This test pins the shape we produce against that validator's expectations.
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const a = agentBuilder().name("a").role("Analyst").goal("Analyze").build();
            const t = taskBuilder().name("t").agent(a).description("Investigate").expectedOutput("Report").build();
            crewBuilder().name("validate-me").goal("Make sure validation passes").withAgent(a).withTask(t).build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.False(string.IsNullOrWhiteSpace(config.Name));
        Assert.False(string.IsNullOrWhiteSpace(config.Goal));
        Assert.NotEmpty(config.Agents);
        Assert.NotEmpty(config.Tasks);
        Assert.All(config.Agents, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.Role));
            Assert.False(string.IsNullOrWhiteSpace(a.Goal));
        });
        Assert.All(config.Tasks, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.False(string.IsNullOrWhiteSpace(t.ExpectedOutput));
            Assert.NotNull(t.AssignedAgentId);
            // Every dependency must reference a real task in the same configuration.
            foreach (var dep in t.Dependencies)
                Assert.Contains(config.Tasks, x => x.Id.Equals(dep));
        });
    }

    [Fact]
    public void Adapt_maps_memory_humanInput_asyncExecution_and_task_tools()
    {
        // The four YAML-parity gaps EX-01 closed, plus first-class script tools:
        // instance names reach the config, and CollectScriptTools hands the loader
        // the instances the crew factory resolves those names to.
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const indicator = toolBuilder()
                .name("script_tool")
                .description("Computes a number")
                .withSchema({ type: "object", properties: { n: { type: "number", description: "n" } }, required: ["n"] })
                .execute((input) => ({ doubled: input.n * 2 }))
                .build();

            const analyst = agentBuilder()
                .name("analyst").role("Analyst").goal("Analyze")
                .withAutonomousTool(indicator)
                .build();

            const work = taskBuilder()
                .name("work").agent(analyst)
                .description("Do the work").expectedOutput("A result")
                .humanInput(true)
                .asyncExecution(true)
                .tools(["json_tool", indicator])
                .build();

            crewBuilder()
                .name("gaps").goal("Close the gaps")
                .memory(true)
                .withAgent(analyst)
                .withTask(work)
                .build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.True(config.Memory);
        var task = Assert.Single(config.Tasks);
        Assert.True(task.HumanInput);
        Assert.True(task.AsyncExecution);
        Assert.Equal(ExpectedTaskTools, task.Tools);
        var agent = Assert.Single(config.Agents);
        Assert.Contains("script_tool", agent.Tools);

        var scriptTools = JsCrewConfigurationAdapter.CollectScriptTools(crew);
        var tool = Assert.Single(scriptTools);
        Assert.Equal("script_tool", tool.Name);
    }

    /// <summary>
    /// GAP-31: YAML parity <c>planning: true</c>. <c>crewBuilder()</c> had no planning switch and
    /// the adapter never filled <see cref="Orkeon.Domain.Configuration.CrewConfiguration.Planning"/>:
    /// a crew ported from YAML to <c>.ork.ts</c> lost its planning on the way.
    /// </summary>
    [Theory]
    [InlineData(".planning()", true)]
    [InlineData(".planning(true)", true)]
    [InlineData(".planning(false)", false)]
    [InlineData("", false)]
    public void Adapt_maps_planning_as_written_and_leaves_it_off_by_default(string call, bool expected)
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, $$"""
            const analyst = agentBuilder().name("analyst").role("Analyst").goal("Analyze").build();
            const work = taskBuilder().name("work").agent(analyst)
                .description("Do the work").expectedOutput("A result").build();

            crewBuilder()
                .name("planned").goal("Plan the work")
                {{call}}
                .withAgent(analyst)
                .withTask(work)
                .build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.Equal(expected, config.Planning);
    }

    [Fact]
    public void Ignored_features_are_empty_when_the_script_declares_only_what_this_path_honours()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const analyst = agentBuilder()
                .name("analyst")
                .role("Analyst")
                .goal("Analyse")
                .maxIterations(4)
                .build();

            const work = taskBuilder()
                .name("work")
                .agent(analyst)
                .description("Do the work")
                .expectedOutput("A result")
                .build();

            crewBuilder()
                .name("clean")
                .goal("Nothing is dropped")
                .process("sequential")
                .withAgent(analyst)
                .withTask(work)
                .build();
            """);

        Assert.Empty(JsCrewConfigurationAdapter.CollectIgnoredFeatures(crew));
    }

    [Fact]
    public void Ignored_features_name_every_declaration_this_path_drops()
    {
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const runner = agentBuilder()
                .name("runner")
                .role("Runner")
                .goal("Run a body that will never be invoked")
                .withState(() => ({ seen: 0 }))
                .body(async (ctx) => "never runs")
                .onError(() => "retry")
                .onAgentStart(() => {})
                .build();

            const work = taskBuilder()
                .name("work")
                .agent(runner)
                .description("Do the work")
                .expectedOutput("A result")
                .build();

            crewBuilder()
                .name("lossy")
                .goal("Declares both halves of the DSL")
                .process("sequential")
                .onCrewComplete(() => {})
                .withAgent(runner)
                .withTask(work)
                .build();
            """);

        var ignored = JsCrewConfigurationAdapter.CollectIgnoredFeatures(crew);

        // Each warning names the member AND, for an agent-scoped one, which agent -- a
        // warning that says "a body was dropped" in a six-agent crew is a second search.
        Assert.Contains(ignored, w => w.Contains(".body()", StringComparison.Ordinal)
            && w.Contains("'runner'", StringComparison.Ordinal));
        Assert.Contains(ignored, w => w.Contains(".withState(", StringComparison.Ordinal)
            && w.Contains("'runner'", StringComparison.Ordinal));
        Assert.Contains(ignored, w => w.Contains(".onError(", StringComparison.Ordinal)
            && w.Contains("'runner'", StringComparison.Ordinal));
        Assert.Contains(ignored, w => w.Contains(".onAgentStart", StringComparison.Ordinal)
            && w.Contains("'runner'", StringComparison.Ordinal));
        Assert.Contains(ignored, w => w.Contains("onCrewComplete", StringComparison.Ordinal));
    }

    [Fact]
    public void A_graph_crew_builds_without_the_method_that_used_to_be_required_to_discard_it()
    {
        // crewBuilder().graph(g) stored the graph in a private field read by nothing --
        // not JsCrewDefinition, not JsCrew, not this adapter -- while process("graph")
        // refused to build without it. The mode was gated behind a no-op.
        var engine = NewEngine();
        var crew = BuildCrew(engine, """
            const worker = agentBuilder()
                .name("worker")
                .role("Worker")
                .goal("Work")
                .build();

            const work = taskBuilder()
                .name("work")
                .agent(worker)
                .description("Do the work")
                .expectedOutput("A result")
                .build();

            crewBuilder()
                .name("graphed")
                .goal("Run on the graph strategy")
                .process("graph")
                .withAgent(worker)
                .withTask(work)
                .build();
            """);

        var config = JsCrewConfigurationAdapter.ToConfiguration(crew);

        Assert.Equal(ProcessType.Graph, config.Process);
        Assert.Empty(JsCrewConfigurationAdapter.CollectIgnoredFeatures(crew));
    }

    // #500: a safety declaration is never dropped. The declarative shape has no way to hold an agent to
    // reads (its tool calls run in the crew's mode, through a gate a host may not have), so it refuses one.
    [Fact]
    [Trait("BR", "ISSUE-500")]
    public void ShouldRefuseTheCrew_WhenAnAgentDeclaresReadOnlyOnTheDeclarativeShape()
    {
        var crew = BuildCrew(NewEngine(), """
            const explorer = agentBuilder().name("explorer").role("Explorer").goal("Survey").readOnly().build();
            const survey = taskBuilder().name("survey").agent(explorer)
                .description("Survey the code").expectedOutput("A survey").build();
            crewBuilder().name("c").goal("Survey").withAgent(explorer).withTask(survey).build();
            """);

        var error = Assert.Throws<InvalidOperationException>(() => JsCrewConfigurationAdapter.ToConfiguration(crew));

        Assert.Contains("'explorer'", error.Message, StringComparison.Ordinal);
        Assert.Contains(".readOnly()", error.Message, StringComparison.Ordinal);
        Assert.Contains("await crew.run()", error.Message, StringComparison.Ordinal);
    }
}
