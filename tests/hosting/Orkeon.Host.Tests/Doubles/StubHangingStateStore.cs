using Orkeon.Application.Interfaces.Checkpointing;

namespace Orkeon.Host.Tests.Doubles;

/// <summary>
/// A state store over a real one whose <see cref="GetAsync"/> waits for its token once <see cref="HangsReads"/> is set: a
/// resume's check that never ends until the run's deadline (or a cancel) stops it.
/// </summary>
internal sealed class StubHangingStateStore(IStateStore inner) : IStateStore
{
    /// <summary>Set it to make every read hang until its token is cancelled.</summary>
    public volatile bool HangsReads;

    public System.Threading.Tasks.Task SaveAsync(SessionState state, CancellationToken ct = default) => inner.SaveAsync(state, ct);

    public async System.Threading.Tasks.Task<SessionState?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (HangsReads)
            await System.Threading.Tasks.Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return await inner.GetAsync(sessionId, ct).ConfigureAwait(false);
    }

    public System.Threading.Tasks.Task<SessionState?> GetLatestForCrewAsync(string crewKey, CancellationToken ct = default) => inner.GetLatestForCrewAsync(crewKey, ct);

    public System.Threading.Tasks.Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

    public System.Threading.Tasks.Task DeleteAsync(string sessionId, CancellationToken ct = default) => inner.DeleteAsync(sessionId, ct);

    public System.Threading.Tasks.Task<VersionedState> SaveVersionedAsync(SessionState state, string? stepId = null, string? label = null, CancellationToken ct = default) =>
        inner.SaveVersionedAsync(state, stepId, label, ct);

    public System.Threading.Tasks.Task<IReadOnlyList<VersionSummary>> GetHistoryAsync(string sessionId, int? limit = null, CancellationToken ct = default) =>
        inner.GetHistoryAsync(sessionId, limit, ct);

    public System.Threading.Tasks.Task<VersionedState?> GetVersionAsync(string sessionId, string versionId, CancellationToken ct = default) =>
        inner.GetVersionAsync(sessionId, versionId, ct);

    public System.Threading.Tasks.Task<VersionedState?> GetAtAsync(string sessionId, DateTime timestamp, CancellationToken ct = default) =>
        inner.GetAtAsync(sessionId, timestamp, ct);

    public System.Threading.Tasks.Task<VersionedState?> GetByStepAsync(string sessionId, string stepId, CancellationToken ct = default) =>
        inner.GetByStepAsync(sessionId, stepId, ct);

    public System.Threading.Tasks.Task<VersionedState> ForkAsync(string sourceSessionId, string sourceVersionId, string? label = null, CancellationToken ct = default) =>
        inner.ForkAsync(sourceSessionId, sourceVersionId, label, ct);

    public System.Threading.Tasks.Task<StateDiff> DiffAsync(string sessionId, string fromVersionId, string toVersionId, CancellationToken ct = default) =>
        inner.DiffAsync(sessionId, fromVersionId, toVersionId, ct);
}
