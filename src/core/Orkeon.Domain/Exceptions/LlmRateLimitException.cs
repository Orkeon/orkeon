namespace Orkeon.Domain.Exceptions;

/// <summary>A rate-limit window longer than the maximum wait the caller accepts.</summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class LlmRateLimitException : DomainException
#pragma warning restore S3925
{
    /// <summary>The wait the server asked for.</summary>
    public TimeSpan Wait { get; }

    /// <summary>Creates the exception without a message.</summary>
    public LlmRateLimitException() { }

    /// <summary>Creates the exception with a message.</summary>
    public LlmRateLimitException(string message) : base(message) { }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public LlmRateLimitException(string message, Exception innerException) : base(message, innerException) { }

    /// <summary>Creates the exception with a message and the wait the server asked for.</summary>
    public LlmRateLimitException(string message, TimeSpan wait) : base(message) => Wait = wait;
}
