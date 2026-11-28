using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Cli.Abstractions.Commands;
using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Cli.Commands.Scripting.Dispatch.Commands;
using Orkeon.Cli.Commands.Scripting.Runtime;
using Orkeon.Cli.Commands.Scripting.Tests.Dispatch;
using Orkeon.Cli.Commands.Scripting.Tests.Doubles;
using Orkeon.Infrastructure.Communication;

namespace Orkeon.Cli.Commands.Scripting.Tests.Runtime;

/// <summary>
/// #502: a line kept by <c>whenBusy: "queue"</c> always gets its turn once a slot is free, whatever escaped a drain or
/// a launch, and never disappears without a word. Every wait is gated on a registry or console event; the hang guard
/// is never reached when a test passes.
/// </summary>
[Collection("PromptScope")]
public sealed class ScriptCommandQueuedLaunchTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "orkeon-queued-launch-" + Guid.NewGuid().ToString("N"));
    private readonly CommandDispatchService _service;
    private readonly GatedScriptHost _host;
    private readonly StubSessionStore _session = new();
    private readonly FakeNotifyingConsole _console = new();
    private readonly IInteractiveCommand _qflow;
    private readonly IInteractiveCommand _qpair;

    public ScriptCommandQueuedLaunchTests()
    {
        Directory.CreateDirectory(_tempDir);
        _service = new CommandDispatchService(
            new InMemoryAgentChannel(NullLogger<InMemoryAgentChannel>.Instance),
            new AgentCommandDirectory(),
            new CommandInstanceRegistry());
        _host = new GatedScriptHost(_service);
        var whitelist = new ScriptServiceWhitelist()
            .AddOptional("script-host", _ => _host)
            .AddOptional("session", _ => _session);
        var commands = ChainHarness.LoadAll(_service, _tempDir, "queue-flow.cmd.ts", whitelist);
        _qflow = commands.Single(c => c.Name == "qflow");
        _qpair = commands.Single(c => c.Name == "qpair");
    }

    public void Dispose()
    {
        _session.Mode.TrySetResult("released");
        _host.OpenAll();
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_slot_freed_by_a_drain_the_operator_cancelled_launches_the_waiting_line_without_another_line()
    {
        // Arrange: "hang" runs, "b" waits; the completed() of "hang" holds the engine on a promise.
        await Type(_qflow, "hang");
        var queued = await Type(_qflow, "b");
        Assert.Equal("Queued [t2] behind t1.", queued.Message);
        _host.Gate("hang").SetResult();
        await Until(() => _session.Reads == 1);

        // Act: a line typed meanwhile gives up waiting for the engine, which ends that drain.
        using var waiting = new CancellationTokenSource();
        await waiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TypeGivingUp(_qflow, "c", waiting.Token));

        // Assert: the waiting line launches, with no further line typed.
        await Until(() => _console.Output.Contains("Launching queued [t2]: qflow b", StringComparison.Ordinal));
        _host.Gate("b").SetResult();
        await Until(() => _console.Output.Contains("done:b-out", StringComparison.Ordinal));
        await Until(() => !_service.Registry.HasRunning);
        Assert.Null(_service.Registry.Get("t2"));
        Assert.False(_service.Registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queued_launch_cancelled_while_its_dispatch_waits_ends_cancelled_and_the_line_behind_it_launches()
    {
        // Arrange: "a" runs, "waitb" and "x" wait; once "a" ends, the dispatch of "waitb" awaits a promise.
        await Type(_qflow, "a");
        await Type(_qflow, "waitb");
        var behind = await Type(_qflow, "x");
        Assert.Equal("Queued [t3] behind t2.", behind.Message);
        _host.Gate("a").SetResult();
        await Until(() => _session.Reads == 1);
        Assert.Contains("Launching queued [t2]: qflow waitb", _console.Output, StringComparison.Ordinal);

        // Act: a line of the same file gives up waiting for the engine, which ends the launch of "waitb".
        using var waiting = new CancellationTokenSource();
        await waiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TypeGivingUp(_qflow, "z", waiting.Token));

        // Assert: "waitb" ends visibly and keeps its ticket; "x" gets its turn.
        await Until(() => _console.Output.Contains("Queued [t2] was not launched: cancelled", StringComparison.Ordinal));
        var unlaunched = _service.Registry.Get("t2");
        Assert.NotNull(unlaunched);
        Assert.Equal(CommandInstanceState.Cancelled, unlaunched.State);
        Assert.False(unlaunched.Snapshot().dropped);
        await Until(() => _console.Output.Contains("Launching queued [t3]: qflow x", StringComparison.Ordinal));
        _host.Gate("x").SetResult();
        await Until(() => _console.Output.Contains("done:x-out", StringComparison.Ordinal));
        await Until(() => !_service.Registry.HasRunning);
        Assert.False(_service.Registry.HasRunning);
    }

    [Theory]
    [Trait("BR", "ISSUE-502")]
    [InlineData("limit")]
    [InlineData("jsboom")]
    public async Task A_completed_that_throws_with_a_line_waiting_still_launches_that_line(string word)
    {
        await Type(_qflow, word);
        await Type(_qflow, "b");

        _host.Gate(word).SetResult();

        await Until(() => _console.Output.Contains("Launching queued [t2]: qflow b", StringComparison.Ordinal));
        _host.Gate("b").SetResult();
        await Until(() => _console.Output.Contains("done:b-out", StringComparison.Ordinal));
        await Until(() => !_service.Registry.HasRunning);
        Assert.False(_service.Registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_run_chained_from_completed_holds_the_slot_while_a_line_waits()
    {
        await Type(_qflow, "chain");
        await Type(_qflow, "b");

        _host.Gate("chain").SetResult();
        await Until(() => _console.Output.Contains("done:chain-out", StringComparison.Ordinal));
        _host.Gate("linked").SetResult();
        await Until(() => _console.Output.Contains("Launching queued [t2]: qflow b", StringComparison.Ordinal));

        // The waiting line launched only once the chained run ended and its completed() drained.
        var output = _console.Output;
        Assert.True(
            output.IndexOf("done:linked-out", StringComparison.Ordinal) < output.IndexOf("Launching queued [t2]", StringComparison.Ordinal),
            output);
        _host.Gate("b").SetResult();
        await Until(() => !_service.Registry.HasRunning);
        Assert.Contains("done:b-out", _console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task Two_slots_run_two_lines_and_the_third_launches_when_either_ends()
    {
        await Type(_qpair, "a");
        await Type(_qpair, "b");
        var third = await Type(_qpair, "c");
        Assert.Equal("Queued [t3] behind t1.", third.Message);

        _host.Gate("b").SetResult();
        await Until(() => _console.Output.Contains("Launching queued [t3]: qpair c", StringComparison.Ordinal));

        Assert.Equal(CommandInstanceState.Running, _service.Registry.Get("t1")!.State);
        Assert.Empty(_service.Registry.List(new CommandInstanceFilter(CommandInstanceState.Queued)));
        _host.Gate("a").SetResult();
        _host.Gate("c").SetResult();
        await Until(() => !_service.Registry.HasRunning);
        Assert.Contains("done:c-out", _console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queued_line_whose_dispatch_throws_ends_failed_and_the_line_behind_it_still_launches()
    {
        await Type(_qflow, "a");
        await Type(_qflow, "throwx");
        await Type(_qflow, "y");

        _host.Gate("a").SetResult();

        await Until(() => _console.Output.Contains("Queued [t2] was not launched: ", StringComparison.Ordinal));
        var failed = _service.Registry.Get("t2");
        Assert.NotNull(failed);
        Assert.Equal(CommandInstanceState.Failed, failed.State);
        Assert.Contains("dispatch broke:throwx", failed.Snapshot().error, StringComparison.Ordinal);
        await Until(() => _console.Output.Contains("Launching queued [t3]: qflow y", StringComparison.Ordinal));
        _host.Gate("y").SetResult();
        await Until(() => !_service.Registry.HasRunning);
        Assert.Contains("done:y-out", _console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queued_launch_is_the_prompt_turn_and_interrupting_it_leaves_the_lines_that_still_wait()
    {
        await Type(_qflow, "a");
        await Type(_qflow, "b");
        await Type(_qflow, "c");

        _host.Gate("a").SetResult();
        await Until(() => _console.Output.Contains("Launching queued [t2]: qflow b", StringComparison.Ordinal)
            && _service.Registry.List(new CommandInstanceFilter(CommandInstanceState.Running)).Count == 1);

        // The run the launch of "b" registered is the turn in flight: Esc interrupts it, and it alone.
        var launched = Assert.Single(_service.Registry.List(new CommandInstanceFilter(CommandInstanceState.Running)));
        Assert.Equal(new[] { launched.ticket }, _service.PromptTurnTickets().ToArray());
        foreach (var ticket in _service.PromptTurnTickets())
            _service.cancel(ticket);

        await Until(() => _console.Output.Contains("Launching queued [t3]: qflow c", StringComparison.Ordinal));
        _host.Gate("c").SetResult();
        await Until(() => !_service.Registry.HasRunning);
        Assert.Contains("done:c-out", _console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_line_dropped_while_it_waits_says_so_in_result_and_inspect_and_stays_listed_as_cancelled()
    {
        await Type(_qflow, "a");
        await Type(_qflow, "b");
        var builtins = DispatchBuiltinCommands.Create(_service);

        Assert.True(_service.cancel("t2"));
        var result = await Run(builtins, "result", "--ticket=t2");
        var inspect = new FakeNotifyingConsole();
        await Run(builtins, "inspect", "--ticket=t2", inspect);
        var ps = new FakeNotifyingConsole();
        await Run(builtins, "ps", "--state=cancelled", ps);

        Assert.Equal("[t2] cancelled: dropped while waiting for a slot, never ran", result.Message);
        Assert.Contains("dropped while waiting for a slot", inspect.Output, StringComparison.Ordinal);
        Assert.Contains("t2", ps.Output, StringComparison.Ordinal);
        Assert.True(_service.get("t2")!.dropped);
        _host.Gate("a").SetResult();
        await Until(() => !_service.Registry.HasRunning);
        Assert.DoesNotContain("Launching queued", _console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task Result_of_a_waiting_line_says_what_it_waits_behind()
    {
        await Type(_qflow, "a");
        await Type(_qflow, "b");

        var result = await Run(DispatchBuiltinCommands.Create(_service), "result", "--ticket=t2");

        Assert.StartsWith("[t2] queued behind t1, waiting for a slot (", result.Message, StringComparison.Ordinal);
        _host.Gate("a").SetResult();
        _host.Gate("b").SetResult();
        await Until(() => !_service.Registry.HasRunning);
    }

    // ---- helpers --------------------------------------------------------------------------

    private Task<CommandResult> Type(IInteractiveCommand command, string word)
        => TypeGivingUp(command, word, TestContext.Current.CancellationToken);

    // A line typed with the token the operator cancels when giving up waiting for the engine.
    private Task<CommandResult> TypeGivingUp(IInteractiveCommand command, string word, CancellationToken ct)
        => command.ExecuteAsync(ChainHarness.Ctx(command.Name + " " + word, word, _console), ct);

    private static async Task<CommandResult> Run(IReadOnlyList<IInteractiveCommand> builtins, string name, string arg, FakeNotifyingConsole? console = null)
        => await builtins.Single(c => c.Name == name).ExecuteAsync(ChainHarness.Ctx(name + " " + arg, arg, console ?? new FakeNotifyingConsole()), TestContext.Current.CancellationToken);

    // Completes once the condition holds, re-read at every registry event and every console write.
    private async Task Until(Func<bool> condition)
    {
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (condition()) met.TrySetResult();
        }
        void OnInstance(object? sender, CommandInstanceEventArgs e) => Check();
        void OnWork(object? sender, EventArgs e) => Check();

        var registry = _service.Registry;
        registry.InstanceRegistered += OnInstance;
        registry.InstanceTerminated += OnInstance;
        registry.WorkSettled += OnWork;
        _console.Written += Check;
        _session.ReadStarted += Check;
        try
        {
            Check();
            await met.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        }
        finally
        {
            registry.InstanceRegistered -= OnInstance;
            registry.InstanceTerminated -= OnInstance;
            registry.WorkSettled -= OnWork;
            _console.Written -= Check;
            _session.ReadStarted -= Check;
        }
    }
}
