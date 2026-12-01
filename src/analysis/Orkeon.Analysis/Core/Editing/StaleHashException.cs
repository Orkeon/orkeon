#pragma warning disable CA1032, CA1064

namespace Orkeon.Analysis.Core.Editing;

#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class StaleHashException : Exception
#pragma warning restore S3925
{
    public StaleHashException(string expected, string actual)
        : base($"Stale hash: expected {expected}, actual {actual}. Re-read the node before replacing it.")
    {
        Expected = expected;
        Actual = actual;
    }

    public string Expected { get; }
    public string Actual { get; }
}
