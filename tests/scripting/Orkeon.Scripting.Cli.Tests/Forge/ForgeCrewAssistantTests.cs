using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.SharedKernel;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Tools;
using Orkeon.Infrastructure.CostTracking;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Forge;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Infrastructure.DependencyInjection;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// Scripted <see cref="ILlmProvider"/>: a queue of canned responses, calls recorded.
/// <para>
/// It streams, like every provider the forge actually talks to. That is not decoration:
/// registering a delta sink is what puts the assistant on the SSE path, so a double that
/// only answers in one buffered piece exercises a branch production never takes.
/// </para>
/// </summary>
internal sealed class ScriptedLlmProvider : ILlmProvider, IStreamingLlmProvider
{
    /// <summary>Characters per streamed fragment — an SSE chunk is a few characters, not a line.</summary>
    private const int ChunkSize = 5;

    private readonly Queue<LlmResponse> _responses = new();

    /// <summary>Every chat call's messages, in call order.</summary>
    public List<LlmMessage[]> Chats { get; } = [];

    /// <summary>Every chat call's configuration, in call order.</summary>
    public List<LlmConfig?> ChatConfigs { get; } = [];

    /// <summary>Queues a plain text answer (no tool call).</summary>
    public ScriptedLlmProvider Answers(string content) =>
        Enqueue(new LlmResponse { Content = content, PromptTokens = 100, CompletionTokens = 20, TokensUsed = 120 });

    /// <summary>Queues a tool call in the OpenAI wire shape <c>JsLlmFacade.TryParseToolCall</c> reads.</summary>
    public ScriptedLlmProvider CallsTool(string name, object arguments)
    {
        var raw = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "",
                        tool_calls = new[]
                        {
                            new { function = new { name, arguments = JsonSerializer.Serialize(arguments) } },
                        },
                    },
                },
            },
        });

        return Enqueue(new LlmResponse
        {
            Content = "",
            RawResponseBody = raw,
            PromptTokens = 100,
            CompletionTokens = 30,
            TokensUsed = 130,
        });
    }

    private ScriptedLlmProvider Enqueue(LlmResponse response)
    {
        _responses.Enqueue(response);
        return this;
    }

    /// <inheritdoc />
    public string Name => "scripted";

    /// <inheritdoc />
    public Task<LlmResponse> GenerateAsync(string prompt, LlmConfig? config = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Next());

    /// <inheritdoc />
    public Task<LlmResponse> ChatAsync(LlmMessage[] messages, LlmConfig? config = null, CancellationToken cancellationToken = default)
    {
        Chats.Add(messages);
        ChatConfigs.Add(config);
        return Task.FromResult(Next());
    }

    private LlmResponse Next() =>
        _responses.Count > 0 ? _responses.Dequeue() : new LlmResponse { Content = "(out of script)" };

    /// <inheritdoc />
    public bool SupportsStreaming => true;

    /// <inheritdoc />
    public async IAsyncEnumerable<string> GenerateStreamingAsync(
        string prompt, LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return Next().Content;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LlmStreamEvent> ChatStreamingAsync(
        LlmMessage[] messages, LlmConfig? config = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        Chats.Add(messages);
        var response = Next();

        for (var at = 0; at < response.Content.Length; at += ChunkSize)
        {
            yield return LlmStreamEvent.Content(
                response.Content.Substring(at, Math.Min(ChunkSize, response.Content.Length - at)));
        }

        yield return LlmStreamEvent.Complete(response);
    }
}

/// <summary>
/// The production assistant end to end, offline: the **real embedded pack** runs in Jint
/// over a scripted provider — the whole pipe (extraction, inputs, act loop, submission
/// tools, transcript, token tally) without a model and without a network.
/// </summary>
public sealed class ForgeCrewAssistantTests : IDisposable
{
    private readonly string _workspace =
        Path.Combine(Path.GetTempPath(), "orkeon-forge-assistant-" + Guid.NewGuid().ToString("N"));

    private readonly ForgeSession _session;
    private readonly ForgeSubmissionBox _box = new();
    private readonly ForgeUsageTally _tally = new();

    public ForgeCrewAssistantTests() => _session = ForgeSession.Create(_workspace, "essai");

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    /// <summary>
    /// The production assistant over <paramref name="provider"/>; <paramref name="crewTools"/> are
    /// stub tools added to the catalogue the blueprint prompt shows, <paramref name="reference"/>
    /// the use case the composition starts from, <paramref name="session"/> another
    /// session than the fixture's.
    /// </summary>
    private ForgeCrewAssistant Build(
        ScriptedLlmProvider provider,
        ForgeReference? reference = null,
        IReadOnlyList<string>? crewTools = null,
        ForgeSession? session = null,
        string? language = null,
        ILoggerFactory? loggerFactory = null,
        IReadOnlyList<ForgeToolInfo>? catalogue = null)
    {
        session ??= _session;
        var packPath = ForgePack.Ensure(session.Directory);

        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(loggerFactory ?? NullLoggerFactory.Instance)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IFileSystemService>(new DiskBackedFileSystemService(session.Directory, "/forge"))
            .AddSingleton(_box)
            .AddSingleton(_tally)
            .AddSingleton<ILlmUsageSink>(_tally)
            // Registered exactly as ForgeCommand does: production puts the tally on both
            // ports, and a fixture that only wires one cannot see a break in the other.
            .AddSingleton<ILlmDeltaSink>(_tally)
            .AddSingleton<IBaseTool>(new BriefSubmitTool(_box))
            .AddSingleton<IBaseTool>(new BlueprintSubmitTool(_box))
            // The way every provider reaches a host: metered for the tally above.
            .AddOrkeonLlmProvider(_ => provider);
        foreach (var tool in crewTools ?? [])
            services.AddSingleton<IBaseTool>(new StubBaseTool(tool) { Description = $"The {tool} tool." });

        return new ForgeCrewAssistant(
            services.BuildServiceProvider(), session, packPath, reference: reference, language: language, crewTools: catalogue);
    }

    /// <summary>
    /// The built-in pack runs without a scripting warning: the factory records every category
    /// into one logger, so any Warning or above of the whole run is checked.
    /// </summary>
    [Fact]
    [Trait("BR", "CH-07")]
    public async Task ShouldLogNoScriptingWarning_WhenTheAssistantPackRuns()
    {
        using var logs = new Orkeon.Tests.Shared.Doubles.RecordingLoggerFactory();
        var provider = new ScriptedLlmProvider().Answers("Quel est votre besoin ?");
        var assistant = Build(provider, loggerFactory: logs);

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "trier mes e-mails" },
            spent: null,
            TestContext.Current.CancellationToken);

        var offending = logs.Logger.Entries
            .Where(entry => entry.Level >= LogLevel.Warning)
            .Select(entry => $"{entry.Level}: {entry.Message}")
            .ToList();
        Assert.True(offending.Count == 0, "Warnings logged: " + string.Join(" | ", offending));
    }

    /// <summary>
    /// The use case the user started from reaches the composer as a model of
    /// structure — in the blueprint phase only, right after the tool catalogue, so the start of
    /// the header stays the same for every session, and cut down to that catalogue.
    /// </summary>
    [Fact]
    public async Task The_reference_reaches_the_composer_in_the_blueprint_phase_only()
    {
        var provider = new ScriptedLlmProvider().Answers("Quel est votre besoin ?").Answers("(no submission)");
        var assistant = Build(provider, ForgeReference.Load("03-email-pipeline"), crewTools: ["json_tool"]);

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "trier mes e-mails" },
            spent: null,
            TestContext.Current.CancellationToken);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        // The interview never sees it: the brief is the user's need, not the example's.
        Assert.Equal(2, provider.Chats.Count);
        Assert.All(provider.Chats[0], message =>
            Assert.DoesNotContain("03-email-pipeline", message.Content, StringComparison.Ordinal));

        var header = provider.Chats[1][0].Content;
        Assert.Contains("## Reference team — a model of STRUCTURE, not content to copy", header, StringComparison.Ordinal);
        // Titled in the brief's language.
        Assert.Contains("\"Tri et réponse aux e-mails\" (03-email-pipeline)", header, StringComparison.Ordinal);
        var catalogue = header.IndexOf("## Tools the team may use", StringComparison.Ordinal);
        var reference = header.IndexOf("## Reference team", StringComparison.Ordinal);
        var ownTools = header.IndexOf("## Your own tools", StringComparison.Ordinal);
        Assert.True(catalogue >= 0 && catalogue < reference && reference < ownTools, header);

        // Its tools the catalogue lacks were removed; the one it offers stays. No backstory.
        Assert.Contains(
            "- trieur (Trieur d'Emails): Classify incoming emails by urgency and category [tools: json_tool]",
            header, StringComparison.Ordinal);
        Assert.DoesNotContain("email_parser", header, StringComparison.Ordinal);
        Assert.DoesNotContain("executive assistant", header, StringComparison.Ordinal);

        // The body carries the brief and the task, never the reference a second time.
        Assert.DoesNotContain("03-email-pipeline", provider.Chats[1][^1].Content, StringComparison.Ordinal);
    }

    /// <summary>
    /// #119: the interview speaks the interface's language (<c>--lang</c>) — it used to be French
    /// whatever the interface said — unless the user writes in or asks for another, which the
    /// brief then records; the plan follows the brief, and writes the team's names in it.
    /// </summary>
    [Fact]
    public async Task The_assistant_speaks_the_interface_language_until_the_brief_records_another()
    {
        var provider = new ScriptedLlmProvider().Answers("What do you need?").Answers("(no submission)");
        var assistant = Build(provider, crewTools: ["json_tool"], language: "de");

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "Post sortieren" },
            spent: null,
            TestContext.Current.CancellationToken);
        var interview = provider.Chats[0][0].Content;
        Assert.Contains("Converse with the user in German — unless the user writes in another", interview, StringComparison.Ordinal);
        Assert.Contains("Set `language` to the code of the language you converse in: 'de'", interview, StringComparison.Ordinal);

        // The brief recorded French: the user wrote in it.
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);
        var design = provider.Chats[1][0].Content;
        Assert.Contains("Converse with the user in French", design, StringComparison.Ordinal);
        Assert.Contains("Write crew.name, the agents' roles and goals and the tasks in French", design, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_language_the_assistant_speaks_english()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "sort my mail" },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("Converse with the user in English", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "BR-09")]
    public async Task ShouldStateThatInternalMessagingSendsNoMail_InTheDesignPrompt()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider, crewTools: ["json_tool"]);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = provider.Chats[0][0].Content;
        var start = header.IndexOf("## Tools the team may use", StringComparison.Ordinal);
        Assert.True(start >= 0, header);
        var next = header.IndexOf("\n## ", start + 3, StringComparison.Ordinal);
        var section = next < 0 ? header[start..] : header[start..next];
        Assert.Contains("client://", section, StringComparison.Ordinal);
        Assert.Contains("never sends an e-mail", section, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("email_send", section, StringComparison.Ordinal);
    }

    /// <summary>#431: the catalogue the command built once is the one the design prompt shows, never a second one.</summary>
    [Fact]
    public async Task The_design_prompt_shows_the_catalogue_the_caller_built()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider, crewTools: ["json_tool"], catalogue: [new ForgeToolInfo("given_tool", "The tool the caller built.")]);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = provider.Chats[0][0].Content;
        var start = header.IndexOf("## Tools the team may use", StringComparison.Ordinal);
        var next = header.IndexOf("\n## ", start + 3, StringComparison.Ordinal);
        var section = next < 0 ? header[start..] : header[start..next];
        Assert.Contains("given_tool", section, StringComparison.Ordinal);
        Assert.DoesNotContain("json_tool", section, StringComparison.Ordinal);
    }

    /// <summary>#431: a decision crew's design prompt states the processes that run decision tasks.</summary>
    [Theory]
    [InlineData("optional")]
    [InlineData("required")]
    public async Task The_design_prompt_of_a_decision_crew_names_the_processes_that_run_decision_tasks(string mode)
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider, session: ForgeSession.Create(_workspace, "process-" + mode, crewDecision: mode));
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("A crew with a decision task runs 'sequential', 'parallel' or 'graph'", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    /// <summary>#431: a decision task also estimates the probability that something holds.</summary>
    [Fact]
    public async Task The_design_prompt_of_a_decision_crew_names_the_probability_use()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider, session: ForgeSession.Create(_workspace, "probability", crewDecision: ForgeCrewDecision.Optional));
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("the probability that something holds", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    /// <summary>#431: the design prompt states what the session's crew decision mode lets the plan hold.</summary>
    [Theory]
    [InlineData("none", "this crew asks System One nothing")]
    [InlineData("optional", "Every decision task names its relay")]
    [InlineData("required", "The crew needs System One")]
    public async Task The_design_prompt_states_the_rules_of_the_crew_decision_mode(string mode, string rule)
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider, session: ForgeSession.Create(_workspace, "tri-" + mode, crewDecision: mode));
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains(rule, provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    /// <summary>#435: System One's process suggestion reaches the design prompt as a suggestion, never as a rule.</summary>
    [Fact]
    public async Task The_design_prompt_names_the_process_hint_as_a_suggestion()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief, ProcessHint = new ForgeProcessHint("parallel", 0.9) },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("Suggestion only: a decision model rates 'parallel'", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    /// <summary>#435: without a suggestion, the design prompt says nothing of System One's process advice.</summary>
    [Fact]
    public async Task The_design_prompt_has_no_suggestion_without_a_process_hint()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Suggestion only", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    private async Task<string> PlanHeaderWith(IReadOnlyList<ForgeLargeFile>? large)
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders =
            [
                new ForgeFolder { Path = "/workspace", Role = "input", Purpose = "Les rapports", Contents = ["report.md"], Large = large },
                new ForgeFolder { Path = "/output", Role = "output", Purpose = "Les notes" },
            ],
        };
        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);
        return provider.Chats[0][0].Content;
    }

    [Fact]
    [Trait("BR", "CH-33")]
    public async Task ShouldNameLargeFilesAndTheReadingRules_InThePlanPrompt()
    {
        var header = await PlanHeaderWith([new ForgeLargeFile { Name = "report.md", Bytes = 768000 }]);

        Assert.Contains("report.md (750 KB)", header, StringComparison.Ordinal);
        Assert.Contains("grep", header, StringComparison.Ordinal);
        Assert.Contains("at least 30", header, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-34")]
    public async Task ShouldStateTheHandOffRule_InThePlanPrompt()
    {
        var header = await PlanHeaderWith(null);

        Assert.Contains("a file one task writes for another is that task's deliverable", header, StringComparison.Ordinal);
        Assert.Contains("the task that reads it lists the writer in dependencies", header, StringComparison.Ordinal);
    }

    // #392 (D22): the designer learns that a binary deliverable needs the tool that writes its format,
    // the rule plan validation enforces.
    [Fact]
    public async Task ShouldStateThatABinaryDeliverableNeedsItsFormatWriter_InThePlanPrompt()
    {
        var header = await PlanHeaderWith(null);

        Assert.Contains("a .docx deliverable needs docx_writer", header, StringComparison.Ordinal);
        Assert.Contains("xlsx_writer", header, StringComparison.Ordinal);
        Assert.Contains("image_generation", header, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-33")]
    public async Task ShouldAddNoLargeFileRules_WhenNoFileIsLarge()
    {
        var header = await PlanHeaderWith(null);

        Assert.DoesNotContain("(750 KB)", header, StringComparison.Ordinal);
        Assert.DoesNotContain("grep", header, StringComparison.Ordinal);
        Assert.DoesNotContain("at least 30", header, StringComparison.Ordinal);
    }

    // #400: the files of a folder whose contents change are examples — named once, as such,
    // with the rule that the plan names none; the large-file rule is said by size.
    [Fact]
    public async Task ShouldPresentTheFilesOfAChangingFolderAsExamples_InTheDesignPrompt()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders =
            [
                new ForgeFolder
                {
                    Path = "/documents", Role = "input", Purpose = "Les documents", Examples = true,
                    Contents = ["README.md", "NOTICES.md"],
                    Large = [new ForgeLargeFile { Name = "NOTICES.md", Bytes = 768000 }],
                },
                new ForgeFolder { Path = "/reference", Role = "input", Purpose = "Le modèle", Contents = ["grille.md"] },
                new ForgeFolder { Path = "/output", Role = "output", Purpose = "Le rapport" },
            ],
        };

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = provider.Chats[0][0].Content;
        Assert.Contains("Examples of what it will hold, replaced from run to run: README.md, NOTICES.md", header, StringComparison.Ordinal);
        Assert.Contains("Large among these examples: NOTICES.md (750 KB)", header, StringComparison.Ordinal);
        Assert.Contains("The contents of /documents change from run to run", header, StringComparison.Ordinal);
        Assert.Contains("no task, no goal and no backstory names one of them", header, StringComparison.Ordinal);
        Assert.Contains("Files too large to read whole will come in /documents", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Large files are listed below", header, StringComparison.Ordinal);
        // The one changing folder showed a large file: the full rule above covers it, once.
        Assert.DoesNotContain("A file to come may be too large", header, StringComparison.Ordinal);
        // The fixed folder beside it keeps today's wording.
        Assert.Contains("The user put in it: grille.md", header, StringComparison.Ordinal);
        Assert.Contains("by these names", header, StringComparison.Ordinal);

        // The brief of the user message names the fixed file and none of the examples.
        var body = string.Concat(provider.Chats[0].Skip(1).Select(m => m.Content));
        Assert.Contains("grille.md", body, StringComparison.Ordinal);
        Assert.Contains("\"examples\":true", body, StringComparison.Ordinal);
        Assert.DoesNotContain("NOTICES.md", body, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", body, StringComparison.Ordinal);
    }

    // #400: the examples say nothing of the sizes to come, so a changing folder whose sample
    // holds no large file — or holds nothing — still gets the reading rule, by size.
    [Fact]
    public async Task ShouldStateTheLargeFileRuleBySize_WhenTheExamplesOfAChangingFolderHoldNoLargeFile()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders =
            [
                new ForgeFolder { Path = "/documents", Role = "input", Purpose = "Les documents", Examples = true, Contents = ["a.md"] },
                new ForgeFolder { Path = "/inbox", Role = "input", Purpose = "Le courrier", Examples = true },
                new ForgeFolder { Path = "/output", Role = "output", Purpose = "Le rapport" },
            ],
        };

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = provider.Chats[0][0].Content;
        Assert.Contains("The contents of /documents, /inbox change from run to run", header, StringComparison.Ordinal);
        Assert.Contains("A file to come may be too large to read whole", header, StringComparison.Ordinal);
        Assert.Contains("never the whole file page by page", header, StringComparison.Ordinal);
        // No large file was seen: neither of the two rules that raise maxIterations is said.
        Assert.DoesNotContain("Files too large to read whole will come in", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Large files are listed below", header, StringComparison.Ordinal);
        Assert.DoesNotContain("at least 30", header, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldAskTheInterviewToFlagAFolderWhoseContentsChange()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");

        await Build(provider).NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "A report from a folder of documents." },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("examples: true to an input folder whose contents change from run to run", provider.Chats[0][0].Content, StringComparison.Ordinal);
    }

    /// <summary>
    /// What the user put in a folder kept inside the team reaches the design prompt,
    /// by names relative to the folder, so the tasks are made for the files that are there.
    /// </summary>
    [Fact]
    public async Task ShouldNameWhatTheUserPutInAFolder_InTheDesignPrompt()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders =
            [
                new ForgeFolder { Path = "/workspace", Role = "input", Purpose = "Les offres", Contents = ["a.pdf", "lots/", "lots/b.pdf"] },
                new ForgeFolder { Path = "/output", Role = "output", Purpose = "Les résumés" },
            ],
        };

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = provider.Chats[0][0].Content;
        Assert.Contains("The user put in it: a.pdf, lots/, lots/b.pdf", header, StringComparison.Ordinal);
        Assert.Contains("design the tasks for them", header, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-37")]
    public async Task ShouldNotSendTheExistingFileList_InTheDesignerInputs()
    {
        var provider = new ScriptedLlmProvider().Answers("(no submission)");
        var assistant = Build(provider);
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders =
            [
                new ForgeFolder { Path = "/workspace", Role = "input", Purpose = "Les offres", Contents = ["alpha.md", "sub/"], Existing = ["alpha.md", "sub/beta.md"] },
                new ForgeFolder { Path = "/output", Role = "output", Purpose = "Les resumes" },
            ],
        };

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        var sent = string.Join("\n", provider.Chats[0].Select(m => m.Content));
        Assert.Contains("alpha.md", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("\"existing\"", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("sub/beta.md", sent, StringComparison.Ordinal);
    }

    /// <summary>
    /// D-03, measured: the same composition with and without the same use case. The reference
    /// adds its section to the stable header and nothing else, within the bound of its outline
    /// plus the section's fixed text.
    /// </summary>
    [Fact]
    public async Task A_reference_adds_no_more_than_its_bounded_section_to_the_composition()
    {
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        var request = new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief };

        var without = new ScriptedLlmProvider().Answers("(no submission)");
        await Build(without, crewTools: ["json_tool", "file_write"])
            .NextAsync(request, spent: null, TestContext.Current.CancellationToken);
        // A session of its own: the first turn's answer joined the fixture session's transcript.
        var with = new ScriptedLlmProvider().Answers("(no submission)");
        await Build(with, ForgeReference.Load("03-email-pipeline"), crewTools: ["json_tool", "file_write"],
                ForgeSession.Create(_workspace, "essai-reference"))
            .NextAsync(request, spent: null, TestContext.Current.CancellationToken);

        var plain = Assert.Single(without.Chats);
        var referenced = Assert.Single(with.Chats);
        Assert.DoesNotContain("## Reference team", plain[0].Content, StringComparison.Ordinal);
        Assert.Equal(plain[^1].Content, referenced[^1].Content);

        var added = referenced[0].Content.Length - plain[0].Content.Length;
        Assert.InRange(added, 1, ForgeReference.MaxOutlineLength + 1000);
        Assert.True(
            LlmUsageEstimator.Prompt(referenced) > LlmUsageEstimator.Prompt(plain),
            "the forge's own estimate must see the section it pays for");
    }

    [Fact]
    public async Task A_conversation_turn_comes_back_as_a_message_and_lands_in_the_transcript()
    {
        var provider = new ScriptedLlmProvider().Answers("Bonjour ! Quel problème résolvons-nous ?");
        var assistant = Build(provider);

        var reply = await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "je veux une veille fournisseur" },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("Bonjour ! Quel problème résolvons-nous ?", reply.Message);
        Assert.Null(reply.BriefJson);
        Assert.True(reply.Usage.TotalTokens > 0);

        var transcript = _session.LoadTranscript();
        Assert.Equal(["user", "assistant"], transcript.Select(t => t.Role));
        Assert.Equal("je veux une veille fournisseur", transcript[0].Text);

        // The system header carried the interview rules; the user body carried the message.
        var messages = Assert.Single(provider.Chats);
        Assert.Equal("system", messages[0].Role);
        Assert.Contains("brief_submit", messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("je veux une veille fournisseur", messages[^1].Content, StringComparison.Ordinal);
    }

    /// <summary>
    /// Step 1 no longer asks how often, where from or what out. The interview
    /// asks about input and output only when the request leaves them unsaid, a complete
    /// request goes through with no question at all, and frequency is never its business —
    /// the wizard's adoption step schedules.
    /// </summary>
    [Fact]
    public async Task The_interview_asks_only_what_the_request_leaves_unsaid_and_never_how_often()
    {
        var provider = new ScriptedLlmProvider().Answers("C'est clair.");
        var assistant = Build(provider);

        await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "résumer mes factures" },
            spent: null,
            TestContext.Current.CancellationToken);

        var header = Assert.Single(provider.Chats)[0].Content;
        Assert.Contains("ONLY when the request does not say", header, StringComparison.Ordinal);
        Assert.Contains("Zero questions is a good result", header, StringComparison.Ordinal);
        Assert.Contains("Never ask how often", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Three to five questions", header, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_brief_submission_comes_back_as_the_validated_document()
    {
        var provider = new ScriptedLlmProvider()
            .CallsTool("brief_submit", new
            {
                goal = "Résumer les offres du fournisseur",
                acceptance = new[] { new { id = "A1", statement = "Cite ses sources", kind = "must" } },
            })
            .Answers("C'est envoyé.");
        var assistant = Build(provider);

        var reply = await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = "vas-y" },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.NotNull(reply.BriefJson);
        Assert.True(ForgeBrief.TryParse(reply.BriefJson!, out var brief, out var errors), string.Join("; ", errors));
        Assert.Equal("Résumer les offres du fournisseur", brief!.Goal);

        // A submission is not conversation: only the user turn joined the transcript.
        Assert.Equal(["user"], _session.LoadTranscript().Select(t => t.Role));
    }

    [Fact]
    [Trait("BR", "CH-34")]
    [Trait("BR", "CH-37")]
    public async Task ShouldAcceptAPlanNamingAnExistingOutputFile_WhenTheBriefListsItInItsContents()
    {
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        brief = brief! with
        {
            Folders = [new ForgeFolder { Path = "/output", Role = "output", Purpose = "The results", Contents = ["template.md"], Existing = ["template.md"] }],
        };
        var json = ForgeDocuments.ValidBlueprint.Replace(
            "Rédiger le résumé\", \"expectedOutput", "Fill /output/template.md then write the summary\", \"expectedOutput", StringComparison.Ordinal);
        Assert.Contains("Fill /output/template.md", json, StringComparison.Ordinal);
        var provider = new ScriptedLlmProvider()
            .CallsTool("blueprint_submit", JsonSerializer.Deserialize<JsonElement>(json))
            .Answers("Sent.");
        var assistant = Build(provider);

        var reply = await assistant.NextAsync(
            new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Blueprint, Brief = brief },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.NotNull(reply.BlueprintJson);
        Assert.Contains("Fill /output/template.md", reply.BlueprintJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_blueprint_phase_hands_the_brief_and_the_errors_to_the_model()
    {
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));

        var provider = new ScriptedLlmProvider().Answers("(thinking aloud, no submission)");
        var assistant = Build(provider);

        var reply = await assistant.NextAsync(
            new ForgeAssistantRequest
            {
                Phase = ForgeAssistantPhase.Blueprint,
                Brief = brief,
                Errors = ["FORGE-TOOL-UNKNOWN: agent 'x' names tool 'ghost_tool', which is not in the catalogue."],
            },
            spent: null,
            TestContext.Current.CancellationToken);

        Assert.NotNull(reply.Message);

        var messages = Assert.Single(provider.Chats);
        Assert.Contains("blueprint_submit", messages[0].Content, StringComparison.Ordinal);
        var body = messages[^1].Content;
        Assert.Contains("Résumer chaque matin", body, StringComparison.Ordinal);   // the brief travelled
        Assert.Contains("ghost_tool", body, StringComparison.Ordinal);              // the errors travelled verbatim
    }

    [Fact]
    public void The_pack_extraction_prefers_an_override_directory()
    {
        var overrideDir = Path.Combine(_workspace, "custom-pack");
        Directory.CreateDirectory(overrideDir);
        File.WriteAllText(Path.Combine(overrideDir, ForgePack.AssistantFileName), "// custom");

        var packPath = ForgePack.Ensure(_session.Directory, overrideDir);

        Assert.Equal("// custom", File.ReadAllText(packPath));

        // Without the override, the embedded pack comes back.
        var restored = ForgePack.Ensure(_session.Directory);
        Assert.Contains("orkeon-script", File.ReadAllText(restored), StringComparison.Ordinal);
    }

    /// <summary>
    /// The owner's report, third round — «pas de tokens montant / descendant pendant la
    /// phase», with the interview visibly running.
    /// <para>
    /// Every seam between the model call and the wire had its own test, and all of them were
    /// green: the tally splits, the stage reports, the engine emits, a client binds. None of
    /// them ran the REAL assistant against a REAL stage, which is the only place a live meter
    /// can actually go missing. This is that test — the production assistant, the embedded
    /// pack, a real <see cref="BriefStage"/> and a real writer — and <c>cost.updated</c> must
    /// be on the wire BEFORE <c>brief.ready</c>, because a meter that only reports once the
    /// waiting is over is the defect, not the fix.
    /// </para>
    /// </summary>
    [Fact]
    public async Task The_meter_reaches_the_wire_during_the_interview_and_not_only_at_its_end()
    {
        var provider = new ScriptedLlmProvider()
            .Answers("Quel problème résolvons-nous ?")
            .CallsTool("brief_submit", new
            {
                goal = "Résumer les offres du fournisseur",
                acceptance = new[] { new { id = "A1", statement = "Cite ses sources", kind = "must" } },
            })
            .Answers("C'est envoyé.");

        using var output = new StringWriter();
        var events = new ForgeEventWriter(output, new FakeOrkeonClock());
        var stage = new BriefStage(
            Build(provider), new ScriptedUserChannel("vas-y"), initialNeed: "une veille fournisseur");

        var outcome = await stage.RunAsync(_session, events, TestContext.Current.CancellationToken);
        Assert.Equal(ForgeTrigger.BriefSubmitted, outcome.Trigger);

        var kinds = Lines(output).Select(line => line.GetProperty("kind").GetString()!).ToList();
        var first = kinds.IndexOf("cost.updated");
        Assert.True(first >= 0, "the interview never metered anything: " + string.Join(", ", kinds));
        Assert.True(
            first < kinds.IndexOf("brief.ready"),
            "the meter only reported once the brief was in: " + string.Join(", ", kinds));

        // And the two directions travel apart, which is what the screen shows. Not on the
        // FIRST line: that one is a reply still being written, whose only knowable half is
        // the descending estimate — the ascending count exists once the call comes back.
        var costs = Lines(output)
            .Where(line => line.GetProperty("kind").GetString() == "cost.updated")
            .ToList();
        Assert.Contains(
            costs,
            line => line.GetProperty("promptTokens").GetInt64() > 0
                && line.GetProperty("completionTokens").GetInt64() > 0);
        Assert.All(costs, line => Assert.True(line.GetProperty("tokens").GetInt64()
            == line.GetProperty("promptTokens").GetInt64() + line.GetProperty("completionTokens").GetInt64(),
            DumpCosts(output)));
    }

    /// <summary>
    /// The finest granularity of the meter: a fragment of a reply that is still being
    /// written already moves the figure. The in-flight part is an approximation, so the line
    /// carries <c>estimatedTokens</c> — that is the «≈» the screen shows until the
    /// provider's own count lands and replaces it.
    /// </summary>
    [Fact]
    public async Task A_reply_still_being_written_already_moves_the_meter()
    {
        var provider = new ScriptedLlmProvider()
            .Answers("Je regarde votre dossier avant de vous répondre, un instant.")
            .CallsTool("brief_submit", new
            {
                goal = "Résumer les offres du fournisseur",
                acceptance = new[] { new { id = "A1", statement = "Cite ses sources", kind = "must" } },
            })
            .Answers("C'est envoyé.");

        using var output = new StringWriter();
        var stage = new BriefStage(
            Build(provider), new ScriptedUserChannel("vas-y"), initialNeed: "une veille fournisseur");

        await stage.RunAsync(
            _session, new ForgeEventWriter(output, new FakeOrkeonClock()), TestContext.Current.CancellationToken);

        var costs = Lines(output)
            .Where(line => line.GetProperty("kind").GetString() == "cost.updated")
            .ToList();

        Assert.NotEmpty(costs);
        Assert.Contains(costs, line => line.GetProperty("estimatedTokens").GetInt64() > 0);
    }

    private static string DumpCosts(StringWriter output) => string.Join(
        "\n",
        Lines(output).Where(l => l.GetProperty("kind").GetString() == "cost.updated").Select(l => l.GetRawText()));

    private static IReadOnlyList<JsonElement> Lines(StringWriter output) =>
    [
        .. output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line)),
    ];
}
