#pragma warning disable CA1032, CA1064

namespace Orkeon.Analysis.Core.Editing;

#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class ParseBrokenException : Exception
#pragma warning restore S3925
{
    public ParseBrokenException(IReadOnlyList<string> diagnostics)
        : base($"The replacement introduces parse errors: {string.Join("; ", diagnostics)}")
    {
        Diagnostics = diagnostics;
    }

    public IReadOnlyList<string> Diagnostics { get; }
}
