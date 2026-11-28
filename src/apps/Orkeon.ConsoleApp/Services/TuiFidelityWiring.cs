using Orkeon.Constants.Configuration;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Cli.Abstractions;
using Orkeon.Cli.Abstractions.Runners;
using Orkeon.Cli.Commands.Scripting.Dispatch;
using Orkeon.Cli.Commands.Scripting.Progress;
using Orkeon.Cli.TerminalGui.Hosting;
using Orkeon.Cli.TerminalGui.Layout;
using Orkeon.Domain.FileSystem;
using Orkeon.Infrastructure.Session;

namespace Orkeon.ConsoleApp.Services;

/// <summary>
/// Populates the TUI's <see cref="TuiIntegration"/> delegate bag and builds the startup
/// <see cref="BannerInfo"/>. This is the one place the fidelity views touch the
/// application services — the TerminalGui layer only references Cli.Abstractions, so
/// the session state bag, the cost tracker and the command-instance registry all have
/// to be closed over HERE, where the service provider exists.
/// </summary>
internal static class TuiFidelityWiring
{
    /// <summary>Session-state key of the /mode default — a contract with the scripted commands.</summary>
    private const string DefaultModeStateKey = Orkeon.Constants.Cli.SessionStateKeys.DefaultPermissionMode;

    /// <summary>Session-state key of the scripted /config override map.</summary>
    private const string ConfigMapStateKey = "config_map";

    /// <summary>The scripted /config command's persisted settings file (VFS path).</summary>
    private const string ConfigFilePath = "/workspace/.orkeon/config.json";

    /// <summary>The /config key carrying the spinner-verb rotation (CSV).</summary>
    private const string SpinnerVerbsKey = "spinnerVerbs";

    /// <summary>
    /// The hint bar's Shift+Tab cycle. The order is deliberate — it runs from the most
    /// restrictive mode to the least, so a distracted Shift+Tab widens authority one
    /// visible step at a time instead of jumping to <c>bypassPermissions</c>. Do not
    /// reorder. <c>dontAsk</c> is excluded from the cycle on purpose: it is reachable by
    /// name only. The modes themselves are specified on <see cref="Orkeon.Infrastructure.Security.ModePermissionGate"/>.
    /// </summary>
    private static readonly string[] ModeCycle = ["default", "acceptEdits", "plan", "bypassPermissions"];

    /// <summary>The share of <paramref name="window"/> that <paramref name="tokens"/> fill, at most 100; null when either is unknown.</summary>
    internal static int? ContextPercent(long tokens, long window)
        => tokens <= 0 || window <= 0 ? null : (int)Math.Min(100, tokens * 100 / window);

    /// <summary>Builds the banner from what the host actually knows. Empty parts are omitted.</summary>
    public static BannerInfo BuildBannerInfo(IConfiguration configuration)
    {
        var version = ProductVersion();
        var model = configuration["Llm:Model"];
        var window = configuration[ConfigurationKeys.CliSessionContextWindowTokens];
        var baseUrl = configuration["Llm:BaseUrl"];

        // No Llm section: the line is omitted, and /doctor + the boot warning say why.
        var modelLine = string.IsNullOrWhiteSpace(model)
            ? ""
            : ComposeModelLine(model, window, baseUrl);

        return new BannerInfo
        {
            ProductLine = $"Orkeon Coding Agent — orkeon-repl {version}",
            ModelLine = modelLine,
            WorkspaceLine = "/workspace",
            Tips =
            [
                "Switch models anytime with /model. Cycle permissions with shift+tab.",
                "+more · /status",
            ],
        };
    }

    /// <summary>The informational version of this assembly without build metadata; "dev" when absent.</summary>
    internal static string ProductVersion()
    {
        var informational = typeof(TuiFidelityWiring).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return "dev";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }

    /// <summary>
    /// The banner's model line: the configured model, followed by the context window and the
    /// endpoint host whenever the configuration says enough for each of them.
    /// </summary>
    private static string ComposeModelLine(string model, string? window, string? baseUrl)
    {
        var contextPart = long.TryParse(window, out var w) && w > 0 ? $" ({FormatWindow(w)} context)" : "";
        var hostPart = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? $" · {uri.Host}" : "";
        return model + contextPart + hostPart;
    }

    /// <summary>
    /// The hint bar's model witness: the selected model (session state, else <c>Llm:Model</c>) and
    /// the availability the retry observer reports for it. A change of the displayed model resets
    /// the observer, so the colour never carries over from another model.
    /// </summary>
    private static Func<ModelWitnessInfo?> BuildModelWitnessReader(
        ISessionBufferService? buffer,
        IConfiguration? configuration,
        LlmRetryProgressObserver? observer)
    {
        var gate = new object();
        string? previous = null;
        return () =>
        {
            var displayed = buffer?.GetState(Orkeon.Constants.Cli.SessionStateKeys.SelectedModel);
            if (string.IsNullOrWhiteSpace(displayed)) displayed = configuration?["Llm:Model"];
            if (string.IsNullOrWhiteSpace(displayed))
                return new ModelWitnessInfo { Model = string.Empty, Availability = ModelAvailability.Unavailable };

            var availability = ModelAvailability.Available;
            lock (gate)
            {
                if (previous is not null && !string.Equals(previous, displayed, StringComparison.Ordinal))
                {
                    observer?.Reset();
                }
                else if (observer is not null)
                {
                    var (model, state) = observer.Current;
                    if (model is null || string.Equals(model, displayed, StringComparison.OrdinalIgnoreCase))
                        availability = state;
                }
                previous = displayed;
            }
            return new ModelWitnessInfo { Model = displayed, Availability = availability };
        };
    }

    private static void WireApprovals(TuiIntegration integration, IToolApprovalWatch? approvals)
    {
        if (approvals is null) return;
        integration.PendingApprovals = () => approvals.Pending;
        integration.AnswerApproval = approvals.TryAnswer;
        approvals.PendingChanged += (_, _) => integration.NotifyApprovalsChanged();
    }

    // A background task's human_input question (#352): the prompt names it, and the task's thread answers it.
    private static void WireQuestions(TuiIntegration integration, ReplHumanInputProvider? questions, IToolApprovalWatch? approvals)
    {
        if (questions is null) return;
        // A tool approval is offered the main field's line first: while one waits, the label does not name a question.
        integration.AnswerPrompt = () => approvals?.Pending.Count > 0 ? null : questions.PromptOverride;
        integration.SendToTask = questions.TryAnswer;
        questions.PendingChanged += (_, _) => integration.NotifyQuestionChanged();
    }

    private static void WirePermissionMode(TuiIntegration integration, ISessionBufferService? buffer)
    {
        if (buffer is null) return;
        integration.PermissionMode = () => buffer.GetState(DefaultModeStateKey) ?? "default";
        integration.CyclePermissionMode = () =>
        {
            var current = buffer.GetState(DefaultModeStateKey) ?? "default";
            var idx = Array.IndexOf(ModeCycle, current);
            buffer.SetState(DefaultModeStateKey, ModeCycle[(idx + 1 + ModeCycle.Length) % ModeCycle.Length]);
        };
    }

    private static void WireContextPercent(
        TuiIntegration integration, IServiceProvider services, ISessionBufferService? buffer, CommandDispatchService dispatch)
    {
        // The window token_budget reports: unset is the session's default. A new prompt shows the last figure until its first call answers.
        var contextWindow = services.GetService<IOptions<CliSessionOptions>>()?.Value.ContextWindowTokens ?? CliSessionOptions.DefaultContextWindowTokens;
        var contextTokens = 0L;
        var sessionHeldMessages = false;
        integration.ContextPercent = () =>
        {
            // A session emptied (a /clear that resets it) no longer holds what the figure measured.
            var sessionHoldsMessages = buffer?.MessageCount > 0;
            if (sessionHeldMessages && !sessionHoldsMessages) contextTokens = 0;
            sessionHeldMessages = sessionHoldsMessages;
            if (dispatch.PromptTurnContextTokens() is > 0 and var latest) contextTokens = latest;
            return ContextPercent(contextTokens, contextWindow);
        };
    }

    /// <summary>
    /// Fills the delegate bag from the built provider. Every closure is defensive:
    /// a missing service leaves its delegate null and the view omits the readout.
    /// </summary>
    public static void Wire(IServiceProvider services)
    {
        var integration = services.GetRequiredService<TuiIntegration>();
        var buffer = services.GetService<ISessionBufferService>();
        var cost = services.GetService<ICostBudgetManager>();
        var dispatch = services.GetService<CommandDispatchService>();
        integration.ToolActivity = services.GetService<Orkeon.Cli.Abstractions.Console.ToolActivityFeed>();
        var approvals = services.GetService<IToolApprovalWatch>();
        WireApprovals(integration, approvals);
        WireQuestions(integration, services.GetService<ReplHumanInputProvider>(), approvals);
        WirePermissionMode(integration, buffer);

        integration.ModelWitness = BuildModelWitnessReader(
            buffer,
            services.GetService<IConfiguration>(),
            services.GetService<LlmRetryProgressObserver>());

        if (cost is not null)
            integration.SessionTokens = () => cost.GetReport().TotalTokens;

        if (dispatch is not null)
            WireContextPercent(integration, services, buffer, dispatch);

        if (dispatch is not null)
        {
            integration.AgentRows = () => BuildAgentRows(dispatch, approvals?.Pending);
            integration.FinishedAgentRows = () => BuildFinishedAgentRows(dispatch);
            integration.InterruptCurrent = () =>
            {
                // "esc to interrupt" acts on the prompt turn in flight: every ticket of it.
                foreach (var ticket in dispatch.PromptTurnTickets())
                    dispatch.cancel(ticket);
            };
            integration.PromptTurnRunning = () => dispatch.PromptTurnTickets().Count > 0;
            integration.DescribeAgent = ticket => DescribeInstance(dispatch.get(ticket), approvals?.Pending);
        }

        if (services.GetService<ProgressBroker>() is { } broker)
        {
            integration.Progress = BuildProgressReader(broker, dispatch);
        }

        // The file layer is a closure over the VFS service so the reader itself carries
        // no (analyzer-forbidden) nullable IFileSystemService dependency.
        var fs = services.GetService<IFileSystemService>();
        integration.SpinnerVerbs = BuildSpinnerVerbsReader(
            buffer,
            fs is null ? null : ct => fs.TryReadAllTextAsync(ConfigFilePath, ct));
    }

    /// <summary>
    /// The status line's progress source, with the staleness guard the design review
    /// called for: a snapshot stamped with a ticket is cross-checked against the
    /// dispatch registry — if its instance is terminal (or gone), the slot is swept and
    /// nothing renders, so a crew that died between report and done cannot park a bar
    /// forever. Unticketed snapshots pass through with <c>FromLiveInstance=false</c>;
    /// the view then only renders them while a foreground command runs.
    /// </summary>
    internal static Func<ProgressInfo?> BuildProgressReader(ProgressBroker broker, CommandDispatchService? dispatch)
    {
        return () =>
        {
            if (broker.Current is not { } s) return null;

            var fromLiveInstance = false;
            if (!string.IsNullOrEmpty(s.Ticket))
            {
                var instance = dispatch?.get(s.Ticket!);
                if (instance is null || instance.state is not ("running" or "dispatched"))
                {
                    // Defensive sweep on top of postWork's finally-clear: the owner is
                    // gone, the snapshot is a leftover.
                    broker.ClearTicket(s.Ticket!);
                    return null;
                }
                fromLiveInstance = true;
            }

            return new ProgressInfo
            {
                Label = s.Label,
                Ratio = s.Ratio,
                Message = s.Message,
                StartedAt = s.StartedAt,
                FromLiveInstance = fromLiveInstance,
            };
        };
    }

    /// <summary>
    /// Live reader of the <c>spinnerVerbs</c> setting, layered like the scripted /config:
    /// session override map first, persisted settings file second. The status line polls
    /// several times a second, so the file layer is cached briefly; the session map is an
    /// in-memory read and stays live.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Config-read fault barrier: a malformed map or unreadable file degrades to the default verbs, never crashes the UI timer.")]
    private static Func<IReadOnlyList<string>?> BuildSpinnerVerbsReader(
        ISessionBufferService? buffer,
        Func<CancellationToken, Task<string?>>? readConfigFile)
    {
        string[] fileVerbs = [];
        var fileReadAt = DateTimeOffset.MinValue;

        return () =>
        {
            try
            {
                if (ReadVerbsFromJsonMap(buffer?.GetState(ConfigMapStateKey)) is { Length: > 0 } session)
                    return session;

                if (readConfigFile is null) return null;
                var now = DateTimeOffset.UtcNow;
                if (now - fileReadAt > TimeSpan.FromSeconds(5))
                {
                    fileReadAt = now;
                    var content = readConfigFile(CancellationToken.None).GetAwaiter().GetResult();
                    fileVerbs = ReadVerbsFromJsonMap(content);
                }
                // Null, not an empty list: the delegate's contract is "no override here",
                // which lets the status line fall back to the boot verbs.
                return fileVerbs.Length > 0 ? fileVerbs : null;
            }
            catch
            {
                return null;
            }
        };
    }

    /// <summary>
    /// Extracts the CSV <c>spinnerVerbs</c> entry from a JSON object map. An unset, malformed
    /// or unreadable key reads as an empty list — never null.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Config-parse fault barrier: malformed JSON reads as an unset key.")]
    private static string[] ReadVerbsFromJsonMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
            if (!doc.RootElement.TryGetProperty(SpinnerVerbsKey, out var el) || el.ValueKind != JsonValueKind.String)
                return [];
            return (el.GetString() ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Transcript detail for one instance (the agents pane's Enter action), with the question the
    /// instance waits on, call and prompt, when one waits (#194).
    /// </summary>
    internal static string? DescribeInstance(CommandInstanceView? view, IReadOnlyList<PendingToolApproval>? approvals = null)
    {
        if (view is null) return null;
        var lines = new List<string>(6)
        {
            $"[{view.ticket}] {view.name}{(string.IsNullOrEmpty(view.targetAgent) ? "" : $" → {view.targetAgent}")}",
            $"  state   : {view.state}",
            $"  intent  : {(string.IsNullOrEmpty(view.intent) ? "—" : view.intent)}",
            $"  elapsed : {TimeSpan.FromMilliseconds(view.elapsedMs):hh\\:mm\\:ss}",
        };
        if (view.progress?.message is { Length: > 0 } pm) lines.Add($"  progress: {pm}");
        if (view.tokens > 0) lines.Add($"  tokens  : {view.tokens:N0}");
        if (approvals?.FirstOrDefault(a => a.Ticket == view.ticket) is { } asked)
            lines.Add($"  waits   : approval of {asked.ToolName} {asked.Arguments} (answer y once, s session, n no)");
        if (!string.IsNullOrEmpty(view.error)) lines.Add($"  error   : {Truncate(view.error!, 300)}");
        else if (view.result?.payload is { Length: > 0 } payload) lines.Add($"  result  : {Truncate(payload, 300)}");
        return string.Join("\n", lines);
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// The tasks rows, mirroring the reference's contract: LIVE work only. <c>main</c> comes
    /// first — and appears only while at least one task runs; with nothing delegated the list
    /// is empty and collapses, <c>main</c> being implied — then one row per running or dispatched async instance
    /// that is not on the main thread (<c>{ onMain: true }</c>), in
    /// creation order (oldest first, so a row never moves under the cursor). Each row carries
    /// its state (<c>running</c> ⇒ running, <c>dispatched</c> ⇒ idle; <c>main</c> runs while the
    /// prompt's turn does). Finished tasks leave the list immediately — <c>idle</c> means
    /// *waiting*, not *finished* (user ruling 2026-08-06) — and stay auditable via
    /// <c>ps</c>/<c>inspect</c>.
    /// </summary>
    internal static List<AgentRowInfo> BuildAgentRows(CommandDispatchService dispatch, IReadOnlyList<PendingToolApproval>? approvals = null)
    {
        var instances = dispatch.list().Where(v => IsRunning(v) && !v.onMain).ToList();
        if (instances.Count == 0) return [];

        var rows = new List<AgentRowInfo>(instances.Count + 1)
        {
            // The primary loop: no description, no metrics — `● main` alone.
            new()
            {
                Name = "main",
                IsActive = true,
                State = dispatch.PromptTurnTickets().Count > 0 ? TaskRowState.Running : TaskRowState.Idle,
            },
        };

        rows.AddRange(instances
            .OrderBy(v => v.startedAt, StringComparer.Ordinal)
            .Select(v =>
            {
                // A live progress snapshot replaces the static intent while it runs —
                // "pass 2/3 · compacting" says more than the launch wording.
                // A question the task waits on says more than either: the task stopped until it is answered (#194).
                string description;
                if (approvals?.FirstOrDefault(a => a.Ticket == v.ticket) is { } asked)
                    description = $"? waits for approval of {asked.ToolName}";
                else if (v.progress is { } p)
                    description = ComposeProgressDescription(p);
                else
                    description = v.intent ?? "";
                return new AgentRowInfo
                {
                    Name = RowName(v),
                    Description = description,
                    Elapsed = v.elapsedMs is > 0 ? TimeSpan.FromMilliseconds(v.elapsedMs) : null,
                    Tokens = v.tokens > 0 ? v.tokens : null,
                    IsActive = false,
                    State = v.state == "running" ? TaskRowState.Running : TaskRowState.Idle,
                    Ticket = v.ticket,
                };
            }));
        return rows;
    }

    /// <summary>
    /// The background tasks that ended and the registry still retains, oldest end first, with
    /// their final state (done, failed, cancelled) and duration: the tasks list's transcript lines
    /// read them, so a task that starts and ends between two polls is still reported, and a
    /// failure reads as one. Sync requests, rejected launches, work on the main thread and a waiting line dropped by
    /// <c>cancel</c> before it ran (#502) are not tasks of the list.
    /// </summary>
    internal static List<AgentRowInfo> BuildFinishedAgentRows(CommandDispatchService dispatch) =>
        dispatch.list()
            .Where(v => v.kind == "async" && !v.onMain && !v.dropped && v.state is "done" or "failed" or "cancelled")
            .OrderBy(v => v.completedAt ?? v.startedAt, StringComparer.Ordinal)
            .ThenBy(v => v.ticket.Length)
            .ThenBy(v => v.ticket, StringComparer.Ordinal)
            .Select(v => new AgentRowInfo
            {
                Name = RowName(v),
                Description = v.intent ?? "",
                Elapsed = v.elapsedMs is > 0 ? TimeSpan.FromMilliseconds(v.elapsedMs) : null,
                Tokens = v.tokens > 0 ? v.tokens : null,
                State = v.state switch
                {
                    "failed" => TaskRowState.Failed,
                    "cancelled" => TaskRowState.Cancelled,
                    _ => TaskRowState.Done,
                },
                Ticket = v.ticket,
            })
            .ToList();

    private static string RowName(CommandInstanceView v) =>
        string.IsNullOrEmpty(v.targetAgent) ? v.name : $"{v.name}@{v.targetAgent}";

    // A line that waits for a slot of its command's quota is a task of the list too, shown waiting (#502).
    private static bool IsRunning(CommandInstanceView v) => v.state is "running" or "dispatched" or "queued";

    private static string ComposeProgressDescription(CommandProgress progress)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(progress.message)) parts.Add(progress.message!.Trim());
        if (progress.percent is { } pc) parts.Add($"{(int)Math.Floor(Math.Clamp(pc, 0, 100))}%");
        else if (progress.step is { } st) parts.Add($"step {st}");
        return string.Join(" · ", parts);
    }

    private static string FormatWindow(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000}M",
        >= 1_000 => $"{tokens / 1_000}K",
        _ => tokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
