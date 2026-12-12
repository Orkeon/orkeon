using Orkeon.Application.Context;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Domain.HumanInput;
using Orkeon.Domain.Task;
using DomainAgent = Orkeon.Domain.Agent.Agent;

namespace Orkeon.Host.Tests.Doubles;

/// <summary>Held by a test: a task that got all its answers waits on it, so the run stays in flight until it is released.</summary>
internal sealed class FormGate
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When false, the task does not wait.</summary>
    public bool Holds { get; set; }

    /// <summary>The prompts asked, each time a question reached the human input provider (in order).</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Lets every waiting task go on.</summary>
    public void Release() => _released.TrySetResult();

    /// <summary>Waits until <see cref="Release"/>, when the gate holds.</summary>
    public System.Threading.Tasks.Task WaitAsync(CancellationToken ct) => Holds ? _released.Task.WaitAsync(ct) : System.Threading.Tasks.Task.CompletedTask;
}

/// <summary>
/// An <see cref="IAgentExecutionService"/> whose only task asks a human each of its <c>prompts</c> in turn, as a form does, then
/// waits on the <see cref="FormGate"/> and answers <c>answers:a|b</c>. A task told to stop on a question ends failed, as the
/// agent loop does.
/// </summary>
internal sealed class FormAgentExecutionService(IHumanInputProvider human, FormGate gate, params string[] prompts) : IAgentExecutionService
{
    /// <inheritdoc />
    public async System.Threading.Tasks.Task<TaskResult> ExecuteTaskAsync(
        DomainAgent agent, ICrewTask task, SimpleExecutionContext context, CancellationToken cancellationToken = default)
    {
        var answers = new List<string>();
        try
        {
            foreach (var prompt in prompts)
            {
                lock (gate.Asked)
                    gate.Asked.Add(prompt);
                answers.Add(await human.GetInputAsync(HumanInputContext.CreateTextInput(agent.Id, task.TaskId, prompt), cancellationToken).ConfigureAwait(false));
            }
        }
        catch (RunSuspendedException ex)
        {
            return new TaskResult(false, "", null, [], TimeSpan.Zero, ex.Message);
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new TaskResult(true, $"answers:{string.Join('|', answers)}", null, [], TimeSpan.Zero);
    }

    /// <inheritdoc />
    public System.Threading.Tasks.Task<TaskResult<TOutput>> ExecuteTaskAsync<TOutput>(
        DomainAgent agent, ICrewTask task, SimpleExecutionContext context, CancellationToken cancellationToken = default)
        where TOutput : class =>
        throw new NotSupportedException();
}
