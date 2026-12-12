using System.Text.Json.Nodes;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;
using Orkeon.Host.Tests.Doubles;

namespace Orkeon.Host.Tests;

/// <summary>#545: the in-process source of <c>GET /events</c>.</summary>
public sealed class HostEventHubTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RunEvent Event(string kind, int seq = 1, JsonObject? payload = null) => new() { Kind = kind, Seq = seq, Payload = payload };

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldHandOnTheRunStatusKindsOnly_NamingTheRunAndItsCrew()
    {
        var hub = new HostEventHub();
        using var subscription = hub.Subscribe(crew: null);
        var sink = hub.SinkFor("run-1", "support");

        foreach (var kind in new[] { RunEventKinds.RunStarted, RunEventKinds.ToolCalled, RunEventKinds.CostUpdated, RunEventKinds.InputNeeded, RunEventKinds.InputGiven, RunEventKinds.RunFinished })
            await sink.WriteAsync(Event(kind), Ct);
        subscription.Dispose();

        var received = new List<HostRunEvent>();
        await foreach (var hostEvent in subscription.Reader.ReadAllAsync(Ct))
            received.Add(hostEvent);

        Assert.Equal(
            [RunEventKinds.RunStarted, RunEventKinds.InputNeeded, RunEventKinds.InputGiven, RunEventKinds.RunFinished],
            received.Select(e => e.Event.Kind));
        Assert.All(received, e =>
        {
            Assert.Equal("run-1", e.RunId);
            Assert.Equal("support", e.Crew);
        });
        Assert.False(subscription.Overflowed);
        Assert.Equal(0, hub.SubscriberCount);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldKeepOnlyTheCrewItWasAskedFor_WhenACrewIsNamed()
    {
        var hub = new HostEventHub();
        using var triage = hub.Subscribe("triage");

        await hub.SinkFor("run-1", "support").WriteAsync(Event(RunEventKinds.RunStarted), Ct);
        await hub.SinkFor("run-2", "triage").WriteAsync(Event(RunEventKinds.RunStarted), Ct);

        Assert.True(triage.Reader.TryRead(out var only));
        Assert.Equal("run-2", only.RunId);
        Assert.False(triage.Reader.TryRead(out _));
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldEndAStreamThatFellTooFarBehind_AfterWhatItHolds()
    {
        var hub = new HostEventHub();
        using var slow = hub.Subscribe(crew: null);
        var sink = hub.SinkFor("run-1", "support");

        for (var seq = 1; seq <= HostEventHub.SubscriberCapacity + 1; seq++)
            await sink.WriteAsync(Event(RunEventKinds.InputNeeded, seq), Ct);

        var count = 0;
        await foreach (var _ in slow.Reader.ReadAllAsync(Ct))
            count++;

        Assert.True(slow.Overflowed);
        Assert.Equal(HostEventHub.SubscriberCapacity, count);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldHandTheEventToTheOtherStreams_WhenTheOverflowCallbackOfOneThrows()
    {
        var hub = new HostEventHub();
        using var slow = hub.Subscribe(crew: null);
        using var aborted = slow.OnOverflow(() => throw new InvalidOperationException("the connection is already gone"));
        using var triage = hub.Subscribe("triage");
        var support = hub.SinkFor("run-1", "support");
        for (var seq = 1; seq <= HostEventHub.SubscriberCapacity; seq++)
            await support.WriteAsync(Event(RunEventKinds.InputNeeded, seq), Ct);

        await hub.SinkFor("run-2", "triage").WriteAsync(Event(RunEventKinds.RunStarted), Ct);

        Assert.True(slow.Overflowed);
        Assert.True(triage.Reader.TryRead(out var received));
        Assert.Equal("run-2", received.RunId);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldReadTheHistoryOnlyForAFrameThatGoesOut_AndNumberAStreamThatConnectedMidRunAsTheHistory()
    {
        // The history holds three events of the run's first part, then the run.started of its resume (seq 4).
        var history = new FakeRunHistoryReader([], eventsPerRun: 4);
        var hub = new HostEventHub();
        var sink = hub.SinkFor("run-1", "support", history);

        await sink.WriteAsync(Event(RunEventKinds.RunStarted, 1), Ct);
        var readsWithNoStream = history.Limits.Count;
        using var late = hub.Subscribe(crew: null);
        await sink.WriteAsync(Event(RunEventKinds.InputNeeded, 2), Ct);

        Assert.Equal(0, readsWithNoStream);
        Assert.True(late.Reader.TryRead(out var frame));
        Assert.Equal(5, frame.Event.Seq);
    }

    [Fact]
    [Trait("BR", "#545")]
    public async Task ShouldWriteNothing_WhenNoStreamIsSubscribed()
    {
        var hub = new HostEventHub();

        await hub.SinkFor("run-1", "support").WriteAsync(Event(RunEventKinds.RunStarted), Ct);

        Assert.Equal(0, hub.SubscriberCount);
    }
}
