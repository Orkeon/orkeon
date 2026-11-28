using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.ConsoleApp.Services;
using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Cli.TerminalGui.Hosting;
using Orkeon.Infrastructure.Communication;

namespace Orkeon.ConsoleApp.Tests.Services;

public sealed class TuiFidelityWiringAgentRowsTests
{
    private static CommandDispatchService NewDispatch()
        => new(
            new InMemoryAgentChannel(NullLogger<InMemoryAgentChannel>.Instance),
            new AgentCommandDirectory(),
            new CommandInstanceRegistry(),
            NullLogger<CommandDispatchService>.Instance);

    [Fact]
    public void With_nothing_delegated_the_pane_is_empty()
    {
        // capture_3 contract: `main` only appears alongside at least one other agent.
        // Sequential work by the primary loop shows no pane at all.
        Assert.Empty(TuiFidelityWiring.BuildAgentRows(NewDispatch()));
    }

    private static System.Threading.Tasks.Task<CommandResponse> Held(TaskCompletionSource<CommandResponse> gate, CancellationToken _) => gate.Task;

    [Fact]
    public void Work_on_the_main_thread_alone_leaves_the_pane_empty()
    {
        var dispatch = NewDispatch();
        var gate = new TaskCompletionSource<CommandResponse>();
        dispatch.postWork("main-loop", "crew:main-loop", ct => Held(gate, ct), onMain: true);

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.Empty(rows);
    }

    [Fact]
    public void A_task_beside_work_on_the_main_thread_brings_main_in_with_its_own_row_only()
    {
        var dispatch = NewDispatch();
        var gate = new TaskCompletionSource<CommandResponse>();
        dispatch.postWork("main-loop", "crew:main-loop", ct => Held(gate, ct), onMain: true);
        var task = dispatch.postWork("review", "crew:review", ct => Held(gate, ct));

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.Equal(["main", task], rows.Select(r => r.Ticket ?? r.Name).ToArray());
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public void A_line_that_waits_for_a_slot_is_a_waiting_row_with_what_it_waits_behind()
    {
        var dispatch = NewDispatch();
        var gate = new TaskCompletionSource<CommandResponse>();
        var running = dispatch.postWork("assistant", "crew:assistant", ct => Held(gate, ct));
        var queued = dispatch.Registry.RegisterQueued("assistant", $"queued behind {running}");

        var row = TuiFidelityWiring.BuildAgentRows(dispatch).Single(r => r.Ticket == queued.Ticket);

        Assert.Equal(TaskRowState.Idle, row.State);
        Assert.Equal("assistant", row.Name);
        Assert.Equal($"queued behind {running}", row.Description);
        Assert.DoesNotContain(TuiFidelityWiring.BuildFinishedAgentRows(dispatch), r => r.Ticket == queued.Ticket);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public void A_waiting_line_dropped_by_cancel_is_no_finished_task()
    {
        var dispatch = NewDispatch();
        var gate = new TaskCompletionSource<CommandResponse>();
        var running = dispatch.postWork("assistant", "crew:assistant", ct => Held(gate, ct));
        var queued = dispatch.Registry.RegisterQueued("assistant", $"queued behind {running}");

        Assert.True(dispatch.cancel(queued.Ticket));

        Assert.Equal("cancelled", dispatch.get(queued.Ticket)!.state);
        Assert.DoesNotContain(TuiFidelityWiring.BuildFinishedAgentRows(dispatch), r => r.Ticket == queued.Ticket);
        Assert.DoesNotContain(TuiFidelityWiring.BuildAgentRows(dispatch), r => r.Ticket == queued.Ticket);
        dispatch.cancel(running);
    }

    [Fact]
    public async Task Work_on_the_main_thread_that_ended_is_no_finished_task()
    {
        var dispatch = NewDispatch();
        var ticket = dispatch.postWork("main-loop", "crew:main-loop", _ => throw new InvalidOperationException("boom"), onMain: true);
        while (dispatch.get(ticket)!.state == "running") await System.Threading.Tasks.Task.Yield();

        var rows = TuiFidelityWiring.BuildFinishedAgentRows(dispatch);

        Assert.Empty(rows);
    }

    [Fact]
    public void A_running_instance_brings_main_in_filled_and_renders_hollow_itself()
    {
        var dispatch = NewDispatch();
        var instance = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "main-loop", Guid.NewGuid());

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        // `● main` first (the primary loop), then the hollow delegated agent.
        var main = Assert.Single(rows, r => r.Name == "main");
        Assert.True(main.IsActive);
        Assert.Equal("", main.Description);
        Assert.Null(main.Elapsed);
        Assert.Null(main.Tokens);

        var row = Assert.Single(rows, r => r.Ticket == instance.Ticket);
        Assert.False(row.IsActive);
    }

    [Fact]
    [Trait("BR", "CH-02")]
    public void A_task_waiting_on_an_approval_says_so_in_its_row()
    {
        var dispatch = NewDispatch();
        var waiting = dispatch.Registry.Register(
            "dev-batches", CommandInstanceKind.Async, "crew:dev-batches", "runs the batches", Guid.NewGuid());
        var other = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "main-loop", Guid.NewGuid());

        var rows = TuiFidelityWiring.BuildAgentRows(
            dispatch, [new Orkeon.Cli.Abstractions.Runners.PendingToolApproval("read", "{}", waiting.Ticket, "dev-batches")]);

        Assert.Equal("? waits for approval of read", Assert.Single(rows, r => r.Ticket == waiting.Ticket).Description);
        Assert.Equal("main-loop", Assert.Single(rows, r => r.Ticket == other.Ticket).Description);
    }

    [Fact]
    [Trait("BR", "CH-02")]
    public void A_task_waiting_on_an_approval_shows_the_call_in_its_detail()
    {
        var dispatch = NewDispatch();
        var waiting = dispatch.Registry.Register(
            "dev-batches", CommandInstanceKind.Async, "crew:dev-batches", "runs the batches", Guid.NewGuid());

        var detail = TuiFidelityWiring.DescribeInstance(
            dispatch.get(waiting.Ticket), [new Orkeon.Cli.Abstractions.Runners.PendingToolApproval("read", "{\"path\":\"PLAN.md\"}", waiting.Ticket, "dev-batches")]);

        Assert.Contains("  waits   : approval of read {\"path\":\"PLAN.md\"} (answer y once, s session, n no)", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("waits", TuiFidelityWiring.DescribeInstance(dispatch.get(waiting.Ticket)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_finished_instance_disappears_immediately()
    {
        // User ruling: `idle` means *waiting*, not *finished* — a finished agent
        // leaves the pane at once (ps/inspect stay the audit trail).
        var dispatch = NewDispatch();
        var instance = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "main-loop", Guid.NewGuid());
        instance.Complete(new CommandResponse("crew:main-loop", "main-loop", success: true, payload: "ok", error: null));

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.DoesNotContain(rows, r => r.Ticket == instance.Ticket);
        // And with it gone, nothing else runs: `main` withdraws too.
        Assert.Empty(rows);
    }

    [Fact]
    public void A_failed_instance_disappears_like_a_completed_one()
    {
        var dispatch = NewDispatch();
        var instance = dispatch.Registry.Register(
            "review", CommandInstanceKind.Async, "crew:code-review", "review", Guid.NewGuid());
        instance.Fail("boom");

        Assert.Empty(TuiFidelityWiring.BuildAgentRows(dispatch));
    }

    [Fact]
    public void Live_progress_replaces_the_intent_in_the_description()
    {
        var dispatch = NewDispatch();
        var instance = dispatch.Registry.Register(
            "compact", CommandInstanceKind.Async, "crew:session-compact", "compact the session", Guid.NewGuid());
        instance.ReportProgress(new CommandProgress(step: null, percent: 40.0, message: "synthesis"));

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);
        Assert.Equal("synthesis · 40%", Assert.Single(rows, r => r.Ticket == instance.Ticket).Description);
    }

    [Fact]
    public void Attributed_tokens_reach_the_row_and_zero_stays_unattributed()
    {
        var dispatch = NewDispatch();
        var credited = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "main-loop", Guid.NewGuid());
        var untouched = dispatch.Registry.Register(
            "review", CommandInstanceKind.Async, "crew:code-review", "review", Guid.NewGuid());
        credited.AddTokens(118_300);

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.Equal(118_300, Assert.Single(rows, r => r.Ticket == credited.Ticket).Tokens);
        // No usage observed ⇒ null, which the pane renders as the honest `—`.
        Assert.Null(Assert.Single(rows, r => r.Ticket == untouched.Ticket).Tokens);
    }

    [Fact]
    public void Main_comes_first_then_the_tasks_in_creation_order_oldest_first()
    {
        // The registry lists newest first; the list reads top-down in the order tasks were launched.
        var dispatch = NewDispatch();
        var first = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "first", Guid.NewGuid());
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > first.StartedAt);
        var second = dispatch.Registry.Register(
            "review", CommandInstanceKind.Async, "crew:code-review", "second", Guid.NewGuid());
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > second.StartedAt);
        var third = dispatch.Registry.Register(
            "compact", CommandInstanceKind.Async, "crew:session-compact", "third", Guid.NewGuid());

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.Equal(
            new string?[] { null, first.Ticket, second.Ticket, third.Ticket },
            rows.Select(r => r.Ticket).ToArray());
        Assert.Equal("main", rows[0].Name);
    }

    [Fact]
    public void A_running_task_reads_running_and_main_reads_idle_without_a_prompt_turn()
    {
        var dispatch = NewDispatch();
        var instance = dispatch.Registry.Register(
            "assistant", CommandInstanceKind.Async, "crew:main-loop", "main-loop", Guid.NewGuid());

        var rows = TuiFidelityWiring.BuildAgentRows(dispatch);

        Assert.Equal(TaskRowState.Idle, Assert.Single(rows, r => r.Name == "main").State);
        Assert.Equal(TaskRowState.Running, Assert.Single(rows, r => r.Ticket == instance.Ticket).State);
    }

    // ── BuildProgressReader (staleness guard) ───────────────────────────────

    [Fact]
    public void Progress_of_a_live_instance_reads_back_as_from_live_instance()
    {
        var dispatch = NewDispatch();
        var broker = new Orkeon.Cli.Commands.Scripting.Progress.ProgressBroker();
        var instance = dispatch.Registry.Register(
            "compact", CommandInstanceKind.Async, "crew:session-compact", "compact", Guid.NewGuid());
        broker.Report(new Orkeon.Cli.Commands.Scripting.Progress.ProgressSnapshot
        {
            Label = "Compacting conversation", Step = 2, Total = 5, Ticket = instance.Ticket,
        });

        var info = TuiFidelityWiring.BuildProgressReader(broker, dispatch)();

        Assert.NotNull(info);
        Assert.True(info!.FromLiveInstance);
        Assert.Equal("Compacting conversation", info.Label);
    }

    [Fact]
    public void Progress_of_a_dead_instance_is_swept_not_rendered()
    {
        // A crew that dies between report and done must not park a bar forever
        // (design-review pitfall): the reader cross-checks the registry and sweeps.
        var dispatch = NewDispatch();
        var broker = new Orkeon.Cli.Commands.Scripting.Progress.ProgressBroker();
        var instance = dispatch.Registry.Register(
            "compact", CommandInstanceKind.Async, "crew:session-compact", "compact", Guid.NewGuid());
        broker.Report(new Orkeon.Cli.Commands.Scripting.Progress.ProgressSnapshot
        {
            Label = "Compacting conversation", Ticket = instance.Ticket,
        });
        instance.Fail("boom");

        Assert.Null(TuiFidelityWiring.BuildProgressReader(broker, dispatch)());
        Assert.Null(broker.Current); // swept, not just hidden
    }

    [Fact]
    public void Unticketed_progress_passes_through_as_foreground_only()
    {
        var broker = new Orkeon.Cli.Commands.Scripting.Progress.ProgressBroker();
        broker.Report(new Orkeon.Cli.Commands.Scripting.Progress.ProgressSnapshot { Label = "deploy", Percent = 50 });

        var info = TuiFidelityWiring.BuildProgressReader(broker, NewDispatch())();

        Assert.NotNull(info);
        Assert.False(info!.FromLiveInstance); // the view renders it only while running
    }
    // ── The finished feed: what left the list since the last poll, with its final state ──

    [Fact]
    public void The_finished_feed_carries_each_ended_background_task_with_its_final_state_oldest_first()
    {
        var dispatch = NewDispatch();
        var done = dispatch.Registry.Register("review", CommandInstanceKind.Async, "reviewer", "check the PR", Guid.NewGuid());
        var failed = dispatch.Registry.Register("build", CommandInstanceKind.Async, "", "build it", Guid.NewGuid());
        var cancelled = dispatch.Registry.Register("index", CommandInstanceKind.Async, "indexer", "index", Guid.NewGuid());
        var running = dispatch.Registry.Register("scan", CommandInstanceKind.Async, "scanner", "scan", Guid.NewGuid());
        done.Complete(new CommandResponse("reviewer", "check the PR", success: true, payload: "ok", error: null));
        failed.Fail("boom");
        cancelled.Cancel();

        var rows = TuiFidelityWiring.BuildFinishedAgentRows(dispatch);

        Assert.Equal([done.Ticket, failed.Ticket, cancelled.Ticket], rows.Select(r => r.Ticket));
        Assert.Equal([TaskRowState.Done, TaskRowState.Failed, TaskRowState.Cancelled], rows.Select(r => r.State));
        Assert.Equal(["review@reviewer", "build", "index@indexer"], rows.Select(r => r.Name));
        Assert.Equal("check the PR", rows[0].Description);
        Assert.DoesNotContain(rows, r => r.Ticket == running.Ticket);
    }

    [Fact]
    public void The_finished_feed_leaves_out_synchronous_requests_and_rejected_commands()
    {
        var dispatch = NewDispatch();
        var sync = dispatch.Registry.Register("request", CommandInstanceKind.Sync, "assistant", "answer", Guid.NewGuid());
        sync.Complete(new CommandResponse("assistant", "answer", success: true, payload: "ok", error: null));
        dispatch.Registry.Register("broken", CommandInstanceKind.Async, "—", "—", Guid.NewGuid()).Reject("bad arguments");

        Assert.Empty(TuiFidelityWiring.BuildFinishedAgentRows(dispatch));
    }
}
