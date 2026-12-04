using Orkeon.Constants.Protocol;
using Orkeon.Tests.Shared.Forge;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Orkeon.Constants.FileSystem;
using Orkeon.Scripting.Cli.Commands.Forge;
using Orkeon.Forge;
using Orkeon.Scripting.Cli.Tests.Doubles;
using Orkeon.Tests.Shared.Launchers;
using static Orkeon.Tests.Shared.Forge.ScheduleForms;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// The managed schedule: <c>forge schedule</c>, <c>forge schedule --check</c> and
/// <c>forge unschedule</c> over each of the three families — the Windows Task Scheduler, the
/// systemd user manager, the crontab — through a hand-written double of the operating system.
/// Nothing here ever runs schtasks, systemctl or crontab.
/// </summary>
[Collection(CliCollection.Name)]
public sealed class ForgeSchedulingTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 10, 0, 0, TimeSpan.Zero);

    private readonly string _workspace =
        Path.Combine(Path.GetTempPath(), "orkeon-forge-schedule-" + Guid.NewGuid().ToString("N"));

    /// <summary>A team folder the way a client names one.</summary>
    private string Team => Path.Combine(_workspace, "teams", "ma-veille");

    /// <summary>The user unit directory the systemd adapter writes into — never the real one.</summary>
    private string UnitDirectory => Path.Combine(_workspace, "home", ".config", "systemd", "user");

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    public static TheoryData<string> Families => ["windows", "linux", "other"];

    private static ForgePromotePlatform Platform(string family) => family switch
    {
        "windows" => ForgePromotePlatform.Windows,
        "linux" => ForgePromotePlatform.Linux,
        _ => ForgePromotePlatform.Other,
    };

    // ── installing ──

    /// <summary>
    /// D-01/D-02/D-03: installing registers the team under the name its folder gives it — the
    /// task « Orkeon ma-veille », the timer orkeon-ma-veille.timer, the cron line marked
    /// « # orkeon:ma-veille » — running its own launcher, and records what was installed —
    /// expression, family, names, folder, date — in schedule/installed.json, beside the artifacts
    /// it describes: forge.json keeps the declared schedule alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task Installing_registers_the_team_under_its_folder_name_and_records_it(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);

        var (exitCode, events) = await RunAsync(host, "schedule", Team);

        Assert.Equal(0, exitCode);
        var state = Assert.Single(events);
        Assert.Equal("schedule.state", Kind(state));
        Assert.Equal("installed", state.GetProperty("state").GetString());
        Assert.Equal("daily@07:30", state.GetProperty("expression").GetString());
        Assert.Equal(family, state.GetProperty("family").GetString());
        Assert.Equal(Team, state.GetProperty("path").GetString());
        Assert.Equal(ExpectedNames(platform, "ma-veille"), state.GetProperty("names").EnumerateArray().Select(n => n.GetString()));
        Assert.True(IsRegistered(os, platform, "ma-veille", Team));

        Assert.True(File.Exists(InstallationRecord(Team)));
        var installed = ForgeScheduleInstallation.TryRead(Team)!;
        Assert.Equal("daily@07:30", installed.Expression);
        Assert.Equal(family, installed.Family);
        Assert.Equal(ExpectedNames(platform, "ma-veille"), installed.Names);
        Assert.Equal(Team, installed.Path);
        Assert.Equal("2026-09-24T10:00:00Z", installed.InstalledAt);
        Assert.Equal(["expression"], ScheduleBlockKeys(Team));
        Assert.Equal("daily@07:30", ForgeTeamRecord.TryRead(Team)!.Schedule!.Expression);
    }

    /// <summary>
    /// The record of what was installed is read in schedule/installed.json and nowhere
    /// else — the check and the removal act on the names it holds; without it, the folder installed
    /// nothing as far as they know, and the OS is not even asked. The removal takes it with
    /// schedule/, and leaves forge.json declaring no schedule, as before.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task The_check_and_the_removal_read_the_record_in_schedule_and_the_removal_takes_it(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        var record = InstallationRecord(Team);
        var aside = Path.Combine(_workspace, "installed.json");
        Assert.True(File.Exists(record));

        File.Move(record, aside);
        os.Invocations.Clear();
        var withoutRecord = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);
        Assert.Equal("absent", withoutRecord.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.NotInstalled, withoutRecord.GetProperty("reason").GetString());
        Assert.Empty(os.Invocations);

        File.Move(aside, record);
        Assert.Equal("installed", Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events).GetProperty("state").GetString());

        var removal = Assert.Single((await RunAsync(host, "unschedule", Team)).Events);
        Assert.True(removal.GetProperty("removed").GetBoolean());
        Assert.Equal(0, RegistrationCount(os, platform));
        Assert.False(File.Exists(record));
        Assert.False(Directory.Exists(Path.Combine(Team, ForgePromoter.ScheduleDirectoryName)));
        Assert.Null(ForgeTeamRecord.TryRead(Team)!.Schedule);
    }

    /// <summary>D-01: installing again is reinstalling — one registration, and the check says it is installed.</summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task Installing_twice_leaves_one_registration_and_the_check_says_installed(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);

        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        var (exitCode, events) = await RunAsync(host, "schedule", Team, "--check");

        Assert.Equal(0, exitCode);
        Assert.Equal("installed", Assert.Single(events).GetProperty("state").GetString());
        Assert.Equal(1, RegistrationCount(os, platform));
    }

    /// <summary>
    /// D-01: removing unregisters, deletes schedule/ — the record of what was installed with it — and
    /// the forge.json block; removing again finds nothing and still succeeds — nothing to remove is a
    /// success.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task Removing_unregisters_and_cleans_the_folder_and_removing_again_is_a_success(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.True(File.Exists(InstallationRecord(Team)));

        var (exitCode, events) = await RunAsync(host, "unschedule", Team);

        Assert.Equal(0, exitCode);
        var state = Assert.Single(events);
        Assert.Equal("absent", state.GetProperty("state").GetString());
        Assert.True(state.GetProperty("removed").GetBoolean());
        Assert.Equal(0, RegistrationCount(os, platform));
        Assert.False(Directory.Exists(Path.Combine(Team, ForgePromoter.ScheduleDirectoryName)));
        Assert.Null(ForgeTeamRecord.TryRead(Team)!.Schedule);
        Assert.NotNull(ForgeTeamRecord.TryRead(Team)!.SessionId);

        var (again, second) = await RunAsync(host, "unschedule", Team);
        Assert.Equal(0, again);
        Assert.False(Assert.Single(second).GetProperty("removed").GetBoolean());
    }

    /// <summary>A folder that never installed its schedule checks absent, and says why.</summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_schedule_never_installed_checks_absent(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);

        var (exitCode, events) = await RunAsync(host, "schedule", Team, "--check");

        Assert.Equal(0, exitCode);
        var state = Assert.Single(events);
        Assert.Equal("absent", state.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.NotInstalled, state.GetProperty("reason").GetString());
        // No record, no name to ask about: the check never guesses one (D-03).
        Assert.Empty(os.Invocations);
    }

    /// <summary>
    /// D-04: the OS refuses — a policy, no user session, a crontab it will not write — and the verb
    /// fails with a typed error that carries the command a person can run instead; nothing is recorded.
    /// </summary>
    [Theory]
    [InlineData("windows", "schtasks /Create", "ERROR: Access is denied.")]
    [InlineData("linux", "systemctl daemon-reload", "Failed to connect to bus: No medium found")]
    [InlineData("other", "crontab -", "crontab: you are not allowed to use this program")]
    public async Task An_os_refusal_is_a_typed_error_with_the_manual_command(string family, string refused, string message)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        os.Refusals[refused] = message;

        var (exitCode, events) = await RunAsync(host, "schedule", Team);

        Assert.Equal(1, exitCode);
        var error = Assert.Single(events);
        Assert.Equal("error", Kind(error));
        Assert.Equal(ForgeErrorCodes.ScheduleRefused, error.GetProperty("code").GetString());
        Assert.Contains(message, error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(ForgeScheduleAdapters.ManualInstallCommand(platform, Team, "ma-veille"), error.GetProperty("command").GetString());
        Assert.True(error.GetProperty("terminal").GetBoolean());
        Assert.Null(ForgeScheduleInstallation.TryRead(Team));
        Assert.False(File.Exists(InstallationRecord(Team)));
        Assert.Equal(0, RegistrationCount(os, platform));
    }

    /// <summary>D-04: a scheduler that is not installed at all — no crontab, no systemctl — is a refusal like any other.</summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_missing_scheduler_is_a_refusal_with_the_manual_command(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        os.MissingPrograms.UnionWith([WindowsTaskScheduleAdapter.Program, SystemdUserScheduleAdapter.Program, CronScheduleAdapter.Program]);

        var (exitCode, events) = await RunAsync(host, "schedule", Team);

        Assert.Equal(1, exitCode);
        var error = Assert.Single(events);
        Assert.Equal(ForgeErrorCodes.ScheduleRefused, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("command").GetString()));
    }

    /// <summary>
    /// D-04: every command is a binary and a list of arguments — schtasks, systemctl, crontab —
    /// never a shell, and never a command line assembled from the folder's path.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task No_command_goes_through_a_shell(string family)
    {
        var platform = Platform(family);
        // A folder name a shell would split and interpret, spaces, quote and ampersand included.
        var team = Path.Combine(_workspace, "teams", "l'équipe & co");
        PromoteScheduled(team, platform);
        var (os, host) = Machine(platform);

        Assert.Equal(0, (await RunAsync(host, "schedule", team)).ExitCode);
        Assert.Equal(0, (await RunAsync(host, "schedule", team, "--check")).ExitCode);
        Assert.Equal(0, (await RunAsync(host, "unschedule", team)).ExitCode);

        Assert.NotEmpty(os.Invocations);
        Assert.All(os.Invocations, invocation =>
        {
            Assert.Contains(invocation.FileName, new[] { WindowsTaskScheduleAdapter.Program, SystemdUserScheduleAdapter.Program, CronScheduleAdapter.Program });
            Assert.DoesNotContain(invocation.Arguments, argument => argument is "-c" or "/c" or "/C");
            Assert.DoesNotContain(invocation.Arguments, argument => argument.Contains("&&", StringComparison.Ordinal) || argument.Contains('|'));
        });
    }

    // ── the families' own details ──

    /// <summary>
    /// D-02, cron: the team's line is marked « # orkeon:ma-veille »; the user's own lines are read
    /// and written back exactly as they were, around it and after it is removed.
    /// </summary>
    [Fact]
    public async Task The_cron_line_carries_its_marker_and_the_users_own_lines_stay_as_they_were()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Other);
        var (os, host) = Machine(ForgePromotePlatform.Other);
        const string mine = "MAILTO=me@example.org\n15 3 * * 1 /usr/local/bin/backup # orkeon:ma-veille-copy\n";
        os.Crontab = mine;

        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);

        var lines = os.Crontab!.TrimEnd('\n').Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("MAILTO=me@example.org", lines[0]);
        Assert.Equal("15 3 * * 1 /usr/local/bin/backup # orkeon:ma-veille-copy", lines[1]);
        Assert.Equal($"30 7 * * * {CronQuoted(Path.Combine(Team, "run.sh"))} # orkeon:ma-veille", lines[2]);

        Assert.Equal(0, (await RunAsync(host, "unschedule", Team)).ExitCode);
        Assert.Equal(mine, os.Crontab);
        Assert.All(os.Invocations, invocation => Assert.Equal(CronScheduleAdapter.Program, invocation.FileName));
        Assert.Contains(os.Invocations, invocation => invocation.Arguments is ["-"] && invocation.StandardInput is not null);
    }

    /// <summary>A crontab that cannot be read is never written over: the user's own lines would be lost.</summary>
    [Fact]
    public async Task A_crontab_that_cannot_be_read_is_never_written_over()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Other);
        var (os, host) = Machine(ForgePromotePlatform.Other);
        os.Refusals["crontab -l"] = "crontab: cannot open your crontab: Permission denied";

        var (exitCode, events) = await RunAsync(host, "schedule", Team);

        Assert.Equal(1, exitCode);
        Assert.Equal(ForgeErrorCodes.ScheduleRefused, Assert.Single(events).GetProperty("code").GetString());
        Assert.DoesNotContain(os.Invocations, invocation => invocation.Arguments is ["-"]);
    }

    /// <summary>D-02, systemd: the units are copied into the user's unit directory, and an install the manager refuses leaves none behind.</summary>
    [Fact]
    public async Task The_units_land_in_the_user_directory_and_a_refused_install_leaves_none()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Linux);
        var (os, host) = Machine(ForgePromotePlatform.Linux);

        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.Contains($"ExecStart={SystemdQuoted(Path.Combine(Team, "run.sh"))}\n",
            await File.ReadAllTextAsync(Path.Combine(UnitDirectory, "orkeon-ma-veille.service"), TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
        Assert.Equal(
            ["--user daemon-reload", "--user enable --now orkeon-ma-veille.timer"],
            os.Invocations.Where(i => i.Arguments[1] is "daemon-reload" or "enable").Select(i => string.Join(' ', i.Arguments)));

        Assert.Equal(0, (await RunAsync(host, "unschedule", Team)).ExitCode);
        Assert.False(File.Exists(Path.Combine(UnitDirectory, "orkeon-ma-veille.timer")));
        Assert.Empty(os.EnabledUnits);

        var evening = Path.Combine(_workspace, "teams", "veille-soir");
        PromoteScheduled(evening, ForgePromotePlatform.Linux);
        os.Refusals["systemctl enable"] = "Failed to connect to bus: No medium found";
        Assert.Equal(1, (await RunAsync(host, "schedule", evening)).ExitCode);
        Assert.Empty(Directory.GetFiles(UnitDirectory));
    }

    /// <summary>
    /// A service left without its timer — a unit deleted by hand — never fires: the check says to
    /// reinstall, and the removal deletes what is left without asking systemd to disable a timer
    /// that is not there, so the team stays deletable.
    /// </summary>
    [Fact]
    public async Task A_service_left_without_its_timer_is_stale_and_removable()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Linux);
        var (os, host) = Machine(ForgePromotePlatform.Linux);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        File.Delete(Path.Combine(UnitDirectory, "orkeon-ma-veille.timer"));
        os.EnabledUnits.Clear();

        var check = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);
        Assert.Equal("stale", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Disabled, check.GetProperty("reason").GetString());

        os.Invocations.Clear();
        Assert.Equal(0, (await RunAsync(host, "unschedule", Team)).ExitCode);
        Assert.False(File.Exists(Path.Combine(UnitDirectory, "orkeon-ma-veille.service")));
        Assert.DoesNotContain(os.Invocations, invocation => invocation.Arguments.Contains("disable"));
    }

    /// <summary>D-02, Windows: the task is created from schedule/windows-task.xml with /F, and read back with /Query /XML.</summary>
    [Fact]
    public async Task The_task_is_created_from_its_xml_and_read_back_to_compare_what_it_runs()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Windows);
        var (os, host) = Machine(ForgePromotePlatform.Windows);

        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.Contains(os.Invocations, i => i.Arguments.SequenceEqual(
            ["/Create", "/TN", "Orkeon ma-veille", "/XML", Path.Combine(Team, "schedule", "windows-task.xml"), "/F"]));
        Assert.Equal(Path.Combine(Team, "run.cmd"), TaskRuns(os.Tasks["Orkeon ma-veille"]));

        os.Invocations.Clear();
        Assert.Equal(0, (await RunAsync(host, "schedule", Team, "--check")).ExitCode);
        Assert.Equal(["/Query", "/TN", "Orkeon ma-veille", "/XML"], Assert.Single(os.Invocations).Arguments);

        // A laptop on battery at the chosen time still runs its team, and a run missed while the
        // machine was off happens when it next can — the systemd timer's Persistent=true.
        var task = os.Tasks["Orkeon ma-veille"];
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", task, StringComparison.Ordinal);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", task, StringComparison.Ordinal);
        Assert.Contains("<StartWhenAvailable>true</StartWhenAvailable>", task, StringComparison.Ordinal);
        Assert.DoesNotContain("<Principal", task, StringComparison.Ordinal);
    }

    /// <summary>
    /// DA-3: the card no longer asks a person to install the schedule — <c>forge schedule</c> does. And it names nothing of the machine
    /// that promoted the team — a folder made to be shared carries no path of it. The command by
    /// hand, for this machine, rides the <c>promoted</c> event, never a file.
    /// </summary>
    [Fact]
    public async Task The_card_says_who_installs_the_schedule_and_the_command_by_hand_rides_the_event()
    {
        ReadySession();
        var (_, host) = Machine(ForgePromotePlatform.Windows);

        var (exitCode, events) = await RunAsync(host, "promote", "veille", "--to", Team, "--schedule", "daily@07:30");

        Assert.Equal(0, exitCode);
        var manual = ForgeScheduleAdapters.ManualInstallCommand(ForgePromoter.DetectPlatform(), Team, "ma-veille");
        Assert.Equal(manual, Assert.Single(events, e => Kind(e) == "promoted").GetProperty("install").GetString());

        var card = await File.ReadAllTextAsync(Path.Combine(Team, ForgePromoter.CardFileName), TestContext.Current.CancellationToken);
        Assert.Contains("`orkeon forge schedule .`", card, StringComparison.Ordinal);
        Assert.Contains("`orkeon forge unschedule .`", card, StringComparison.Ordinal);
        Assert.Contains("En ligne de commande, depuis ce dossier", card, StringComparison.Ordinal);
        Assert.DoesNotContain("installez l'artefact vous-même", card, StringComparison.Ordinal);
        Assert.DoesNotContain("À la main", card, StringComparison.Ordinal);
        Assert.DoesNotContain(manual, card, StringComparison.Ordinal);
        foreach (var platform in new[] { ForgePromotePlatform.Windows, ForgePromotePlatform.Linux, ForgePromotePlatform.Other })
            Assert.DoesNotContain(ForgeScheduleAdapters.ManualInstallCommand(platform, Team, "ma-veille"), card, StringComparison.Ordinal);
        Assert.DoesNotContain(_workspace, card, StringComparison.Ordinal);
    }

    /// <summary>Without <c>--events</c> the verb speaks to a person: one line, in words.</summary>
    [Fact]
    public async Task Without_events_the_verb_says_it_in_words()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Other);
        var (_, host) = Machine(ForgePromotePlatform.Other);
        using var console = new TestConsole();

        Assert.Equal(0, await ForgeCommand.DispatchAsync(console, ["schedule", Team], _workspace, host));

        Assert.Equal("✔ scheduled (daily@07:30): orkeon:ma-veille", console.Stdout.Trim());
    }

    /// <summary>A registration disabled by hand still exists, and no longer fires: to reinstall.</summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_registration_disabled_by_hand_checks_stale(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        switch (platform)
        {
            case ForgePromotePlatform.Windows:
                os.DisabledTasks.Add("Orkeon ma-veille");
                break;
            case ForgePromotePlatform.Linux:
                os.EnabledUnits.Clear();
                break;
            default:
                os.Crontab = "#" + os.Crontab;
                break;
        }

        var state = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);

        Assert.Equal("stale", state.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Disabled, state.GetProperty("reason").GetString());
    }

    // ── a folder that moved, a copy, a name taken ──

    /// <summary>
    /// The folder was renamed by hand after its schedule was installed: the registration runs a
    /// path that is gone, under the former name. The check says it is stale; installing removes
    /// that registration — recorded, never guessed — and installs the folder under its new name.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_moved_folder_checks_stale_and_reinstalls_under_its_new_name(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        var moved = Path.Combine(_workspace, "teams", "veille-matin");
        Directory.Move(Team, moved);

        var check = Assert.Single((await RunAsync(host, "schedule", moved, "--check")).Events);
        Assert.Equal("stale", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Moved, check.GetProperty("reason").GetString());

        Assert.Equal(0, (await RunAsync(host, "schedule", moved)).ExitCode);

        Assert.False(IsRegistered(os, platform, "ma-veille", Team));
        Assert.True(IsRegistered(os, platform, "veille-matin", moved));
        Assert.Equal(1, RegistrationCount(os, platform));
        Assert.Equal(moved, ForgeScheduleInstallation.TryRead(moved)!.Path);
        Assert.Equal("installed", Assert.Single((await RunAsync(host, "schedule", moved, "--check")).Events).GetProperty("state").GetString());
    }

    /// <summary>
    /// A copy of a scheduled team, made by hand, carries its original's schedule/ — the record of what
    /// was installed included, with the folder it was made for. The registration it names
    /// is the original's, which still claims it: the copy checks absent, its removal leaves the
    /// original's in place, and installing it registers one of its own.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_copy_never_touches_its_originals_registration(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        var copy = Path.Combine(_workspace, "teams", "ma-veille-copy");
        ForgePromoter.CopyDirectory(Team, copy);
        Assert.Equal(Team, ForgeScheduleInstallation.TryRead(copy)!.Path);

        var check = Assert.Single((await RunAsync(host, "schedule", copy, "--check")).Events);
        Assert.Equal("absent", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Copy, check.GetProperty("reason").GetString());

        var (removal, removalEvents) = await RunAsync(host, "unschedule", copy);
        Assert.Equal(0, removal);
        Assert.Equal(ForgeErrorCodes.ScheduleNotOwned, removalEvents[0].GetProperty("code").GetString());
        Assert.False(removalEvents[^1].GetProperty("removed").GetBoolean());
        Assert.True(IsRegistered(os, platform, "ma-veille", Team));

        ForgePromoter.CopyDirectory(Team, Path.Combine(_workspace, "teams", "ma-veille-copy-2"));
        var second = Path.Combine(_workspace, "teams", "ma-veille-copy-2");
        Assert.Equal(0, (await RunAsync(host, "schedule", second)).ExitCode);
        Assert.True(IsRegistered(os, platform, "ma-veille", Team));
        Assert.True(IsRegistered(os, platform, "ma-veille-copy-2", second));
        Assert.Equal(2, RegistrationCount(os, platform));
        Assert.Equal(second, ForgeScheduleInstallation.TryRead(second)!.Path);
        Assert.Equal(Team, ForgeScheduleInstallation.TryRead(Team)!.Path);
    }

    /// <summary>
    /// An install regenerates the artifacts of a copy or of a moved folder — and keeps the
    /// record of what was installed, read before the regeneration: the system refusing the new
    /// registration afterwards forgets nothing. The copy still checks as a copy; the moved folder
    /// still knows the names it installed under, which the next install removes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task Artifacts_regenerated_for_a_copy_or_a_moved_folder_leave_the_record_in_place(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        var original = await File.ReadAllBytesAsync(InstallationRecord(Team), TestContext.Current.CancellationToken);

        // A copy made by hand, its original still where it was.
        var copy = Path.Combine(_workspace, "teams", "ma-veille-copy");
        ForgePromoter.CopyDirectory(Team, copy);
        RefuseEveryChange(os, platform);
        Assert.Equal(1, (await RunAsync(host, "schedule", copy)).ExitCode);
        Assert.Equal(original, await File.ReadAllBytesAsync(InstallationRecord(copy), TestContext.Current.CancellationToken));
        Assert.Contains("orkeon-ma-veille-copy.service", ScheduleFiles(copy));
        Assert.DoesNotContain("orkeon-ma-veille.service", ScheduleFiles(copy));
        os.Refusals.Clear();
        Assert.Equal(ForgeScheduleReasons.Copy,
            Assert.Single((await RunAsync(host, "schedule", copy, "--check")).Events).GetProperty("reason").GetString());

        // The original moved by hand: the names it installed under stay known.
        var moved = Path.Combine(_workspace, "teams", "veille-matin");
        Directory.Move(Team, moved);
        RefuseEveryChange(os, platform);
        Assert.Equal(1, (await RunAsync(host, "schedule", moved)).ExitCode);
        Assert.Equal(original, await File.ReadAllBytesAsync(InstallationRecord(moved), TestContext.Current.CancellationToken));
        Assert.Contains("orkeon-veille-matin.service", ScheduleFiles(moved));
        os.Refusals.Clear();

        Assert.Equal(0, (await RunAsync(host, "schedule", moved)).ExitCode);
        Assert.False(IsRegistered(os, platform, "ma-veille", Team));
        Assert.True(IsRegistered(os, platform, "veille-matin", moved));
        Assert.Equal(1, RegistrationCount(os, platform));
        Assert.Equal(moved, ForgeScheduleInstallation.TryRead(moved)!.Path);
    }

    /// <summary>
    /// Two team folders of the same name in two places take the same scheduler name: the second
    /// is refused, and the first team's registration is never replaced.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task A_name_another_team_holds_is_never_replaced(string family)
    {
        var platform = Platform(family);
        PromoteScheduled(Team, platform);
        var elsewhere = Path.Combine(_workspace, "elsewhere", "ma-veille");
        PromoteScheduled(elsewhere, platform);
        var (os, host) = Machine(platform);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);

        var (exitCode, events) = await RunAsync(host, "schedule", elsewhere);

        Assert.Equal(1, exitCode);
        var error = Assert.Single(events);
        Assert.Equal(ForgeErrorCodes.ScheduleNameTaken, error.GetProperty("code").GetString());
        Assert.Contains(Team, error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.True(IsRegistered(os, platform, "ma-veille", Team));
    }

    // ── the promotion's part ──

    /// <summary>D-03: the promotion records the declared schedule in forge.json; a promotion without one records none.</summary>
    [Fact]
    public void The_promotion_records_the_declared_schedule_and_nothing_when_there_is_none()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Linux, "hourly");
        Assert.Equal("hourly", ForgeTeamRecord.TryRead(Team)!.Schedule!.Expression);
        Assert.Equal(["expression"], ScheduleBlockKeys(Team));
        Assert.Null(ForgeScheduleInstallation.TryRead(Team));
        Assert.False(File.Exists(InstallationRecord(Team)));

        var bare = Path.Combine(_workspace, "teams", "sans-planification");
        ForgePromoter.Promote(ReadySession(), bare, schedule: null, settingsPath: null, copySettings: false, ForgePromotePlatform.Linux, Now);
        Assert.Null(ForgeTeamRecord.TryRead(bare)!.Schedule);
    }

    /// <summary>
    /// A re-adoption rewrites forge.json and schedule/ and keeps the record of what was installed —
    /// the names are the only way back to the registration (Schedule/installed.json, the
    /// one file of schedule/ it keeps). One that drops the schedule touches no OS: it warns that the
    /// registration still runs the team, and the check calls it stale until it is removed.
    /// </summary>
    [Fact]
    public async Task A_readoption_keeps_the_installation_record_and_one_that_drops_the_schedule_warns()
    {
        var session = PromoteScheduled(Team, ForgePromotePlatform.Linux);
        var (os, host) = Machine(ForgePromotePlatform.Linux);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        session.Document.PromotedTo = Team;
        session.SetState(ForgeState.Ready);
        session.SetStatus(ForgeSessionStatus.Ready);
        session.Save(Now);
        var invocations = os.Invocations.Count;

        var (exitCode, events) = await RunAsync(host, "promote", session.Document.Slug, "--to", Team);

        Assert.Equal(0, exitCode);
        Assert.Equal(invocations, os.Invocations.Count);
        var warning = Assert.Single(events, e => Kind(e) == "warning");
        Assert.Equal(ForgeErrorCodes.ScheduleStillInstalled, warning.GetProperty("code").GetString());
        Assert.Contains("forge unschedule", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Null(ForgeTeamRecord.TryRead(Team)!.Schedule);
        Assert.Equal([ConventionalNames.ScheduleInstallationFile],
            Directory.GetFileSystemEntries(Path.Combine(Team, ForgePromoter.ScheduleDirectoryName)).Select(Path.GetFileName));
        Assert.Equal(Team, ForgeScheduleInstallation.TryRead(Team)!.Path);

        var check = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);
        Assert.Equal("stale", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Undeclared, check.GetProperty("reason").GetString());

        Assert.Equal(0, (await RunAsync(host, "unschedule", Team)).ExitCode);
        Assert.Empty(os.EnabledUnits);
    }

    /// <summary>A re-adoption that changes the schedule leaves the registration of the former one: stale until reinstalled.</summary>
    [Fact]
    public async Task A_readoption_that_changes_the_schedule_checks_stale_until_reinstalled()
    {
        var session = PromoteScheduled(Team, ForgePromotePlatform.Windows);
        var (_, host) = Machine(ForgePromotePlatform.Windows);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        session.Document.PromotedTo = Team;
        Assert.True(ForgeSchedule.TryParse("hourly", out var hourly, out _));
        var record = await File.ReadAllBytesAsync(InstallationRecord(Team), TestContext.Current.CancellationToken);

        ForgePromoter.Promote(session, Team, hourly, null, false, ForgePromotePlatform.Windows, Now);

        Assert.Equal(record, await File.ReadAllBytesAsync(InstallationRecord(Team), TestContext.Current.CancellationToken));
        Assert.Equal(["expression"], ScheduleBlockKeys(Team));
        var check = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);
        Assert.Equal("stale", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Changed, check.GetProperty("reason").GetString());
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.Equal("installed", Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events).GetProperty("state").GetString());
    }

    /// <summary>A folder that declares no schedule has nothing to install: said, with the code.</summary>
    [Fact]
    public async Task A_folder_that_declares_no_schedule_cannot_be_scheduled()
    {
        ForgePromoter.Promote(ReadySession(), Team, schedule: null, settingsPath: null, copySettings: false, ForgePromotePlatform.Linux, Now);
        var (os, host) = Machine(ForgePromotePlatform.Linux);

        var (exitCode, events) = await RunAsync(host, "schedule", Team);

        Assert.Equal(1, exitCode);
        Assert.Equal(ForgeErrorCodes.ScheduleNone, Assert.Single(events).GetProperty("code").GetString());
        Assert.Empty(os.Invocations);

        var (missing, missingEvents) = await RunAsync(host, "unschedule", Path.Combine(_workspace, "nowhere"));
        Assert.Equal(1, missing);
        Assert.Equal(ForgeErrorCodes.TeamUnreadable, Assert.Single(missingEvents).GetProperty("code").GetString());
        Assert.True(Assert.Single(missingEvents).GetProperty("terminal").GetBoolean());
    }

    /// <summary>
    /// The schedule/ of a copied folder names its original's launcher and name: installing
    /// regenerates it for the folder as it is now, and never registers another folder's launcher.
    /// </summary>
    [Fact]
    public async Task Installing_regenerates_artifacts_that_describe_another_folder()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Linux);
        var copy = Path.Combine(_workspace, "teams", "ma-veille-copy");
        ForgePromoter.CopyDirectory(Team, copy);
        var (os, host) = Machine(ForgePromotePlatform.Linux);

        Assert.Equal(0, (await RunAsync(host, "schedule", copy)).ExitCode);

        var schedule = Path.Combine(copy, ForgePromoter.ScheduleDirectoryName);
        Assert.False(File.Exists(Path.Combine(schedule, "orkeon-ma-veille.service")));
        Assert.Contains($"ExecStart={SystemdQuoted(Path.Combine(copy, "run.sh"))}\n",
            await File.ReadAllTextAsync(Path.Combine(schedule, "orkeon-ma-veille-copy.service"), TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
        Assert.Contains("orkeon-ma-veille-copy.timer", os.EnabledUnits);
    }

    // ── The line that runs a scheduled launcher ──

    /// <summary>
    /// Decision 6: the task runs <c>cmd.exe</c> itself — <c>/d</c> no AutoRun command, <c>/v:off</c>
    /// a <c>!</c> kept, <c>/s</c> the first and the last quote removed and they alone — on the
    /// launcher's path, its one argument: the model of that reading gives the path back whole,
    /// whatever it holds. Nothing to reinstall when the launcher is written again.
    /// </summary>
    [Theory]
    [MemberData(nameof(HostileLauncherInputs.LauncherDirectoryData), MemberType = typeof(HostileLauncherInputs))]
    public void The_task_runs_cmd_on_the_launcher_whatever_its_path_holds(string directory)
    {
        var launcher = directory + "run.cmd";
        Assert.True(ForgeSchedule.TryParse("daily@07:30", out var daily, out _));

        var xml = ForgePromoter.WindowsTaskDefinition("equipe", launcher, daily!, Now);

        var exec = XDocument.Parse(xml).Descendants().Single(e => e.Name.LocalName == "Exec");
        Assert.Equal(@"%SystemRoot%\System32\cmd.exe", exec.Elements().Single(e => e.Name.LocalName == "Command").Value);
        var arguments = exec.Elements().Single(e => e.Name.LocalName == "Arguments").Value;
        Assert.Equal($"/d /v:off /s /c \"\"{launcher}\"\"", arguments);
        Assert.Equal(launcher, CmdBatchModel.SlashCProgram(arguments));

        var probe = WindowsTaskScheduleAdapter.ReadTask(xml);
        Assert.Equal(launcher, probe.Launcher);
        Assert.False(probe.Outdated);
    }

    /// <summary>
    /// A task an earlier version registered — <c>run.cmd</c> as its command, whose quotes
    /// <c>cmd /c</c> keeps or strips by what the path holds — reads « to reinstall », which the
    /// card offers; installing again writes the current form.
    /// </summary>
    [Fact]
    public async Task A_task_of_the_former_form_reads_to_reinstall_and_installing_again_writes_the_current_one()
    {
        PromoteScheduled(Team, ForgePromotePlatform.Windows);
        var (os, host) = Machine(ForgePromotePlatform.Windows);
        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        os.Tasks["Orkeon ma-veille"] = FormerTask(Path.Combine(Team, "run.cmd"));

        var check = Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events);
        Assert.Equal("stale", check.GetProperty("state").GetString());
        Assert.Equal(ForgeScheduleReasons.Outdated, check.GetProperty("reason").GetString());

        Assert.Equal(0, (await RunAsync(host, "schedule", Team)).ExitCode);
        Assert.True(IsRegistered(os, ForgePromotePlatform.Windows, "ma-veille", Team));
        Assert.Equal("installed", Assert.Single((await RunAsync(host, "schedule", Team, "--check")).Events).GetProperty("state").GetString());
    }

    /// <summary>
    /// The <c>schedule/</c> an earlier version wrote — the task's command, <c>ExecStart</c> and the
    /// cron line unescaped — is written again before an install, for a folder whose path systemd,
    /// cron and the shell would each misread.
    /// </summary>
    [Theory]
    [MemberData(nameof(Families))]
    public async Task Artifacts_of_the_former_form_are_written_again_before_an_install(string family)
    {
        var platform = Platform(family);
        var team = Path.Combine(_workspace, "R&D 100% $x", "ma-veille");
        PromoteScheduled(team, platform);
        var schedule = Path.Combine(team, ForgePromoter.ScheduleDirectoryName);
        var cancellation = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(schedule, "windows-task.xml"), FormerTask(Path.Combine(team, "run.cmd")), cancellation);
        await File.WriteAllTextAsync(Path.Combine(schedule, "orkeon-ma-veille.service"),
            $"[Unit]\nDescription=Orkeon crew 'ma-veille'\n\n[Service]\nType=oneshot\nExecStart=\"{Path.Combine(team, "run.sh")}\"\n", cancellation);
        await File.WriteAllTextAsync(Path.Combine(schedule, "cron.txt"),
            $"30 7 * * * \"{Path.Combine(team, "run.sh").Replace("%", "\\%", StringComparison.Ordinal)}\" # orkeon:ma-veille\n", cancellation);
        var (os, host) = Machine(platform);

        Assert.Equal(0, (await RunAsync(host, "schedule", team)).ExitCode);

        Assert.True(IsRegistered(os, platform, "ma-veille", team));
    }

    /// <summary>
    /// Decision 6, systemd: <c>ExecStart</c> escapes what systemd reads in a quoted word — a
    /// backslash and a quote as in C, <c>%</c> as a specifier, <c>$</c> as a variable — and the
    /// adapter reads the launcher back, from the former, unescaped form too.
    /// </summary>
    [Fact]
    public void The_service_escapes_the_launcher_for_systemd_and_reads_it_back()
    {
        const string Launcher = "/home/zoé/R&D 100%/$x \"y\" a\\b/équipe/run.sh";

        var unit = ForgePromoter.SystemdService("equipe", Launcher);

        Assert.Contains("\nExecStart=\"/home/zoé/R&D 100%%/$$x \\\"y\\\" a\\\\b/équipe/run.sh\"\n", unit, StringComparison.Ordinal);
        Assert.Equal(Launcher, SystemdUserScheduleAdapter.ExecStartLauncher(unit));
        Assert.Equal("/home/zoé/équipe/run.sh", SystemdUserScheduleAdapter.ExecStartLauncher("[Service]\nExecStart=\"/home/zoé/équipe/run.sh\"\n"));
    }

    /// <summary>
    /// Decision 6, cron: the line puts the launcher between single quotes — the shell cron hands it
    /// to expands nothing there — and escapes every <c>%</c>, cron's line separator; the adapter
    /// reads it back, and the former double-quoted line too.
    /// </summary>
    [Fact]
    public void The_cron_line_quotes_the_launcher_for_the_shell_and_reads_it_back()
    {
        const string Launcher = "/home/zoé/R&D 100%/$x \"y\" o'b/équipe/run.sh";
        Assert.True(ForgeSchedule.TryParse("hourly", out var hourly, out _));

        var job = CronJob(ForgePromoter.CronFile("equipe", Launcher, hourly!));

        Assert.Equal("0 * * * * '/home/zoé/R&D 100\\%/$x \"y\" o'\\''b/équipe/run.sh' # orkeon:equipe", job);
        Assert.Equal(Launcher, CronScheduleAdapter.QuotedPath(job));
        Assert.Equal("/home/zoé/100%/run.sh", CronScheduleAdapter.QuotedPath("0 * * * * \"/home/zoé/100\\%/run.sh\" # orkeon:equipe"));
    }

    /// <summary>The cron command, as cron hands it to <c>/bin/sh</c>, runs the launcher of a folder the shell would misread.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void The_cron_command_runs_the_launcher_through_the_shell()
    {
        Assert.SkipUnless(PosixLauncherShell.IsAvailable, "cron's shell is /bin/sh.");
        var team = Path.Combine(_workspace, "R&D 100% $x \"y\" o'b `z`", "équipe");
        Directory.CreateDirectory(team);
        var launcher = Path.Combine(team, "run.sh");
        File.WriteAllText(launcher, "#!/bin/sh\nprintf 'ran:%s' \"$0\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.True(ForgeSchedule.TryParse("hourly", out var hourly, out _));

        // cron: five fields, then the command — an escaped % is a %, the rest goes to /bin/sh -c.
        var job = CronJob(ForgePromoter.CronFile("equipe", launcher, hourly!));
        var command = string.Join(' ', job.Split(' ').Skip(5)).Replace("\\%", "%", StringComparison.Ordinal);
        var startInfo = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, error);
        Assert.Equal("ran:" + launcher, output);
    }

    // ── the grammar ──

    /// <summary>The two verbs take the team folder, and nothing but --events — and --check for schedule.</summary>
    [Fact]
    public void Schedule_and_unschedule_take_the_team_folder_and_only_events_and_check()
    {
        var schedule = ForgeCommandOptions.Parse(["schedule", "/teams/veille", "--check", "--events", "jsonl"]);
        Assert.Null(schedule.Error);
        Assert.Equal("/teams/veille", schedule.ScheduleDirectory);
        Assert.True(schedule.Check);
        Assert.True(schedule.Events);

        var unschedule = ForgeCommandOptions.Parse(["unschedule", "/teams/veille"]);
        Assert.Null(unschedule.Error);
        Assert.Equal("/teams/veille", unschedule.UnscheduleDirectory);

        Assert.Contains("needs the team folder", ForgeCommandOptions.Parse(["schedule"]).Error, StringComparison.Ordinal);
        Assert.Contains("needs the team folder", ForgeCommandOptions.Parse(["schedule", "--check"]).Error, StringComparison.Ordinal);
        Assert.Contains("needs the team folder", ForgeCommandOptions.Parse(["unschedule"]).Error, StringComparison.Ordinal);
        Assert.Contains("--check only applies to `forge schedule`", ForgeCommandOptions.Parse(["unschedule", "/t", "--check"]).Error, StringComparison.Ordinal);
        Assert.Contains("--check only applies to `forge schedule`", ForgeCommandOptions.Parse(["une veille", "--check"]).Error, StringComparison.Ordinal);
        Assert.Contains("take no option but --events", ForgeCommandOptions.Parse(["schedule", "/t", "--dry"]).Error, StringComparison.Ordinal);
        Assert.Contains("take no option but --events", ForgeCommandOptions.Parse(["unschedule", "/t", "de trop"]).Error, StringComparison.Ordinal);
        Assert.Contains("only apply to `forge promote`", ForgeCommandOptions.Parse(["schedule", "/t", "--schedule", "hourly"]).Error, StringComparison.Ordinal);
        Assert.Contains("--read only applies", ForgeCommandOptions.Parse(["schedule", "/t", "--read", "/d"]).Error, StringComparison.Ordinal);
        // Only the first argument is a verb.
        Assert.Equal("veille schedule", ForgeCommandOptions.Parse(["veille", "schedule"]).Need);
    }

    // ── helpers ──

    private ForgeSession ReadySession(string slug = "veille")
    {
        var session = ForgeSession.Create(_workspace, slug);
        session.Document.Title = "Résumer chaque matin les nouvelles offres";
        Assert.True(ForgeBrief.TryParse(ForgeDocuments.ValidBrief, out var brief, out _));
        session.SaveArtifact(ForgeSession.BriefFileName, brief!);

        var crew = Path.Combine(session.Directory, ForgeYamlRenderer.CrewDirectoryName);
        Directory.CreateDirectory(Path.Combine(crew, "agents"));
        File.WriteAllText(Path.Combine(crew, "config.yaml"), "name: veille\n");
        File.WriteAllText(Path.Combine(crew, "agents", "collecteur.yaml"), "role: Collecteur\n");

        session.SetState(ForgeState.Ready);
        session.SetStatus(ForgeSessionStatus.Ready);
        session.Save(Now);
        return session;
    }

    /// <summary>A team promoted into <paramref name="destination"/> with <paramref name="schedule"/>, as <paramref name="platform"/> would.</summary>
    private ForgeSession PromoteScheduled(string destination, ForgePromotePlatform platform, string schedule = "daily@07:30")
    {
        Assert.True(ForgeSchedule.TryParse(schedule, out var parsed, out _));
        var session = ReadySession();
        ForgePromoter.Promote(session, destination, parsed, settingsPath: null, copySettings: false, platform, Now);
        return session;
    }

    private (FakeScheduleOs Os, ForgeScheduleHost Host) Machine(ForgePromotePlatform platform)
    {
        var os = new FakeScheduleOs(UnitDirectory);
        return (os, new ForgeScheduleHost(ForgeScheduleAdapters.For(platform, os, UnitDirectory), () => Now));
    }

    private async Task<(int ExitCode, List<JsonElement> Events)> RunAsync(ForgeScheduleHost host, params string[] args)
    {
        using var console = new TestConsole();
        var exitCode = await ForgeCommand.DispatchAsync(console, [.. args, "--events", "jsonl"], _workspace, host);
        return (exitCode, Events(console.Stdout));
    }

    private static IReadOnlyList<string> ExpectedNames(ForgePromotePlatform platform, string name) => platform switch
    {
        ForgePromotePlatform.Windows => [$"Orkeon {name}"],
        ForgePromotePlatform.Linux => [$"orkeon-{name}.timer", $"orkeon-{name}.service"],
        _ => [$"orkeon:{name}"],
    };

    /// <summary>Whether the OS holds <paramref name="name"/>'s registration, running <paramref name="team"/>'s launcher.</summary>
    private bool IsRegistered(FakeScheduleOs os, ForgePromotePlatform platform, string name, string team) => platform switch
    {
        ForgePromotePlatform.Windows =>
            os.Tasks.TryGetValue($"Orkeon {name}", out var xml) && TaskRuns(xml) == Path.Combine(team, "run.cmd"),
        ForgePromotePlatform.Linux =>
            os.EnabledUnits.Contains($"orkeon-{name}.timer")
            && File.ReadAllText(Path.Combine(UnitDirectory, $"orkeon-{name}.service"))
                .Contains($"ExecStart={SystemdQuoted(Path.Combine(team, "run.sh"))}\n", StringComparison.Ordinal),
        _ =>
            (os.Crontab ?? "").Split('\n').Any(line =>
                CronScheduleAdapter.IsTagged(line, $"orkeon:{name}")
                && line.Contains($" {CronQuoted(Path.Combine(team, "run.sh"))} ", StringComparison.Ordinal)),
    };

    private static int RegistrationCount(FakeScheduleOs os, ForgePromotePlatform platform) => platform switch
    {
        ForgePromotePlatform.Windows => os.Tasks.Count,
        ForgePromotePlatform.Linux => os.EnabledUnits.Count,
        _ => (os.Crontab ?? "").Split('\n').Count(line => line.Contains("# orkeon:", StringComparison.Ordinal)),
    };

    /// <summary>Where <c>forge schedule</c> records what it installed.</summary>
    private static string InstallationRecord(string team) =>
        Path.Combine(team, ConventionalNames.ScheduleDirectory, ConventionalNames.ScheduleInstallationFile);

    /// <summary>The keys of forge.json's <c>schedule</c> block, as the file spells them.</summary>
    private static List<string> ScheduleBlockKeys(string team) =>
        [.. ((JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(team, ForgeTeamRecord.FileName)))!["schedule"]!).Select(property => property.Key)];

    /// <summary>The system refuses every change — a new registration, and the removal of a former one.</summary>
    private static void RefuseEveryChange(FakeScheduleOs os, ForgePromotePlatform platform)
    {
        switch (platform)
        {
            case ForgePromotePlatform.Windows:
                os.Refusals["schtasks /Create"] = "ERROR: Access is denied.";
                os.Refusals["schtasks /Delete"] = "ERROR: Access is denied.";
                break;
            case ForgePromotePlatform.Linux:
                os.Refusals["systemctl enable"] = "Failed to connect to bus: No medium found";
                os.Refusals["systemctl disable"] = "Failed to connect to bus: No medium found";
                break;
            default:
                os.Refusals["crontab -"] = "crontab: you are not allowed to use this program";
                break;
        }
    }

    /// <summary>The files of a folder's schedule/, by name.</summary>
    private static List<string?> ScheduleFiles(string team) =>
        [.. Directory.GetFiles(Path.Combine(team, ForgePromoter.ScheduleDirectoryName)).Select(Path.GetFileName)];

    private static string? Kind(JsonElement e) => e.GetProperty("kind").GetString();

    private static List<JsonElement> Events(string stdout) => stdout
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonElement.Parse(line))
        .ToList();
}
