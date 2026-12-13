using Orkeon.Scripting.Configuration;

namespace Orkeon.Cli.Commands.Scripting.Configuration;

/// <summary>
/// CLI-specific sandbox profile. WRAPS — never replaces — <see cref="ScriptingLimitsOptions"/>:
/// produces a fresh instance for the CLI's own <c>JsEngineFactory</c> so the global
/// scripting profile (agents / crews) stays untouched.
/// </summary>
/// <remarks>
/// <para>
/// Defaults match spec §8.1: 64 MB / 100 / 5 min. Less memory than the global 100 MB, because a
/// CLI command should not load an entire crew into memory; a deeper recursion than the global 64
/// and more time than its 30 s.
/// </para>
/// <para>
/// Per-script overrides (<c>defineCommand({ limits: ... })</c>) are NOT honoured in v1:
/// honouring them would require one <c>JsEngineFactory</c> per script, since the limits
/// are engine-construction parameters. The values below apply to every scripted command.
/// </para>
/// </remarks>
public sealed record CliScriptLimitsOptions
{
    /// <summary>Configuration section name (<c>Orkeon:Cli:ScriptCommands:Limits</c>).</summary>
    public const string SectionName = "Orkeon:Cli:ScriptCommands:Limits";

    /// <summary>Memory cap in bytes. Default: 64 MB (spec §8.1 CLI profile).</summary>
    public long MemoryLimitBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Recursion depth cap. Default: 100, above the scripts' 64.</summary>
    public int RecursionLimit { get; init; } = 100;

    /// <summary>Hard timeout for a single command invocation. Default: 5 minutes.</summary>
    public TimeSpan ExecutionTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Produces a <see cref="ScriptingLimitsOptions"/> consumable by <see cref="Orkeon.Scripting.JsEngineFactory"/>.</summary>
    public ScriptingLimitsOptions ToScriptingLimits() => new()
    {
        MemoryLimitBytes = MemoryLimitBytes,
        RecursionLimit = RecursionLimit,
        ExecutionTimeout = ExecutionTimeout,
        // A handler awaits a model or an operator for as long as it takes; Esc-Esc or Ctrl+C ends the wait.
        PromiseTimeout = Timeout.InfiniteTimeSpan,
    };
}
