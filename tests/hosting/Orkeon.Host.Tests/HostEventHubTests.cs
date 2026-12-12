using System.Text.Json.Nodes;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;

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
    public async Task ShouldWriteNothing_WhenNoStreamIsSubscribed()
    {
        var hub = new HostEventHub();

        await hub.SinkFor("run-1", "support").WriteAsync(Event(RunEventKinds.RunStarted), Ct);

        Assert.Equal(0, hub.SubscriberCount);
    }
}
