using System.Globalization;

namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when <c>ctx.receive({ timeout })</c> expires before a message arrives.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class ReceiveTimeoutException : Exception
#pragma warning restore S3925
{
    /// <summary>Timeout that elapsed.</summary>
    public TimeSpan Timeout { get; }

    /// <inheritdoc />
    public ReceiveTimeoutException(TimeSpan timeout)
        : base(string.Format(CultureInfo.InvariantCulture,
            "ctx.receive timed out after {0:N1}s without receiving a message.", timeout.TotalSeconds))
    {
        Timeout = timeout;
    }

    /// <inheritdoc />
    public ReceiveTimeoutException() { }

    /// <inheritdoc />
    public ReceiveTimeoutException(string message) : base(message) { }

    /// <inheritdoc />
    public ReceiveTimeoutException(string message, Exception innerException) : base(message, innerException) { }
}
