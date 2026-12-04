using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orkeon.Constants.Protocol;
using Orkeon.Forge;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Scripting.Cli.Tests.Doubles;
using Orkeon.Tests.Shared.Forge;
using Orkeon.Tests.Shared.Produced;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// #530: the forge's event kinds are declared once, in <see cref="ForgeEventKinds"/>, and used where they are
/// written and read. The forge emits exactly <see cref="ForgeEventKinds.All"/>, through the constants; the CLI's stdin
/// channel reads exactly <see cref="ForgeEventKinds.Inbound"/>. A kind renamed, added or spelled as a literal on one
/// side fails here instead of being skipped by the other side.
/// </summary>
public sealed partial class ForgeEventKindsTieTests : IDisposable
{
    private const string Library = "src/scripting/Orkeon.Forge";
    private const string Channel = "src/scripting/Orkeon.Scripting.Cli/Commands/Forge/ForgeUserChannels.cs";

    [GeneratedRegex(@"\bEmit\(\s*ForgeEventKinds\.(\w+)")]
    private static partial Regex EmittedConstant();

    [GeneratedRegex(@"\bEmit\(\s*""")]
    private static partial Regex EmittedLiteral();

    [GeneratedRegex(@"kind\.GetString\(\),\s*ForgeEventKinds\.(\w+)")]
    private static partial Regex ReadConstant();

    [GeneratedRegex(@"kind\.GetString\(\),\s*""")]
    private static partial Regex ReadLiteral();

    /// <summary>The value of each <see cref="ForgeEventKinds"/> constant, by its name.</summary>
    private static readonly Dictionary<string, string> s_kinds = typeof(ForgeEventKinds)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral)
        .ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!, StringComparer.Ordinal);

    private static List<(string Path, string Text)> Sources(string folder)
    {
        var root = ProducedFile.RepositoryRoot();
        return [.. RepositoryFiles.Under([folder], path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Select(path => (path, File.ReadAllText(Path.Combine(root, path))))];
    }

    private static string[] Kinds(IEnumerable<string> constantNames) =>
        [.. constantNames.Select(name => s_kinds[name]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [Fact]
    public void TheForge_ShouldEmitEveryKindOfAll_AndNoOther_ThroughTheConstants()
    {
        var sources = Sources(Library);
        Assert.True(sources.Count > 40, $"only {sources.Count} files under {Library}: the guard reads the wrong folder.");

        Assert.Empty(sources.Where(file => EmittedLiteral().IsMatch(file.Text)).Select(file => file.Path));
        var emitted = Kinds(sources.SelectMany(file => EmittedConstant().Matches(file.Text).Select(match => match.Groups[1].Value)));

        Assert.Equal([.. ForgeEventKinds.All.Order(StringComparer.Ordinal)], emitted);
    }

    [Fact]
    public void TheStdinChannel_ShouldReadEveryKindOfInbound_AndNoOther_ThroughTheConstants()
    {
        var text = File.ReadAllText(Path.Combine(ProducedFile.RepositoryRoot(), Channel));

        Assert.DoesNotMatch(ReadLiteral(), text);
        var read = Kinds(ReadConstant().Matches(text).Select(match => match.Groups[1].Value));

        Assert.Equal([.. ForgeEventKinds.Inbound.Order(StringComparer.Ordinal)], read);
    }

    [Fact]
    public void FoldersFilled_ShouldGoBothWays()
    {
        Assert.Contains(ForgeEventKinds.FoldersFilled, ForgeEventKinds.All);
        Assert.Contains(ForgeEventKinds.FoldersFilled, ForgeEventKinds.Inbound);
    }

    // --- behaviour: what the forge does, not how its source reads ------------------------------------------------

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "orkeon-forge-kinds-tie-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    private static List<string> KindsOf(string jsonLines) =>
    [
        .. jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line).GetProperty("kind").GetString()!),
    ];

    /// <summary>The run stream's kinds a forge's model call travels under (<see cref="ForgeEventKinds"/>).</summary>
    private static readonly string[] s_modelCallKinds =
        [RunEventKinds.LlmCallStarted, RunEventKinds.LlmCallProgress, RunEventKinds.LlmCallFinished, RunEventKinds.LlmFallback];

    /// <summary>
    /// #530: every kind the forge emits while it runs - a whole cycle on scripted doubles, then the promotion, the
    /// reopen, the rename, the schedule check and the rephrase of the library - is one of <see cref="ForgeEventKinds.All"/> (or a model call's run kind),
    /// however the emit site spells it (a variable, a helper, a constant of its own).
    /// </summary>
    [Fact]
    public async Task EveryKindTheForgeEmits_ShouldBeInAll()
    {
        var emitted = new List<string>();
        var cancellationToken = TestContext.Current.CancellationToken;

        // A whole cycle, interview to verdict.
        var session = ForgeSession.Create(_workspace, "veille");
        var assistant = new FakeAssistant().SubmitsBrief(ForgeDocuments.ValidBrief).SubmitsBlueprint(ForgeDocuments.ValidBlueprint);
        var channel = new FakeUserChannel().Decides("accept");
        var cycleOutput = new StringWriter();
        var engine = new ForgeEngine(
            session,
            new ForgeEventWriter(cycleOutput, new FakeOrkeonClock()),
            [
                new BriefStage(assistant, channel, "Résumer chaque matin les offres du fournisseur"),
                new BlueprintStage(assistant),
                new RenderStage(),
                new ValidateStage(ForgeDocuments.KnownTools),
                new TestStage(new FakeTestBench().Succeeds(), new ForgeRunObserver()),
                new DiagnoseStage(new FakeJudge().Approves()),
                new VerdictStage(false, channel, ForgeDocuments.KnownTools),
            ],
            new FakeOrkeonClock());
        await engine.RunAsync(cancellationToken: cancellationToken);
        emitted.AddRange(KindsOf(cycleOutput.ToString()));

        // The library's verbs on the team it produced, each through the CLI's own sink.
        var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
        {
            Workspace = _workspace,
            EngineHosts = new StubForgeEngineHostFactory { Provider = new FakeBillingLlmProvider { Answer = "Un brief clair." } },
        });
        var team = Path.Combine(_workspace, "teams", "veille");
        async Task<ForgeOutcome> Verb(Func<ForgeConversation, Task<ForgeOutcome>> run)
        {
            var output = new StringWriter();
            var outcome = await run(new ForgeConversation { Events = new JsonLinesForgeEventSink(output) });
            emitted.AddRange(KindsOf(output.ToString()));
            return outcome;
        }

        Assert.Equal(0, (await Verb(io => workshop.PromoteAsync(
            new ForgePromoteRequest { Slug = session.Document.Slug, Destination = team }, io, cancellationToken))).ExitCode);
        Assert.Equal(0, (await Verb(io => workshop.ReopenAsync(team, io, cancellationToken))).ExitCode);
        await Verb(io => workshop.ScheduleAsync(team, ForgeScheduleAction.Check, io, cancellationToken));
        await Verb(io => workshop.RenameAsync(team, "Veille du matin", io, cancellationToken));
        // A refusal's kinds too: a slug that names no session.
        await Verb(io => workshop.PromoteAsync(new ForgePromoteRequest { Slug = "absent", Destination = team }, io, cancellationToken));

        var rephrased = new StringWriter();
        var rephrase = await workshop.RephraseAsync("un besoin flou", new JsonLinesForgeEventSink(rephrased), cancellationToken);
        Assert.Equal(0, rephrase.ExitCode);
        emitted.AddRange(KindsOf(rephrased.ToString()));

        // The flows reached the kinds they exist for, so the check below checks something.
        Assert.Contains(ForgeEventKinds.VerdictReady, emitted);
        Assert.Contains(ForgeEventKinds.Promoted, emitted);
        Assert.Contains(ForgeEventKinds.TeamReopened, emitted);
        Assert.Contains(ForgeEventKinds.ScheduleState, emitted);
        Assert.Contains(ForgeEventKinds.TeamRenamed, emitted);
        Assert.Contains(ForgeEventKinds.NeedRephrased, emitted);
        // The model calls travel under the run stream's own kinds, as ForgeEventKinds says.
        Assert.Contains(RunEventKinds.LlmCallFinished, emitted);
        Assert.Empty(emitted.Distinct(StringComparer.Ordinal).Except(ForgeEventKinds.All.Concat(s_modelCallKinds), StringComparer.Ordinal));
    }

    /// <summary>
    /// #530: the kinds the stdin channel accepts are exactly <see cref="ForgeEventKinds.Inbound"/>. Every reader of the
    /// channel is fed a well-formed line of every kind, outbound and inbound: the kinds some reader takes are the
    /// inbound ones, and each inbound kind is taken by one.
    /// </summary>
    [Fact]
    public async Task TheKindsTheStdinChannelAccepts_ShouldBeInbound()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var readers = new Func<JsonLinesUserChannel, Task<bool>>[]
        {
            async c => await c.ReadUserMessageAsync(cancellationToken) is not null,
            async c => await c.ReadDecisionAsync(["accept"], cancellationToken) is not null,
            async c => await c.ReadBlueprintAsync(cancellationToken) is not null,
            async c => await c.ReadFoldersAsync([], cancellationToken) is not null,
            async c => await c.ReadFolderFillAsync([], cancellationToken),
        };

        var accepted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var kind in ForgeEventKinds.All.Concat(ForgeEventKinds.Inbound).Distinct(StringComparer.Ordinal))
        {
            var line = JsonSerializer.Serialize(new { kind, text = "x", value = "accept", blueprint = new { }, folders = Array.Empty<object>() });
            foreach (var read in readers)
            {
                using var reader = new StringReader(line + "\n");
                if (await read(new JsonLinesUserChannel(reader)))
                    accepted.Add(kind);
            }
        }

        Assert.Equal([.. ForgeEventKinds.Inbound.Order(StringComparer.Ordinal)], accepted.ToArray());
    }

    /// <summary>
    /// The kinds the terminal renderer prints as their raw line: the rest of <see cref="ForgeEventKinds.All"/> has a
    /// rendering of its own. A kind added to <see cref="ForgeEventKinds.All"/> without one fails here until it is
    /// rendered or listed.
    /// </summary>
    private static readonly string[] s_printedRaw =
    [
        ForgeEventKinds.CostUpdated,
        ForgeEventKinds.DecisionNeeded,
        ForgeEventKinds.FoldersFilled,
        ForgeEventKinds.NeedRephrased,
        ForgeEventKinds.RunFinished,
        ForgeEventKinds.RunStarted,
        ForgeEventKinds.TaskCompleted,
        ForgeEventKinds.TeamReopened,
        ForgeEventKinds.VerdictReady,
    ];

    /// <summary>#530: the terminal renderer handles every kind of <see cref="ForgeEventKinds.All"/>: rendered, or
    /// printed raw on purpose (<see cref="s_printedRaw"/>), never by falling through unnoticed.</summary>
    [Fact]
    public void TheTerminalRenderer_ShouldRenderEveryKindOfAll_OrPrintItRawOnPurpose()
    {
        var raw = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var kind in ForgeEventKinds.All)
        {
            var line = JsonSerializer.Serialize(new
            {
                kind,
                slug = "veille",
                stage = "brief",
                iteration = 1,
                attempt = 1,
                text = "x",
                path = "/t",
                code = "X",
                message = "m",
                status = "ready",
                exitCode = 0,
                ok = true,
                errors = Array.Empty<object>(),
                folders = Array.Empty<object>(),
                state = "absent",
            });
            using var console = new StringWriter();
            using var renderer = new ForgeTerminalRenderer(console);

            renderer.WriteLine(line);

            if (console.ToString() == line + console.NewLine)
                raw.Add(kind);
        }

        Assert.Equal([.. s_printedRaw.Order(StringComparer.Ordinal)], raw.ToArray());
    }
}
