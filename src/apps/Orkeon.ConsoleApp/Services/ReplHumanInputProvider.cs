using Orkeon.Application.Interfaces.Ports;
using Orkeon.Cli.Abstractions.Console;
using Orkeon.Cli.Abstractions.Runners;
using Orkeon.Cli.Commands.Scripting.Progress;
using Orkeon.Domain.HumanInput;

namespace Orkeon.ConsoleApp.Services;

/// <summary>
/// Asks the operator through the REPL read loop, never beside it (RT-08). A question a background task asks names
/// that task on the screen the operator looks at and in the prompt, and takes its answer from the main field or from
/// the task's own thread (#352).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Process-lifetime singleton; the semaphore holds no handle until waited on asynchronously.")]
internal sealed class ReplHumanInputProvider : IHumanInputProvider, IReplLineInterceptor
{
    private const string AnswerPrompt = "answer> ";

    private readonly Lazy<IConsoleAdapter> _console;
    private readonly Func<(string Ticket, string Name)?> _origin;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _gate = new();
    private Pending? _pending;

    /// <param name="console">The REPL's console, resolved at the first question.</param>
    /// <param name="origin">
    /// The background task of the asking flow, ticket and name; null on the main thread. Defaults to the flow's
    /// console thread (<see cref="ConsoleThread.Current"/>) named by the dispatch's ambient instance
    /// (<see cref="ProgressAmbient.CurrentInstance"/>).
    /// </param>
    public ReplHumanInputProvider(Func<IConsoleAdapter> console, Func<(string Ticket, string Name)?>? origin = null)
    {
        _console = new(console);
        _origin = origin ?? AmbientTask;
    }

    /// <summary>Raised when a question starts waiting, and when it is answered or withdrawn.</summary>
    public event EventHandler? PendingChanged;

    public string? PromptOverride
    {
        get
        {
            lock (_gate)
                return _pending is null ? null : PromptFor(_pending.Origin);
        }
    }

    // The thread the flow writes to names the task (null on main); the ambient instance gives its name.
    private static (string Ticket, string Name)? AmbientTask()
    {
        if (ConsoleThread.Current is not { } ticket)
            return null;
        var name = ProgressAmbient.CurrentInstance is { } instance && instance.Ticket == ticket ? instance.Name : ticket;
        return (ticket, name);
    }

    private static string PromptFor((string Ticket, string Name)? origin)
        => origin is { } task ? $"answer [{task.Ticket}]> " : AnswerPrompt;

    public bool TryConsume(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var answer = line.Trim();
        if (answer.StartsWith('/'))
            return false;
        return Answer(null, answer);
    }

    /// <summary>
    /// Answers the question the task <paramref name="ticket"/> asked, typed in that task's thread. False when that
    /// task waits for no answer: nothing was taken.
    /// </summary>
    public bool TryAnswer(string ticket, string line)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(line);
        return Answer(ticket, line.Trim());
    }

    // ticket null: the main field, which answers whatever question waits.
    private bool Answer(string? ticket, string answer)
    {
        string? problem;
        Pending pending;
        lock (_gate)
        {
            if (_pending is null || (ticket is not null && _pending.Origin?.Ticket != ticket))
                return false;

            pending = _pending;
            problem = pending.Accept(answer);
            if (problem is null)
                _pending = null;
        }

        if (problem is not null)
        {
            Say(pending.Origin, problem);
            return true;
        }

        if (pending.Origin is { } task)
            Say(task, $"[{task.Ticket}] answer taken: {(answer.Length == 0 ? "(default)" : answer)}");
        PendingChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public Task<string> GetInputAsync(HumanInputContext context, CancellationToken cancellationToken = default)
        => AskAsync(
            context,
            static (_, a) => (a, null),
            static c => c.DefaultValue ?? string.Empty,
            options: false,
            cancellationToken);

    public Task<bool> GetConfirmationAsync(HumanInputContext context, CancellationToken cancellationToken = default)
        => AskAsync(
            context,
            static (_, a) => a.ToUpperInvariant() switch
            {
                "Y" or "YES" or "O" or "OUI" => (true, null),
                "N" or "NO" or "NON" => (false, null),
                _ => (false, "Answer yes or no."),
            },
            static c => bool.TryParse(c.DefaultValue, out var d) && d,
            options: false,
            cancellationToken);

    public async Task<string> GetChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Panels() is { } panels && context.Options.Count > 0)
        {
            var answer = await AskOneInPanelAsync(panels, context, multi: false, cancellationToken).ConfigureAwait(false);
            return answer is { Values: [var picked, ..] } ? picked : LeftChoice(context);
        }

        return await TypedChoiceAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private Task<string> TypedChoiceAsync(HumanInputContext context, CancellationToken cancellationToken)
        => AskAsync(
            context,
            static (c, a) => Resolve(c, a) is { } v ? (v, null) : (string.Empty, "Pick a number or a value from the list."),
            LeftChoice,
            options: true,
            cancellationToken);

    public async Task<IReadOnlyList<string>> GetMultiChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Panels() is { } panels && context.Options.Count > 0)
        {
            var answer = await AskOneInPanelAsync(panels, context, multi: true, cancellationToken).ConfigureAwait(false);
            return answer?.Values ?? LeftMulti(context);
        }

        return await TypedMultiChoiceAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<string>> TypedMultiChoiceAsync(HumanInputContext context, CancellationToken cancellationToken)
        => AskAsync<IReadOnlyList<string>>(
            context,
            static (c, a) =>
            {
                var picked = new List<string>();
                foreach (var part in a.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (Resolve(c, part) is not { } v)
                        return ([], $"'{part}' is not in the list: pick numbers or values, comma-separated.");
                    picked.Add(v);
                }

                return (picked, null);
            },
            LeftMulti,
            options: true,
            cancellationToken);

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>
    /// Asks the questions together in a form, one tab each, when the console shows panels; otherwise one after the
    /// other as numbered lines, where an empty line takes the recommended option or leaves the question unanswered.
    /// </summary>
    public async Task<HumanInputFormResult> GetFormAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Questions.Count == 0)
            return new HumanInputFormResult();

        if (Panels() is not { } panels)
        {
            var typed = new List<HumanInputAnswer>(context.Questions.Count);
            foreach (var question in context.Questions)
                typed.Add(await AskTypedAsync(question, Preselects(context), cancellationToken).ConfigureAwait(false));
            return new HumanInputFormResult { Answers = typed };
        }

        var answers = await InPanelAsync(panels, ReplForms.Request(context.Questions, FormTitle(_origin(), context.Prompt), Preselects(context)), cancellationToken).ConfigureAwait(false);
        if (answers is null)
            return new HumanInputFormResult { Cancelled = true };

        var result = ReplForms.Answers(context.Questions, answers);
        Echo(context.Questions, result);
        return new HumanInputFormResult { Answers = result };
    }

    // A default value the caller set is its "no answer" sentinel: the recommended option is then marked only, never
    // preselected nor taken on an empty line on the person's behalf.
    private static bool Preselects(HumanInputContext context) => string.IsNullOrEmpty(context.DefaultValue);

    // The console's panels, when it can show one now: a replay answers from its lines instead.
    private IChoiceConsole? Panels() => _console.Value is IChoiceConsole { CanChoose: true, CanAskForms: true } panels ? panels : null;

    private static string? Title((string Ticket, string Name)? origin)
        => origin is { } task ? $"[{task.Ticket}] {task.Name} asks" : null;

    // A form's title: who asks, then the form's own prompt.
    private static string? FormTitle((string Ticket, string Name)? origin, string? prompt)
    {
        var text = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        if (origin is not { } task)
            return text;
        return text is null ? $"[{task.Ticket}] {task.Name} asks" : $"[{task.Ticket}] {task.Name} asks: {text}";
    }

    // A choice or a multiple choice asked as a form of one question, without a free answer.
    private async Task<HumanInputAnswer?> AskOneInPanelAsync(IChoiceConsole panels, HumanInputContext context, bool multi, CancellationToken cancellationToken)
    {
        var question = new HumanInputQuestion
        {
            Id = "answer",
            Prompt = context.Prompt,
            Options = [.. context.Options.Select(o => new HumanInputOption(o))],
            Multi = multi,
            Recommended = context.Recommended,
            AllowOther = false,
        };
        var answers = await InPanelAsync(panels, ReplForms.Request([question], Title(_origin()), Preselects(context)), cancellationToken).ConfigureAwait(false);
        if (answers is null)
            return null;
        var answer = ReplForms.Answers([question], answers)[0];
        Echo([question], [answer]);
        return answer;
    }

    // One panel at a time, after the question that waits: the same queue as the typed questions.
    private async Task<IReadOnlyList<ConsoleFormAnswer>?> InPanelAsync(IChoiceConsole panels, ConsoleFormRequest request, CancellationToken cancellationToken)
    {
        var origin = _origin();
        await WaitTurnAsync(origin, cancellationToken).ConfigureAwait(false);
        try
        {
            var answers = await panels.AskFormAsync(request, cancellationToken).ConfigureAwait(false);

            // A panel closed by the token completes with null, as Esc does: the withdrawal is not an answer.
            if (answers is null)
                cancellationToken.ThrowIfCancellationRequested();
            return answers;
        }
        catch (OperationCanceledException) when (origin is { } task && cancellationToken.IsCancellationRequested)
        {
            Say(origin, $"[{task.Ticket}] question withdrawn");
            throw;
        }
        finally
        {
            _one.Release();
        }
    }

    // What the panel was answered with stays in the scrollback: one line per question.
    private void Echo(IReadOnlyList<HumanInputQuestion> questions, IReadOnlyList<HumanInputAnswer> answers)
    {
        var origin = _origin();
        var tag = origin is { } task ? $"[{task.Ticket}] " : string.Empty;
        for (var i = 0; i < questions.Count; i++)
            Say(origin, $"{tag}{questions[i].Prompt} → {ReplForms.Describe(answers[i])}");
    }

    // A question of a form asked as numbered lines: numbers (comma-separated when several may be picked), a value,
    // or a free answer (ReplForms.Parse); the recommended option is marked, and an empty line takes it when
    // <paramref name="preselect"/> holds, as the panel preselects it, and leaves the question unanswered otherwise.
    private Task<HumanInputAnswer> AskTypedAsync(HumanInputQuestion question, bool preselect, CancellationToken cancellationToken)
    {
        var context = new HumanInputContext
        {
            Prompt = string.IsNullOrWhiteSpace(question.Detail) ? question.Prompt : $"{question.Prompt}\n{question.Detail}",
            Options = [.. question.Options.Select(o => o.Label)],
            Recommended = question.Recommended,
            Multi = question.Multi,
        };
        return AskAsync(
            context,
            (c, a) => ReplForms.Parse(question, c, a),
            c => preselect && Recommended(c) is { } r ? new HumanInputAnswer(question.Id) { Values = [r] } : new HumanInputAnswer(question.Id),
            options: context.Options.Count > 0,
            cancellationToken);
    }

    // A choice left (Esc, an empty line): a default the caller set wins, since it may be its "no answer" sentinel and
    // no option is taken on the person's behalf; without one, the recommended option.
    private static string LeftChoice(HumanInputContext c)
        => !string.IsNullOrEmpty(c.DefaultValue) ? c.DefaultValue : Recommended(c) ?? string.Empty;

    // A multiple choice left: nothing when the caller set a default, the recommended option otherwise.
    private static IReadOnlyList<string> LeftMulti(HumanInputContext c)
    {
        if (!string.IsNullOrEmpty(c.DefaultValue))
            return [];
        return Recommended(c) is { } r ? [r] : [];
    }

    private static string? Recommended(HumanInputContext c)
        => c.Recommended is { } i && i >= 0 && i < c.Options.Count ? c.Options[i] : null;

    internal static string? Resolve(HumanInputContext c, string token)
    {
        if (int.TryParse(token, out var n))
            return n >= 1 && n <= c.Options.Count ? c.Options[n - 1] : null;
        return c.Options.FirstOrDefault(o => string.Equals(o, token, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<T> AskAsync<T>(
        HumanInputContext context,
        Func<HumanInputContext, string, (T Value, string? Problem)> parse,
        Func<HumanInputContext, T> whenEmpty,
        bool options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var origin = _origin();
        await WaitTurnAsync(origin, cancellationToken).ConfigureAwait(false);

        try
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new Pending(origin, a =>
            {
                if (a.Length == 0)
                {
                    completion.TrySetResult(whenEmpty(context));
                    return null;
                }

                var (value, problem) = parse(context, a);
                if (problem is null)
                    completion.TrySetResult(value);
                return problem;
            });

            // Registered before the question is written: an answer typed right after it shows is never lost.
            lock (_gate)
                _pending = pending;
            PendingChanged?.Invoke(this, EventArgs.Empty);
            Write(pending.Origin, context, options);

            await using var registration = cancellationToken.Register(() =>
            {
                bool withdrawn;
                lock (_gate)
                {
                    withdrawn = ReferenceEquals(_pending, pending);
                    if (withdrawn)
                        _pending = null;
                }

                completion.TrySetCanceled(cancellationToken);
                if (!withdrawn)
                    return;

                if (origin is { } task)
                    Say(origin, $"[{task.Ticket}] question withdrawn");
                PendingChanged?.Invoke(this, EventArgs.Empty);
            });
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task WaitTurnAsync((string Ticket, string Name)? origin, CancellationToken cancellationToken)
    {
        if (_one.CurrentCount == 0)
            Say(origin, origin is { } queued
                ? $"[{queued.Ticket}] {queued.Name} has a question: asked once the one waiting is answered."
                : "A question waits its turn: asked once the one waiting is answered.");

        try
        {
            await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (origin is { } announced && cancellationToken.IsCancellationRequested)
        {
            // Announced while queued, withdrawn before its turn: the announcement gets its end.
            Say(origin, $"[{announced.Ticket}] question withdrawn");
            throw;
        }
    }

    private void Write((string Ticket, string Name)? origin, HumanInputContext context, bool options)
    {
        Say(origin, origin is { } task ? $"[{task.Ticket}] {task.Name} asks: {context.Prompt}" : context.Prompt);
        if (!options)
            return;

        for (var i = 0; i < context.Options.Count; i++)
        {
            var marker = i == context.Recommended ? " (recommended)" : string.Empty;
            Say(origin, $"  {i + 1}. {context.Options[i]}{marker}");
        }
    }

    // A task's line goes to its thread as an attention line, which the screen the operator looks at shows too; a
    // console that does not separate threads gets a plain line, the task tag inline.
    private void Say((string Ticket, string Name)? origin, string text)
    {
        var console = _console.Value;
        if (origin is { } task && console is IThreadedConsole { SeparatesThreads: true } threaded)
            threaded.WriteAttention(task.Ticket, text);
        else
            console.WriteLine(text);
    }

    private sealed class Pending
    {
        private readonly Func<string, string?> _accept;

        public Pending((string Ticket, string Name)? origin, Func<string, string?> accept)
        {
            Origin = origin;
            _accept = accept;
        }

        public (string Ticket, string Name)? Origin { get; }

        public string? Accept(string answer) => _accept(answer);
    }
}
