namespace Orkeon.Forge;

/// <summary>The diagnostic ids of the forge library (#526).</summary>
public static class ForgeDiagnostics
{
    /// <summary>
    /// The experimental id of the whole <c>Orkeon.Forge</c> surface: the forge and the use-case gallery as a
    /// library a host runs in-process. It may change in a minor release until the hosts that use it have settled it
    /// (docs/reference/stability.md).
    /// </summary>
    public const string Experimental = "ORKEXP011";

    /// <summary>Where the experimental diagnostics are described: the help link of <see cref="Experimental"/>.</summary>
#pragma warning disable S1075 // Documentation link of a shipped public constant, used as the [Experimental] UrlFormat; not a filesystem path.
    public const string ExperimentalUrl = "https://github.com/Orkeon/orkeon/blob/main/docs/reference/experimental-apis.md";
#pragma warning restore S1075
}
