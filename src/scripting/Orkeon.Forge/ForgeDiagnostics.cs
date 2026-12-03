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
}
