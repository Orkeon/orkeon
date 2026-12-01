using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Cli.Commands.Scripting.Progress;

namespace Orkeon.ConsoleApp.Services;

/// <summary>
/// Routes the codebase indexer's build notifications (<see cref="IndexBuildProgress"/>)
/// into the CLI <see cref="ProgressBroker"/>, so a long <c>index_codebase</c> run drives
/// the TUI status-line bar like any scripted operation. <see cref="IndexBuildPhase.Done"/>,
/// the builder's last report, clears that bar, only when it is still this instance's.
/// </summary>
/// <remarks>
/// Implements <see cref="IProgress{T}"/> directly (no <see cref="Progress{T}"/> base):
/// the BCL class marshals through the captured SynchronizationContext, which under
/// Terminal.Gui would queue every per-file tick onto the UI loop — the broker is already
/// thread-safe and the UI polls it, so reports must stay on the calling thread.
/// Two builds of one instance at once share the label and the ticket: the first Done clears
/// the bar until the other build reports again, as the broker's single slot implies.
/// </remarks>
internal sealed class IndexProgressBrokerAdapter : IProgress<IndexBuildProgress>
{
    private const string Label = "Indexing codebase";

    private readonly ProgressBroker _broker;

    public IndexProgressBrokerAdapter(ProgressBroker broker)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
    }

    public void Report(IndexBuildProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Phase == IndexBuildPhase.Done)
        {
            // The build has ended: the bar goes, rather than staying frozen on its last phase until the crew ends (#515).
            // Label and ticket both: another crew's indexing bar, or this crew's own progress_report bar, stays.
            _broker.ClearLabel(Label, ProgressAmbient.CurrentInstance?.Ticket);
            return;
        }
        var counted = value.Total > 0;
        _broker.Report(new ProgressSnapshot
        {
            Label = Label,
            Step = counted ? value.Current : null,
            Total = counted ? value.Total : null,
            Message = Describe(value.Phase),
            StartedAt = DateTimeOffset.UtcNow,
            Ticket = ProgressAmbient.CurrentInstance?.Ticket,
        });
    }

    private static string Describe(IndexBuildPhase phase) => phase switch
    {
        IndexBuildPhase.Discovery => "discovering files",
        IndexBuildPhase.Parse => "parsing sources",
        IndexBuildPhase.Resolve => "resolving dependencies",
        IndexBuildPhase.Enrich => "summarizing nodes",
        IndexBuildPhase.Embed => "embedding nodes",
        IndexBuildPhase.Persist => "persisting vectors",
        _ => "indexing",
    };
}
