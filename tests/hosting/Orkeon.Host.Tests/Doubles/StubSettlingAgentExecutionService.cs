using Orkeon.Application.Context;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Domain.Task;
using DomainAgent = Orkeon.Domain.Agent.Agent;

namespace Orkeon.Host.Tests.Doubles;

/// <summary>
/// Held by a test: the run's scope, disposed after the run recorded <c>run.finished</c> and before it frees its slot, waits on
/// it, so the run stays in the registry while its history already reads how it ended.
/// </summary>
internal sealed class SettlingGate : IDisposable
{
    private readonly ManualResetEventSlim _released = new(initialState: false);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When false, the scope is disposed at once.</summary>
    public bool Holds { get; set; }

    /// <summary>Completes when a scope started to wait.</summary>
    public System.Threading.Tasks.Task Reached => _reached.Task;

    /// <summary>Lets every waiting scope go on.</summary>
    public void Release()
    {
        Holds = false;
        _released.Set();
    }

    /// <summary>Waits until <see cref="Release"/>, when the gate holds; a hang guard ends the wait of a test that never releases.</summary>
    public void Wait()
    {
        if (!Holds)
            return;
        _reached.TrySetResult();
        _released.Wait(TimeSpan.FromMinutes(2));
    }

    /// <inheritdoc />
    public void Dispose() => _released.Dispose();
}

/// <summary>An <see cref="IAgentExecutionService"/> that does what <c>inner</c> does and, disposed with the run's scope, waits on the <see cref="SettlingGate"/>.</summary>
internal sealed class StubSettlingAgentExecutionService(IAgentExecutionService inner, SettlingGate gate) : IAgentExecutionService, IDisposable
{
    /// <inheritdoc />
    public System.Threading.Tasks.Task<TaskResult> ExecuteTaskAsync(DomainAgent agent, ICrewTask task, SimpleExecutionContext context, CancellationToken cancellationToken = default) =>
        inner.ExecuteTaskAsync(agent, task, context, cancellationToken);

    /// <inheritdoc />
    public System.Threading.Tasks.Task<TaskResult<TOutput>> ExecuteTaskAsync<TOutput>(
        DomainAgent agent, ICrewTask task, SimpleExecutionContext context, CancellationToken cancellationToken = default)
        where TOutput : class =>
        inner.ExecuteTaskAsync<TOutput>(agent, task, context, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => gate.Wait();
}
