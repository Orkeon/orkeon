#pragma warning disable CA1032, CA1064

namespace Orkeon.Analysis.Core.Editing;

#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class EditConflictException : Exception
#pragma warning restore S3925
{
    public EditConflictException(string message)
        : base(message)
    {
    }
}
