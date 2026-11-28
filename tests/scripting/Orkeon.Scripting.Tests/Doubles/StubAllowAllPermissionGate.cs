using Orkeon.Application.Interfaces.Security;
using Orkeon.Domain.Tools;

namespace Orkeon.Scripting.Tests.Doubles;

/// <summary>A gate that allows every call whatever the mode, and records the modes it was asked under.</summary>
internal sealed class StubAllowAllPermissionGate : IPermissionGate
{
    public List<string> Modes { get; } = new();

    public Task<PermissionVerdict> CheckAsync(
        string toolName, IReadOnlyDictionary<string, object?> arguments, string mode,
        ToolAccess declaredAccess = ToolAccess.Unspecified, CancellationToken cancellationToken = default)
    {
        lock (Modes) Modes.Add(mode);
        return Task.FromResult(PermissionVerdict.Allow());
    }
}
