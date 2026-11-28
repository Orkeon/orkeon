using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Domain.Common;

namespace Orkeon.Cli.Commands.Scripting.Tests.Dispatch;

public sealed class CommandInstanceRegistryTests
{
    [Fact]
    public void Register_starts_running_with_unique_ticket()
    {
        var registry = new CommandInstanceRegistry();
        var a = registry.Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());
        var b = registry.Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());

        Assert.NotEqual(a.Ticket, b.Ticket);
        Assert.Equal(CommandInstanceState.Running, a.State);
        Assert.False(a.IsTerminal);
    }

    [Fact]
    public void Complete_marks_done_and_freezes_elapsed()
    {
        var registry = new CommandInstanceRegistry();
        var instance = registry.Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());

        instance.Complete(new CommandResponse("echo", "run", success: true, payload: "PONG", error: null));

        var view = registry.Get(instance.Ticket)!.Snapshot();
        Assert.Equal("done", view.state);
        Assert.Equal("PONG", view.result!.payload);
        Assert.NotNull(view.completedAt);
    }

    [Fact]
    public void Terminal_transition_is_one_shot()
    {
        var instance = new CommandInstanceRegistry()
            .Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());

        instance.Complete(new CommandResponse("echo", "run", true, "first", null));
        instance.Fail("ignored — already terminal");

        Assert.Equal(CommandInstanceState.Done, instance.State);
    }

    [Fact]
    public void AttachTerminalCallback_fires_immediately_when_already_terminal()
    {
        var instance = new CommandInstanceRegistry()
            .Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());
        instance.Complete(new CommandResponse("echo", "run", true, "x", null));

        var fired = 0;
        instance.AttachTerminalCallback(_ => Interlocked.Increment(ref fired));

        Assert.Equal(1, fired);
    }

    [Fact]
    public void AttachTerminalCallback_fires_once_on_later_completion()
    {
        var instance = new CommandInstanceRegistry()
            .Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());

        var fired = 0;
        instance.AttachTerminalCallback(_ => Interlocked.Increment(ref fired));
        instance.Complete(new CommandResponse("echo", "run", true, "x", null));
        instance.Cancel(); // already terminal — must not refire

        Assert.Equal(1, fired);
    }

    [Fact]
    public void List_filters_by_state_name_and_agent()
    {
        var registry = new CommandInstanceRegistry();
        var done = registry.Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());
        done.Complete(new CommandResponse("echo", "run", true, "ok", null));
        registry.Register("askbg", CommandInstanceKind.Async, "writer", "run", Guid.NewGuid()); // running

        Assert.Single(registry.List(new CommandInstanceFilter(State: CommandInstanceState.Done)));
        Assert.Single(registry.List(new CommandInstanceFilter(State: CommandInstanceState.Running)));
        Assert.Single(registry.List(new CommandInstanceFilter(Agent: "echo")));
        Assert.Single(registry.List(new CommandInstanceFilter(Name: "askbg")));
        Assert.Equal(2, registry.List().Count);
    }

    [Fact]
    public void Retention_evicts_oldest_terminal_entries_over_the_limit()
    {
        var registry = new CommandInstanceRegistry { RetentionLimit = 3 };
        for (var i = 0; i < 10; i++)
        {
            var inst = registry.Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());
            inst.Complete(new CommandResponse("echo", "run", true, "ok", null));
        }

        Assert.True(registry.Count <= 3, $"expected ≤ 3 retained, got {registry.Count}");
    }

    [Fact]
    public void Directory_registers_resolves_and_unregisters()
    {
        var directory = new AgentCommandDirectory();
        var id = AgentId.Create();

        var handle = directory.Register("echo", id);
        Assert.Equal(id, directory.Resolve("echo"));
        Assert.True(directory.Contains("ECHO")); // case-insensitive

        handle.Dispose();
        Assert.Null(directory.Resolve("echo"));
    }

    [Fact]
    public void Register_raises_InstanceRegistered_with_the_instance()
    {
        var registry = new CommandInstanceRegistry();
        var registered = new List<CommandInstance>();
        registry.InstanceRegistered += (_, e) => registered.Add(e.Instance);

        var instance = registry.Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());

        Assert.Equal([instance], registered);
    }

    [Theory]
    [InlineData("complete", CommandInstanceState.Done)]
    [InlineData("fail", CommandInstanceState.Failed)]
    [InlineData("cancel", CommandInstanceState.Cancelled)]
    public void A_terminal_transition_raises_InstanceTerminated_once_in_its_final_state(string transition, CommandInstanceState expected)
    {
        var registry = new CommandInstanceRegistry();
        var states = new List<CommandInstanceState>();
        registry.InstanceTerminated += (_, e) => states.Add(e.Instance.State);
        var instance = registry.Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());

        Terminate(instance, transition);
        Terminate(instance, transition);

        Assert.Equal([expected], states);
    }

    [Fact]
    public void HasRunning_is_true_until_every_instance_ended()
    {
        var registry = new CommandInstanceRegistry();
        Assert.False(registry.HasRunning);
        var first = registry.Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());
        var second = registry.Register("ask", CommandInstanceKind.Sync, "echo", "run", Guid.NewGuid());

        first.Fail("broken");
        Assert.True(registry.HasRunning);
        second.Complete(new CommandResponse("echo", "run", true, "ok", null));

        Assert.False(registry.HasRunning);
    }

    [Fact]
    public void HasRunning_stays_true_while_work_is_held_and_WorkSettled_fires_when_it_ends()
    {
        var registry = new CommandInstanceRegistry();
        var settled = 0;
        registry.WorkSettled += (_, _) => settled++;

        var drain = registry.BeginWork();
        Assert.True(registry.HasRunning);
        drain.Dispose();
        drain.Dispose();

        Assert.False(registry.HasRunning);
        Assert.Equal(1, settled);
    }

    [Fact]
    public void HasRunning_stays_true_until_the_terminal_observers_have_run()
    {
        var registry = new CommandInstanceRegistry();
        var instance = registry.Register("ask", CommandInstanceKind.Async, "echo", "run", Guid.NewGuid());
        bool? runningWhileSettling = null;
        registry.InstanceTerminated += (_, _) => runningWhileSettling = registry.HasRunning;

        instance.Fail("broken");

        Assert.True(runningWhileSettling);
        Assert.False(registry.HasRunning);
    }

    private static void Terminate(CommandInstance instance, string transition)
    {
        switch (transition)
        {
            case "complete":
                instance.Complete(new CommandResponse("echo", "run", true, "ok", null));
                break;
            case "fail":
                instance.Fail("broken");
                break;
            default:
                instance.Cancel("stopped");
                break;
        }
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public void A_withdrawn_queued_line_is_never_seen_done_and_cancel_can_no_longer_end_it()
    {
        var registry = new CommandInstanceRegistry();
        var queued = registry.RegisterQueued("askq", "queued");

        Assert.True(registry.Withdraw(queued));

        Assert.Null(registry.Get(queued.Ticket));
        Assert.Equal("queued", queued.Snapshot().state);
        Assert.True(queued.IsTerminal);
        Assert.False(queued.TryDrop("late"));
        queued.Cancel("late");
        Assert.Equal(CommandInstanceState.Queued, queued.State);
        Assert.True(registry.HasRunning);
        registry.EndWithdrawn(queued);
        Assert.False(registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public void A_withdrawn_line_whose_launch_failed_comes_back_terminal_under_its_ticket()
    {
        var registry = new CommandInstanceRegistry();
        var queued = registry.RegisterQueued("askq", "queued");
        Assert.True(registry.Withdraw(queued));

        registry.ReinstateUnlaunched(queued, CommandInstanceState.Failed, "boom");

        var view = registry.Get(queued.Ticket)!.Snapshot();
        Assert.Equal("failed", view.state);
        Assert.Equal("boom", view.error);
        Assert.False(view.dropped);
        Assert.False(registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public void A_dropped_line_can_no_longer_be_withdrawn_and_is_marked_dropped()
    {
        var registry = new CommandInstanceRegistry();
        var queued = registry.RegisterQueued("askq", "queued");

        Assert.True(queued.TryDrop("dropped"));

        Assert.False(registry.Withdraw(queued));
        Assert.Equal(CommandInstanceState.Cancelled, queued.State);
        Assert.True(queued.Snapshot().dropped);
        Assert.False(registry.HasRunning);
    }
}
