using Orkeon.Infrastructure.Configuration;
using Orkeon.Infrastructure.Serialization;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Forge;
using Orkeon.Tests.Shared.Doubles;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// The compiler (SPEC-ORKEON-FORGE §8): one source of truth — the DTOs the loader reads and
/// the configuration the shared validator judges derive from the same compilation, so what
/// is written and what is validated cannot drift.
/// </summary>
public class ForgeBlueprintCompilerTests
{
    private static readonly string[] MailCatalogue = ["email_send", "email_parser", "file_read", "shell_command"];

    private static ForgeBlueprint Parse(string json)
    {
        Assert.True(ForgeBlueprint.TryParse(json, out var blueprint, out var errors, []), string.Join("; ", errors));
        return blueprint!;
    }

    [Fact]
    public void A_valid_blueprint_compiles_and_passes_the_shared_validator()
    {
        var compilation = ForgeBlueprintCompiler.Compile(Parse(ForgeDocuments.ValidBlueprint));
        var verdict = ForgeBlueprintCompiler.Validate(compilation, ForgeDocuments.KnownTools);

        Assert.Empty(verdict.Errors);
        Assert.Equal("veille-fournisseur", compilation.Configuration.Name);
        Assert.Equal(2, compilation.Configuration.Agents.Count);
        Assert.Equal(2, compilation.Configuration.Tasks.Count);
        Assert.Equal("/output/resume.md", compilation.Tasks["resume"].Deliverable!.Path);
    }

    [Fact]
    [Trait("BR", "BR-01")]
    public void ShouldAcceptABlueprintNamingEmailSend_WhenValidating()
    {
        var json = """
            {
              "crew": { "name": "courrier", "goal": "g" },
              "agents": [ { "key": "a", "role": "r", "goal": "g", "tools": [ "email_send" ] } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ]
            }
            """;
        var catalogue = ForgeSandbox
            .SelectCrewTools(MailCatalogue.Select(n => new StubBaseTool(n)).ToList())
            .Select(tool => tool.Name)
            .ToList();

        var verdict = ForgeBlueprintCompiler.Validate(ForgeBlueprintCompiler.Compile(Parse(json)), catalogue);

        Assert.Empty(verdict.Errors);
    }

    [Fact]
    public void An_unknown_tool_is_refused_naming_the_agent_and_the_tool()
    {
        var compilation = ForgeBlueprintCompiler.Compile(Parse(ForgeDocuments.ValidBlueprint));
        var verdict = ForgeBlueprintCompiler.Validate(compilation, ["file_read"]);

        Assert.Contains(verdict.Errors, e =>
            e.Contains("FORGE-TOOL-UNKNOWN", StringComparison.Ordinal)
            && e.Contains("collecteur", StringComparison.Ordinal)
            && e.Contains("web_scrape", StringComparison.Ordinal));
    }

    [Fact]
    public void A_ghost_agent_reference_is_refused_before_the_compilation()
    {
        // GAP-33: the mapper no longer erases a reference that names nothing, it refuses it — by an
        // exception, which would end the session in the render or validate stage. The plan's own
        // check names it first, where blueprint_submit answers the model. Same for a ghost dependency.
        var json = """
            {
              "crew": { "name": "x", "goal": "g" },
              "agents": [ { "key": "a", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "ghost", "dependencies": [ "nowhere" ] } ]
            }
            """;

        Assert.False(ForgeBlueprint.TryParse(json, out _, out var errors, []));

        Assert.Contains(errors, e => e.Contains("'ghost'", StringComparison.Ordinal) && e.Contains("Agents: a", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("'nowhere'", StringComparison.Ordinal) && e.Contains("Tasks: t", StringComparison.Ordinal));
    }

    [Fact]
    public void A_ghost_manager_is_refused_before_the_compilation_too()
    {
        var json = """
            {
              "crew": { "name": "x", "goal": "g", "process": "hierarchical" },
              "agents": [ { "key": "a", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ],
              "manager": "phantom"
            }
            """;

        Assert.False(ForgeBlueprint.TryParse(json, out _, out var errors, []));

        Assert.Contains(errors, e => e.Contains("'phantom'", StringComparison.Ordinal) && e.Contains("Agents: a", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("sequential")]
    [InlineData("parallel")]
    [InlineData("graph")]
    [InlineData("autonomous")]
    [InlineData(null)]
    public void A_manager_in_a_mode_without_one_is_refused_before_the_compilation(string? process)
    {
        // GAP-33: the mapper refuses the manager of a mode that has none. Before the compilation, the
        // plan says so in words the assistant can act on.
        var processJson = process is null ? "" : $""", "process": "{process}" """;
        var json = $$"""
            {
              "crew": { "name": "x", "goal": "g"{{processJson}} },
              "agents": [ { "key": "chef", "role": "Chef", "goal": "g" }, { "key": "a", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ],
              "manager": "chef"
            }
            """;

        Assert.False(ForgeBlueprint.TryParse(json, out _, out var errors, []));

        var error = Assert.Single(errors);
        Assert.Contains("'manager'", error, StringComparison.Ordinal);
        Assert.Contains($"'{process ?? "sequential"}'", error, StringComparison.Ordinal);
        Assert.Contains("hierarchical", error, StringComparison.Ordinal);
        Assert.Contains("consensual", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_consensual_plan_keeps_its_manager_as_the_crews_arbiter()
    {
        var json = """
            {
              "crew": { "name": "x", "goal": "g", "process": "consensual" },
              "agents": [ { "key": "chair", "role": "Chair", "goal": "g" }, { "key": "a", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ],
              "manager": "chair"
            }
            """;

        var compilation = ForgeBlueprintCompiler.Compile(Parse(json));
        var verdict = ForgeBlueprintCompiler.Validate(compilation, ForgeDocuments.KnownTools);

        Assert.Empty(verdict.Errors);
        Assert.Equal(compilation.Configuration.Agents.Single(a => a.Role == "Chair").Id, compilation.Configuration.ManagerAgentId);
    }

    [Fact]
    public void An_edited_plan_with_a_misplaced_manager_is_a_repairable_error_not_an_exception()
    {
        // The arbitration's edit and `forge resume --edit` validate a hand-amended plan in full: a
        // manager on a sequential crew is a recoverable FORGE-BLUEPRINT-INVALID, never a throw of
        // the compilation that ends the session.
        var json = ForgeDocuments.ValidBlueprint.Replace(
            "\"tasks\": [", "\"manager\": \"redacteur\",\n  \"tasks\": [", StringComparison.Ordinal);
        using var output = new StringWriter();

        var edited = VerdictStage.ValidateEditedBlueprint(json, ForgeDocuments.KnownTools, new ForgeEventWriter(output), terminal: false, []);

        Assert.Null(edited);
        using var line = System.Text.Json.JsonDocument.Parse(Assert.Single(
            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        var error = line.RootElement;
        Assert.Equal("error", error.GetProperty("kind").GetString());
        Assert.Equal(ForgeErrorCodes.BlueprintInvalid, error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("recoverable").GetBoolean());
        Assert.False(error.GetProperty("terminal").GetBoolean());
        Assert.Contains("'redacteur'", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-34")]
    [Trait("BR", "CH-37")]
    public void ShouldAcceptTheEditedPlan_WhenTheNamedFileAlreadyExistsInAnOutputFolder()
    {
        var json = ForgeDocuments.ValidBlueprint.Replace(
            "Rédiger le résumé\", \"expectedOutput", "Fill /output/template.md then write the summary\", \"expectedOutput", StringComparison.Ordinal);
        Assert.Contains("Fill /output/template.md", json, StringComparison.Ordinal);
        ForgeFolder[] folders = [new() { Path = "/output", Role = "output", Purpose = "The results", Contents = ["template.md"], Existing = ["template.md"] }];
        using var output = new StringWriter();

        var edited = VerdictStage.ValidateEditedBlueprint(json, ForgeDocuments.KnownTools, new ForgeEventWriter(output), terminal: false, ForgeFolders.ExistingPaths(folders), folders);

        Assert.NotNull(edited);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void A_hierarchical_blueprint_without_a_manager_is_refused_before_its_trial()
    {
        // GAP-19: it passed with a warning — "the first agent will be used as manager" — and its
        // trial then failed, the crew builder refusing a hierarchical crew without a manager. It is
        // an error now, which the repair prompt carries.
        var json = """
            {
              "crew": { "name": "x", "goal": "g", "process": "hierarchical" },
              "agents": [ { "key": "a", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ]
            }
            """;

        var compilation = ForgeBlueprintCompiler.Compile(Parse(json));
        var verdict = ForgeBlueprintCompiler.Validate(compilation, ForgeDocuments.KnownTools);

        var error = Assert.Single(verdict.Errors);
        Assert.Contains("requires a manager agent", error, StringComparison.Ordinal);
        Assert.Empty(verdict.Warnings);
    }
    [Fact]
    public void An_iteration_cap_below_the_floor_is_raised_and_an_absent_one_stays_absent()
    {
        // The mail test of 2026-10-12: a plan capped its agent at 3 iterations, which a mail
        // send, a retry and a log write used up before any answer. A forged agent runs with
        // at least ForgeBlueprintAgent.MinIterations; a plan that sets none keeps the default.
        var json = """
            {
              "crew": { "name": "x", "goal": "g" },
              "agents": [
                { "key": "tight", "role": "r", "goal": "g", "maxIterations": 3 },
                { "key": "roomy", "role": "r2", "goal": "g", "maxIterations": 12 },
                { "key": "unset", "role": "r3", "goal": "g" }
              ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "tight" } ]
            }
            """;

        var compilation = ForgeBlueprintCompiler.Compile(Parse(json));

        Assert.Equal(ForgeBlueprintAgent.MinIterations, compilation.Agents["tight"].MaxIter);
        Assert.Equal(12, compilation.Agents["roomy"].MaxIter);
        Assert.Null(compilation.Agents["unset"].MaxIter);
    }

    /// <summary>The valid blueprint with its writer stripped of <c>file_write</c> (#392).</summary>
    internal static readonly string BlueprintWithoutFileWrite = ForgeDocuments.ValidBlueprint.Replace(
        "\"tools\": [ \"file_write\" ]", "\"tools\": [ \"file_read\" ]", StringComparison.Ordinal);

    [Fact]
    public void ShouldKeepTheToolCallSource_WhenTheDeliveringAgentHasFileWrite()
    {
        var compilation = ForgeBlueprintCompiler.Compile(Parse(ForgeDocuments.ValidBlueprint));

        Assert.Null(compilation.Tasks["resume"].Deliverable!.Source);
        var task = Assert.Single(compilation.Configuration.Tasks, t => t.Key == "resume");
        Assert.Equal(Orkeon.Domain.Task.ValueObjects.DeliverableSource.ToolCall, task.Deliverable!.Source);
    }

    [Fact]
    public void ShouldEmitTheFinalMessageSource_WhenTheDeliveringAgentHasNoFileWrite()
    {
        var compilation = ForgeBlueprintCompiler.Compile(Parse(BlueprintWithoutFileWrite));

        Assert.Equal("final_message", compilation.Tasks["resume"].Deliverable!.Source);
        var task = Assert.Single(compilation.Configuration.Tasks, t => t.Key == "resume");
        Assert.Equal(Orkeon.Domain.Task.ValueObjects.DeliverableSource.FinalMessage, task.Deliverable!.Source);
        Assert.Equal("/output/resume.md", task.Deliverable.Path);
        Assert.Empty(ForgeBlueprintCompiler.Validate(compilation, ForgeDocuments.KnownTools).Errors);
    }

    private static ForgeBlueprintAgent Agent(string key, params string[] tools) => new() { Key = key, Role = key, Goal = "g", Tools = tools };

    private static ForgeBlueprintTask DeliveringTask(string agent, string deliverable = "/output/t.md") =>
        new() { Key = "t", Description = "d", ExpectedOutput = "o", Agent = agent, Deliverable = deliverable };

    private static ForgeBlueprint Plan(string process, string? manager, ForgeBlueprintTask task, params ForgeBlueprintAgent[] agents) =>
        new() { Crew = new ForgeBlueprintCrew { Name = "x", Goal = "g", Process = process }, Manager = manager, Agents = agents, Tasks = [task] };

    // D21 (VF-6): a sequential, parallel or graph crew runs the task on the agent it names, and on that one only.
    [Theory]
    [InlineData("sequential")]
    [InlineData("parallel")]
    [InlineData("graph")]
    public void ShouldKeepTheToolCallSource_WhenTheProcessBindsTheTaskToAnAgentThatWrites(string process)
    {
        var task = DeliveringTask("writer");
        var plan = Plan(process, null, task, Agent("writer", "file_write"), Agent("reader", "file_read"));

        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
    }

    // D21 (VF-6): a coordinated crew may give the task to any worker, whatever agent the plan names.
    [Theory]
    [InlineData("hierarchical")]
    [InlineData("consensual")]
    [InlineData("autonomous")]
    public void ShouldEmitTheFinalMessageSource_WhenAWorkerOfACoordinatedCrewCannotWrite(string process)
    {
        var task = DeliveringTask("writer");
        var plan = Plan(process, null, task, Agent("writer", "file_write"), Agent("reader", "file_read"));

        Assert.Equal("final_message", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
    }

    [Theory]
    [InlineData("hierarchical")]
    [InlineData("consensual")]
    public void ShouldLeaveTheManagerOut_WhenEveryWorkerCanWrite(string process)
    {
        var task = DeliveringTask("writer");
        var plan = Plan(process, "lead", task, Agent("lead"), Agent("writer", "file_write"), Agent("editor", "file_write"));

        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
    }

    // D20 (VF-1): docx_writer writes the .docx itself; final_message would overwrite it with the answer's text.
    [Fact]
    public void ShouldKeepTheToolCallSource_WhenTheAgentWritesTheBinaryFormatWithItsOwnTool()
    {
        var task = DeliveringTask("reporter", "/output/rapport.docx");
        var plan = Plan("sequential", null, task, Agent("reporter", "file_read", "docx_writer"));

        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
        var compiled = ForgeBlueprintCompiler.Compile(plan);
        Assert.Null(compiled.Tasks["t"].Deliverable!.Source);
        Assert.Equal(
            Orkeon.Domain.Task.ValueObjects.DeliverableSource.ToolCall,
            Assert.Single(compiled.Configuration.Tasks).Deliverable!.Source);
    }

    // D22: a binary file is never the final answer's text; plan validation refuses the plan instead.
    // VX-6: the binary formats are the engine's (DeliverableToolCheck.IsBinary), the macro and e-book ones included.
    [Theory]
    [Trait("BR", "CH-392")]
    [InlineData("/output/rapport.docx")]
    [InlineData("/output/macro.docm")]
    [InlineData("/output/book.epub")]
    [InlineData("/output/store.sqlite")]
    [InlineData("/output/table.parquet")]
    public void ShouldNeverEmitTheFinalMessageSource_ForABinaryDeliverable(string path)
    {
        var task = DeliveringTask("reader", path);
        var plan = Plan("sequential", null, task, Agent("reader", "file_read"));

        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
    }

    // The engine counts the task's own tools beside its agent's (#392): so does the forge.
    [Fact]
    [Trait("BR", "CH-392")]
    public void ShouldCountTheTasksOwnTools_WhenDecidingWhetherItsAgentWrites()
    {
        var text = DeliveringTask("reader") with { Tools = ["file_write"] };
        var binary = DeliveringTask("reader", "/output/rapport.docx") with { Tools = ["docx_writer"] };
        var textPlan = Plan("sequential", null, text, Agent("reader", "file_read"));
        var binaryPlan = Plan("sequential", null, binary, Agent("reader", "file_read"));

        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(textPlan, text));
        Assert.Empty(binaryPlan.Validate([]));
        Assert.Equal(["file_write"], ForgeBlueprintCompiler.Compile(textPlan).Tasks["t"].Tools!);
    }

    [Fact]
    [Trait("BR", "CH-392")]
    public void ShouldRefuseATaskTool_WhenItIsNotInTheCatalogue()
    {
        var task = DeliveringTask("reader") with { Tools = ["ghost_tool"] };
        var compilation = ForgeBlueprintCompiler.Compile(Plan("sequential", null, task, Agent("reader", "file_read")));

        var error = Assert.Single(ForgeBlueprintCompiler.Validate(compilation, ForgeDocuments.KnownTools).Errors,
            e => e.Contains("ghost_tool", StringComparison.Ordinal));
        Assert.Contains("task 't' names tool 'ghost_tool'", error, StringComparison.Ordinal);
    }

    // RTF is plain text (#392): the forge treats it as a text deliverable, never refused as a binary one.
    [Fact]
    [Trait("BR", "CH-392")]
    public void ShouldTreatAnRtfDeliverableAsText()
    {
        var task = DeliveringTask("reader", "/output/letter.rtf");
        var plan = Plan("sequential", null, task, Agent("reader", "file_read"));

        Assert.Equal("final_message", ForgeBlueprintCompiler.EmittedDeliverableSource(plan, task));
        Assert.Empty(plan.Validate([]));
        var writing = DeliveringTask("writer", "/output/letter.rtf");
        Assert.Equal("tool_call", ForgeBlueprintCompiler.EmittedDeliverableSource(
            Plan("sequential", null, writing, Agent("writer", "file_write")), writing));
    }
}

/// <summary>
/// The renderer (SPEC-ORKEON-FORGE §8.1): per-entity layout, serialized from the very DTOs
/// the loader deserializes with the very serializer it uses — the round-trip test closes
/// the loop without touching the VFS.
/// </summary>
public sealed class ForgeYamlRendererTests : IDisposable
{
    private readonly string _sessionDirectory =
        Path.Combine(Path.GetTempPath(), "orkeon-forge-render-" + Guid.NewGuid().ToString("N"));

    public ForgeYamlRendererTests() => Directory.CreateDirectory(_sessionDirectory);

    public void Dispose()
    {
        if (Directory.Exists(_sessionDirectory))
            Directory.Delete(_sessionDirectory, recursive: true);
    }

    private static ForgeCompilation CompileValid()
    {
        Assert.True(ForgeBlueprint.TryParse(ForgeDocuments.ValidBlueprint, out var blueprint, out _, []));
        return ForgeBlueprintCompiler.Compile(blueprint!);
    }

    [Fact]
    public void The_compiled_settings_name_the_confirmed_folders_or_the_roots_the_blueprint_addresses()
    {
        // VFS-90: the crew says which roots it expects (mounts:), so a bare `orkeon run crew/`
        // refuses instead of writing nowhere — and the same list reaches the configuration the
        // validator judges. The confirmed folder list is that set; a plan compiled
        // without one names what it addresses by itself.
        Assert.True(ForgeBlueprint.TryParse(ForgeDocuments.ValidBlueprint, out var blueprint, out _, []));
        var derived = ForgePromoter.DerivedMounts(blueprint).Select(m => m.VirtualRoot).ToList();
        Assert.NotEmpty(derived);

        var compilation = ForgeBlueprintCompiler.Compile(blueprint!);

        Assert.Equal(derived, compilation.Settings.Mounts);
        Assert.Equal(derived, compilation.Configuration.Mounts!.Select(m => m.VirtualRoot));
        Assert.All(compilation.Configuration.Mounts!, m => Assert.Null(m.Id));

        var confirmed = ForgeBlueprintCompiler.Compile(blueprint!,
        [
            new ForgeFolder { Path = "/sources", Role = "input" },
            new ForgeFolder { Path = "/output", Role = "output" },
        ]);

        Assert.Equal(["/sources", "/output"], confirmed.Settings.Mounts);
        Assert.Equal(["/sources", "/output"], confirmed.Configuration.Mounts!.Select(m => m.VirtualRoot));
    }

    [Fact]
    public void The_per_entity_layout_is_written_one_file_per_entity()
    {
        var written = ForgeYamlRenderer.Render(CompileValid(), _sessionDirectory);

        Assert.Equal(
            [
                Path.Combine("crew", "config.yaml"),
                Path.Combine("crew", "agents", "collecteur.yaml"),
                Path.Combine("crew", "agents", "redacteur.yaml"),
                Path.Combine("crew", "tasks", "collecte.yaml"),
                Path.Combine("crew", "tasks", "resume.yaml"),
            ],
            written);

        foreach (var path in written)
            Assert.True(File.Exists(Path.Combine(_sessionDirectory, path)), path);
    }

    [Fact]
    public void The_rendered_files_round_trip_through_the_loader_serializer_and_revalidate()
    {
        ForgeYamlRenderer.Render(CompileValid(), _sessionDirectory);
        var crewDir = Path.Combine(_sessionDirectory, "crew");
        var serializer = new YamlDotNetSerializer();

        var settings = serializer.Deserialize<CrewSettingsYamlConfig>(
            File.ReadAllText(Path.Combine(crewDir, "config.yaml")));
        var agents = Directory.EnumerateFiles(Path.Combine(crewDir, "agents"), "*.yaml")
            .ToDictionary(
                f => Path.GetFileNameWithoutExtension(f),
                f => serializer.Deserialize<AgentYamlConfig>(File.ReadAllText(f)));
        var tasks = Directory.EnumerateFiles(Path.Combine(crewDir, "tasks"), "*.yaml")
            .ToDictionary(
                f => Path.GetFileNameWithoutExtension(f),
                f => serializer.Deserialize<TaskYamlConfig>(File.ReadAllText(f)));

        // Same mapper, same validator as the runtime path: the reloaded crew must be as
        // valid as the compiled one, or the render lied.
        var mapper = new YamlCrewMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var reloaded = mapper.BuildConfiguration(
            new CrewMappingSettings
            {
                Name = settings.Name,
                Goal = settings.Goal,
                Process = settings.Process,
                ManagerAgent = settings.ManagerAgent,
            },
            agents!,
            tasks!);

        var verdict = CrewDefinitionValidator.Validate(reloaded);
        Assert.True(verdict.IsValid, string.Join("; ", verdict.Errors));
        Assert.Equal("veille-fournisseur", reloaded.Name);
        Assert.Equal(["collecte"], tasks["resume"].Dependencies!);
    }

    /// <summary>
    /// These files are meant to be read and edited by hand. YamlDotNet's default handling
    /// wrote every unset property as a bare <c>key:</c> line — eight under the crew and nine
    /// under each task — so the three lines carrying the design were outnumbered by the ones
    /// carrying nothing. The round-trip test above could never catch it: the semantics are
    /// identical either way.
    /// </summary>
    [Fact]
    public void The_rendered_files_carry_no_key_nobody_set()
    {
        ForgeYamlRenderer.Render(CompileValid(), _sessionDirectory);

        foreach (var file in Directory.EnumerateFiles(
                     Path.Combine(_sessionDirectory, "crew"), "*.yaml", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!line.TrimEnd().EndsWith(':') || line.TrimStart().StartsWith('-'))
                    continue;

                // A trailing colon is legitimate when something follows: a mapping indented
                // deeper, or a sequence — which YamlDotNet writes with its dashes at the
                // SAME indentation as the key that owns them.
                var indent = line.Length - line.TrimStart().Length;
                var next = i + 1 < lines.Length ? lines[i + 1] : "";
                var nextIndent = next.Length - next.TrimStart().Length;
                var opensABlock = next.Trim().Length > 0
                    && (nextIndent > indent || (nextIndent == indent && next.TrimStart().StartsWith('-')));

                Assert.True(opensABlock, $"{Path.GetFileName(file)} writes an empty key: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void A_re_render_leaves_no_stale_entity_behind()
    {
        ForgeYamlRenderer.Render(CompileValid(), _sessionDirectory);

        var smaller = """
            {
              "crew": { "name": "x", "goal": "g" },
              "agents": [ { "key": "solo", "role": "r", "goal": "g" } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "solo" } ]
            }
            """;
        Assert.True(ForgeBlueprint.TryParse(smaller, out var blueprint, out _, []));
        ForgeYamlRenderer.Render(ForgeBlueprintCompiler.Compile(blueprint!), _sessionDirectory);

        var agentFiles = Directory.EnumerateFiles(Path.Combine(_sessionDirectory, "crew", "agents"))
            .Select(Path.GetFileName);
        Assert.Equal(["solo.yaml"], agentFiles);
    }
}
