using Orkeon.Cli.Abstractions.Commands;

namespace Orkeon.Cli.Commands.Scripting.Dispatch.Commands;

/// <summary>
/// Factory for the runner-integrated introspection / control commands (design §6, §8 item 10):
/// <c>ps</c>, <c>inspect</c>, <c>result</c>, <c>cancel</c>. They read (and, for <c>cancel</c>,
/// mutate) the shared <see cref="CommandInstanceRegistry"/> and are fast sync commands that
/// stay responsive while detached async commands run.
/// </summary>
public static class DispatchBuiltinCommands
{
    /// <summary>Group the runner's own commands are listed under by <c>help</c>.</summary>
    internal const string RunnerGroup = "runner";

    /// <summary>Builds the four built-ins over <paramref name="dispatch"/>.</summary>
    public static IReadOnlyList<IInteractiveCommand> Create(CommandDispatchService dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        return new IInteractiveCommand[]
        {
            new PsCommand(dispatch.Registry),
            new InspectCommand(dispatch.Registry),
            new ResultCommand(dispatch.Registry),
            new CancelCommand(dispatch),
        };
    }

    /// <summary>Reads the leading <c>--flag=value</c> / <c>--flag value</c> / bare token for a flag.</summary>
    internal static string? ReadOption(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token.StartsWith("--" + flag + "=", StringComparison.OrdinalIgnoreCase))
                return token[(flag.Length + 3)..];
            if (string.Equals(token, "--" + flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return args[i + 1];
        }
        // Bare first positional token (e.g. `inspect t3`).
        return args.FirstOrDefault(a => !a.StartsWith('-'));
    }
}

/// <summary>Lists running (or filtered) command instances.</summary>
internal sealed class PsCommand(CommandInstanceRegistry registry) : IInteractiveCommand
{
    public string Name => "ps";
    public string? Group => DispatchBuiltinCommands.RunnerGroup;
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "List in-flight (or filtered) dispatched commands.";

    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        // Without a state: what is in flight, the lines that wait for a slot among them (#502).
        var stateArg = DispatchBuiltinCommands.ReadOption(context.Args, "state");
        IReadOnlyList<CommandInstanceView> rows;
        if (stateArg is null)
            rows = registry.List().Where(v => v.state is "running" or "queued").ToList();
        else if (stateArg.Equals("all", StringComparison.OrdinalIgnoreCase))
            rows = registry.List();
        else
            rows = registry.List(new CommandInstanceFilter(State: ParseState(stateArg)));

        if (rows.Count == 0)
        {
            context.Console.WriteLine("(no commands)");
            return Task.FromResult(CommandResult.Continue());
        }

        context.Console.WriteLine($"{"TICKET",-8}{"CMD",-16}{"AGENT",-16}{"STATE",-12}ELAPSED");
        foreach (var r in rows)
            context.Console.WriteLine($"{r.ticket,-8}{Trim(r.name, 15),-16}{Trim(r.targetAgent, 15),-16}{r.state,-12}{r.elapsedMs}ms");
        return Task.FromResult(CommandResult.Continue());
    }

    private static CommandInstanceState? ParseState(string token) =>
#pragma warning disable CA1308 // normalized key for a switch; lowercase is the required form, not a comparison normalization
        token.ToLowerInvariant() switch
    {
        "running" => CommandInstanceState.Running,
        "done" => CommandInstanceState.Done,
        "failed" => CommandInstanceState.Failed,
        "cancelled" or "canceled" => CommandInstanceState.Cancelled,
        "rejected" => CommandInstanceState.Rejected,
        "queued" => CommandInstanceState.Queued,
        _ => null,
    };
#pragma warning restore CA1308

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>Shows the detail of one command instance by ticket.</summary>
internal sealed class InspectCommand(CommandInstanceRegistry registry) : IInteractiveCommand
{
    public string Name => "inspect";
    public string? Group => DispatchBuiltinCommands.RunnerGroup;
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Show details of a dispatched command by its ticket.";

    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var ticket = DispatchBuiltinCommands.ReadOption(context.Args, "ticket");
        if (string.IsNullOrWhiteSpace(ticket))
            return Task.FromResult(CommandResult.Fail("Usage: inspect --ticket=<ticket>"));

        var instance = registry.Get(ticket);
        if (instance is null)
            return Task.FromResult(CommandResult.Fail($"Unknown ticket '{ticket}'."));

        var view = instance.Snapshot();
        var c = context.Console;
        c.WriteLine($"ticket    : {view.ticket}");
        c.WriteLine($"command   : {view.name} ({view.kind})");
        c.WriteLine($"depth     : {instance.Depth}");
        c.WriteLine($"agent     : {view.targetAgent}");
        c.WriteLine($"intent    : {view.intent}");
        c.WriteLine(view.dropped ? $"state     : {view.state} (dropped while waiting for a slot, never ran)" : $"state     : {view.state}");
        c.WriteLine($"elapsed   : {view.elapsedMs}ms");
        c.WriteLine($"corrId    : {view.correlationId}");
        if (view.tokens > 0) c.WriteLine($"tokens    : {view.tokens}");
        if (view.progress?.message is { } pm) c.WriteLine($"progress  : {pm}");
        if (view.result is { } res) c.WriteLine($"result    : {res.payload}");
        if (view.error is { } err) c.WriteLine($"error     : {err}");
        return Task.FromResult(CommandResult.Continue());
    }
}

/// <summary>Prints the result payload of a ticket (poll ⊂ get).</summary>
internal sealed class ResultCommand(CommandInstanceRegistry registry) : IInteractiveCommand
{
    public string Name => "result";
    public string? Group => DispatchBuiltinCommands.RunnerGroup;
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Print the result payload of a dispatched command by ticket.";

    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var ticket = DispatchBuiltinCommands.ReadOption(context.Args, "ticket");
        if (string.IsNullOrWhiteSpace(ticket))
            return Task.FromResult(CommandResult.Fail("Usage: result --ticket=<ticket>"));

        var view = registry.Get(ticket)?.Snapshot();
        if (view is null)
            return Task.FromResult(CommandResult.Fail($"Unknown ticket '{ticket}'."));

        return Task.FromResult(view.state switch
        {
            "running" => CommandResult.Continue($"[{ticket}] still running ({view.elapsedMs}ms)."),
            // #502: a line that waits for a slot of its command's quota; its intent says what it waits behind.
            "queued" => CommandResult.Continue($"[{ticket}] {view.intent}, waiting for a slot ({view.elapsedMs}ms)."),
            "done" => CommandResult.Continue($"[{ticket}] {view.result?.payload}"),
            _ => CommandResult.Continue($"[{ticket}] {view.state}: {view.error ?? "(no detail)"}"),
        });
    }
}

/// <summary>Requests cancellation of an in-flight ticket.</summary>
internal sealed class CancelCommand(CommandDispatchService dispatch) : IInteractiveCommand
{
    public string Name => "cancel";
    public string? Group => DispatchBuiltinCommands.RunnerGroup;
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Cancel an in-flight dispatched command by ticket.";

    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var ticket = DispatchBuiltinCommands.ReadOption(context.Args, "ticket");
        if (string.IsNullOrWhiteSpace(ticket))
            return Task.FromResult(CommandResult.Fail("Usage: cancel --ticket=<ticket>"));

        // An unknown ticket fails (a replay stops on it); one already terminal is reported, not an error.
        var notCancellable = $"[{ticket}] not cancellable (unknown or already terminal).";
        if (dispatch.Registry.Get(ticket) is null)
            return Task.FromResult(CommandResult.Fail(notCancellable));

        var ok = dispatch.cancel(ticket);
        return Task.FromResult(CommandResult.Continue(ok ? $"[{ticket}] cancellation requested." : notCancellable));
    }
}
