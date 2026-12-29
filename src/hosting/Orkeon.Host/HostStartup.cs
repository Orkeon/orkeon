using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orkeon.Constants.FileSystem;
using Orkeon.Domain.FileSystem;
using Orkeon.Hosting;

namespace Orkeon.Host;

/// <summary>
/// The command line the daemon was started with, read once into the shape the startup
/// sequence needs. Parsing is deliberately separate from validating: every check below can
/// then be read — and tested — as a question about the same parsed shape.
/// </summary>
/// <param name="SettingsPath">The <c>--settings</c> file the operator named, or null.</param>
/// <param name="Mounts">The operator's own <c>--mount</c> specs, in the order given.</param>
/// <param name="WorkingDirectory">The <c>--working-dir</c> the process must move to, or null.</param>
/// <param name="AllowExternalMounts">Whether <c>--allow-external-mounts</c> was given.</param>
internal sealed record HostCommandLine(
    string? SettingsPath,
    IReadOnlyList<string> Mounts,
    string? WorkingDirectory,
    bool AllowExternalMounts = false);

/// <summary>
/// The outcome of the reserved-root guard: a refusal to report, warnings to re-emit, or
/// neither. <c>RunnerExecution.EnsureReservedRootsAreFree</c> writes its own diagnostics to the
/// writer it is handed (it is shared with three CLI commands), so the daemon captures them — the
/// message has to reach the Windows event log too, where stderr goes nowhere.
/// </summary>
/// <param name="Error">The refusal to report before exiting 78, or null when the roots are free.</param>
/// <param name="Warnings">What the guard wrote to stderr while accepting, verbatim, or null.</param>
internal sealed record ReservedRootsOutcome(string? Error, string? Warnings);

/// <summary>
/// What the startup sequence produced: the host to run, or — its refusal already reported — the
/// exit code to leave with.
/// </summary>
/// <param name="Host">The host, built and not started; null when the configuration was refused.</param>
/// <param name="ExitCode">0 with a host; <see cref="HostConfigurationException.ExitCode"/> after a refusal.</param>
internal sealed record HostLaunch(IHost? Host, int ExitCode);

/// <summary>
/// Everything the daemon does before its host starts: what the command line says, the host it
/// builds, and every reason to refuse a configuration rather than start on it (GATE-01, GAP-35).
/// <para>
/// Each check answers with the operator-facing message instead of writing it, and
/// <see cref="Prepare"/> hands every refusal to one reporter, so <c>Program.cs</c> stays one
/// <c>Report</c> + exit 78 — and so a test can drive the whole sequence, and hold the wording,
/// without a process or a captured console.
/// </para>
/// </summary>
internal static class HostStartup
{
    private const string HelpText = """
    orkeon-host — the Orkeon service host: hosts crews as a daemon and answers chat channels
    and, when enabled, A2A peers.

    Usage (a long option takes its value as '--name value' or '--name=value'):
      orkeon-host [--settings <file>] [--working-dir <dir>] [--mount <physical>:<virtual>:<ro|rw|rwnd>]... [--allow-external-mounts]

    Options:
      -s, --settings <file>     Configuration file (JSON). Defaults to ./appsettings.json,
                                resolved against the working directory; a file named here
                                replaces it.
      -m, --mount <spec>        Additional VFS mount, '<physical>:<virtual>:<rights>'. All three
                                segments are required; rights are ro, rw or rwnd. The virtual
                                path starts with '/' — a physical path is never a virtual path.
                                Quote a segment containing ':' or ';': "C:\src":/workspace:ro.
                                Hosted crew directories are mounted automatically, read-only.
          --working-dir <dir>   Directory to move to before anything is read. Relative settings
                                and crew paths resolve against it. A Windows service starts in
                                System32 — this flag is how it leaves it.
          --allow-external-mounts
                                Allow mounts outside the working directory.
      -h, --help                Show this help and exit.
          --version             Show the version and exit.

    Configuration lives under Orkeon:Host (crews, RunTimeout, ShutdownGracePeriod),
    Orkeon:Host:Discord, Orkeon:Host:Teams, Orkeon:Host:Telegram and Orkeon:Host:A2A. Orkeon:Host:Files gives each
    conversation its files folders, /inbox and /outbox; on Teams, in the personal chat, with
    Orkeon:Host:Teams:SharePointNames and :CertificatePathEnvironmentVariable. Secrets are named
    by environment variable, never written in files.
    Documentation: docs/architecture/service-host.md
    """;

    /// <summary>
    /// What <c>--help</c> or <c>--version</c> asks for, or null when the daemon must run.
    /// <para>
    /// Before this existed, <c>orkeon-host --help</c> silently ignored the flag and started the
    /// daemon — the least helpful possible reading of a question, from a binary whose whole
    /// documentation says "run it in a terminal first".
    /// </para>
    /// </summary>
    public static string? InformationalText(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal))
            return HelpText;

        if (!args.Contains("--version", StringComparer.Ordinal))
            return null;

        var version = typeof(OrkeonHostOptions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            is [System.Reflection.AssemblyInformationalVersionAttribute info, ..] ? info.InformationalVersion : "unknown";

        return $"orkeon-host {version}";
    }

    /// <summary>
    /// The whole sequence that precedes the start, under one barrier (GAP-35): the command line,
    /// the configuration the daemon boots from, the mounts, the runner host and the daemon's own
    /// sections — <c>Orkeon:Host</c>, its <c>A2A</c> and <c>Discord</c> —, read once, here. Every
    /// refusal is reported, and answered with exit 78, which the systemd unit excludes from its
    /// restarts. The runner host used to be built outside the barrier: a typo crashed the daemon,
    /// restarted every ten seconds; and a <c>Discord</c> value the binder could not convert crashed
    /// it later still, when the host built its services.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="report">Where a refusal is reported: the startup failure reporter, or a test's sink.</param>
    /// <param name="configureBuilder">What the binary adds to the host builder: the supervisors' lifetimes.</param>
    /// <returns>The host, built and not started, or the exit code of a refusal already reported.</returns>
    public static HostLaunch Prepare(string[] args, Action<string> report, Action<IHostBuilder>? configureBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(report);

        var command = Read(args);

        // Flags that need a value have one, --working-dir is applied (before anything else touches the
        // disk) and the settings file the operator named really exists.
        if (ValidateArguments(args, command) is { } argumentError)
            return Refused(report, argumentError);

        // The one settings file the daemon reads — the --settings file, else ./appsettings.json —,
        // resolved once --working-dir has moved the process: the boot configuration, the reserved-root
        // guard and the host read that file and no other (GAP-36). The default .NET host laid
        // ./appsettings.json under the file --settings named, and the guard saw neither.
        var settingsPath = StartupProbes.ResolveSettingsPath(command.SettingsPath);

        // Each hosted crew's directory is mounted read-only under a NAME — /crews, /crews-1, …
        // (ADR-008), never identity-mapped: the loader reads through the VFS, and a crew path that
        // only exists on the physical disk would pass the startup probe and then fail on every
        // message. The crew definitions are the host's primary input — declared by the operator in
        // the configuration — and so are the folders it grants its crews: all are inputs of the daemon,
        // readable without the external-mounts opt-in. Only an operator --mount outside the working
        // directory needs --allow-external-mounts (or ORKEON_ALLOW_EXTERNAL_MOUNTS=1).
        HostCrewMountPlan crewPlan;
        List<string> inputs;
        OrkeonHostOptions hostOptions;
        string? teamsCertificate;
        try
        {
            var bootConfiguration = StartupProbes.BuildBootConfiguration(settingsPath);
            hostOptions = ReadSection<OrkeonHostOptions>(bootConfiguration, OrkeonHostOptions.SectionName);
            var crews = hostOptions.Crews;
            crewPlan = HostCrewMounts.For(crews);
            inputs = [.. crewPlan.Mounts.Concat(crews.SelectMany(crew => crew.Mounts))
                .Where(mount => !string.IsNullOrWhiteSpace(mount))
                .Select(FileSystemMount.TryGetBasePath)
                .OfType<string>()];
            if (GrantedFolderRefusal(crews, hostOptions.Files.Enabled) is { } grantError)
                return Refused(report, grantError);
            if (hostOptions.Files.Enabled && hostOptions.Files.Problem() is { } filesProblem)
                return Refused(report, $"orkeon-host: {filesProblem}");

            // Read by the channel alone, from a folder no agent sees: what an unset or relative path means is the channel's to refuse.
            var teams = ReadSection<Gateway.TeamsChannelOptions>(bootConfiguration, Gateway.TeamsChannelOptions.SectionName);
            teamsCertificate = teams.Enabled && hostOptions.Files.Enabled ? teams.ReadCertificatePath() : null;
        }
        catch (HostConfigurationException ex)
        {
            return Refused(report, $"orkeon-host: {ex.Message}");
        }

        // A malformed operator --mount is a configuration error, refused here rather than at the
        // first message.
        if (ValidateMounts(command.Mounts) is { } mountError)
            return Refused(report, mountError);

        if (GuardReservedRoots(command, settingsPath, crewPlan, hostOptions, report) is { } reservedRefusal)
            return reservedRefusal;

        var mounts = new List<string>(command.Mounts);
        mounts.AddRange(crewPlan.Mounts);

        IHost? host = null;
        try
        {
            host = RunnerHost.Build(
                settingsPath,
                new RunnerMountPlan
                {
                    CliMounts = mounts,
                    InputDirectories = inputs,
                    AllowExternalMounts = command.AllowExternalMounts || RunnerEnvironment.AllowExternalMounts,
                    // The daemon keeps the history of its runs unless Orkeon:RunHistory:Enabled says false (FWK-08).
                    RunHistoryByDefault = true,
                    CredentialFiles = teamsCertificate is null ? [] : [(teamsCertificate, Gateway.TeamsChannelOptions.SectionName)],
                },
                configureLogging: null,
                // Everything the daemon adds to the runner host lives in HostServiceRegistration, so a
                // test builds the very host this binary runs — its sections read there, once.
                configureServices: (context, services) => services.AddHostServices(context.Configuration, crewPlan),
                configureBuilder: configureBuilder);
            if (hostOptions.Files.Enabled && FilesRefusal(host, hostOptions) is { } filesRefusal)
                return Refused(report, $"orkeon-host: {filesRefusal}");

            var launch = new HostLaunch(host, 0);
            host = null; // Handed over: the caller disposes of it.
            return launch;
        }
        catch (RunnerSettingsException ex)
        {
            return Refused(report, $"orkeon-host: {ex.Message}");
        }
        catch (HostConfigurationException ex)
        {
            return Refused(report, $"orkeon-host: {ex.Message}");
        }
        finally
        {
            host?.Dispose();
        }
    }

    /// <summary>The refusal of an operator mount that claims a root the daemon needs, null when none does.</summary>
    private static HostLaunch? GuardReservedRoots(
        HostCommandLine command, string? settingsPath, HostCrewMountPlan crewPlan, OrkeonHostOptions hostOptions, Action<string> report)
    {
        // An operator --mount claiming a root the daemon needs for its own crews would otherwise
        // surface as a raw "Duplicate virtual paths" exception thrown out of a DI factory (ADR-008,
        // decision 5). /sandbox is in this list because AddOrkeonFileSystem mounts it unconditionally,
        // in every host — so the guard has to run even when the daemon hosts no crew of its own.
        // settingsPath, not just --mount: the daemon is the most settings-driven entry point in the
        // repo and was the one the guard could not see, so a /crews claimed in appsettings.json met the
        // host's own crew mount and came back as "Duplicate virtual paths" out of a DI factory.
        var reservedRoots = CheckReservedRoots(
            command.Mounts, settingsPath, [.. crewPlan.Roots, RunnerVirtualRoots.Sandbox, .. hostOptions.Files.Enabled ? Files.HostFilesStartup.Roots : []]);
        if (reservedRoots.Error is { } reservedRootsError)
            return Refused(report, reservedRootsError);

        // Accepted, but the guard still had something to say: re-emitted so the terminal and journald
        // contracts stay byte-identical to the CLI's.
        if (reservedRoots.Warnings is { } reservedRootsWarnings)
            HostConsole.Error.Write(reservedRootsWarnings);

        return null;
    }

    /// <summary>
    /// Why the conversations' files cannot be kept where the settings say, judged on the mounts the host was built with;
    /// the operator is warned of a shell no confinement keeps out of them.
    /// </summary>
    private static string? FilesRefusal(IHost host, OrkeonHostOptions options)
    {
        if (Files.HostFilesStartup.Refusal(options, host.Services.GetRequiredService<FileSystemRegistry>()) is { } refusal)
            return refusal;

        if (Files.HostFilesStartup.ShellWarning(host.Services.GetRequiredService<IConfiguration>(), Files.HostFilesStartup.InContainer()) is { } warning)
            HostConsole.Error.WriteLine(warning);
        return null;
    }

    /// <summary>
    /// Binds one of the daemon's sections. A value the binder cannot convert — a
    /// <c>RunTimeout</c> of <c>"abc"</c> — is a refused configuration naming its key (exit 78),
    /// not an exception escaping the start (GAP-35). Only binding happens here, so only the
    /// binder's refusal is converted.
    /// </summary>
    /// <exception cref="HostConfigurationException">A value of the section cannot be converted.</exception>
    internal static T ReadSection<T>(IConfiguration configuration, string sectionName)
        where T : new()
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            return configuration.GetSection(sectionName).Get<T>() ?? new T();
        }
        catch (InvalidOperationException ex)
        {
            // #469: the binder's and the converter's messages quote the value; the refusal names the key alone.
            var refused = RunnerHost.Refused(ex);
            throw refused.InnerException is { } inner
                ? new HostConfigurationException(refused.Message, inner)
                : new HostConfigurationException(refused.Message);
        }
    }

    private static HostLaunch Refused(Action<string> report, string refusal)
    {
        report(refusal);
        return new HostLaunch(null, HostConfigurationException.ExitCode);
    }

    /// <summary>
    /// Reads the flags the daemon understands out of the raw argument array. A long name is read
    /// as <c>--name value</c> or <c>--name=value</c> (cut at the first '='); a short name takes the
    /// next argument whole, '=' included.
    /// </summary>
    public static HostCommandLine Read(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        return ScanLine(args).Command;
    }

    /// <summary>
    /// Everything that must be true before a byte of configuration is read, in the order it
    /// matters: <c>--working-dir</c> is applied FIRST because the settings probe, the boot
    /// configuration and the host itself all resolve relative paths against the current
    /// directory — and a Windows service starts in System32. Applied unconditionally, not only
    /// under the SCM: a terminal <c>--working-dir</c> must mean the same thing, and that is
    /// also what makes the behavior testable off Windows.
    /// <para>
    /// A <c>--settings</c> with no value used to become a silent null, and a typo'd path was
    /// silently ignored by the host builder — the daemon then started with zero crews and the
    /// operator got "nothing configured" instead of "your file is not where you said". Both
    /// are configuration errors, refused before anything starts.
    /// </para>
    /// <para>
    /// OUT-OF-SCOPE: probing the operator-supplied settings path happens on the physical disk;
    /// this bootstrap runs before the VFS exists (see <see cref="StartupProbes"/>).
    /// </para>
    /// </summary>
    /// <returns>The operator-facing refusal, or null when the daemon may carry on.</returns>
    public static string? ValidateArguments(string[] args, HostCommandLine command)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(command);

        if (ScanLine(args).Error is { } scanError)
            return scanError;

        if (command.WorkingDirectory is not null
            && StartupProbes.TryApplyWorkingDirectory(command.WorkingDirectory) is { } workingDirError)
        {
            return $"orkeon-host: {workingDirError}";
        }

        if (command.SettingsPath is not null && !StartupProbes.SettingsFileExists(command.SettingsPath))
            return $"orkeon-host: settings file not found: {command.SettingsPath}";

        return null;
    }

    /// <summary>
    /// CH-10: the first folder granted to a crew that is malformed or missing, the line naming the crew; with the
    /// conversations' files on, the first that claims a path of theirs.
    /// </summary>
    [Orkeon.Compliance.Vfs.SuppressVfsCompliance("EXCEPTION-BOOTSTRAP: probes operator-granted folders on the physical disk at start, before the VFS exists.")]
    private static string? GrantedFolderRefusal(IEnumerable<HostedCrewOptions> crews, bool filesEnabled)
    {
        foreach (var crew in crews)
        {
            foreach (var grant in crew.Mounts.Where(m => !string.IsNullOrWhiteSpace(m)))
            {
                try
                {
                    var mount = FileSystemMount.Parse(grant);
                    if (!Directory.Exists(mount.BasePath))
                        return $"orkeon-host: crew '{crew.Name}' is granted a folder that does not exist: '{grant}'.";
                    if (filesEnabled && Files.HostFilesStartup.Claimed(mount.VirtualPath) is { } claimed)
                        return $"orkeon-host: crew '{crew.Name}' is granted '{grant}': '{claimed}' is the conversation's own folder. Give this mount another virtual name.";
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    return $"orkeon-host: crew '{crew.Name}' is granted an invalid mount '{grant}': {ex.Message}";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses a malformed operator <c>--mount</c> here rather than at the first message. The
    /// mount registry is built lazily inside DI, so an unparseable spec used to let the daemon
    /// log READY, pass its health check, and then fail every crew run it was started for — the
    /// one failure mode a service is least able to report.
    /// </summary>
    /// <returns>The operator-facing refusal, or null when every spec parses.</returns>
    public static string? ValidateMounts(IEnumerable<string> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);

        foreach (var mount in mounts)
        {
            try
            {
                _ = FileSystemMount.Parse(mount);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                return $"orkeon-host: invalid --mount '{mount}': {ex.Message}";
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses an operator mount claiming a root the daemon needs for its own crews, which
    /// would otherwise surface as a raw "Duplicate virtual paths" exception thrown out of a DI
    /// factory — a crash, rather than the configuration mistake it is (ADR-008, decision 5).
    /// <para>
    /// The guard writes its refusal to a buffer of its own here: under the Windows SCM that
    /// message would otherwise go nowhere, and the caller
    /// re-emits whatever the guard wrote so the terminal and journald contracts stay
    /// byte-identical.
    /// </para>
    /// </summary>
    public static ReservedRootsOutcome CheckReservedRoots(
        IEnumerable<string> mounts,
        string? settingsPath,
        string[] reservedRoots)
    {
        ArgumentNullException.ThrowIfNull(reservedRoots);

        using var capture = new StringWriter();
        var free = RunnerExecution.EnsureReservedRootsAreFree(mounts, settingsPath, capture, reservedRoots);

        var written = capture.ToString();
        if (!free)
        {
            var captured = written.TrimEnd();
            return new ReservedRootsOutcome(
                captured.Length > 0 ? captured : "orkeon-host: a reserved virtual root is already claimed.",
                null);
        }

        return new ReservedRootsOutcome(null, written.Length > 0 ? written : null);
    }

    private static readonly string[] ValueFlags = ["--settings", "-s", "--working-dir", "--mount", "-m"];
    private static readonly string[] SwitchFlags = ["--allow-external-mounts", "--help", "-h", "--version"];

    /// <summary>
    /// The one pass over the line: what was read, and the first refusal, if any (an unknown
    /// argument, a flag without its value, an empty or attached value, a repeated --settings or
    /// --working-dir). A bare invocation has no flag, so no refusal.
    /// </summary>
    private static (HostCommandLine Command, string? Error) ScanLine(string[] args)
    {
        string? settings = null;
        string? workingDirectory = null;
        var mounts = new List<string>();
        var allowExternalMounts = false;
        string? error = null;

        for (var index = 0; index < args.Length && error is null; index++)
        {
            var argument = args[index];
            var (name, value) = SplitAttached(argument);
            if (SwitchFlags.Contains(name, StringComparer.Ordinal))
            {
                error = ReadSwitch(name, value, ref allowExternalMounts);
                continue;
            }

            if (!ValueFlags.Contains(name, StringComparer.Ordinal))
            {
                error = $"orkeon-host: unknown argument '{argument}'; see orkeon-host --help";
                continue;
            }

            error = ReadValue(args, ref index, name, ref value);
            if (error is null)
                error = AssignValue(name, value!, ref settings, ref workingDirectory, mounts);
        }

        return (new HostCommandLine(settings, mounts, workingDirectory, allowExternalMounts), error);
    }

    /// <summary>Reads the switch <paramref name="name"/>; the refusal when a value is attached to it.</summary>
    private static string? ReadSwitch(string name, string? value, ref bool allowExternalMounts)
    {
        if (value is not null)
            return $"orkeon-host: {name} takes no value.";
        if (name == "--allow-external-mounts")
            allowExternalMounts = true;
        return null;
    }

    /// <summary>Records the value of the value flag <paramref name="name"/>; the refusal when --settings or --working-dir is repeated.</summary>
    private static string? AssignValue(string name, string value, ref string? settings, ref string? workingDirectory, List<string> mounts)
    {
        string? error = null;
        switch (name)
        {
            case "--settings" or "-s":
                if (settings is not null)
                    error = "orkeon-host: --settings given twice.";
                settings = value;
                break;
            case "--working-dir":
                if (workingDirectory is not null)
                    error = "orkeon-host: --working-dir given twice.";
                workingDirectory = value;
                break;
            default:
                mounts.Add(value);
                break;
        }

        return error;
    }

    /// <summary>The name of <paramref name="argument"/> and the value attached to it (<c>--name=value</c>), null when none is.</summary>
    private static (string Name, string? Value) SplitAttached(string argument)
    {
        var equals = argument.StartsWith("--", StringComparison.Ordinal) ? argument.IndexOf('=', StringComparison.Ordinal) : -1;
        return equals >= 0 ? (argument[..equals], argument[(equals + 1)..]) : (argument, null);
    }

    /// <summary>
    /// Completes <paramref name="value"/> of the value flag <paramref name="name"/>: the next argument
    /// when none is attached. The refusal when there is none, or when the attached one is empty.
    /// </summary>
    private static string? ReadValue(string[] args, ref int index, string name, ref string? value)
    {
        if (value is not null)
            return value.Length == 0 ? $"orkeon-host: {name}= has an empty value." : null;
        if (index + 1 >= args.Length)
            return MissingValue(name);
        value = args[++index];
        return null;
    }

    /// <summary>The refusal of a value flag given last, without its value.</summary>
    private static string MissingValue(string name)
    {
        if (name is "--mount" or "-m")
            return $"orkeon-host: {name} requires a value.";
        var shown = name == "-s" ? "--settings" : name;
        return $"orkeon-host: {shown} requires a path.";
    }
}

/// <summary>Bootstrap-time disk probes, before the host and its VFS exist.</summary>
[Orkeon.Compliance.Vfs.SuppressVfsCompliance("EXCEPTION-BOOTSTRAP: probes the operator-supplied settings path before the host (and thus IFileSystemService) is built.")]
internal static class StartupProbes
{
    /// <summary>Whether the operator-supplied settings file exists on the physical disk.</summary>
    public static bool SettingsFileExists(string path) => File.Exists(path);

    /// <summary>
    /// Applies <c>--working-dir</c>: moves the process to <paramref name="path"/> so every
    /// later relative resolution — the settings probe, <see cref="BuildBootConfiguration"/>,
    /// the host built afterwards — reads from where the operator said, not from wherever the
    /// process happened to start (System32, under the Windows SCM).
    /// </summary>
    /// <returns>An error message when the directory does not exist; null when applied.</returns>
    public static string? TryApplyWorkingDirectory(string path)
    {
        if (!Directory.Exists(path))
            return $"working directory not found: {path}";

        Directory.SetCurrentDirectory(path);
        return null;
    }

    /// <summary>
    /// The settings file the daemon reads: the one <c>--settings</c> names, else
    /// <c>./appsettings.json</c> when there is one — what <c>--help</c> promises —, else none. Both
    /// are read from the working directory, made absolute here once: the boot configuration, the
    /// reserved-root guard and the runner host then read the same file.
    /// </summary>
    /// <param name="settingsPath">The <c>--settings</c> value, or null.</param>
    /// <returns>The absolute path of the file to read, or null when there is none.</returns>
    public static string? ResolveSettingsPath(string? settingsPath)
    {
        if (settingsPath is not null)
            return Path.GetFullPath(settingsPath);

        var conventional = Path.GetFullPath(ConventionalNames.SettingsFile);
        return File.Exists(conventional) ? conventional : null;
    }

    /// <summary>
    /// The configuration the daemon boots from — the one that decides which crew directories
    /// become VFS mounts, read before the host exists —, composed as the host composes its own
    /// (<see cref="RunnerSettings.ReadConfiguration"/>): the variables without a prefix, the file
    /// <see cref="ResolveSettingsPath"/> finds, the <c>ORKEON_</c> variables.
    /// <para>
    /// The file is read from the working directory, explicitly. A bare
    /// <see cref="ConfigurationBuilder"/> resolves a relative file against
    /// <see cref="AppContext.BaseDirectory"/> — the executable's own folder — while
    /// <c>--help</c> promises <c>./appsettings.json</c>, <see cref="SettingsFileExists"/>
    /// probes the working directory, and the real host built a few lines later reads the
    /// working directory too. The daemon therefore took its crew list from one file and
    /// everything else from another, and an operator running
    /// <c>orkeon-host</c> from their crews folder got a daemon hosting nothing with no
    /// diagnostic — the file they were looking at had simply never been read.
    /// </para>
    /// <para>
    /// One file (GAP-36): <c>./appsettings.json</c> and the <c>--settings</c> file used to be read
    /// both, the named one over the other — as the default .NET host read them under the host.
    /// </para>
    /// </summary>
    /// <exception cref="HostConfigurationException">
    /// A settings file cannot be read: named, with the line and the position of what its JSON gets
    /// wrong (GAP-35) — it used to escape the start as an unhandled exception.
    /// </exception>
    public static IConfiguration BuildBootConfiguration(string? settingsPath)
    {
        try
        {
            return RunnerSettings.ReadConfiguration(ResolveSettingsPath(settingsPath));
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException or UnauthorizedAccessException)
        {
            throw new HostConfigurationException(RunnerSettings.DescribeUnreadableSettings(ex), ex);
        }
    }
}
