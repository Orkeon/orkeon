using Orkeon.Application.Interfaces.Security;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Infrastructure.Security;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tools.Code.Confinement;
using Orkeon.Tools.Code.Sessions;
using Orkeon.Tools.Code.Tests.Doubles;

namespace Orkeon.Tools.Code.Tests;

/// <summary>
/// The access class a <c>shell_command</c> call declares (#494), and the verdict the mode gate draws from it:
/// a <c>run</c> of a default read-only command is a read when the tool can state where it reads (#497), everything
/// else executes.
/// </summary>
public sealed class ShellCommandToolAccessTests
{
    private static readonly string[] s_extraMake = ["make"];

    // One mount, /workspace, which is the working directory; a nested mount when a test asks for one.
    private static FakeFileSystemService Workspace(params string[] otherMounts)
    {
        var fileSystem = new FakeFileSystemService().AddMount("/workspace");
        foreach (var mount in otherMounts)
            fileSystem.AddMount(mount);
        fileSystem.WorkingDirectory = "/workspace";
        return fileSystem.AddDirectory("/workspace").AddDirectory("/workspace/src");
    }

    // Unconfined by default; confined, a bubblewrap view built from the mounts (a git call reads only there).
    private static ShellCommandTool Tool(
        bool allowInterpreters = false, IEnumerable<string>? extra = null, FakeFileSystemService? fileSystem = null, bool confined = false)
 =>
        new(fileSystem ?? Workspace(), allowInterpreters: allowInterpreters, extraAllowedCommands: extra)
        {
            Confinement = confined ? new ShellConfinementOptions { Mode = ShellConfinementMode.Bubblewrap } : TestConfinement.Off(),
            Sandbox = confined ? SandboxNamed("bubblewrap") : null,
            // A git recent enough for the whole safe set, whatever the host has (see ShellCommandToolGitHardeningTests).
            GitVersion = () => ShellCommandTool.MinimumSafeGitVersion,
        };

    // A git call reads only in a shell confined to the mounts (#497): its rows run confined.
    private static bool IsGit(string command) => command.StartsWith("git", StringComparison.Ordinal);

    private static ToolAccess Access(
        Dictionary<string, object?> arguments, bool allowInterpreters = false, IEnumerable<string>? extra = null, bool confined = false)
    {
        using var tool = Tool(allowInterpreters, extra, confined: confined);
        return tool.AccessFor(arguments);
    }

    private static Dictionary<string, object?> Run(string command, string? action = null, string? workingDirectory = null)
    {
        var arguments = new Dictionary<string, object?> { ["command"] = command };
        if (action is not null)
            arguments["action"] = action;
        if (workingDirectory is not null)
            arguments["working_directory"] = workingDirectory;
        return arguments;
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat /home/u/.ssh/id_ed25519")]
    [InlineData("grep -r TOKEN /home/u/.config")]
    [InlineData("ls /")]
    [InlineData("cat /workspaces/x")]
    [InlineData("cat /workspace/../etc/passwd")]
    [InlineData("cat ~/.ssh/id_ed25519")]
    [InlineData("cat ~")]
    [InlineData("cat ../../some/other/project/.env")]
    [InlineData("cat ../workspace/x")]
    [InlineData("grep --file=/etc/passwd x")]
    [InlineData("grep --file=../x y")]
    [InlineData("grep -f/etc/passwd x")]
    [InlineData("grep -f ~/.netrc x")]
    [InlineData("wc a=/etc/passwd")]
    [InlineData("cat C:/Users/u/.ssh/id")]
    [InlineData("git diff -- /etc/passwd")]
    [InlineData("git log -- ../..")]
    [InlineData("git diff --no-index /workspace/a /etc/passwd")]
    [InlineData("cat ./src/../README.md")]
    [InlineData("cat link/../secret.txt")]
    [InlineData("grep --file=link/../x y")]
    [InlineData("git show HEAD:../x")]
    [InlineData("git show HEAD:./src/../../x")]
    public void A_path_the_tool_cannot_place_in_a_mount_executes(string command)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run(command)));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat src/a.cs", null)]
    [InlineData("cat /workspace/src/a.cs", null)]
    [InlineData("grep -rn Foo src", null)]
    [InlineData("grep -rn --include=*.cs Foo .", null)]
    [InlineData("grep -e ^/usr x", null)]
    [InlineData("grep --file=/workspace/patterns x", null)]
    [InlineData("cat ../README.md", "/workspace/src")]
    [InlineData("ls ..", "/workspace/src")]
    [InlineData("git show HEAD:src/a.cs", null)]
    [InlineData("git log --oneline -- src", null)]
    [InlineData("echo /etc/passwd", null)]
    [InlineData("pwd", null)]
    public void A_path_inside_a_mount_reads(string command, string? workingDirectory)
    {
        Assert.Equal(ToolAccess.Read, Access(Run(command, workingDirectory: workingDirectory), confined: IsGit(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_working_directory_outside_the_mounts_executes()
    {
        Assert.Equal(ToolAccess.Execute, Access(Run("ls", workingDirectory: "/home/u")));
        Assert.Equal(ToolAccess.Execute, Access(Run("ls", workingDirectory: "/workspace/..")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void With_no_mount_nothing_is_placed_and_a_command_executes()
    {
        using var tool = Tool(fileSystem: new FakeFileSystemService());

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat README.md")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_relative_path_that_ends_in_a_nested_mount_executes()
    {
        // The process resolves 'sub/x' from the physical working directory, never through the /workspace/sub mount.
        using var tool = Tool(fileSystem: Workspace("/workspace/sub").AddDirectory("/workspace/sub/d"));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat sub/x")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/sub/x")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat ../x", workingDirectory: "/workspace/sub/d")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat ../../x", workingDirectory: "/workspace/sub/d")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("grep -R x .")]
    [InlineData("grep -rnR x .")]
    [InlineData("grep --dereference-recursive x .")]
    [InlineData("grep --deref x .")]
    [InlineData("ls -L")]
    [InlineData("ls -LR .")]
    [InlineData("ls -lH src")]
    [InlineData("ls --dereference-command-line .")]
    [InlineData("wc --files0-from=list")]
    [InlineData("wc --files0-from list")]
    [InlineData("wc --files0 list")]
    public void An_option_that_follows_links_or_reads_a_file_list_executes(string command)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run(command)));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("grep -rn x .")]
    [InlineData("ls -lR .")]
    [InlineData("wc -l src/a.cs")]
    [InlineData("git log --format=%h/%s")]
    [InlineData("grep -fpatterns x")]
    public void An_option_that_stays_on_the_named_paths_reads(string command)
    {
        Assert.Equal(ToolAccess.Read, Access(Run(command), confined: IsGit(command)));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("where $USERPROFILE:*")]
    [InlineData("where ..:*")]
    [InlineData("where src:x")]
    public void A_where_argument_holding_a_colon_executes(string command)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run(command)));
        Assert.Equal(ToolAccess.Read, Access(Run("where git")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_climb_out_of_a_nested_mount_by_its_absolute_path_executes()
    {
        using var tool = Tool(fileSystem: Workspace("/workspace/sub"));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /workspace/sub/../x")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/sub/d/../x")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_leading_climb_from_a_directory_the_file_system_does_not_describe_executes()
    {
        // /workspace/gone is no directory the file system knows: it may be a link the kernel would climb out of.
        Assert.Equal(ToolAccess.Execute, Access(Run("cat ../README.md", workingDirectory: "/workspace/gone")));
        Assert.Equal(ToolAccess.Read, Access(Run("cat README.md", workingDirectory: "/workspace/gone")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("echo hello")]
    [InlineData("pwd")]
    public void Echo_and_pwd_read_with_no_mount(string command)
    {
        using var tool = Tool(fileSystem: new FakeFileSystemService());

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void With_no_working_directory_set_a_command_executes()
    {
        var fileSystem = new FakeFileSystemService().AddMount("/workspace");
        using var tool = Tool(fileSystem: fileSystem);

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat README.md")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat README.md", workingDirectory: "/workspace")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData(FileAccessRights.Write)]
    [InlineData(FileAccessRights.None)]
    public void A_path_in_a_mount_that_grants_no_read_executes(FileAccessRights rights)
    {
        var fileSystem = new FakeRightsFileSystemService()
            .AddMount("/workspace", FileAccessRights.ReadOnly)
            .AddMount("/drop", rights);
        using var tool = new ShellCommandTool(fileSystem) { Confinement = TestConfinement.Off() };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /drop/x", workingDirectory: "/workspace")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("ls", workingDirectory: "/drop")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/x", workingDirectory: "/workspace")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_working_directory_without_read_falls_back_to_the_write_directory()
    {
        var fileSystem = new FakeRightsFileSystemService()
            .AddMount("/docs", FileAccessRights.Write)
            .AddMount("/output", FileAccessRights.ReadWrite);
        fileSystem.WorkingDirectory = "/docs";
        fileSystem.WriteDirectory = "/output";
        using var tool = new ShellCommandTool(fileSystem) { Confinement = TestConfinement.Off() };

        // No directory named: the command runs in /output, where 'a' is placed.
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat a")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat a", workingDirectory: "/docs")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_path_outside_the_agent_root_executes()
    {
        using var tool = Tool();

        await using (Orkeon.Domain.Execution.AgentRunScope.Begin("agent-1", "dev", "/workspace/src"))
        {
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /workspace/README.md")));
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat ../README.md")));
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/src/a.cs")));
        }
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("none")]
    [InlineData("appcontainer")]
    [InlineData("bubblewrap-extra")]
    [InlineData("seatbelt-extra")]
    public void A_git_in_a_shell_that_does_not_confine_reads_executes(string shell)
    {
        using var tool = new ShellCommandTool(Workspace())
        {
            Confinement = TestConfinement.Off(),
            Sandbox = shell switch
            {
                "none" => null,
                "bubblewrap-extra" => SandboxNamed("bubblewrap"),
                "seatbelt-extra" => SandboxNamed("seatbelt"),
                _ => SandboxNamed(shell),
            },
            GitVersion = () => ShellCommandTool.MinimumSafeGitVersion,
        };
        if (shell.EndsWith("-extra", StringComparison.Ordinal))
            tool.Confinement.ReadOnlyPaths.Add("/opt/sdk");

        // The repository's configuration and layout can make git read outside the mounts: never a read there.
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git log -p")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git show HEAD:src/a.cs")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("ls")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [MemberData(nameof(ConfiningSandboxes))]
    public void A_confined_git_reads_only_when_its_arguments_are_placed(string sandbox)
    {
        using var tool = new ShellCommandTool(Workspace()) { Sandbox = SandboxNamed(sandbox), GitVersion = () => ShellCommandTool.MinimumSafeGitVersion };

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("git status")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("git log --oneline -- src")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git diff -- /etc/passwd")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git show HEAD:../x")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git commit -m x")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_confined_shell_with_no_mount_reads()
    {
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = SandboxNamed("bubblewrap") };

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /etc/hostname")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void Auto_in_a_container_places_the_arguments()
    {
        using var tool = new ShellCommandTool(Workspace())
        {
            Confinement = new ShellConfinementOptions { Mode = ShellConfinementMode.Auto },
            ContainerDetector = new Doubles.FakeContainerDetector { InContainer = true },
            Platform = ShellPlatform.Linux,
            Bubblewrap = () => BubblewrapAvailability.Available("/usr/bin/bwrap"),
        };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat src/a.cs")));
    }

    public static TheoryData<string> ConfiningSandboxes => ["bubblewrap", "seatbelt"];

    private static IShellSandbox SandboxNamed(string name) => name switch
    {
        "bubblewrap" => new BubblewrapShellSandbox(() => BubblewrapAvailability.Available("/usr/bin/bwrap")),
        "seatbelt" => new SeatbeltShellSandbox(() => ShellSandboxAvailability.Available),
        _ => new AppContainerShellSandbox(() => ShellSandboxAvailability.Available),
    };

    [Theory]
    [Trait("BR", "CH-497")]
    [MemberData(nameof(ConfiningSandboxes))]
    public void A_shell_confined_to_the_mounts_reads_whatever_it_names(string sandbox)
    {
        using var tool = new ShellCommandTool(Workspace()) { Sandbox = SandboxNamed(sandbox), GitVersion = () => ShellCommandTool.MinimumSafeGitVersion };

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat ../../x/.env")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("npm test")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [MemberData(nameof(ConfiningSandboxes))]
    public void An_extra_read_only_path_makes_a_confined_shell_place_its_arguments(string sandbox)
    {
        using var tool = new ShellCommandTool(Workspace()) { Sandbox = SandboxNamed(sandbox) };
        tool.Confinement.ReadOnlyPaths.Add("/opt/sdk");

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /opt/sdk/secret")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/a")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void An_app_container_places_its_arguments()
    {
        using var tool = new ShellCommandTool(Workspace()) { Sandbox = SandboxNamed("appcontainer") };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat src/a.cs")));
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git log --oneline -5")]
    [InlineData("git diff HEAD~1")]
    [InlineData("ls")]
    [InlineData("ls -la /workspace")]
    [InlineData("cat README.md")]
    [InlineData("grep -n foo src")]
    public void A_run_of_a_read_only_command_is_a_read(string command)
    {
        Assert.Equal(ToolAccess.Read, Access(Run(command), confined: IsGit(command)));
        Assert.Equal(ToolAccess.Read, Access(Run(command, "run"), confined: IsGit(command)));
    }

    [Theory]
    [InlineData("git commit -m x")]
    [InlineData("git diff --output=x")]
    [InlineData("git diff -ox")]
    [InlineData("git -c core.pager=x log")]
    [InlineData("git")]
    [InlineData("npm test")]
    [InlineData("ls | grep x")]
    [InlineData("cat a > b")]
    [InlineData("rm -rf x")]
    [InlineData("")]
    public void A_command_that_may_write_or_is_refused_executes(string command)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run(command)));
    }

    [Theory]
    [InlineData("start_job")]
    [InlineData("job_status")]
    [InlineData("job_tail")]
    public void Any_action_but_run_executes(string action)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run("ls", action)));
    }

    [Fact]
    public void A_command_the_extra_allowlist_adds_executes()
    {
        Assert.Equal(ToolAccess.Execute, Access(Run("make"), extra: s_extraMake));
        Assert.Equal(ToolAccess.Read, Access(Run("ls"), extra: s_extraMake));
    }

    [Fact]
    public void Interpreters_and_the_git_they_unlock_execute()
    {
        Assert.Equal(ToolAccess.Execute, Access(Run("npm test"), allowInterpreters: true));
        Assert.Equal(ToolAccess.Execute, Access(Run("git commit -m x"), allowInterpreters: true));
        Assert.Equal(ToolAccess.Execute, Access(Run("git -c core.pager=x log"), allowInterpreters: true));
        Assert.Equal(ToolAccess.Execute, Access(Run("git diff --output=x"), allowInterpreters: true));
        Assert.Equal(ToolAccess.Read, Access(Run("ls"), allowInterpreters: true));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("git status")]
    [InlineData("git log --oneline -5")]
    [InlineData("git diff HEAD~1")]
    [InlineData("git show HEAD")]
    public void The_four_git_reads_stay_reads_with_interpreters(string command)
    {
        Assert.Equal(ToolAccess.Read, Access(Run(command), allowInterpreters: true, confined: true));
        Assert.Equal(ToolAccess.Execute, Access(Run(command + " -- /etc"), allowInterpreters: true, confined: true));
        Assert.Equal(ToolAccess.Execute, Access(Run(command), allowInterpreters: true));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_git_too_old_for_the_safe_set_executes_with_interpreters()
    {
        using var tool = new ShellCommandTool(Workspace(), allowInterpreters: true)
        {
            Confinement = TestConfinement.Off(),
            GitVersion = () => new Version(2, 43, 0),
        };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status")));
    }

    [Fact]
    public void A_json_string_argument_is_read_like_a_string()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""{"command":"git status","action":"run"}""");
        var arguments = document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

        Assert.Equal(ToolAccess.Read, Access(arguments, confined: true));
    }

    [Theory]
    [InlineData("git status", null, false)]
    [InlineData("ls", null, false)]
    [InlineData("git status", null, true)]
    [InlineData("git log --oneline -5", null, true)]
    public async Task Plan_mode_lets_a_read_only_command_run(string command, string? action, bool interpreters)
    {
        var verdict = await CheckAsync("plan", interpreters, Run(command, action), confined: IsGit(command));

        Assert.Equal(PermissionAction.Allow, verdict.Action);
    }

    [Theory]
    [InlineData("git status", null, false)]
    [InlineData("git log --oneline -5", null, true)]
    [InlineData("git commit -m x", null, false)]
    [InlineData("git diff --output=x", null, false)]
    [InlineData("npm test", null, false)]
    [InlineData("npm test", null, true)]
    [InlineData("ls", "start_job", false)]
    [InlineData("cat /home/u/.ssh/id_ed25519", null, false)]
    [InlineData("cat ../../x/.env", null, false)]
    public async Task Plan_mode_denies_the_rest_naming_what_it_allows(string command, string? action, bool interpreters)
    {
        var verdict = await CheckAsync("plan", interpreters, Run(command, action));

        Assert.Equal(PermissionAction.Deny, verdict.Action);
        Assert.Contains("plan mode", verdict.Message, StringComparison.Ordinal);
        Assert.Contains("read-only command", verdict.Message, StringComparison.Ordinal);
        Assert.Contains("git status/log/diff/show", verdict.Message, StringComparison.Ordinal);
        foreach (var name in s_readOnlyCommands)
            Assert.Contains($"{name}, ", verdict.Message, StringComparison.Ordinal);
    }

    // Every default read-only command but git, which the message names with its subcommands.
    private static readonly string[] s_readOnlyCommands = ["ls", "cat", "pwd", "which", "grep", "wc", "echo", "dir", "type", "where"];

    [Theory]
    [InlineData("git commit -m x", null)]
    [InlineData("git diff --output=x", null)]
    [InlineData("npm test", null)]
    [InlineData("ls", "start_job")]
    [InlineData("cat /home/u/.ssh/id_ed25519", null)]
    [InlineData("grep -r TOKEN /home/u/.config", null)]
    public async Task Default_mode_still_asks_for_what_may_write(string command, string? action)
    {
        var verdict = await CheckAsync("default", true, Run(command, action), interactive: true);

        Assert.Equal(PermissionAction.Ask, verdict.Action);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("ls")]
    public async Task Default_mode_runs_a_read_only_command(string command)
    {
        var verdict = await CheckAsync("default", false, Run(command), interactive: true, confined: IsGit(command));

        Assert.Equal(PermissionAction.Allow, verdict.Action);
    }

    private static Task<PermissionVerdict> CheckAsync(
        string mode, bool allowInterpreters, Dictionary<string, object?> arguments, bool interactive = false, bool confined = false) =>
        new ModePermissionGate(interactive).CheckAsync(
            "shell_command", arguments, mode, Access(arguments, allowInterpreters, confined: confined), TestContext.Current.CancellationToken);

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat a\0b", "/workspace")]
    [InlineData("git status", "/workspace\0/x")]
    [InlineData("\0", null)]
    public void A_nul_in_the_call_executes(string command, string? workingDirectory)
    {
        Assert.Equal(ToolAccess.Execute, Access(Run(command, workingDirectory: workingDirectory)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void The_classification_never_throws()
    {
        using var tool = Tool();
        var random = new Random(497);
        string[] words = ["cat", "ls", "grep", "git", "dir", "wc", "echo", "-R", "-L", "--", "status", "log", "show", "..", "../..", "/",
            "~", "C:", "\\", "a:b", "-f", "--x=", "=", "\"", "'", "$", "`", "|", "\0", "\n", "\t", " ", "é", "\uFFFF", "\uD800", "%"];
        using var document = System.Text.Json.JsonDocument.Parse("[1]");
        object?[] values = [null, "", " ", 1, true, new object(), document.RootElement];
        for (var i = 0; i < 2000; i++)
        {
            var command = string.Join(random.Next(2) == 0 ? " " : "", Enumerable.Range(0, random.Next(1, 8)).Select(_ => words[random.Next(words.Length)]));
            var arguments = new Dictionary<string, object?>
            {
                ["command"] = random.Next(10) == 0 ? values[random.Next(values.Length)] : command,
                ["working_directory"] = random.Next(3) == 0 ? values[random.Next(values.Length)] : words[random.Next(words.Length)],
            };
            if (random.Next(5) == 0)
                arguments["action"] = values[random.Next(values.Length)];

            var access = tool.AccessFor(arguments);

            Assert.True(access is ToolAccess.Read or ToolAccess.Execute, $"{command}: {access}");
        }
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeTheLastCommand_WhenTheKeyIsDoubledUnderAnotherCase()
    {
        // The binder keeps the last of two keys that fold to the same name: that is the command that runs.
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?> { ["command"] = "ls", ["Command"] = "rm -rf x" }));
        Assert.Equal(ToolAccess.Read, Access(new Dictionary<string, object?> { ["Command"] = "rm -rf x", ["command"] = "ls" }));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeTheLastActionAndWorkingDirectory_WhenTheirKeysAreRecasedOrDoubled()
    {
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?> { ["command"] = "ls", ["action"] = "run", ["Action"] = "start_job" }));
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?> { ["command"] = "ls", ["Working_Directory"] = "/home/u" }));
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?> { ["command"] = "ls", ["workingDirectory"] = "/home/u" }));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeARecasedCommand_AsTheLowercaseOne()
    {
        Assert.Equal(Access(Run("ls")), Access(new Dictionary<string, object?> { ["Command"] = "ls" }));
        Assert.Equal(ToolAccess.Read, Access(new Dictionary<string, object?> { ["COMMAND"] = "ls" }));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeTheWorkingDirectoryThatBinds_WhenADoubledKeyIsNull()
    {
        // The binder drops a null value: the directory the command runs in is /home/u.
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?> { ["command"] = "ls", ["working_directory"] = "/home/u", ["Working_Directory"] = null }));
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?>
        {
            ["command"] = "ls",
            ["working_directory"] = "/home/u",
            ["Working_Directory"] = System.Text.Json.JsonSerializer.SerializeToElement<string?>(null),
        }));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeTheWorkingDirectoryInTheBindersOrder_WhenThreeSpellingsAreGiven()
    {
        // First pass: workingDirectory and WorkingDirectory merge (C wins, first slot kept); second pass renames
        // it to working_directory, which the later working_directory (B) overrides.
        Assert.Equal(ToolAccess.Read, Access(new Dictionary<string, object?>
        {
            ["command"] = "ls", ["workingDirectory"] = "/home/u", ["working_directory"] = "/workspace", ["WorkingDirectory"] = "/home/u",
        }));
        Assert.Equal(ToolAccess.Execute, Access(new Dictionary<string, object?>
        {
            ["command"] = "ls", ["workingDirectory"] = "/workspace", ["working_directory"] = "/home/u", ["WorkingDirectory"] = "/workspace",
        }));
    }

    public static TheoryData<int> BinderCases() => new(Enumerable.Range(0, s_binderCases.Length));

    private static readonly Dictionary<string, object?>[] s_binderCases =
    [
        new() { ["command"] = "ls", ["working_directory"] = "/a" },
        new() { ["Command"] = "ls", ["WorkingDirectory"] = "/a" },
        new() { ["command"] = "ls", ["Command"] = "rm x", ["workingDirectory"] = "/a", ["working_directory"] = "/b" },
        new() { ["Command"] = "rm x", ["command"] = "ls", ["working_directory"] = "/b", ["workingDirectory"] = "/a" },
        new() { ["command"] = "ls", ["COMMAND"] = null, ["working_directory"] = "/a", ["Working_Directory"] = null },
        new() { ["workingDirectory"] = "/a", ["working_directory"] = "/b", ["WorkingDirectory"] = "/c", ["command"] = "ls" },
        new() { ["working_directory"] = "/b", ["WorkingDirectory"] = "/c", ["workingDirectory"] = "/a" },
        new() { ["WORKING_DIRECTORY"] = "/a", ["workingDirectory"] = "/b", ["Working_Directory"] = "/c" },
        new() { ["command"] = "ls", ["Working_Directory"] = System.Text.Json.JsonSerializer.SerializeToElement<string?>(null), ["working_directory"] = "/a" },
    ];

    [Theory]
    [Trait("BR", "ISSUE-506")]
    [MemberData(nameof(BinderCases))]
    public void ShouldReadTheValueTheBinderBinds_ForEveryArgumentDictionary(int index)
    {
        var arguments = s_binderCases[index];
        var bound = new Orkeon.Infrastructure.Serialization.JsonComponentSerializer().Deserialize<ShellCommandRequest>(new Dictionary<string, object?>(arguments));

        Assert.Equal(bound.Command, ArgumentProbe.Read(arguments, "command") ?? "");
        Assert.Equal(bound.WorkingDirectory, ArgumentProbe.Read(arguments, "working_directory") ?? "");
    }

    // Reaches the protected ToolBase.ArgumentValue; never instantiated.
    private abstract class ArgumentProbe : ShellCommandTool
    {
        protected ArgumentProbe() : base(new FakeFileSystemService()) { }

        internal static string? Read(Dictionary<string, object?> arguments, string name) => ArgumentValue(arguments, name, out _) switch
        {
            null => null,
            System.Text.Json.JsonElement element => element.GetString(),
            var value => value.ToString(),
        };
    }
}
