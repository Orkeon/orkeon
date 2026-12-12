namespace Orkeon.Host.Tests.Doubles;

/// <summary>The real runner, whose <see cref="ResumeAsync"/> throws once <see cref="ThrowsOnResume"/> is set.</summary>
internal sealed class StubThrowingCrewRunner(ICrewRunner inner) : ICrewRunner
{
    /// <summary>Set it to make every resume throw.</summary>
    public volatile bool ThrowsOnResume;

    public Task<HostedRunResult> RunAsync(
        string crewName,
        string prompt,
        string origin,
        Action<string>? onProgress = null,
        Func<string, Task>? onStarted = null,
        IReadOnlyDictionary<string, string>? variables = null,
        RunIdempotency? idempotency = null,
        HostedConversation? conversation = null) =>
        inner.RunAsync(crewName, prompt, origin, onProgress, onStarted, variables, idempotency, conversation);

    public Task<HostedRunResult> ResumeAsync(string runId, string crewName, HostedRunInput input, Func<string, Task>? onStarted = null) =>
        ThrowsOnResume
            ? throw new InvalidOperationException("The resume broke.")
            : inner.ResumeAsync(runId, crewName, input, onStarted);
}
