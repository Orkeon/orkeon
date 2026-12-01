namespace Orkeon.Scripting.Exceptions;

/// <summary>
/// Thrown when a script tries to mutate <c>ctx.state</c> directly instead of going
/// through <c>ctx.state.with(fn)</c>. SCR-08 enforces this via a JS proxy that traps
/// <c>set</c> on the state object.
/// </summary>
#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class StateMutationOutsideWithException : Exception
#pragma warning restore S3925
{
    /// <summary>Property the script tried to set.</summary>
    public string PropertyName { get; }

    /// <inheritdoc />
    public StateMutationOutsideWithException(string propertyName)
        : base($"Direct mutation of ctx.state.'{propertyName}' is forbidden. Use ctx.state.with(prev => ...) for atomic updates.")
    {
        PropertyName = propertyName;
    }

    /// <inheritdoc />
    public StateMutationOutsideWithException()
    {
        PropertyName = string.Empty;
    }

    /// <inheritdoc />
    public StateMutationOutsideWithException(string message, Exception innerException) : base(message, innerException)
    {
        PropertyName = string.Empty;
    }
}
