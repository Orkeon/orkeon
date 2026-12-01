namespace Orkeon.Analysis.Core.Structural;

#pragma warning disable S3925 // BinaryFormatter serialization is obsolete in .NET 10 (SYSLIB0051); ISerializable pattern not required
public sealed class UnsupportedRuleKeyException : Exception
#pragma warning restore S3925
{
    public UnsupportedRuleKeyException()
    {
    }

    public UnsupportedRuleKeyException(string key)
        : base($"Unsupported rule key '{key}'. Supported keys: {RuleParser.SupportedKeys}.")
    {
        Key = key;
    }

    public UnsupportedRuleKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string Key { get; } = string.Empty;
}
