using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Infrastructure.Configuration;
using Orkeon.Scripting;
using Orkeon.Scripting.Adapters;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Forge;
using Orkeon.Scripting.Toolchain;
using Orkeon.Tests.Shared.FileSystem;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// The <c>.ork.ts</c> render (SPEC-ORKEON-FORGE §8.2-8.3). The load-bearing test is the
/// real round-trip: the rendered file reloaded through <c>ScriptHost</c> →
/// <c>JsCrewConfigurationAdapter</c> → the same <c>CrewDefinitionValidator</c> as the YAML
/// path — the template is deliberately TypeScript-compatible plain JavaScript, so the
/// round-trip runs offline (pass-through) while `orkeon run` uses the real toolchain.
/// </summary>
public sealed class ForgeScriptRendererTests : IDisposable
{
    private readonly string _sessionDirectory =
        Path.Combine(Path.GetTempPath(), "orkeon-forge-script-" + Guid.NewGuid().ToString("N"));

    public ForgeScriptRendererTests() => Directory.CreateDirectory(_sessionDirectory);

    public void Dispose()
    {
        if (Directory.Exists(_sessionDirectory))
            Directory.Delete(_sessionDirectory, recursive: true);
    }

    private static ForgeBlueprint Parse(string json)
    {
        Assert.True(ForgeBlueprint.TryParse(json, out var blueprint, out var errors, []), string.Join("; ", errors));
        return blueprint!;
    }

    private async Task<Orkeon.Domain.Configuration.CrewConfiguration> ReloadAsync()
    {
        var engineFactory = new JsEngineFactory(
            loggerFactory: NullLoggerFactory.Instance,
            builtInTools: []);
        var scriptHost = new ScriptHost(
            new DiskBackedFileSystemService(_sessionDirectory, "/forge"),
            PassThroughTranspiler.Instance,
            engineFactory,
            NullLogger<ScriptHost>.Instance);

        var jsCrew = await scriptHost.LoadCrewFromFileAsync(
            Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName),
            $"/forge/crew/{ForgeScriptRenderer.ScriptFileName}",
            TestContext.Current.CancellationToken);
        return JsCrewConfigurationAdapter.ToConfiguration(jsCrew);
    }

    [Fact]
    public async Task The_rendered_script_reloads_through_the_script_host_into_the_same_validator()
    {
        var blueprint = Parse(ForgeDocuments.ValidBlueprint);

        var written = ForgeScriptRenderer.Render(blueprint, _sessionDirectory);

        Assert.Equal([Path.Combine("crew", ForgeScriptRenderer.ScriptFileName)], written);
        var source = await File.ReadAllTextAsync(
            Path.Combine(_sessionDirectory, written[0]), TestContext.Current.CancellationToken);
        // The version directive in the form tsc accepts, so the generated crew type-checks.
        Assert.StartsWith("// @orkeon-script 1.0\n", source, StringComparison.Ordinal);

        // The real reload: ScriptHost → adapter — §8.3's script column, executed for real.
        var configuration = await ReloadAsync();

        Assert.Equal("veille-fournisseur", configuration.Name);
        Assert.Equal("Résumer les nouvelles offres", configuration.Goal);
        Assert.Equal(Orkeon.Domain.SharedKernel.ValueObjects.ProcessType.Sequential, configuration.Process);
        Assert.Equal(2, configuration.Agents.Count);
        Assert.Equal(2, configuration.Tasks.Count);

        var collecteur = configuration.Agents.Single(a => a.Role == "Web Researcher");
        Assert.Equal(["web_scrape"], collecteur.Tools);

        var resume = configuration.Tasks.Single(t => t.Description == "Rédiger le résumé");
        Assert.Equal(configuration.Agents.Single(a => a.Role == "Writer").Id, resume.AssignedAgentId);
        Assert.Equal([configuration.Tasks.Single(t => t.Description == "Collecter les offres du jour").Id],
            resume.Dependencies);
        Assert.Equal("/output/resume.md", resume.Deliverable?.Path);

        // …into the same validator as the YAML path.
        var verdict = CrewDefinitionValidator.Validate(configuration);
        Assert.True(verdict.IsValid, string.Join("; ", verdict.Errors));
    }

    // #392: the tools a task grants itself are rendered, so the script grants what the YAML does.
    [Fact]
    [Trait("BR", "CH-392")]
    public async Task ShouldRenderTheTasksOwnTools_WhenTheTaskGrantsSome()
    {
        var blueprint = Parse(ForgeDocuments.ValidBlueprint);
        blueprint = blueprint with
        {
            Tasks = [.. blueprint.Tasks!.Select(task => task.Key == "resume" ? task with { Tools = ["file_write"] } : task)],
        };

        ForgeScriptRenderer.Render(blueprint, _sessionDirectory);
        var configuration = await ReloadAsync();

        Assert.Equal(["file_write"], configuration.Tasks.Single(t => t.Description == "Rédiger le résumé").Tools);
    }

    [Fact]
    public async Task An_iteration_cap_below_the_floor_is_rendered_raised()
    {
        var blueprint = Parse("""
            {
              "crew": { "name": "x", "goal": "g" },
              "agents": [ { "key": "a", "role": "r", "goal": "g", "maxIterations": 3 } ],
              "tasks": [ { "key": "t", "description": "d", "expectedOutput": "o", "agent": "a" } ]
            }
            """);

        var written = ForgeScriptRenderer.Render(blueprint, _sessionDirectory);
        var source = await File.ReadAllTextAsync(
            Path.Combine(_sessionDirectory, written[0]), TestContext.Current.CancellationToken);

        Assert.Contains($".maxIterations({ForgeBlueprintAgent.MinIterations})", source, StringComparison.Ordinal);
        Assert.DoesNotContain(".maxIterations(3)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Kebab_keys_become_prefixed_identifiers_and_the_french_stays_readable()
    {
        var blueprint = Parse(ForgeDocuments.ValidBlueprint
            .Replace("\"collecteur\"", "\"deux-mots\"", StringComparison.Ordinal));

        ForgeScriptRenderer.Render(blueprint, _sessionDirectory);
        var source = File.ReadAllText(Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName));

        Assert.Contains("const agent_deux_mots = agentBuilder()", source, StringComparison.Ordinal);
        Assert.Contains(".agent(agent_deux_mots)", source, StringComparison.Ordinal);
        // Relaxed escaping: the owner reads their own language, not \u sequences.
        Assert.Contains("Résumer les nouvelles offres", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u00e9", source, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_script_render_replaces_the_yaml_render_entirely()
    {
        var blueprint = Parse(ForgeDocuments.ValidBlueprint);
        ForgeYamlRenderer.Render(ForgeBlueprintCompiler.Compile(blueprint), _sessionDirectory);
        Assert.True(Directory.Exists(Path.Combine(_sessionDirectory, "crew", "agents")));

        ForgeScriptRenderer.Render(blueprint, _sessionDirectory);

        // Same stale-entity policy as YAML: nothing of the previous shape survives.
        Assert.False(Directory.Exists(Path.Combine(_sessionDirectory, "crew", "agents")));
        Assert.Equal([ForgeScriptRenderer.ScriptFileName],
            Directory.GetFiles(Path.Combine(_sessionDirectory, "crew")).Select(Path.GetFileName).ToList());
    }

    [Fact]
    public async Task The_render_stage_picks_the_script_render_from_the_session_format()
    {
        var session = ForgeSession.Create(_sessionDirectory, "veille", format: ForgeSession.FormatScript);
        session.SaveArtifact(ForgeSession.BlueprintFileName, Parse(ForgeDocuments.ValidBlueprint));
        using var output = new StringWriter();

        var outcome = await new RenderStage().RunAsync(
            session, new ForgeEventWriter(output), TestContext.Current.CancellationToken);

        Assert.Equal(ForgeTrigger.Rendered, outcome.Trigger);
        Assert.True(File.Exists(Path.Combine(session.Directory, "crew", ForgeScriptRenderer.ScriptFileName)));
        Assert.Contains("crew.ork.ts", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Tasks_are_declared_in_dependency_order_regardless_of_blueprint_order()
    {
        // 'resume' (depends on 'collecte') listed FIRST: a naive render would reference
        // task_collecte before its const exists.
        var blueprint = Parse("""
            {
              "crew": { "name": "veille", "goal": "Résumer", "process": "sequential" },
              "agents": [ { "key": "solo", "role": "Writer", "goal": "Tout faire" } ],
              "tasks": [
                { "key": "resume", "description": "Rédiger", "expectedOutput": "Le résumé",
                  "agent": "solo", "dependencies": [ "collecte" ] },
                { "key": "collecte", "description": "Collecter", "expectedOutput": "La liste", "agent": "solo" }
              ]
            }
            """);

        ForgeScriptRenderer.Render(blueprint, _sessionDirectory);
        var source = File.ReadAllText(Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName));

        Assert.True(
            source.IndexOf("const task_collecte", StringComparison.Ordinal)
                < source.IndexOf("const task_resume", StringComparison.Ordinal),
            "the dependency must be declared before the task that references it");
        Assert.Contains(".withContext(task_collecte)", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldRenderAndReloadTheFinalMessageSource_WhenTheDeliveringAgentHasNoFileWrite()
    {
        ForgeScriptRenderer.Render(Parse(ForgeBlueprintCompilerTests.BlueprintWithoutFileWrite), _sessionDirectory);
        var source = await File.ReadAllTextAsync(Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName), TestContext.Current.CancellationToken);

        Assert.Contains(".deliverable({ path: \"/output/resume.md\", source: \"final_message\" })", source, StringComparison.Ordinal);
        var reloaded = await ReloadAsync();
        var task = Assert.Single(reloaded.Tasks, t => t.Deliverable is not null);
        Assert.Equal(Orkeon.Domain.Task.ValueObjects.DeliverableSource.FinalMessage, task.Deliverable!.Source);
    }

    // D24 (CO-2): the script always states the source, so a reader of the .ork.ts sees it without knowing the default.
    [Fact]
    public async Task ShouldRenderAndReloadTheToolCallSource_WhenTheDeliveringAgentHasFileWrite()
    {
        ForgeScriptRenderer.Render(Parse(ForgeDocuments.ValidBlueprint), _sessionDirectory);
        var source = await File.ReadAllTextAsync(Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName), TestContext.Current.CancellationToken);

        Assert.Contains(".deliverable({ path: \"/output/resume.md\", source: \"tool_call\" })", source, StringComparison.Ordinal);
        var reloaded = await ReloadAsync();
        var task = Assert.Single(reloaded.Tasks, t => t.Deliverable is not null);
        Assert.Equal(Orkeon.Domain.Task.ValueObjects.DeliverableSource.ToolCall, task.Deliverable!.Source);
    }

    // D24 (CO-2): both sources type-check against the shipped typings. Skipped without node or the
    // bootstrapped tsc (tools/scripting-typecheck), as the other type-check tests are.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldTypeCheckTheRenderedScript_WhicheverSourceItWrites(bool withoutFileWrite)
    {
        var checker = new TscTypeChecker();
        Assert.SkipUnless(CompilerAvailable(checker), "tsc is not bootstrapped (npm --prefix tools/scripting-typecheck install --prefer-offline).");
        ForgeScriptRenderer.Render(
            Parse(withoutFileWrite ? ForgeBlueprintCompilerTests.BlueprintWithoutFileWrite : ForgeDocuments.ValidBlueprint),
            _sessionDirectory);

        var diagnostics = await checker.CheckAsync(
            Path.Combine(_sessionDirectory, "crew", ForgeScriptRenderer.ScriptFileName),
            $"/forge/crew/{ForgeScriptRenderer.ScriptFileName}",
            TestContext.Current.CancellationToken);

        Assert.Empty(diagnostics);
    }

    private static bool CompilerAvailable(TscTypeChecker checker)
    {
        try
        {
            _ = checker.ResolveBinary();
            return true;
        }
        catch (TscNotFoundException)
        {
            return false;
        }
    }
}
