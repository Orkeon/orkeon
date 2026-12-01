using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Cli.Commands.Scripting.Dispatch;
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

    [Fact]
    public async Task Done_leaves_the_indexing_bar_of_another_instance()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        await Task.Run(() => AsInstance("t1", () => adapter.Report(new IndexBuildProgress(IndexBuildPhase.Embed, 0, 0))), TestContext.Current.CancellationToken);

        await Task.Run(() => AsInstance("t2", () => adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0))), TestContext.Current.CancellationToken);

        Assert.Equal("t1", broker.Current?.Ticket);
    }

    [Fact]
    public async Task Done_clears_the_indexing_bar_of_its_own_instance()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        await Task.Run(() => AsInstance("t1", () => adapter.Report(new IndexBuildProgress(IndexBuildPhase.Embed, 0, 0))), TestContext.Current.CancellationToken);

        await Task.Run(() => AsInstance("t1", () => adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0))), TestContext.Current.CancellationToken);

        Assert.Null(broker.Current);
    }

    [Fact]
    public async Task Done_leaves_its_instances_own_progress_bar()
    {
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        broker.Report(new ProgressSnapshot { Label = "Drafting", Ticket = "t1", StartedAt = DateTimeOffset.UtcNow });

        await Task.Run(() => AsInstance("t1", () => adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0))), TestContext.Current.CancellationToken);

        Assert.Equal("Drafting", broker.Current?.Label);
    }

    [Fact]
    public async Task Reports_from_parallel_workers_and_a_later_done_share_the_instance_ticket()
    {
        // The builder's shape: Parse reports from Parallel.ForEachAsync workers, awaits with
        // ConfigureAwait(false), then Done from a finally, all inside the instance's flow.
        var broker = new ProgressBroker();
        var adapter = new IndexProgressBrokerAdapter(broker);
        string? ticketWhileBuilding = null;

        await Task.Run(async () =>
        {
            ProgressAmbient.CurrentInstance = new CommandInstance(
                "t1", "dev-spec", CommandInstanceKind.Async, "agent", "intent", Guid.NewGuid(), DateTimeOffset.UtcNow);
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(1, 16), new ParallelOptions { MaxDegreeOfParallelism = 4 },
                    async (i, ct) =>
                    {
                        await Task.Yield();
                        adapter.Report(new IndexBuildProgress(IndexBuildPhase.Parse, i, 16));
                    }).ConfigureAwait(false);
                await Task.Delay(1, TestContext.Current.CancellationToken).ConfigureAwait(false);
                ticketWhileBuilding = broker.Current?.Ticket;
            }
            finally
            {
                adapter.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0));
            }
        }, TestContext.Current.CancellationToken);

        Assert.Equal("t1", ticketWhileBuilding);
        Assert.Null(broker.Current);
    }

    // Runs inside Task.Run so the ambient instance never leaks into another test's flow.
    private static void AsInstance(string ticket, Action report)
    {
        ProgressAmbient.CurrentInstance = new CommandInstance(
            ticket, "dev-spec", CommandInstanceKind.Async, "agent", "intent", Guid.NewGuid(), DateTimeOffset.UtcNow);
        report();
    }
}
