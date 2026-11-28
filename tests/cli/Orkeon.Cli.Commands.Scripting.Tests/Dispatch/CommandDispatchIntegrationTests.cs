using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Cli.Abstractions.Commands;
using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.Abstractions.Runners;
using Orkeon.Cli.Commands;
using Orkeon.Cli.Registry;
using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Cli.Commands.Scripting.Loading;
using Orkeon.Cli.Commands.Scripting.Registry;
using Orkeon.Cli.Commands.Scripting.Runtime;
using Orkeon.Cli.Commands.Scripting.Tests.Fixtures;
using Orkeon.Domain.Common;
using Orkeon.Infrastructure.Communication;
using Orkeon.Scripting;
using Orkeon.Scripting.Builders;
using Orkeon.Scripting.Toolchain;
using Orkeon.Tests.Shared.FileSystem;

namespace Orkeon.Cli.Commands.Scripting.Tests.Dispatch;

/// <summary>
/// End-to-end coverage of the command-dispatch layer (design §8): a <c>.cmd.ts</c> command
/// dispatches by name to an agent that declared <c>onCommand</c>, exercising the sync path,
/// the async post + completed-drain path, and the per-command admission quota.
/// </summary>
[Collection("PromptScope")]
public sealed class CommandDispatchIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<IDisposable> _disposables = new();

    public CommandDispatchIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "orkeon-dispatch-it-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Sync_request_round_trips_through_agent_onCommand()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service); // onCommand uppercases the payload

        var registry = LoadFixture("ask.cmd.ts", service);
        var console = new ScriptedTestConsole();
        var runner = NewRunner(registry, console);

        console.EnqueueLine("ask hello");
        console.EnqueueLine("exit");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await runner.RunAsync(cts.Token);

        Assert.Contains("reply:HELLO", console.Output);
    }

    [Fact]
    public async Task Async_post_completes_and_completed_drains_on_next_pump()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service);

        var registry = LoadFixture("askbg.cmd.ts", service);
        var askbg = registry.ScriptCommands.Single(c => c.Name == "askbg");
        var console = new ScriptedTestConsole();

        // 1st invocation: dispatch detaches; the prompt returns immediately.
        await askbg.ExecuteAsync(Ctx("askbg hello", "hello", console), CancellationToken.None);

        // The background request settles; wait for the instance to reach a terminal state.
        await WaitUntil(() => service.Registry.List(new CommandInstanceFilter(State: CommandInstanceState.Done)).Count >= 1);

        // Next invocations on the same engine are the pumps that replay completed() for the
        // 1st. The drain enqueue (terminal callback) happens just AFTER the state flips to
        // Done, so a single pump can race it — pump until the replay is observed.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!console.Output.Contains("done:HELLO", StringComparison.Ordinal))
        {
            if (DateTime.UtcNow > deadline) break;
            await askbg.ExecuteAsync(Ctx("askbg world", "world", console), CancellationToken.None);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Contains("done:HELLO", console.Output);
    }

    /// <summary>
    /// GAP-13: <c>ctx.command.rawInput</c> is the line the user typed. It used to be the
    /// command's name, so a handler reading <c>/deploy prod --force</c> saw <c>"deploy"</c>.
    /// </summary>
    [Fact]
    public async Task Handler_reads_the_typed_line_in_ctx_command_rawInput()
    {
        var registry = LoadFixture("raw-input.cmd.ts", NewDispatchService());
        var deploy = registry.ScriptCommands.Single(c => c.Name == "deploy");
        var console = new ScriptedTestConsole();

        var result = await deploy.ExecuteAsync(Ctx("/deploy prod", "prod", console), CancellationToken.None);

        Assert.Equal("raw:/deploy prod|name:deploy", result.Message);
    }

    /// <summary>
    /// GAP-13: the <c>completed</c> replay sees the line that launched its ticket, kept on the
    /// instance — never the line of a later invocation that pumps the drain queue.
    /// </summary>
    [Fact]
    public async Task Completed_replay_reads_the_line_that_launched_its_ticket()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service);

        var registry = LoadFixture("askbg-raw.cmd.ts", service);
        var cmd = registry.ScriptCommands.Single(c => c.Name == "askbg-raw");
        var console = new ScriptedTestConsole();

        await cmd.ExecuteAsync(Ctx("/askbg-raw hello", "hello", console), CancellationToken.None);

        await WaitUntil(() => console.Output.Contains("done:HELLO@/askbg-raw hello", StringComparison.Ordinal));

        Assert.Contains("done:HELLO@/askbg-raw hello", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Async_dispatch_with_a_pending_promise_still_launches_before_the_prompt_returns()
    {
        // The /assistant shape since B-5: `async dispatch` suspends on a Task-backed await
        // BEFORE posting. Pre-fix, ExecuteAsync returned with the body still pending and the
        // launch only happened at the NEXT engine pump — a user typing one free-text line
        // saw nothing happen, ever.
        var service = NewDispatchService();
        RegisterEchoAgent(service);

        var registry = LoadFixture("askbg-async.cmd.ts", service, w => w.AddOptional("slow", _ => new SlowService()));
        var cmd = registry.ScriptCommands.Single(c => c.Name == "askbg-async");
        var console = new ScriptedTestConsole();

        await cmd.ExecuteAsync(Ctx("askbg-async hello", "hello", console), CancellationToken.None);

        // The launch completed during ExecuteAsync: the instance is already registered.
        Assert.Single(service.Registry.List());

        // And the completion push-drains without any further command invocation.
        await WaitUntil(() => console.Output.Contains("done:HELLO", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Push_drain_counts_as_work_in_flight_until_completed_ended()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service);
        var held = new HeldService();
        _disposables.Add(held);

        var registry = LoadFixture("askbg-held.cmd.ts", service, w => w.AddOptional("held", _ => held));
        var cmd = registry.ScriptCommands.Single(c => c.Name == "askbg-held");
        var console = new ScriptedTestConsole();
        await cmd.ExecuteAsync(Ctx("askbg-held hello", "hello", console), CancellationToken.None);

        // completed() runs and holds: the instance is done, the drain is not.
        Assert.True(held.Entered.Wait(HangGuard, TestContext.Current.CancellationToken));
        Assert.Equal(CommandInstanceState.Done, service.Registry.All().Single().State);
        Assert.True(service.Registry.HasRunning);

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Registry.WorkSettled += (_, _) => { if (!service.Registry.HasRunning) settled.TrySetResult(); };
        held.Release.Set();

        await settled.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        Assert.Contains("held-done:HELLO", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completed_that_throws_reports_the_failure_before_the_drain_ends()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service);
        var failures = new List<(string Ticket, string Error, bool RunningWhenReported)>();
        service.Registry.CompletionFailed += (_, e) => failures.Add((e.Instance.Ticket, e.Error, service.Registry.HasRunning));
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Registry.WorkSettled += (_, _) => { if (!service.Registry.HasRunning) settled.TrySetResult(); };

        var registry = LoadFixture("askbg-throws.cmd.ts", service);
        var cmd = registry.ScriptCommands.Single(c => c.Name == "askbg-throws");
        var console = new ScriptedTestConsole();
        await cmd.ExecuteAsync(Ctx("askbg-throws hello", "hello", console), CancellationToken.None);

        await settled.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        var failure = Assert.Single(failures);
        Assert.Equal("t1", failure.Ticket);
        Assert.Contains("render broke", failure.Error, StringComparison.Ordinal);
        Assert.True(failure.RunningWhenReported);
    }

    [Fact]
    public async Task Async_admission_quota_rejects_a_second_in_flight_instance()
    {
        var service = NewDispatchService();

        // A deliberately slow agent named "echo" (the fixture's target) so the first instance
        // stays Running and keeps the maxConcurrent:1 slot held.
        var gate = new TaskCompletionSource();
        var slowId = AgentId.Create();
        service.Directory.Register("echo", slowId);
        _disposables.Add(service.Channel.RegisterHandler(slowId, async (req, ct) =>
        {
            await gate.Task.ConfigureAwait(false);
            return AgentChannelResponse.Ok(req.CorrelationId, slowId, "eventually");
        }));

        var registry = LoadFixture("askbg.cmd.ts", service);
        var askbg = registry.ScriptCommands.Single(c => c.Name == "askbg");
        var console = new ScriptedTestConsole();

        // 1st: acquires the lone slot and stays in flight.
        await askbg.ExecuteAsync(Ctx("askbg a", "a", console), CancellationToken.None);
        // 2nd: slot is held → admission refuses, dispatch never runs.
        var rejected = await askbg.ExecuteAsync(Ctx("askbg b", "b", console), CancellationToken.None);

        Assert.Contains("quota of 1", rejected.Message);
        Assert.Single(service.Registry.List(new CommandInstanceFilter(State: CommandInstanceState.Running)));

        gate.SetResult(); // let the first finish so background threads unwind cleanly
    }

    // #502: a slow "echo" agent whose answer to each payload waits for the test to open that payload's gate.
    private sealed class GatedEcho
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Entered { get; } = new();

        public TaskCompletionSource Gate(string payload)
            => _gates.GetOrAdd(payload, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public void OpenAll()
        {
            foreach (var payload in new[] { "a", "b", "c", "d" }) Gate(payload).TrySetResult();
        }
    }

    private (IInteractiveCommand Askq, GatedEcho Echo) LoadQueueingCommand(CommandDispatchService service)
    {
        var echo = new GatedEcho();
        var id = AgentId.Create();
        service.Directory.Register("echo", id);
        _disposables.Add(service.Channel.RegisterHandler(id, async (req, ct) =>
        {
            echo.Entered.Enqueue(req.Payload);
            await echo.Gate(req.Payload).Task.ConfigureAwait(false);
            return AgentChannelResponse.Ok(req.CorrelationId, id, req.Payload.ToUpperInvariant());
        }));
        var registry = LoadFixture("askq.cmd.ts", service);
        return (registry.ScriptCommands.Single(c => c.Name == "askq"), echo);
    }

    private static IReadOnlyList<CommandInstanceView> InState(CommandDispatchService service, CommandInstanceState state)
        => service.Registry.List(new CommandInstanceFilter(State: state));

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queueing_command_keeps_the_line_its_quota_refuses_and_launches_it_when_the_first_ends()
    {
        var service = NewDispatchService();
        var (askq, echo) = LoadQueueingCommand(service);
        var console = new ScriptedTestConsole();

        await askq.ExecuteAsync(Ctx("askq a", "a", console), CancellationToken.None);
        var running = Assert.Single(InState(service, CommandInstanceState.Running));
        var queued = await askq.ExecuteAsync(Ctx("askq b", "b", console), CancellationToken.None);

        var waiting = Assert.Single(InState(service, CommandInstanceState.Queued));
        Assert.False(queued.Failed);
        Assert.Equal($"Queued [{waiting.ticket}] behind {running.ticket}.", queued.Message);
        Assert.Equal($"queued behind {running.ticket}", waiting.intent);
        Assert.Equal("askq", waiting.name);
        // The agent answers on its own thread: wait for it to hold "a" before reading what it was handed.
        await WaitUntil(() => !echo.Entered.IsEmpty);
        Assert.Equal(["a"], echo.Entered);
        Assert.True(service.Registry.HasRunning);

        echo.Gate("a").SetResult();
        await WaitUntil(() => echo.Entered.Count == 2);

        // The waiting line left the list: the instance its launch registered stands for it.
        Assert.Equal(["a", "b"], echo.Entered);
        Assert.Empty(InState(service, CommandInstanceState.Queued));
        Assert.Null(service.Registry.Get(waiting.ticket));
        Assert.Contains("done:A@askq a", console.Output, StringComparison.Ordinal);

        echo.Gate("b").SetResult();
        await WaitUntil(() => console.Output.Contains("done:B@askq b", StringComparison.Ordinal));

        // completed() of the queued launch reads the line that was queued, not the one typed last.
        Assert.Contains("done:B@askq b", console.Output, StringComparison.Ordinal);
        await WaitUntil(() => !service.Registry.HasRunning);
        Assert.False(service.Registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queueing_command_launches_its_lines_in_the_order_typed_and_refuses_past_its_bound()
    {
        var service = NewDispatchService();
        var (askq, echo) = LoadQueueingCommand(service);
        var console = new ScriptedTestConsole();

        await askq.ExecuteAsync(Ctx("askq a", "a", console), CancellationToken.None);
        var second = await askq.ExecuteAsync(Ctx("askq b", "b", console), CancellationToken.None);
        var third = await askq.ExecuteAsync(Ctx("askq c", "c", console), CancellationToken.None);
        var fourth = await askq.ExecuteAsync(Ctx("askq d", "d", console), CancellationToken.None);

        var queued = InState(service, CommandInstanceState.Queued).OrderBy(v => v.ticket.Length).ThenBy(v => v.ticket, StringComparer.Ordinal).ToList();
        Assert.Equal(2, queued.Count);
        Assert.StartsWith($"Queued [{queued[0].ticket}] behind ", second.Message, StringComparison.Ordinal);
        Assert.Equal($"Queued [{queued[1].ticket}] behind {queued[0].ticket}.", third.Message);
        Assert.True(fourth.Failed);
        Assert.Equal("Rejected: queue of 2 line(s) of 'askq' is full.", fourth.Message);

        echo.OpenAll();
        await WaitUntil(() => console.Output.Contains("done:C@askq c", StringComparison.Ordinal));

        Assert.Equal(["a", "b", "c"], echo.Entered);
        Assert.DoesNotContain("done:D", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task A_queued_line_dropped_by_cancel_never_launches()
    {
        var service = NewDispatchService();
        var (askq, echo) = LoadQueueingCommand(service);
        var console = new ScriptedTestConsole();

        await askq.ExecuteAsync(Ctx("askq a", "a", console), CancellationToken.None);
        await askq.ExecuteAsync(Ctx("askq b", "b", console), CancellationToken.None);
        await askq.ExecuteAsync(Ctx("askq c", "c", console), CancellationToken.None);
        // The line "b": the older of the two that wait.
        var dropped = InState(service, CommandInstanceState.Queued).OrderBy(v => v.ticket.Length).ThenBy(v => v.ticket, StringComparer.Ordinal).First();

        Assert.True(service.cancel(dropped.ticket));
        Assert.Equal(CommandInstanceState.Cancelled, service.Registry.Get(dropped.ticket)!.State);

        echo.OpenAll();
        await WaitUntil(() => console.Output.Contains("done:C@askq c", StringComparison.Ordinal));
        await WaitUntil(() => !service.Registry.HasRunning);

        Assert.Equal(["a", "c"], echo.Entered);
        Assert.DoesNotContain("done:B", console.Output, StringComparison.Ordinal);
        Assert.False(service.Registry.HasRunning);
    }

    [Fact]
    [Trait("BR", "ISSUE-502")]
    public async Task Builtin_ps_lists_a_queued_line_beside_the_running_one()
    {
        var service = NewDispatchService();
        var (askq, echo) = LoadQueueingCommand(service);
        var console = new ScriptedTestConsole();
        await askq.ExecuteAsync(Ctx("askq a", "a", console), CancellationToken.None);
        await askq.ExecuteAsync(Ctx("askq b", "b", console), CancellationToken.None);
        var ps = Orkeon.Cli.Commands.Scripting.Dispatch.Commands.DispatchBuiltinCommands.Create(service).Single(c => c.Name == "ps");

        await ps.ExecuteAsync(new CommandContext { RawInput = "ps", Args = [], Console = console, Scope = EmptyProvider.Instance }, CancellationToken.None);
        var all = console.Output;
        var onlyQueued = new ScriptedTestConsole();
        await ps.ExecuteAsync(Ctx("ps --state=queued", "--state=queued", onlyQueued), CancellationToken.None);

        Assert.Contains("running", all, StringComparison.Ordinal);
        Assert.Contains("queued", all, StringComparison.Ordinal);
        Assert.Contains("queued", onlyQueued.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("running", onlyQueued.Output, StringComparison.Ordinal);

        echo.OpenAll();
        await WaitUntil(() => !service.Registry.HasRunning);
    }

    [Fact]
    public async Task Builtin_ps_inspect_and_result_report_in_flight_instances()
    {
        var service = NewDispatchService();

        // Slow agent keeps the instance Running so ps/inspect have something to show.
        var gate = new TaskCompletionSource();
        var id = AgentId.Create();
        service.Directory.Register("echo", id);
        _disposables.Add(service.Channel.RegisterHandler(id, async (req, ct) =>
        {
            await gate.Task.ConfigureAwait(false);
            return AgentChannelResponse.Ok(req.CorrelationId, id, "later");
        }));

        var registry = LoadFixture("askbg.cmd.ts", service);
        var console = new ScriptedTestConsole();

        await registry.ScriptCommands.Single(c => c.Name == "askbg")
            .ExecuteAsync(Ctx("askbg a", "a", console), CancellationToken.None);

        var ticket = service.Registry.List(new CommandInstanceFilter(State: CommandInstanceState.Running)).Single().ticket;

        // ps (default state=running) lists the in-flight instance.
        await Builtin(registry, "ps").ExecuteAsync(Ctx("ps", "", console), CancellationToken.None);
        Assert.Contains("echo", console.Output);

        // inspect shows the detail by ticket.
        await Builtin(registry, "inspect").ExecuteAsync(Ctx($"inspect --ticket={ticket}", $"--ticket={ticket}", console), CancellationToken.None);
        Assert.Contains(ticket, console.Output);

        // result reports it as still running.
        var result = await Builtin(registry, "result").ExecuteAsync(Ctx($"result --ticket={ticket}", $"--ticket={ticket}", console), CancellationToken.None);
        Assert.Contains("still running", result.Message);

        gate.SetResult();
    }

    [Fact]
    [Trait("BR", "CH-03")]
    public async Task Sync_typed_line_takes_over_the_prompt_turn_from_an_earlier_crew_line()
    {
        var service = NewDispatchService();
        RegisterEchoAgent(service);

        string earlier;
        using (service.BeginCommand("index", CancellationToken.None, timeout: null, promptLine: "/index"))
        {
            earlier = service.postWork("index", "crew:x", async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new CommandResponse("x", "index", success: true, payload: string.Empty, error: null);
            });
        }
        Assert.Contains(earlier, service.PromptTurnTickets());

        var registry = LoadFixture("ask.cmd.ts", service);
        var ask = registry.ScriptCommands.Single(c => c.Name == "ask");
        var console = new ScriptedTestConsole();

        await ask.ExecuteAsync(Ctx("ask hello", "hello", console), CancellationToken.None);

        Assert.DoesNotContain(earlier, service.PromptTurnTickets());
        service.cancel(earlier);
    }

    private static IInteractiveCommand Builtin(ScriptCommandRegistry registry, string name)
        => registry.Commands.Single(c => string.Equals(c.Name, name, StringComparison.Ordinal));

    // ---- helpers --------------------------------------------------------------------------

    private static CommandDispatchService NewDispatchService()
        => new(new InMemoryAgentChannel(NullLogger<InMemoryAgentChannel>.Instance),
               new AgentCommandDirectory(),
               new CommandInstanceRegistry());

    private void RegisterEchoAgent(CommandDispatchService service)
    {
        var engine = new JsEngineFactory().Create();
        var agent = (JsAgent)engine.Evaluate(
            "agentBuilder().name('echo').role('r').goal('g')" +
            ".onCommand(function(env){ return env.payload.toUpperCase(); }).build();").ToObject()!;
        var gate = new SemaphoreSlim(1, 1);
        _disposables.Add(gate);
        _disposables.Add(AgentCommandRegistrar.Register(agent, engine, gate, service.Channel, service.Directory));
    }

    private ScriptCommandRegistry LoadFixture(
        string fixture, CommandDispatchService service, Action<ScriptServiceWhitelist>? extraServices = null)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), Path.Combine(_tempDir, fixture));

        var builder = new ScriptServiceWhitelist().AddOptional("commands", _ => service);
        extraServices?.Invoke(builder);
        var whitelist = builder.Build();
        var locator = new ScriptServiceLocator(whitelist, EmptyProvider.Instance);

        var loader = new ScriptCommandLoader(
            new DiskBackedFileSystemService(_tempDir, virtualRoot: "/cmd"),
            PassThroughTranspiler.Instance,
            new JsEngineFactory(),
            Microsoft.Extensions.Options.Options.Create(new ScriptCommandLoaderOptions
            {
                Directories = ImmutableArray.Create("/cmd"),
                EsbuildTranspile = false,
            }),
            new ScriptCommandLoaderDependencies
            {
                LoggerFactory = null,
                Services = locator,
                Dispatch = service,
            });

        var (registry, _) = loader.LoadAndRegisterAsync(CancellationToken.None).GetAwaiter().GetResult();
        return registry;
    }

    private static CommandContext Ctx(string raw, string arg, IConsoleAdapter console) => new()
    {
        RawInput = raw,
        Args = new[] { arg },
        Console = console,
        Scope = EmptyProvider.Instance,
    };

    private static async Task WaitUntil(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    private static TestRunner NewRunner(ScriptCommandRegistry registry, ScriptedTestConsole console)
    {
        var defaults = new DefaultCommandRegistry(new HelpCommand(), new ExitCommand(), new ClearCommand());
        var services = new ServiceCollection().AddSingleton(defaults).BuildServiceProvider();
        return new TestRunner(defaults, registry, console, services);
    }

    private sealed class TestRunner(
        DefaultCommandRegistry defaults,
        ScriptCommandRegistry specific,
        IConsoleAdapter console,
        IServiceProvider services)
        : InteractiveRunnerBase(defaults, specific, console, NullLogger<TestRunner>.Instance, services)
    {
        protected override string Banner => "(dispatch test)";
        protected override string Prompt => "test> ";
    }

    private sealed class EmptyProvider : IServiceProvider
    {
        public static readonly EmptyProvider Instance = new();
        public object? GetService(Type serviceType) => null;
    }

    // A hang guard, never reached when the test passes: no test bounds a duration.
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    /// <summary>A service whose <c>Hold</c> signals <see cref="Entered"/>, then blocks until <see cref="Release"/> is set.</summary>
    private sealed class HeldService : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void Hold()
        {
            Entered.Set();
            Release.Wait(HangGuard);
        }

        public void Dispose() => Release.Set();
    }

    /// <summary>A service whose method returns a genuinely pending Task (never synchronously complete).</summary>
    /// <remarks>Instance member on purpose: Jint's interop exposes instance methods on the wrapped object.</remarks>
    private sealed class SlowService
    {
        private readonly TimeSpan _delay = TimeSpan.FromMilliseconds(100);

        public async Task<string> WaitAsync()
        {
            await Task.Delay(_delay).ConfigureAwait(false);
            return "ok";
        }
    }
}
