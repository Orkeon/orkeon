namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when a script-supplied builder configuration is invalid: missing required
/// fields, illegal value combinations, or contracts violated by the script author.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class InvalidScriptException : Exception
#pragma warning restore S3925
{
    /// <inheritdoc />
    public InvalidScriptException() { }

    /// <inheritdoc />
    public InvalidScriptException(string message) : base(message) { }

    /// <inheritdoc />
    public InvalidScriptException(string message, Exception inner) : base(message, inner) { }
}
