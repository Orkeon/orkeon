using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Infrastructure.FileSystem;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.FileSystem;

namespace Orkeon.Tools.Code.Tests;

/// <summary>
/// Where an unconfined read-only call reads, on a real disk (#497 review): a symbolic link climbed through
/// <c>..</c> and an option that follows links or names a file make the call an execution; an unconfined git is
/// always one, and runs with the tool's safe options once let through.
/// </summary>
public sealed class ShellCommandToolReadPlacementTests : IDisposable
{
    private static readonly bool s_isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    private readonly string _root = Directory.CreateTempSubdirectory("orkeon-shell-place-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort */ } catch (UnauthorizedAccessException) { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Run(string command, string workingDirectory = "/workspace") =>
        new() { ["command"] = command, ["working_directory"] = workingDirectory };

    // A /workspace on disk whose .env the mount refuses, with a link out of it and a link to a deeper directory in it.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The registry is captured by the returned FileSystemService and lives for the test.")]
    private ShellCommandTool LinkedWorkspace(bool? forWindows = null)
    {
        Assert.SkipWhen(s_isWindows, "The links are POSIX symbolic links.");
        var workspace = Path.Combine(_root, "ws");
        var outside = Path.Combine(_root, "outside", "deep");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        Directory.CreateDirectory(Path.Combine(workspace, "c", "d"));
        Directory.CreateDirectory(Path.Combine(workspace, "a", "b"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(workspace, ".env"), "secret");
        File.WriteAllText(Path.Combine(workspace, "secret.txt"), "in");
        Directory.CreateSymbolicLink(Path.Combine(workspace, "link"), outside);
        Directory.CreateSymbolicLink(Path.Combine(workspace, "a", "b", "lnk"), Path.Combine(workspace, "c", "d"));
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(workspace, "/workspace", FileAccessRights.ReadWrite, [new SubPathOverride(".env", FileAccessRights.None)]),
        ]);
        var fileSystem = new FileSystemService(registry, new StubPathValidator().AllowAll(), NullLogger<FileSystemService>.Instance);
        return new ShellCommandTool(fileSystem) { Confinement = TestConfinement.Off(), PlacesForWindows = forWindows };
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("type .e?v")]
    [InlineData("cat .e*")]
    [InlineData("grep x .e?v")]
    [InlineData("grep --file=.e?v x")]
    [InlineData("grep -f.e?v x")]
    [InlineData("grep -e* x")]
    public void A_wildcard_executes_for_a_Windows_target(string command)
    {
        using var tool = LinkedWorkspace(forWindows: true);

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run(command)));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat .e?v")]
    [InlineData("grep a.*b src")]
    [InlineData("grep --file=.e?v x")]
    public void A_wildcard_is_a_literal_name_for_a_POSIX_target(string command)
    {
        using var tool = LinkedWorkspace(forWindows: false);

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_word_with_no_wildcard_reads_for_a_Windows_target()
    {
        using var tool = LinkedWorkspace(forWindows: true);

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("type secret.txt")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat link/../secret.txt")]
    [InlineData("cat link")]
    [InlineData("grep -f.env x")]
    [InlineData("grep -R x .")]
    [InlineData("ls -LR .")]
    [InlineData("dir -LR .")]
    [InlineData("dir --dereference .")]
    // A walk reads every file below what it walks: below /workspace lies the .env the mount refuses.
    [InlineData("grep -rn x .")]
    [InlineData("grep -r secret")]
    [InlineData("grep -r secret src")]
    [InlineData("grep --recursive secret")]
    [InlineData("grep --rec secret")]
    [InlineData("grep -d recurse secret")]
    [InlineData("grep -drecurse secret")]
    [InlineData("grep --directories=recurse secret")]
    [InlineData("grep --directories recurse secret")]
    [InlineData("grep -inr secret")]
    [InlineData("ls -R")]
    [InlineData("ls -lR .")]
    [InlineData("ls --recursive src")]
    [InlineData("dir -lR .")]
    public void A_read_that_can_reach_past_the_mount_executes(string command)
    {
        using var tool = LinkedWorkspace();

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run(command)));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("cat secret.txt")]
    [InlineData("grep -fpatterns x")]
    [InlineData("grep -n x .")]
    [InlineData("grep -e r x")]
    [InlineData("grep -d read x .")]
    [InlineData("grep --directories=skip x .")]
    [InlineData("ls -l .")]
    [InlineData("ls src")]
    public void A_read_that_stays_in_the_mount_reads(string command)
    {
        using var tool = LinkedWorkspace();

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_leading_climb_reads_only_from_a_directory_reached_through_no_link()
    {
        using var tool = LinkedWorkspace();

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat ../secret.txt", "/workspace/src")));
        // /workspace/a/b/lnk is /workspace/c/d: '../..' climbs to /workspace physically, to /workspace/a as written.
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat ../../secret.txt", "/workspace/a/b/lnk")));
    }

    // ── walks: no narrower right below what they walk ────────────────

    // A /workspace on disk with src/hid, docs, a nested mount /workspace/nested when asked, a link lnk to src,
    // and the sub-path overrides given.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The registry is captured by the returned FileSystemService and lives for the test.")]
    private FileSystemService PlainWorkspace(bool nested = false, FileAccessRights rights = FileAccessRights.ReadWrite, params SubPathOverride[] overrides)
    {
        Assert.SkipWhen(s_isWindows, "The layout holds a POSIX symbolic link.");
        var workspace = Path.Combine(_root, "plain");
        Directory.CreateDirectory(Path.Combine(workspace, "src", "hid"));
        Directory.CreateDirectory(Path.Combine(workspace, "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        File.WriteAllText(Path.Combine(workspace, "src", "hid", "key"), "secret");
        File.WriteAllText(Path.Combine(workspace, "docs", "a.md"), "doc");
        if (!Directory.Exists(Path.Combine(workspace, "lnk")))
            Directory.CreateSymbolicLink(Path.Combine(workspace, "lnk"), Path.Combine(workspace, "src"));
        List<FileSystemMount> mounts = [new FileSystemMount(workspace, "/workspace", rights, overrides)];
        if (nested)
            mounts.Add(new FileSystemMount(Path.Combine(_root, "nested"), "/workspace/nested", FileAccessRights.ReadWrite));
        return new FileSystemService(new FileSystemRegistry(mounts), new StubPathValidator().AllowAll(), NullLogger<FileSystemService>.Instance);
    }

    private static ShellCommandTool Unconfined(IFileSystemService fileSystem) =>
        new(fileSystem) { Confinement = TestConfinement.Off() };

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("grep -rn x .")]
    [InlineData("grep -r x")]
    [InlineData("grep -r x src docs")]
    [InlineData("ls -R")]
    [InlineData("dir -R src")]
    public void A_walk_with_no_narrower_right_below_reads(string command)
    {
        using var tool = Unconfined(PlainWorkspace());

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_walk_of_a_directory_holding_a_denied_sub_path_executes()
    {
        using var tool = Unconfined(PlainWorkspace(overrides: [new SubPathOverride("src/hid", FileAccessRights.None)]));

        // From /workspace/docs, the working directory holds no denial: what it names decides.
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("ls -R", "/workspace/docs")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat ../src/a.cs", "/workspace/docs")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("ls -R /workspace/src", "/workspace/docs")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key ../src", "/workspace/docs")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_walk_over_a_write_only_sub_path_executes()
    {
        using var tool = Unconfined(PlainWorkspace(overrides: [new SubPathOverride("src/hid", FileAccessRights.Write)]));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key src")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_walk_over_a_nested_mount_executes()
    {
        using var tool = Unconfined(PlainWorkspace(nested: true));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("ls -R")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("ls -R", "/workspace/docs")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_walk_through_a_link_executes()
    {
        using var tool = Unconfined(PlainWorkspace());

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key lnk")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("ls -R", "/workspace/lnk")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_walk_past_the_agent_root_executes()
    {
        using var tool = Unconfined(PlainWorkspace());

        await using (Orkeon.Domain.Execution.AgentRunScope.Begin("agent-1", "dev", "/workspace/src"))
        {
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("grep -r key .", "/workspace/src")));
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key /workspace", "/workspace/src")));
        }
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_walk_over_a_narrower_scope_entry_executes()
    {
        var fileSystem = PlainWorkspace();
        using var tool = Unconfined(fileSystem);
        var scope = AgentFileSystemScope.Resolve("agent-1",
            [new FileSystemScopeEntry("/workspace"), new FileSystemScopeEntry("/workspace/src/hid", FileAccessRights.Write)],
            fileSystem.GetAvailableMounts());

        await using (Orkeon.Domain.Execution.AgentRunScope.Begin("agent-1", "dev", null, scope))
        {
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("grep -r key docs", "/workspace/docs")));
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key src")));
        }
    }

    // ── confined: the view must grant what the file system grants ─────

    private static ShellCommandTool Confined(IFileSystemService fileSystem) =>
        new(fileSystem)
        {
            Sandbox = new Orkeon.Tools.Code.Sessions.BubblewrapShellSandbox(() => Orkeon.Tools.Code.Confinement.BubblewrapAvailability.Available("/usr/bin/bwrap")),
            GitVersion = () => ShellCommandTool.MinimumSafeGitVersion,
        };

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_view_that_grants_what_the_mounts_grant_reads_whatever_it_names()
    {
        using var tool = Confined(PlainWorkspace());

        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("git status")));
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("write-only")]
    [InlineData("denied-sub-path")]
    [InlineData("write-only-sub-path")]
    public void A_view_wider_than_the_mounts_places_the_arguments(string layout)
    {
        using var tool = Confined(layout switch
        {
            "write-only" => PlainWorkspace(rights: FileAccessRights.Write),
            "denied-sub-path" => PlainWorkspace(overrides: [new SubPathOverride("src/hid", FileAccessRights.None)]),
            _ => PlainWorkspace(overrides: [new SubPathOverride("src/hid", FileAccessRights.Write)]),
        });

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status")));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("grep -r key src")));
        if (layout != "write-only")
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat docs/a.md")));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_view_at_an_agent_root_places_the_arguments()
    {
        using var tool = Confined(PlainWorkspace());

        await using (Orkeon.Domain.Execution.AgentRunScope.Begin("agent-1", "dev", "/workspace/src"))
        {
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519", "/workspace/src")));
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status", "/workspace/src")));
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat hid/key", "/workspace/src")));
        }
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_view_under_a_file_system_scope_places_the_arguments()
    {
        var fileSystem = PlainWorkspace();
        using var tool = Confined(fileSystem);
        var scope = AgentFileSystemScope.Resolve("agent-1", [new FileSystemScopeEntry("/workspace")], fileSystem.GetAvailableMounts());

        await using (Orkeon.Domain.Execution.AgentRunScope.Begin("agent-1", "dev", null, scope))
        {
            Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("cat /home/u/.ssh/id_ed25519")));
            Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat docs/a.md")));
        }
    }

    // ── git: unconfined, always an execution ─────────────────────────

    private static void SkipUnlessGit()
    {
        Assert.SkipWhen(s_isWindows, "The repositories are built with POSIX paths.");
        Assert.SkipUnless(ShellCommandToolGitHardeningTests.HostGitVersion() >= ShellCommandTool.MinimumSafeGitVersion,
            "A git recent enough for the tool's overrides is not on the PATH.");
    }

    private static string Git(string directory, params string[] arguments) => ShellCommandToolGitHardeningTests.Git(directory, arguments);

    // A repository at <_root>/<name> holding out/secret.txt, committed.
    private string NewRepository(string name = "repo")
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(repo, "out"));
        Git(repo, "init", "-q");
        Git(repo, "config", "user.email", "agent@example.com");
        Git(repo, "config", "user.name", "Agent");
        File.WriteAllText(Path.Combine(repo, "out", "secret.txt"), "parent secret\n");
        File.WriteAllText(Path.Combine(repo, "f.txt"), "one\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "init");
        return repo;
    }

    private static ShellCommandTool ToolOn(string physicalMount) =>
        new(new DiskBackedFileSystemService(physicalMount, "/workspace")) { Confinement = TestConfinement.Off() };

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task An_unconfined_git_of_a_repository_in_the_mount_executes_and_runs()
    {
        SkipUnlessGit();
        var repo = NewRepository();
        using var tool = ToolOn(repo);

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git log -p")));
        var result = await tool.CallAsync(new ToolCallRequest("shell_command", Run("git log -p")), Ct);

        Assert.True(result.Success, result.Error);
        Assert.Contains("parent secret", Assert.IsType<string>(Assert.IsType<Dictionary<string, object?>>(result.Result)["stdout"]), StringComparison.Ordinal);
    }

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("git log -p")]
    [InlineData("git show HEAD:out/secret.txt")]
    [InlineData("git status")]
    public void A_mount_inside_a_larger_repository_executes(string command)
    {
        SkipUnlessGit();
        var repo = NewRepository();
        using var tool = ToolOn(Path.Combine(repo, "out"));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run(command)));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_mailmap_the_configuration_names_outside_is_not_read()
    {
        SkipUnlessGit();
        var repo = NewRepository();
        var mailmap = Path.Combine(_root, "mailmap");
        await File.WriteAllTextAsync(mailmap, "Outside Secret <agent@example.com>\n", Ct);
        Git(repo, "config", "mailmap.file", mailmap);
        Assert.Contains("Outside Secret", Git(repo, "log", "--format=%aN"), StringComparison.Ordinal);
        using var tool = ToolOn(repo);

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git log --format=%aN")));
        var result = await tool.CallAsync(new ToolCallRequest("shell_command", Run("git log --format=%aN")), Ct);

        Assert.True(result.Success, result.Error);
        var stdout = Assert.IsType<string>(Assert.IsType<Dictionary<string, object?>>(result.Result)["stdout"]);
        Assert.DoesNotContain("Outside Secret", stdout, StringComparison.Ordinal);
        Assert.Contains("Agent", stdout, StringComparison.Ordinal);
    }
}
