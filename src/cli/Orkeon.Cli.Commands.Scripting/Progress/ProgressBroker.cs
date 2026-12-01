namespace Orkeon.Cli.Commands.Scripting.Progress;

/// <summary>
/// Host-side rendezvous between the operations that report progress (command scripts via
/// <c>ctx.progress</c>, crew scripts via the <c>progress_report</c> tool, framework hooks
/// like the codebase indexer) and the surfaces that render it (the TUI status line, the
/// agents pane). Single slot, last-write-wins.
/// </summary>
/// <remarks>
/// A single slot is deliberate: the REPL's long operations are serialised in practice
/// (the main loop is <c>maxConcurrent: 1</c>), and one status line can only show one bar.
/// <see cref="ProgressSnapshot.Ticket"/> keeps the door open for keying by instance if
/// concurrent operations ever become real. Thread-safe: written from pool threads and the
/// Jint engine thread, read from the Terminal.Gui UI timer.
/// </remarks>
public sealed class ProgressBroker
{
    private readonly object _gate = new();
    private ProgressSnapshot? _current;

    /// <summary>The operation currently reporting, or null when the slot is clear.</summary>
    public ProgressSnapshot? Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// Publishes a snapshot. When the label matches the current one the original
    /// <see cref="ProgressSnapshot.StartedAt"/> is preserved so the elapsed readout does
    /// not restart on every update.
    /// </summary>
    public void Report(ProgressSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            // A publisher that left StartedAt unset is stamped "now"; a snapshot carrying the
            // same label as the current one keeps the stamp it already had.
            var reported = snapshot.StartedAt == default ? DateTimeOffset.UtcNow : snapshot.StartedAt;
            var startedAt = _current is { } cur && string.Equals(cur.Label, snapshot.Label, StringComparison.Ordinal)
                ? cur.StartedAt
                : reported;
            _current = snapshot with { StartedAt = startedAt };
        }
    }

    /// <summary>Clears the slot unconditionally.</summary>
    public void Clear()
    {
        lock (_gate) _current = null;
    }

    /// <summary>
    /// Clears the slot only if the current snapshot carries <paramref name="ticket"/> —
    /// the completion path of one instance must not erase a newer operation's progress.
    /// </summary>
    public void ClearTicket(string ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return;
        lock (_gate)
        {
            if (string.Equals(_current?.Ticket, ticket, StringComparison.Ordinal))
                _current = null;
        }
    }

    /// <summary>
    /// Clears the slot only if the current snapshot carries <paramref name="label"/> —
    /// same guard as <see cref="ClearTicket"/> for publishers that have no ticket. A publisher that
    /// stamps a ticket clears with <see cref="ClearLabel(string, string?)"/>, so it leaves the same
    /// label another instance is reporting.
    /// </summary>
    public void ClearLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return;
        lock (_gate)
        {
            if (string.Equals(_current?.Label, label, StringComparison.Ordinal))
                _current = null;
        }
    }

    /// <summary>
    /// Clears the slot only if the current snapshot carries both <paramref name="label"/> and
    /// <paramref name="ticket"/> (null matching an unticketed snapshot): a publisher clears its own bar without
    /// hiding the same label another instance is still reporting, nor the other bars of its own instance.
    /// </summary>
    public void ClearLabel(string label, string? ticket)
    {
        if (string.IsNullOrEmpty(label)) return;
        lock (_gate)
        {
            if (string.Equals(_current?.Label, label, StringComparison.Ordinal)
                && string.Equals(_current?.Ticket, ticket, StringComparison.Ordinal))
                _current = null;
        }
    }
}
