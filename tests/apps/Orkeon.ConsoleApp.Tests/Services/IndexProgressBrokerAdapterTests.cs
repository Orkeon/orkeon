using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Cli.Commands.Scripting.Progress;
using Orkeon.ConsoleApp.Services;
using Xunit;

namespace Orkeon.ConsoleApp.Tests.Services;

public sealed class IndexProgressBrokerAdapterTests
{
    [Fact]
    public void A_phase_shows_the_indexing_bar()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);

        adapter.Report(new IndexBuildProgress(IndexBuildPhase.Persist, 0, 0));

        Assert.NotNull(broker.Current);
        Assert.Equal("Indexing codebase", broker.Current!.Label);
        Assert.Equal("persisting vectors", broker.Current.Message);
    }

    [Fact]
    public void Done_clears_the_indexing_bar()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        adapter.Report(new IndexBuildProgress(IndexBuildPhase.Enrich, 0, 0));

        adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0));

        Assert.Null(broker.Current);
    }

    [Fact]
    public void Done_leaves_another_operations_bar()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        broker.Report(new ProgressSnapshot { Label = "Other", StartedAt = DateTimeOffset.UtcNow });

        adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0));

        Assert.Equal("Other", broker.Current?.Label);
    }
}
