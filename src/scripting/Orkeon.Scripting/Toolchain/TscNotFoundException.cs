namespace Orkeon.Scripting.Toolchain;

/// <summary>
/// Thrown when the TypeScript compiler (<c>tsc</c>) cannot be located or started, so a script
/// cannot be type-checked. A host decides what that costs (<see cref="Configuration.TypeCheckMode"/>).
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class TscNotFoundException : Exception
#pragma warning restore S3925
{
    /// <inheritdoc />
    public TscNotFoundException(string message) : base(message) { }

    /// <inheritdoc />
    public TscNotFoundException() { }

    /// <inheritdoc />
    public TscNotFoundException(string message, Exception innerException) : base(message, innerException) { }
}
