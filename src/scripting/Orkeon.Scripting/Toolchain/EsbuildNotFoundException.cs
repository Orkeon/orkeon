namespace Orkeon.Scripting.Toolchain;

/// <summary>
/// Thrown when the esbuild binary cannot be located through any of the configured
/// resolution strategies (config, env var, bundled binary, PATH).
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class EsbuildNotFoundException : Exception
#pragma warning restore S3925
{
    /// <inheritdoc />
    public EsbuildNotFoundException(string message) : base(message) { }

    /// <inheritdoc />
    public EsbuildNotFoundException() { }

    /// <inheritdoc />
    public EsbuildNotFoundException(string message, Exception innerException) : base(message, innerException) { }
}
