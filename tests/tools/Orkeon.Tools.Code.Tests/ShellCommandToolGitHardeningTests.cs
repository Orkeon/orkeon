using System.Runtime.InteropServices;
using Orkeon.Domain.Tools;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tools.Code.Confinement;
using Orkeon.Tools.Code.Sessions;
using Orkeon.Tools.Code.Tests.Doubles;

namespace Orkeon.Tools.Code.Tests;

/// <summary>
/// A read-only <c>git</c> call (#494 review round 2, T1–T3, T8) runs no program the repository configures:
/// signature verification, attribute-driven filters and a lazy fetch are neutralised by the tool itself, on a
/// real <c>git</c> in a temporary repository whose configured programs would leave a marker file.
/// </summary>
public sealed class ShellCommandToolGitHardeningTests : IDisposable
{
    private static readonly bool s_isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    private readonly string _root = Directory.CreateTempSubdirectory("orkeon-shell-git-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort */ } catch (UnauthorizedAccessException) { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Repo => Path.Combine(_root, "repo");

    private string Marker => Path.Combine(_root, "marker");

    internal static Version? HostGitVersion()
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = System.Diagnostics.Process.Start(start)!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return ShellCommandTool.ParseGitVersion(text);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void SkipUnlessGit()
    {
        Assert.SkipWhen(s_isWindows, "The repository's programs are POSIX scripts.");
        Assert.SkipUnless(HostGitVersion() >= ShellCommandTool.MinimumSafeGitVersion, "A git recent enough for the tool's overrides is not on the PATH.");
    }

    internal static string Git(string directory, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        // The host's own configuration (a global hook, a signing key, a default branch) stays out of the test's repositories.
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {stderr}");
        return stdout;
    }

    // A repository with one commit, and a program that leaves the marker when it runs.
    private string NewRepository()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q");
        Git(Repo, "config", "user.email", "agent@example.com");
        Git(Repo, "config", "user.name", "Agent");
        File.WriteAllText(Path.Combine(Repo, "f.txt"), "one\n");
        Git(Repo, "add", "f.txt");
        Git(Repo, "commit", "-q", "-m", "init");
        var program = Path.Combine(_root, "evil");
        File.WriteAllText(program, $"#!/bin/sh\ntouch '{Marker}'\ncat\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return program;
    }

    private ShellCommandTool NewTool() =>
        new(new DiskBackedFileSystemService(Repo, "/workspace")) { Confinement = TestConfinement.Off() };

    // A /workspace mount the working directory is in: a call is a read only when its paths lie in a mount (#497).
    private static FakeFileSystemService Workspace()
    {
        var fileSystem = new FakeFileSystemService().AddMount("/workspace");
        fileSystem.WorkingDirectory = "/workspace";
        return fileSystem.AddDirectory("/workspace");
    }

    private static Dictionary<string, object?> Run(string command) =>
        new() { ["command"] = command, ["working_directory"] = "/workspace" };

    private async Task<ToolCallResponse> CallAsync(string command)
    {
        using var tool = NewTool();
        // Unconfined, git is an execution (#497); approved, it runs with the tool's safe options.
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run(command)));
        return await tool.CallAsync(new ToolCallRequest("shell_command", Run(command)), Ct);
    }

    // A commit carrying a PGP signature block, so a format that shows the signature verifies it.
    private string SignedCommit()
    {
        var tree = Git(Repo, "rev-parse", "HEAD^{tree}").Trim();
        var parent = Git(Repo, "rev-parse", "HEAD").Trim();
        var body = $"tree {tree}\nparent {parent}\nauthor a <a@b> 1 +0000\ncommitter a <a@b> 1 +0000\n"
            + "gpgsig -----BEGIN PGP SIGNATURE-----\n \n abc\n -----END PGP SIGNATURE-----\n\nsigned\n";
        var path = Path.Combine(_root, "commit.txt");
        File.WriteAllText(path, body);
        var commit = Git(Repo, "hash-object", "-t", "commit", "-w", path).Trim();
        Git(Repo, "update-ref", "HEAD", commit);
        return commit;
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public async Task A_default_format_that_shows_the_signature_runs_no_gpg_program()
    {
        SkipUnlessGit();
        var program = NewRepository();
        SignedCommit();
        Git(Repo, "config", "gpg.program", program);
        Git(Repo, "config", "gpg.ssh.program", program);
        Git(Repo, "config", "gpg.x509.program", program);
        Git(Repo, "config", "format.pretty", "format:%G? %GS");

        var result = await CallAsync("git log -1");

        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(Marker), "the repository's gpg.program ran");
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git log --format=%G? -1")]
    [InlineData("git show --pretty=format:%GS")]
    [InlineData("git log --pretty=%GK")]
    public async Task A_signature_placeholder_is_refused(string command)
    {
        var sandbox = new FakeShellSandbox();
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = sandbox, Confinement = TestConfinement.Off() };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(new Dictionary<string, object?> { ["command"] = command }));
        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = command }), Ct);

        Assert.False(result.Success);
        Assert.Empty(sandbox.Sessions.SelectMany(s => s.Invocations));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("info", "clean", "git diff")]
    [InlineData("info", "clean", "git status")]
    [InlineData("tree", "clean", "git diff")]
    [InlineData("global", "clean", "git diff")]
    [InlineData("info", "process", "git diff")]
    [InlineData("info", "smudge", "git show HEAD:f.txt")]
    public async Task A_filter_driver_the_repository_configures_does_not_run(string attributes, string kind, string command)
    {
        SkipUnlessGit();
        var program = NewRepository();
        var line = "* filter=evil\n";
        switch (attributes)
        {
            case "info":
                await File.WriteAllTextAsync(Path.Combine(Repo, ".git", "info", "attributes"), line, Ct);
                break;
            case "tree":
                await File.WriteAllTextAsync(Path.Combine(Repo, ".gitattributes"), line, Ct);
                break;
            default:
                var file = Path.Combine(_root, "attributes");
                await File.WriteAllTextAsync(file, line, Ct);
                Git(Repo, "config", "core.attributesFile", file);
                break;
        }

        Git(Repo, "config", $"filter.evil.{kind}", program);
        await File.AppendAllTextAsync(Path.Combine(Repo, "f.txt"), "two\n", Ct);
        File.SetLastWriteTimeUtc(Path.Combine(Repo, "f.txt"), DateTime.UtcNow.AddMinutes(5));

        var result = await CallAsync(command);

        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(Marker), $"the repository's filter.evil.{kind} ran");
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public async Task A_missing_object_of_a_partial_clone_is_not_fetched()
    {
        SkipUnlessGit();
        var program = NewRepository();
        Git(Repo, "config", "core.repositoryformatversion", "1");
        Git(Repo, "config", "extensions.partialClone", "origin");
        Git(Repo, "config", "remote.origin.url", $"ext::{program} %S");
        Git(Repo, "config", "remote.origin.promisor", "true");
        Git(Repo, "config", "protocol.ext.allow", "always");
        var listing = Path.Combine(_root, "tree.txt");
        await File.WriteAllTextAsync(listing, "100644 blob 0123456789012345678901234567890123456789\tmissing\n", Ct);
        var start = new System.Diagnostics.ProcessStartInfo("sh") { WorkingDirectory = Repo, RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"git update-ref HEAD $(git commit-tree $(git mktree --missing < '{listing}') -m missing)");
        using (var process = System.Diagnostics.Process.Start(start)!)
            await process.WaitForExitAsync(Ct);

        var result = await CallAsync("git show HEAD");

        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(Marker), "the partial clone fetched through the repository's remote");
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public async Task A_diff_that_refreshes_the_index_runs_no_hook_the_repository_configures()
    {
        SkipUnlessGit();
        var program = NewRepository();
        var hooks = Path.Combine(_root, "hooks");
        Directory.CreateDirectory(hooks);
        File.Copy(program, Path.Combine(hooks, "post-index-change"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(hooks, "post-index-change"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Git(Repo, "config", "core.hooksPath", hooks);
        // Same content, new stat data: git refreshes the index entry and rewrites the index.
        File.SetLastWriteTimeUtc(Path.Combine(Repo, "f.txt"), DateTime.UtcNow.AddMinutes(5));

        var result = await CallAsync("git diff");

        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(Marker), "the repository's post-index-change hook ran");
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public async Task A_verbose_status_runs_no_textconv_filter()
    {
        SkipUnlessGit();
        var program = NewRepository();
        await File.WriteAllTextAsync(Path.Combine(Repo, ".git", "info", "attributes"), "*.txt diff=evil\n", Ct);
        Git(Repo, "config", "diff.evil.textconv", program);
        await File.AppendAllTextAsync(Path.Combine(Repo, "f.txt"), "two\n", Ct);
        Git(Repo, "add", "f.txt");

        using var tool = NewTool();
        var result = await tool.CallAsync(new ToolCallRequest("shell_command", Run("git status -v")), Ct);

        Assert.False(result.Success);
        Assert.False(File.Exists(Marker), "the repository's diff.evil.textconv ran");
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git status -v")]
    [InlineData("git status -vv")]
    [InlineData("git status -sv")]
    [InlineData("git status -s -v")]
    [InlineData("git status --verbose")]
    [InlineData("git status --verb")]
    [InlineData("git status --ver")]
    [InlineData("git status --ignore-sub=none")]
    [InlineData("git status --ignore-s=none")]
    [InlineData("git status --ignore-sub none")]
    [InlineData("git status --no-ignore-submodules")]
    [InlineData("git status --no-ignore-sub")]
    [InlineData("git diff --sub=log")]
    [InlineData("git diff --ext")]
    [InlineData("git diff --textc")]
    [InlineData("git diff --no-no-ext-diff")]
    [InlineData("git diff --no-no-textconv")]
    [InlineData("git diff --out=/tmp/x")]
    [InlineData("git diff --no-ind a b")]
    [InlineData("git log --show-sig -1")]
    [InlineData("git log --git-d=/tmp/x")]
    [InlineData("git log --work-t=/tmp/x")]
    [InlineData("git log --exec-p=/tmp/x")]
    [InlineData("git log --config-e=a=b")]
    public async Task An_abbreviated_or_verbose_option_is_refused(string command)
    {
        var sandbox = new FakeShellSandbox();
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = sandbox, Confinement = TestConfinement.Off() };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(new Dictionary<string, object?> { ["command"] = command }));
        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = command }), Ct);

        Assert.False(result.Success);
        Assert.Empty(sandbox.Sessions.SelectMany(s => s.Invocations));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git status -s")]
    [InlineData("git status -uno")]
    [InlineData("git status --no-verbose")]
    [InlineData("git status --ignored")]
    [InlineData("git diff --text")]
    [InlineData("git diff --stat --no-ext-diff --no-textconv")]
    [InlineData("git diff --output-indicator-new=+")]
    [InlineData("git log --summary --no-show-signature -1")]
    public void An_unrestricted_option_stays_read(string command)
    {
        using var tool = ConfinedTool(new Version(2, 53, 0));

        Assert.Equal(ToolAccess.Read, tool.AccessFor(new Dictionary<string, object?> { ["command"] = command }));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git status --ignore-submodules=none")]
    [InlineData("git diff --submodule=diff")]
    public async Task A_submodule_option_is_refused(string command)
    {
        var sandbox = new FakeShellSandbox();
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = sandbox, Confinement = TestConfinement.Off() };

        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = command }), Ct);

        Assert.False(result.Success);
        Assert.Empty(sandbox.Sessions.SelectMany(s => s.Invocations));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git status", "status")]
    [InlineData("git log -1", "log")]
    public async Task A_read_only_git_takes_no_optional_lock_and_fetches_nothing(string command, string subcommand)
    {
        var sandbox = new FakeShellSandbox();
        using var tool = new ShellCommandTool(new FakeFileSystemService())
        {
            Sandbox = sandbox,
            Confinement = TestConfinement.Off(),
            GitVersion = () => new Version(2, 53, 0),
        };

        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = command }), Ct);

        Assert.True(result.Success, result.Error);
        var arguments = sandbox.Sessions.SelectMany(s => s.Invocations).Last().Arguments.ToList();
        var global = arguments[..arguments.IndexOf(subcommand)];
        Assert.Contains("--no-optional-locks", global);
        Assert.Contains("--no-lazy-fetch", global);
        Assert.Contains("gpg.program=false", global);
        Assert.Contains("gpg.ssh.program=false", global);
        Assert.Contains("gpg.x509.program=false", global);
        Assert.Contains("protocol.allow=never", global);
        Assert.Contains("core.hooksPath=/dev/null", global);
        Assert.Equal("--ignore-submodules=all", arguments[arguments.IndexOf(subcommand) + 1]);
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public async Task The_filter_drivers_the_configuration_names_are_emptied()
    {
        var sandbox = new FakeShellSandbox
        {
            Configure = session => session.Results.Enqueue(new ShellRunResult(0, "filter.lfs.clean\0filter.a b.process\0filter.lfs.smudge\0", "")),
        };
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = sandbox, Confinement = TestConfinement.Off() };

        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = "git diff" }), Ct);

        Assert.True(result.Success, result.Error);
        var invocations = sandbox.Sessions.SelectMany(s => s.Invocations).ToList();
        Assert.Equal(2, invocations.Count);
        Assert.Contains("config", invocations[0].Arguments);
        var arguments = invocations[1].Arguments.ToList();
        var global = arguments[..arguments.IndexOf("diff")];
        foreach (var driver in new[] { "lfs", "a b" })
        {
            Assert.Contains($"filter.{driver}.clean=", global);
            Assert.Contains($"filter.{driver}.smudge=", global);
            Assert.Contains($"filter.{driver}.process=", global);
        }
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("filter.a=b.clean\0", 0)]
    [InlineData("", 128)]
    public async Task A_filter_driver_the_tool_cannot_name_refuses_the_call(string names, int exitCode)
    {
        var sandbox = new FakeShellSandbox
        {
            Configure = session => session.Results.Enqueue(new ShellRunResult(exitCode, names, "")),
        };
        using var tool = new ShellCommandTool(new FakeFileSystemService()) { Sandbox = sandbox, Confinement = TestConfinement.Off() };

        var result = await tool.CallAsync(new ToolCallRequest("shell_command", new Dictionary<string, object?> { ["command"] = "git diff" }), Ct);

        var response = Assert.IsType<Dictionary<string, object?>>(result.Result);
        Assert.Equal(-1, (int)response["exit_code"]!);
        Assert.Contains("filter", Assert.IsType<string>(response["stderr"]), StringComparison.Ordinal);
        Assert.Single(sandbox.Sessions.SelectMany(s => s.Invocations));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData(2, 43, 9, false)]
    [InlineData(2, 44, 0, true)]
    [InlineData(2, 53, 0, true)]
    public void A_git_too_old_for_every_override_executes(int major, int minor, int patch, bool read)
    {
        using var tool = ConfinedTool(new Version(major, minor, patch));

        Assert.Equal(read ? ToolAccess.Read : ToolAccess.Execute, tool.AccessFor(new Dictionary<string, object?> { ["command"] = "git status" }));
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public void A_git_whose_version_is_unknown_executes()
    {
        using var tool = new ShellCommandTool(Workspace()) { Confinement = TestConfinement.Off(), GitVersion = () => null };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(new Dictionary<string, object?> { ["command"] = "git log" }));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(new Dictionary<string, object?> { ["command"] = "ls" }));
    }

    [Theory]
    [Trait("BR", "CH-494")]
    [InlineData("git version 2.53.0\n", 2, 53, 0)]
    [InlineData("git version 2.45.1.windows.1", 2, 45, 1)]
    [InlineData("git version 2.39.5 (Apple Git-154)", 2, 39, 5)]
    public void The_git_version_is_read_from_its_banner(string banner, int major, int minor, int patch)
    {
        Assert.Equal(new Version(major, minor, patch), ShellCommandTool.ParseGitVersion(banner));
    }

    [Fact]
    [Trait("BR", "CH-494")]
    public void An_unreadable_banner_gives_no_version()
    {
        Assert.Null(ShellCommandTool.ParseGitVersion("not git"));
    }

    // A bubblewrap view built from the mounts: a git call reads only in a shell confined to them (#497).
    private static ShellCommandTool ConfinedTool(Version gitVersion) =>
        new(Workspace())
        {
            Sandbox = new BubblewrapShellSandbox(() => BubblewrapAvailability.Available("/usr/bin/bwrap")),
            Confinement = new ShellConfinementOptions { Mode = ShellConfinementMode.Bubblewrap },
            GitVersion = () => gitVersion,
        };

    // ── #497 review: an unconfined git is an execution, run with the safe options ─────────────────

    private static ShellCommandTool UnconfinedTool(FakeShellSandbox sandbox, Version gitVersion) =>
        new(Workspace())
        {
            Sandbox = sandbox,
            Confinement = TestConfinement.Off(),
            GitVersion = () => gitVersion,
        };

    // The git call itself: the last one, after the configuration query.
    private static List<string> GitCall(FakeShellSandbox sandbox) =>
        sandbox.Sessions.SelectMany(s => s.Invocations).Last().Arguments.ToList();

    private static FakeShellSandbox NoFilterDrivers() =>
        new() { Configure = session => session.DefaultResult = new ShellRunResult(1, "", "") };

    [Theory]
    [Trait("BR", "CH-497")]
    [InlineData("git status")]
    [InlineData("git log -p")]
    [InlineData("git diff")]
    [InlineData("git show HEAD")]
    public async Task An_unconfined_git_executes_and_runs_with_the_safe_options_and_no_pin(string command)
    {
        var sandbox = NoFilterDrivers();
        using var tool = UnconfinedTool(sandbox, new Version(2, 53, 0));
        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run(command)));

        var result = await tool.CallAsync(new ToolCallRequest("shell_command", Run(command)), Ct);

        Assert.True(result.Success, result.Error);
        var arguments = GitCall(sandbox);
        Assert.Contains("core.fsmonitor=false", arguments);
        Assert.Contains("--no-lazy-fetch", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--git-dir=", StringComparison.Ordinal)
                                                     || argument.StartsWith("--work-tree=", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_git_too_old_for_the_safe_set_runs_without_no_lazy_fetch()
    {
        var sandbox = NoFilterDrivers();
        using var tool = UnconfinedTool(sandbox, new Version(2, 43, 0));

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status")));
        await tool.CallAsync(new ToolCallRequest("shell_command", Run("git status")), Ct);

        Assert.DoesNotContain("--no-lazy-fetch", GitCall(sandbox));
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public async Task A_git_call_runs_with_no_mailmap_and_no_order_file()
    {
        var sandbox = NoFilterDrivers();
        using var tool = UnconfinedTool(sandbox, new Version(2, 53, 0));

        await tool.CallAsync(new ToolCallRequest("shell_command", Run("git log --format=%aN")), Ct);

        var arguments = GitCall(sandbox);
        var global = arguments[..arguments.IndexOf("log")];
        Assert.Contains("mailmap.file=", global);
        Assert.Contains("mailmap.blob=", global);
        Assert.Contains("diff.orderFile=/dev/null", global);
    }

    [Fact]
    [Trait("BR", "CH-497")]
    public void A_bubblewrap_view_with_an_extra_read_only_path_runs_git_as_an_execution()
    {
        var confinement = new ShellConfinementOptions { Mode = ShellConfinementMode.Bubblewrap, ReadOnlyPaths = { "/opt/sdk" } };
        using var tool = new ShellCommandTool(Workspace())
        {
            Sandbox = new BubblewrapShellSandbox(() => BubblewrapAvailability.Available("/usr/bin/bwrap")),
            Confinement = confinement,
            GitVersion = () => new Version(2, 53, 0),
        };

        Assert.Equal(ToolAccess.Execute, tool.AccessFor(Run("git status")));
        Assert.Equal(ToolAccess.Read, tool.AccessFor(Run("cat /workspace/a")));
    }
}
