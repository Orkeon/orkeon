using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.HumanInput;

namespace Orkeon.Application.Tests.Doubles;

/// <summary>An <see cref="IHumanInputProvider"/> without a form of its own: answers each kind with a set reply and keeps what it was asked.</summary>
internal sealed class FakeHumanInputProvider : IHumanInputProvider
{
    public string InputReply { get; set; } = string.Empty;

    public string ChoiceReply { get; set; } = string.Empty;

    public IReadOnlyList<string> MultiChoiceReply { get; set; } = [];

    /// <summary>Whether a person answers; false plays an unattended provider.</summary>
    public bool AsksAPerson { get; set; } = true;

    /// <summary>When set, a choice reply that is none of the options becomes the first option, as a durable provider does.</summary>
    public bool ChoiceKeepsToOptions { get; set; }

    /// <summary>Run after each call is recorded, to act between two questions.</summary>
    public Action? OnCall { get; set; }

    /// <summary>The calls received, in order: the method's kind ("input", "choice", "multi") and its context.</summary>
    public List<(string Kind, HumanInputContext Context)> Calls { get; } = [];

    public System.Threading.Tasks.Task<string> GetInputAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add(("input", context));
        OnCall?.Invoke();
        return System.Threading.Tasks.Task.FromResult(InputReply);
    }

    public System.Threading.Tasks.Task<bool> GetConfirmationAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add(("confirm", context));
        OnCall?.Invoke();
        return System.Threading.Tasks.Task.FromResult(true);
    }

    public System.Threading.Tasks.Task<string> GetChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add(("choice", context));
        OnCall?.Invoke();
        var reply = ChoiceKeepsToOptions && !context.Options.Contains(ChoiceReply, StringComparer.Ordinal) ? context.Options[0] : ChoiceReply;
        return System.Threading.Tasks.Task.FromResult(reply);
    }

    public System.Threading.Tasks.Task<IReadOnlyList<string>> GetMultiChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add(("multi", context));
        OnCall?.Invoke();
        return System.Threading.Tasks.Task.FromResult(MultiChoiceReply);
    }

    public System.Threading.Tasks.Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => System.Threading.Tasks.Task.FromResult(true);
}
