using Orkeon.Domain.HumanInput;

namespace Orkeon.Application.Interfaces.Ports;

/// <summary>
/// Interface for providing human input to agents.
/// </summary>
public interface IHumanInputProvider
{
    /// <summary>
    /// Requests input from a human user.
    /// </summary>
    System.Threading.Tasks.Task<string> GetInputAsync(HumanInputContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests confirmation from a human user.
    /// </summary>
    System.Threading.Tasks.Task<bool> GetConfirmationAsync(HumanInputContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a choice from a human user.
    /// </summary>
    System.Threading.Tasks.Task<string> GetChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests several choices from a human user.
    /// </summary>
    System.Threading.Tasks.Task<IReadOnlyList<string>> GetMultiChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This provider does not support multiple choices.");

    /// <summary>
    /// Asks the questions of <see cref="HumanInputContext.Questions"/> together. A provider that shows no form asks
    /// them one after the other through the other methods (<see cref="HumanInputForms.AskOneByOneAsync"/>).
    /// </summary>
    System.Threading.Tasks.Task<HumanInputFormResult> GetFormAsync(HumanInputContext context, CancellationToken cancellationToken = default)
        => HumanInputForms.AskOneByOneAsync(this, context, cancellationToken);

    /// <summary>
    /// Gets whether this provider puts the question to a person who answers it (a terminal, a stream a client reads). A
    /// provider that answers on its own (auto-approve) says false: a run that can pause for a human does so instead of
    /// asking it (FWK-23).
    /// </summary>
    bool AsksAPerson => true;

    /// <summary>
    /// Checks if human input is available.
    /// </summary>
    System.Threading.Tasks.Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
}
