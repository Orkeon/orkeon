using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Orkeon.Compliance.Vfs;
using Orkeon.Tools.Web.Browser;
using Orkeon.Tools.Web.Chromium;
using Orkeon.Tools.Web.Firefox;
using Orkeon.Tools.Web.Firefox.BiDi;

namespace Orkeon.Tools.Web.Obscura;

/// <summary>
/// Starts <c>obscura serve</c> on the loopback, on a port the system picks, reads its address from the
/// ready file it writes, and drives it over its DevTools protocol through <see cref="ObscuraTransport"/>.
/// Obscura has no window: it always runs headless. Experimental: verified on <see cref="MinimumVersion"/>.
/// </summary>
internal sealed partial class ObscuraEngine : IBrowserEngine
{
    /// <summary>The value of <c>Engine</c> that picks Obscura.</summary>
    public const string EngineId = "obscura";

    /// <summary>The variable Obscura reads its access token from.</summary>
    internal const string TokenVariable = "OBSCURA_CDP_TOKEN";

    /// <summary>The variable that would let Obscura load private addresses: set off unless the tool allows them.</summary>
    internal const string PrivateNetworkVariable = "OBSCURA_ALLOW_PRIVATE_NETWORK";

    /// <summary>The file, in the browser's folder, Obscura writes its address to once it listens.</summary>
    internal const string ReadyFileName = "ready.json";

    /// <summary>The oldest Obscura the engine was verified on: an older one is refused.</summary>
    internal static readonly Version MinimumVersion = new(0, 2, 9);

    private static readonly TimeSpan s_readyPoll = TimeSpan.FromMilliseconds(50);

    private readonly FirefoxToolOptions _options;
    private readonly ILogger? _logger;
    private readonly Func<string, string?> _readEnvironment;
    private readonly Func<string, CancellationToken, Task<string?>> _readVersion;
    private readonly Func<string> _newToken;

    public ObscuraEngine(
        FirefoxToolOptions options,
        ILogger? logger = null,
        Func<string, string?>? readEnvironment = null,
        Func<string, CancellationToken, Task<string?>>? readVersion = null,
        Func<string>? newToken = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
        _readEnvironment = readEnvironment ?? Environment.GetEnvironmentVariable;
        _readVersion = readVersion ?? ReadVersionAsync;
        _newToken = newToken ?? NewToken;
    }

    /// <inheritdoc/>
    public string Id => EngineId;

    /// <inheritdoc/>
    public string DisplayName => "Obscura";

    /// <inheritdoc/>
    public BrowserEngineCapabilities Capabilities { get; } = new() { Headless = true, HeadlessOnly = true, NamedProfiles = false };

    /// <summary>
    /// The arguments <c>obscura serve</c> is started with: the loopback, a port the system picks, one worker,
    /// the ready file. <c>--allow-private-network</c> only when the tool allows it; never <c>--stealth</c>.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string readyFile, bool allowPrivateNetwork)
    {
        ArgumentException.ThrowIfNullOrEmpty(readyFile);
        List<string> arguments = ["serve", "--host", "127.0.0.1", "--port", "0", "--workers", "1", "--ready-file", readyFile];
        if (allowPrivateNetwork)
            arguments.Add("--allow-private-network");
        return arguments;
    }

    /// <summary>
    /// The variables added to Obscura's environment: the token of this launch, and private addresses kept
    /// refused when the tool does not allow them, whatever the host's environment says.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildEnvironment(string token, bool allowPrivateNetwork)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { [TokenVariable] = token };
        if (!allowPrivateNetwork)
            environment[PrivateNetworkVariable] = "0";
        return environment;
    }

    /// <summary>The version <c>obscura --version</c> prints (<c>obscura 0.2.9</c>), or <c>null</c>.</summary>
    public static Version? ParseVersion(string? output)
    {
        var match = output is null ? Match.Empty : VersionPattern().Match(output);
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    /// <summary>The WebSocket endpoint a ready file describes, or <c>null</c> when it describes none on the loopback.</summary>
    public static Uri? ReadEndpoint(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        JsonObject? ready;
        try
        {
            ready = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        var host = ready?["host"] is JsonValue h && h.TryGetValue<string>(out var name) ? name : null;
        var port = ready?["port"] is JsonValue p && p.TryGetValue<int>(out var number) ? number : 0;
        var path = ready?["websocket_path"] is JsonValue w && w.TryGetValue<string>(out var at) ? at : null;
        if (host is null || port is <= 0 or > 65535 || path is null || !path.StartsWith('/'))
            return null;

        // Obscura was told to listen on the loopback: an address elsewhere is not its own.
        if (!IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address))
            return null;
        var authority = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : host;
        return Uri.TryCreate(string.Create(CultureInfo.InvariantCulture, $"ws://{authority}:{port}{path}"), UriKind.Absolute, out var endpoint) ? endpoint : null;
    }

    /// <summary>A token of 32 random bytes, in base64url.</summary>
    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <inheritdoc/>
    public async Task<IBrowserProcess> LaunchAsync(BrowserProfileChoice profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var executable = LocateOnHost() ?? throw BrowserHost.Missing(DisplayName, _options);
        await CheckVersionAsync(executable, cancellationToken).ConfigureAwait(false);
        var headless = BrowserHost.ResolveHeadless(this, _options, _readEnvironment, _logger);

        var folder = ChromiumProfile.Create(ResolveRoot(_options.ProfileRoot));
        var readyFile = Path.Combine(folder.Directory, ReadyFileName);
        var token = _newToken();
        var startup = TimeSpan.FromSeconds(_options.StartupTimeoutSeconds);
        var commandTimeout = TimeSpan.FromSeconds(_options.CommandTimeoutSeconds);
        return await BrowserHost.LaunchAsync(new BrowserLaunch
        {
            DisplayName = DisplayName,
            Executable = executable,
            Arguments = BuildArguments(readyFile, _options.AllowPrivateNetwork),
            Environment = BuildEnvironment(token, _options.AllowPrivateNetwork),
            ReadEndpoint = static _ => null,
            AwaitEndpointAsync = ct => WaitForReadyFileAsync(readyFile, ct),
            ConnectAsync = async (endpoint, ct) =>
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(startup);
                return await ObscuraTransport.ConnectAsync(endpoint, token, commandTimeout, _logger, bounded.Token).ConfigureAwait(false);
            },
            RemoveProfileAsync = folder.RemoveAsync,
            Profile = profile,
            Headless = headless,
            Startup = startup,

            // Obscura answers Browser.close and keeps serving: there is nothing to wait for.
            ExitGrace = TimeSpan.Zero,
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Refuses, by name, an Obscura older than <see cref="MinimumVersion"/> or one that does not say its version.</summary>
    /// <exception cref="FirefoxException">The version is unknown or too old.</exception>
    internal async Task CheckVersionAsync(string executable, CancellationToken cancellationToken)
    {
        var said = await _readVersion(executable, cancellationToken).ConfigureAwait(false);
        var version = ParseVersion(said)
            ?? throw new FirefoxException(
                $"Obscura at '{executable}' did not say its version (obscura --version): the browser tool needs Obscura {MinimumVersion} or later.");
        if (version < MinimumVersion)
        {
            throw new FirefoxException(
                $"Obscura {version} is older than {MinimumVersion}, the oldest version the browser tool was verified on: install Obscura {MinimumVersion} or later.");
        }
    }

    [SuppressVfsCompliance("OUT-OF-SCOPE: probes the host for the obscura program, as the docker sandbox probes for docker; not a VFS path.")]
    internal string? LocateOnHost() => BrowserHost.Locate(
        _options.ExecutablePath, ["obscura"], _readEnvironment("PATH"), [], File.Exists, OperatingSystem.IsWindows());

    [SuppressVfsCompliance("OUT-OF-SCOPE: the browser's own folder on the host, outside every mount.")]
    private static string ResolveRoot(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? Path.Combine(Path.GetTempPath(), "orkeon-" + EngineId) : Path.GetFullPath(configured);

    /// <summary>Waits for the ready file Obscura writes, atomically, once it listens.</summary>
    [SuppressVfsCompliance("OUT-OF-SCOPE: the ready file of the browser process, in its own folder on the host, outside every mount.")]
    internal static async Task<Uri> WaitForReadyFileAsync(string readyFile, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (File.Exists(readyFile))
            {
                string json;
                try
                {
                    json = await File.ReadAllTextAsync(readyFile, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // Being written: read again at the next poll.
                    json = string.Empty;
                }
                catch (UnauthorizedAccessException ex)
                {
                    // Said without the path: it is the host's, which no answer names.
                    throw new FirefoxException("Obscura's ready file could not be read: access to it was refused.", ex);
                }

                if (ReadEndpoint(json) is { } endpoint)
                    return endpoint;
                if (json.Length > 0)
                    throw new FirefoxException("Obscura wrote a ready file that names no address on the loopback.");
            }

            await Task.Delay(s_readyPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What <c>obscura --version</c> prints, or <c>null</c> when it does not say it within the startup
    /// timeout. Its error stream is read to the end beside its output, so a program that writes there
    /// cannot block on a full pipe; a program still running when the read ends - timed out, or the caller
    /// gave up - is killed.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification = "Best-effort end of a child that may have exited meanwhile.")]
    private async Task<string?> ReadVersionAsync(string executable, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--version");
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new FirefoxException($"Obscura could not be started from '{executable}' ({ex.Message}).", ex);
        }

        process.StandardInput.Close();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(_options.StartupTimeoutSeconds));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(bounded.Token);
            var output = await process.StandardOutput.ReadToEndAsync(bounded.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
            return output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // Gone meanwhile.
            }
        }
    }

    [GeneratedRegex(@"^\s*obscura\s+v?(\d+\.\d+\.\d+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex VersionPattern();
}
