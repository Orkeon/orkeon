using Orkeon.Constants.Protocol;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Forge;
using Orkeon.Scripting.Cli.Events;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// A clock the test scripts: each read advances by one second, so lines differ visibly. The run writers read it as
/// an <see cref="IOrkeonClock"/>, the forge's (#526) as a <see cref="TimeProvider"/>.
/// </summary>
internal sealed class FakeOrkeonClock : TimeProvider, IOrkeonClock
{
    private DateTimeOffset _now = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Reads the current instant and advances by one second.</summary>
    public DateTimeOffset UtcNow => GetUtcNow();

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow()
    {
        var now = _now;
        _now = _now.AddSeconds(1);
        return now;
    }
}

/// <summary>
/// The event protocol (SPEC-ORKEON-FORGE §6) is a versioned wire contract, like
/// <c>orkeon doctor --json</c>: this golden test pins the exact serialized lines. A failure
/// here means the protocol changed — bump <c>v</c> and the clients, or fix the regression.
/// </summary>
public class ForgeEventWriterTests
{
    [Fact]
    [Trait("BR", "BR-03")]
    [Trait("BR", "BR-08")]
    public void ShouldPrintTheSimulatedActions_WhenTheTerminalRendersRunFinished()
    {
        var console = new StringWriter();
        using var renderer = new ForgeTerminalRenderer(console);
        renderer.WriteLine(
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"run.finished","run":1,"success":true,"durationMs":40,"tokens":500,"mailActions":[{"kind":"send","account":"trial","recipients":["client@example.com"],"subject":"Morning summary","body":"All quiet.","folder":"Sent","target":""}]}""");
        var printed = console.ToString();
        Assert.Contains("client@example.com", printed);
        Assert.Contains("Morning summary", printed);
        Assert.Contains("simulated", printed, StringComparison.OrdinalIgnoreCase);
        var simulatedLines = printed.Split('\n')
            .Where(l => l.Contains("simulated", StringComparison.OrdinalIgnoreCase)
                && !l.TrimStart().StartsWith('{'))
            .ToList();
        Assert.Contains(simulatedLines, l => l.Contains("All quiet."));

        var plain = new StringWriter();
        using var plainRenderer = new ForgeTerminalRenderer(plain);
        plainRenderer.WriteLine(
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"run.finished","run":1,"success":true,"durationMs":40,"tokens":500}""");
        var none = plain.ToString();
        Assert.DoesNotContain("client@example.com", none);
        Assert.DoesNotContain("simulated", none, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// #453: <c>recoverable</c> says whether the session stays resumable, <c>terminal</c> whether this process goes
    /// no further — two answers the writer always writes, so an error the engine loops on reads apart from one it ends on.
    /// </summary>
    [Fact]
    public void An_error_says_whether_the_process_goes_on_beside_whether_the_session_is_resumable()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.Error("FORGE-BLUEPRINT-INVALID", "agents[0] has no role.", recoverable: true, terminal: false);
        writer.Error("FORGE-STAGE-FAILED", "boom", recoverable: false, terminal: true);

        var expected = string.Join('\n',
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"error","code":"FORGE-BLUEPRINT-INVALID","message":"agents[0] has no role.","recoverable":true,"terminal":false}""",
            """{"v":2,"seq":2,"ts":"2026-08-19T12:00:01Z","kind":"error","code":"FORGE-STAGE-FAILED","message":"boom","recoverable":false,"terminal":true}""",
            "");

        Assert.Equal(expected.ReplaceLineEndings("\n"), output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void The_envelope_is_the_pinned_golden_form()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.Emit("stage.entered", new { stage = "brief", iteration = 1 });
        writer.Emit("question.asked", new { id = "q1", text = "Quel est l'objectif ?", answerKind = "free" });
        writer.Error("FORGE-BUDGET-EXHAUSTED", "The session's token budget is exhausted.", recoverable: true, terminal: true);
        writer.SessionFinished("abandoned", 0);

        var expected = string.Join('\n',
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"stage.entered","stage":"brief","iteration":1}""",
            """{"v":2,"seq":2,"ts":"2026-08-19T12:00:01Z","kind":"question.asked","id":"q1","text":"Quel est l'objectif ?","answerKind":"free"}""",
            """{"v":2,"seq":3,"ts":"2026-08-19T12:00:02Z","kind":"error","code":"FORGE-BUDGET-EXHAUSTED","message":"The session's token budget is exhausted.","recoverable":true,"terminal":true}""",
            """{"v":2,"seq":4,"ts":"2026-08-19T12:00:03Z","kind":"session.finished","status":"abandoned","exitCode":0}""",
            "");

        Assert.Equal(expected.ReplaceLineEndings("\n"), output.ToString().ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// The two lines of a team rename, pinned like the rest: <c>session.renamed</c> when the session folder
    /// followed its team, <c>warning</c> when the disk refused — the promotion stands either way.
    /// </summary>
    [Fact]
    public void The_rename_and_warning_lines_are_the_pinned_golden_form()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.SessionRenamed("veille", "ma-veille-2", "/ws/.orkeon/forge/ma-veille-2", suffixed: true);
        writer.Warning(ForgeErrorCodes.SessionNotRenamed, "The session folder 'veille' keeps its name: access denied.");

        var expected = string.Join('\n',
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"session.renamed","from":"veille","to":"ma-veille-2","dir":"/ws/.orkeon/forge/ma-veille-2","suffixed":true}""",
            """{"v":2,"seq":2,"ts":"2026-08-19T12:00:01Z","kind":"warning","code":"FORGE-SESSION-NOT-RENAMED","message":"The session folder 'veille' keeps its name: access denied."}""",
            "");

        Assert.Equal(expected.ReplaceLineEndings("\n"), output.ToString().ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// The folders step: the proposal as it goes out — a folder inside the team
    /// carries no <c>dir</c>, <c>defaults</c> says whether the request named none —
    /// and a client's answer,
    /// as the channel reads it back.
    /// </summary>
    [Fact]
    public async Task The_folders_proposed_line_is_the_pinned_golden_form()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.Emit("folders.proposed", new
        {
            folders = new[]
            {
                new ForgeFolder { Path = "/inpdf", Role = "input", Purpose = "Les PDF à convertir" },
                new ForgeFolder { Path = "/outmd", Role = "output", Purpose = "Les fichiers Markdown" },
            },
            defaults = false,
        });

        Assert.Equal(
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"folders.proposed","folders":[{"path":"/inpdf","role":"input","purpose":"Les PDF à convertir"},{"path":"/outmd","role":"output","purpose":"Les fichiers Markdown"}],"defaults":false}""" + "\n",
            output.ToString().ReplaceLineEndings("\n"));

        var client = new StringReader(
            """{"kind":"folders.confirmed","folders":[{"path":"/inpdf","role":"input","purpose":"Les PDF \u00E0 convertir","dir":"/data/pdf"},{"path":"/markdown","role":"output","purpose":"Les fichiers Markdown"}]}""");
        var confirmed = await new JsonLinesUserChannel(client).ReadFoldersAsync([], TestContext.Current.CancellationToken);

        Assert.NotNull(confirmed);
        Assert.Equal(["/inpdf", "/markdown"], confirmed.Select(f => f.Path));
        Assert.Equal("/data/pdf", confirmed[0].Directory);
        Assert.Equal("Les PDF à convertir", confirmed[0].Purpose);
    }

    /// <summary>
    /// Without <c>--events</c>, both lines are said in words: a raw JSON line for an event every
    /// adoption can carry would read as a bug to whoever runs <c>forge promote</c> by hand.
    /// </summary>
    [Fact]
    public void The_terminal_says_the_rename_and_the_warning_in_words()
    {
        var console = new StringWriter();
        using var renderer = new ForgeTerminalRenderer(console);
        var writer = new ForgeEventWriter(renderer, new FakeOrkeonClock());

        writer.SessionRenamed("veille", "ma-veille-2", "/ws/.orkeon/forge/ma-veille-2", suffixed: true);
        writer.Warning(ForgeErrorCodes.SessionNotRenamed, "The session folder 'veille' keeps its name.");

        var lines = console.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            ["  session renamed after the team: veille → ma-veille-2 (another session already had that name)",
             "⚠ [FORGE-SESSION-NOT-RENAMED] The session folder 'veille' keeps its name."],
            lines);
    }

    /// <summary>
    /// The lines, pinned like the rest: <c>schedule.state</c> for each of the three states,
    /// and the <c>error</c> of a refusal carrying the command a person can run instead.
    /// </summary>
    [Fact]
    public void The_schedule_lines_are_the_pinned_golden_form()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/home/u/Orkeon/teams/ma-veille",
            State = ForgeScheduleState.Installed,
            Expression = "daily@08:00",
            Family = "windows",
            Names = ["Orkeon ma-veille"],
        });
        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/home/u/Orkeon/teams/ma-veille",
            State = ForgeScheduleState.Stale,
            Reason = ForgeScheduleReasons.Moved,
            Expression = "daily@08:00",
            Family = "linux",
            Names = ["orkeon-ma-veille.timer", "orkeon-ma-veille.service"],
        });
        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/home/u/Orkeon/teams/ma-veille",
            State = ForgeScheduleState.Absent,
            Reason = ForgeScheduleReasons.NotInstalled,
            Family = "other",
            Names = ["orkeon:ma-veille"],
            Removed = true,
        });
        writer.Error(ForgeErrorCodes.ScheduleRefused, "The other scheduler refused: crontab: permission denied", recoverable: true, terminal: true,
            "( crontab -l 2>/dev/null; cat \"/home/u/Orkeon/teams/ma-veille/schedule/cron.txt\" ) | crontab -");

        var expected = string.Join('\n',
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"schedule.state","path":"/home/u/Orkeon/teams/ma-veille","state":"installed","expression":"daily@08:00","family":"windows","names":["Orkeon ma-veille"]}""",
            """{"v":2,"seq":2,"ts":"2026-08-19T12:00:01Z","kind":"schedule.state","path":"/home/u/Orkeon/teams/ma-veille","state":"stale","reason":"moved","expression":"daily@08:00","family":"linux","names":["orkeon-ma-veille.timer","orkeon-ma-veille.service"]}""",
            """{"v":2,"seq":3,"ts":"2026-08-19T12:00:02Z","kind":"schedule.state","path":"/home/u/Orkeon/teams/ma-veille","state":"absent","reason":"not-installed","family":"other","names":["orkeon:ma-veille"],"removed":true}""",
            """{"v":2,"seq":4,"ts":"2026-08-19T12:00:03Z","kind":"error","code":"FORGE-SCHEDULE-REFUSED","message":"The other scheduler refused: crontab: permission denied","recoverable":true,"terminal":true,"command":"( crontab -l 2>/dev/null; cat \"/home/u/Orkeon/teams/ma-veille/schedule/cron.txt\" ) | crontab -"}""",
            "");

        Assert.Equal(expected.ReplaceLineEndings("\n"), output.ToString().ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// The lines, pinned like the rest: the session's folder following its team, the team
    /// renamed, and a refusal — after which nothing changed.
    /// </summary>
    [Fact]
    public void The_rename_lines_are_the_pinned_golden_form()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        writer.SessionRenamed("ma-veille", "veille-du-matin", "/home/u/.config/Orkeon/.orkeon/forge/veille-du-matin", suffixed: false);
        writer.TeamRenamed("/home/u/Orkeon/teams/ma-veille", "/home/u/Orkeon/teams/veille-du-matin", "Veille du matin");
        writer.Error(ForgeErrorCodes.RenameTaken,
            "The name's folder '/home/u/Orkeon/teams/veille-du-matin' is taken: another team is already there. Choose another name.",
            recoverable: true,
            terminal: true);

        var expected = string.Join('\n',
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"session.renamed","from":"ma-veille","to":"veille-du-matin","dir":"/home/u/.config/Orkeon/.orkeon/forge/veille-du-matin","suffixed":false}""",
            """{"v":2,"seq":2,"ts":"2026-08-19T12:00:01Z","kind":"team.renamed","from":"/home/u/Orkeon/teams/ma-veille","path":"/home/u/Orkeon/teams/veille-du-matin","name":"Veille du matin"}""",
            """{"v":2,"seq":3,"ts":"2026-08-19T12:00:02Z","kind":"error","code":"FORGE-RENAME-TAKEN","message":"The name's folder '/home/u/Orkeon/teams/veille-du-matin' is taken: another team is already there. Choose another name.","recoverable":true,"terminal":true}""",
            "");

        Assert.Equal(expected.ReplaceLineEndings("\n"), output.ToString().ReplaceLineEndings("\n"));
    }

    /// <summary>Without <c>--events</c>, a folder's schedule and a refusal are said in words — the refusal with what to run by hand.</summary>
    [Fact]
    public void The_terminal_says_the_schedule_and_the_manual_command_in_words()
    {
        var console = new StringWriter();
        using var renderer = new ForgeTerminalRenderer(console);
        var writer = new ForgeEventWriter(renderer, new FakeOrkeonClock());

        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/t/ma-veille", State = ForgeScheduleState.Installed, Expression = "hourly",
            Family = "windows", Names = ["Orkeon ma-veille"],
        });
        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/t/ma-veille", State = ForgeScheduleState.Stale, Reason = ForgeScheduleReasons.Renamed,
            Family = "windows", Names = ["Orkeon veille"],
        });
        writer.ScheduleState(new ForgeScheduleReport
        {
            TeamDirectory = "/t/ma-veille", State = ForgeScheduleState.Absent, Reason = ForgeScheduleReasons.NotInstalled,
            Family = "windows", Names = ["Orkeon ma-veille"], Removed = true,
        });
        writer.Error(ForgeErrorCodes.ScheduleRefused, "The windows scheduler refused: ERROR: Access is denied.", recoverable: true, terminal: true,
            "schtasks /Delete /TN \"Orkeon ma-veille\" /F");

        var lines = console.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            ["✔ scheduled (hourly): Orkeon ma-veille",
             "⚠ schedule to reinstall (renamed): Orkeon veille — run `orkeon forge schedule \"/t/ma-veille\"`",
             "✔ schedule removed: Orkeon ma-veille",
             "✖ [FORGE-SCHEDULE-REFUSED] The windows scheduler refused: ERROR: Access is denied.",
             "  by hand: schtasks /Delete /TN \"Orkeon ma-veille\" /F"],
            lines);
    }

    [Fact]
    public void The_sequence_is_strictly_increasing_from_one()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        for (var i = 0; i < 3; i++)
            writer.Emit("stage.entered", new { stage = "brief", iteration = 1 });

        var sequences = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => System.Text.Json.JsonElement.Parse(line).GetProperty("seq").GetInt32());

        Assert.Equal([1, 2, 3], sequences);
    }

    [Fact]
    public void A_payload_never_overrides_the_envelope_fields()
    {
        var output = new StringWriter();
        var writer = new ForgeEventWriter(output, new FakeOrkeonClock());

        // A hostile or buggy payload naming an envelope field must not corrupt the contract.
        // The identity names are reserved too, and the forge emits with an empty scope — so
        // a payload cannot smuggle a crewId in through the back door either.
        writer.Emit("stage.entered", new
        {
            v = 99,
            seq = 99,
            kind = "spoofed",
            crewId = "forged",
            causationId = "forged",
            stage = "brief",
        });

        var root = System.Text.Json.JsonElement.Parse(output.ToString());

        Assert.Equal(OrkeonEventWriter.ProtocolVersion, root.GetProperty("v").GetInt32());
        Assert.Equal(1, root.GetProperty("seq").GetInt32());
        Assert.Equal("stage.entered", root.GetProperty("kind").GetString());
        Assert.Equal("brief", root.GetProperty("stage").GetString());

        // Absent identity stays absent: the key is omitted, never written as null.
        Assert.False(root.TryGetProperty("crewId", out _));
        Assert.False(root.TryGetProperty("causationId", out _));
    }

    [Fact]
    public void A_scoped_event_carries_its_identity_in_the_envelope()
    {
        var output = new StringWriter();
        var writer = new OrkeonEventWriter(output, new FakeOrkeonClock());

        writer.Emit(
            "task.completed",
            new OrkeonEventScope { CrewId = "c-7f3a", AgentId = "a-91b", CorrelationId = "r-3311" },
            new { taskId = "collect", success = true });

        Assert.Equal(
            """{"v":2,"seq":1,"ts":"2026-08-19T12:00:00Z","kind":"task.completed","crewId":"c-7f3a","agentId":"a-91b","correlationId":"r-3311","taskId":"collect","success":true}""",
            output.ToString().TrimEnd('\r', '\n'));
    }

    [Theory]
    [Trait("BR", "CH-25")]
    [InlineData(true)]
    [InlineData(false)]
    public async System.Threading.Tasks.Task The_forge_trial_reports_a_task_that_ended_on_its_iteration_cap(bool capped)
    {
        var output = new StringWriter();
        var observer = new ForgeRunObserver();
        observer.Attach(new ForgeEventWriter(output, new FakeOrkeonClock()));

        await observer.OnTaskCompletedAsync(
            new Orkeon.Application.Crew.TaskExecutionSnapshot
            {
                TaskId = "read",
                AgentRole = "reader",
                Success = true,
                Duration = TimeSpan.FromSeconds(1),
                CompletedAt = DateTimeOffset.UnixEpoch,
                EndedOnIterationCap = capped,
            },
            TestContext.Current.CancellationToken);

        var root = System.Text.Json.JsonElement.Parse(output.ToString());
        Assert.Equal("task.completed", root.GetProperty("kind").GetString());
        Assert.Equal(capped, root.GetProperty("endedOnIterationCap").GetBoolean());
    }

    [Theory]
    [Trait("BR", "CH-392")]
    [InlineData(true)]
    [InlineData(false)]
    public async System.Threading.Tasks.Task The_forge_trial_reports_a_task_that_did_not_write_its_deliverable(bool missing)
    {
        var output = new StringWriter();
        var observer = new ForgeRunObserver();
        observer.Attach(new ForgeEventWriter(output, new FakeOrkeonClock()));

        await observer.OnTaskCompletedAsync(
            new Orkeon.Application.Crew.TaskExecutionSnapshot
            {
                TaskId = "read",
                AgentRole = "reader",
                Success = true,
                Duration = TimeSpan.FromSeconds(1),
                CompletedAt = DateTimeOffset.UnixEpoch,
                DeliverableMissing = missing,
            },
            TestContext.Current.CancellationToken);

        var root = System.Text.Json.JsonElement.Parse(output.ToString());
        Assert.Equal("task.completed", root.GetProperty("kind").GetString());
        Assert.Equal(missing, root.GetProperty("deliverableMissing").GetBoolean());
    }

    [Fact]
    public void Stage_names_are_spelled_lowercase_on_the_wire()
    {
        Assert.Equal("brief", ForgeEventWriter.Spell(ForgeState.Brief));
        Assert.Equal("verdict", ForgeEventWriter.Spell(ForgeState.Verdict));
    }

    [Fact]
    public void A_null_payload_field_is_omitted_never_written()
    {
        // "An absent key is omitted, never written as null" is the contract's own sentence,
        // and the writer is the only place that can hold every emitter to it. The first
        // version enforced it for envelope fields alone; payloads with nulls (a topic-less
        // hub.message, a question without choices) leaked `null` onto the wire, and the E2E
        // invariant only ever ran on a stream that could not fault.
        var output = new StringWriter();
        var writer = new OrkeonEventWriter(output, new FakeOrkeonClock());

        writer.Emit("x", new { present = "yes", missing = (string?)null });

        var root = System.Text.Json.JsonElement.Parse(output.ToString());
        Assert.Equal("yes", root.GetProperty("present").GetString());
        Assert.False(root.TryGetProperty("missing", out _));
    }
}
