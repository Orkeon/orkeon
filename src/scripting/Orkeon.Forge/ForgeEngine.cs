using Orkeon.Constants.Protocol;
using Orkeon.Domain.Common.StateMachine;

namespace Orkeon.Forge;

/// <summary>What one stage runner tells the engine to do next.</summary>
internal sealed record ForgeStageOutcome
{
    /// <summary>The trigger to fire; the machine says whether it is legal.</summary>
    public required ForgeTrigger Trigger { get; init; }

    /// <summary>
    /// What the stage consumed, split by direction and marked when approximated — charged
    /// to the session budget, and shown to the user while they wait.
    /// </summary>
    public ForgeUsageSnapshot Usage { get; init; }

    /// <summary>Carried into the failure message when <see cref="Trigger"/> is <see cref="ForgeTrigger.Fail"/>.</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// The public error code of a <see cref="ForgeTrigger.Fail"/> outcome (e.g.
    /// <c>FORGE-VALIDATION-FAILED</c>); the engine falls back to its generic
    /// <c>FORGE-STAGE-FAILED</c> when a stage does not name one.
    /// </summary>
    public string? FailureCode { get; init; }

    /// <summary>
    /// The budget dimension the stage ran out of partway (#431: a trial between its passes). The engine charges
    /// <see cref="Usage"/>, then ends the session on <c>FORGE-BUDGET-EXHAUSTED</c> without moving the machine: a
    /// resume with a raised budget runs the stage again, which picks up where it stopped.
    /// </summary>
    public ForgeBudgetDimension? BudgetExhausted { get; init; }
}

/// <summary>
/// One stage of the cycle. The engine owns the transitions, the budget and the persistence;
/// a runner owns exactly one stage's work and reports the trigger that concludes it. The
/// slices F3–F7 provide the real runners; the engine never knows which build it is in.
/// </summary>
internal interface IForgeStageRunner
{
    /// <summary>The stage this runner implements.</summary>
    ForgeState Stage { get; }

    /// <summary>Does the stage's work and names the trigger that concludes it.</summary>
    Task<ForgeStageOutcome> RunAsync(ForgeSession session, ForgeEventWriter events, CancellationToken cancellationToken);
}

/// <summary>How a run of the engine ended.</summary>
internal enum ForgeEngineOutcome
{
    /// <summary>The run stopped at a deliberate boundary (<c>--dry</c>); the session resumes from there.</summary>
    Paused,

    /// <summary>A conforming crew is waiting to be promoted.</summary>
    Ready,

    /// <summary>The session was promoted (a Ready-stage runner was present and ran).</summary>
    Promoted,

    /// <summary>The user stopped the cycle.</summary>
    Abandoned,

    /// <summary>A budget dimension ran out; the session is resumable with a raised budget.</summary>
    BudgetExhausted,

    /// <summary>An unrecoverable error; the session records why.</summary>
    Failed,
}

/// <summary>The engine's verdict, with the CLI exit code it maps to.</summary>
internal sealed record ForgeEngineResult(ForgeEngineOutcome Outcome, int ExitCode);

/// <summary>
/// The forge cycle's deterministic spine (SPEC-ORKEON-FORGE §3.3): a loop over the state
/// machine that runs one stage at a time, charges the budget, appends the transition
/// history, saves the session after every step, and emits the event protocol. Nothing
/// here calls an LLM — that is the runners' business, and only through the triggers they
/// return can they influence the cycle.
/// </summary>
internal sealed class ForgeEngine
{
    /// <summary>A stage has no runner in this build — an engine invariant, not a user error.</summary>
    public const string CodeEngineIncomplete = ForgeErrorCodes.EngineIncomplete;

    /// <summary>A runner returned a trigger the machine refuses from the current stage.</summary>
    public const string CodeInvalidTransition = ForgeErrorCodes.EngineInvalidTransition;

    /// <summary>A stage reported an unrecoverable error of its own.</summary>
    public const string CodeStageFailed = ForgeErrorCodes.StageFailed;

    /// <summary>A budget dimension ran out (SPEC §4.2): hard stop, session resumable.</summary>
    public const string CodeBudgetExhausted = ForgeErrorCodes.BudgetExhausted;

    /// <summary>A stage threw something nobody expected — reported, never swallowed.</summary>
    public const string CodeEngineCrashed = ForgeErrorCodes.EngineCrashed;

    private readonly ForgeSession _session;
    private readonly ForgeEventWriter _events;
    private readonly Dictionary<ForgeState, IForgeStageRunner> _runners;
    private readonly TimeProvider _clock;

    /// <summary>Builds the engine over a session and the runners this build carries.</summary>
    public ForgeEngine(
        ForgeSession session,
        ForgeEventWriter events,
        IEnumerable<IForgeStageRunner> runners,
        TimeProvider? clock = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _runners = (runners ?? throw new ArgumentNullException(nameof(runners))).ToDictionary(r => r.Stage);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Runs the cycle from the session's saved state until a stop: Ready with no promotion
    /// runner, a terminal state, an exhausted budget — or <paramref name="stopBefore"/>,
    /// the deliberate boundary of <c>--dry</c> (generate and validate, never execute):
    /// the session pauses there, resumable, and the run exits 0. Cancellation saves the
    /// session first and then propagates — the CLI's 130 contract is the caller's business.
    /// <paramref name="announce"/> false skips the <c>session.started</c> emission — for
    /// the one caller (<c>resume --edit</c>) that already announced the session before its
    /// own pre-engine exchange; the protocol still opens with exactly one announcement.
    /// </summary>
    public async Task<ForgeEngineResult> RunAsync(
        bool resumed = false,
        ForgeState? stopBefore = null,
        bool announce = true,
        CancellationToken cancellationToken = default)
    {
        var budget = _session.Document.Budget;

        // The first pass is a cycle too: charge it once, resume included.
        if (budget.ConsumedIterations == 0)
            budget.RegisterIteration();
        _session.Document.Iteration = budget.ConsumedIterations;

        if (announce)
            _events.SessionStarted(_session, resumed);

        // The run owns the machine, the budget and the wall-time base from here on.
        var run = new ForgeRun(this);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var state = run.Machine.CurrentState;
                var (stop, runner) = SelectRunner(run, state, stopBefore);
                if (stop is not null)
                    return stop;

                _events.StageEntered(state, _session.Document.Iteration);

                // SelectRunner returned no stop, so it named the runner that owns the stage.
                var outcome = await runner!.RunAsync(_session, _events, cancellationToken).ConfigureAwait(false);

                if (ApplyOutcome(run, state, outcome) is { } result)
                    return result;
            }
        }
        catch (OperationCanceledException)
        {
            // Interrupted, not finished: the session stays Active and resumable; the
            // caller owns the 130 exit contract.
            run.Checkpoint();
            throw;
        }
#pragma warning disable CA1031 // the engine boundary: an unexpected throw must still leave a saved session and a closed protocol
        catch (Exception ex)
        {
            // Anything else used to escape straight past Checkpoint() AND SessionFinished:
            // the wire ended mid-sentence with no verdict, and the session lost whatever
            // the last stage had done. A consumer waiting on session.finished waited for
            // ever. Report it the way every other failure is reported.
            return run.Fail(CodeEngineCrashed, $"{ex.GetType().Name}: {ex.Message}");
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Everything decided before a stage runs: a terminal state, the <c>--dry</c> boundary,
    /// an exhausted budget, or a stage this build carries no runner for. Exactly one half of
    /// the pair is non-null — a result that ends the run, or the runner that owns
    /// <paramref name="state"/>.
    /// </summary>
    private (ForgeEngineResult? Stop, IForgeStageRunner? Runner) SelectRunner(
        ForgeRun run, ForgeState state, ForgeState? stopBefore)
    {
        if (run.Machine.IsTerminal)
            return (run.Finish(state), null);

        if (state == stopBefore)
        {
            // The deliberate boundary: everything before it ran and was saved; the
            // session waits exactly here for a resume without --dry.
            run.Checkpoint();
            _events.SessionFinished("paused", 0);
            return (new ForgeEngineResult(ForgeEngineOutcome.Paused, 0), null);
        }

        if (run.Budget.ExhaustedDimension() is { } dimension)
            return (run.FinishBudgetExhausted(dimension), null);

        if (_runners.TryGetValue(state, out var runner))
            return (null, runner);

        // Ready without a promotion runner is the ordinary stop of a cycle:
        // the crew waits; `forge promote` (or the client) takes over.
        if (state == ForgeState.Ready)
        {
            _session.SetStatus(ForgeSessionStatus.Ready);
            run.Checkpoint();
            _events.SessionFinished("ready", 0);
            return (new ForgeEngineResult(ForgeEngineOutcome.Ready, 0), null);
        }

        return (
            run.Fail(CodeEngineIncomplete, $"No runner for stage '{ForgeEventWriter.Spell(state)}' in this build."),
            null);
    }

    /// <summary>
    /// Charges what the stage consumed and moves the machine. Returns the result that ends
    /// the run, or <see langword="null"/> when the cycle carries on to the next stage.
    /// </summary>
    private ForgeEngineResult? ApplyOutcome(ForgeRun run, ForgeState state, ForgeStageOutcome outcome)
    {
        run.Budget.RegisterTokens(outcome.Usage);

        // The cost lives (UX study §7): every stage that spent tokens tells the
        // client where the meter stands. Nothing is pending here — the budget has
        // just been charged the whole stage — so this closes the meter on the
        // figures a long stage was already streaming through ForgeCost.Emit.
        if (outcome.Usage.TotalTokens > 0)
            ForgeCost.Emit(_events, run.Budget, pending: default);

        if (outcome.BudgetExhausted is { } partway)
            return run.FinishBudgetExhausted(partway);

        // Looping back is what iterations meter: the budget arbitrates before the
        // machine moves, so a refused cycle costs nothing and the session stays
        // exactly where it was — resumable with a raised budget. A user edit loops
        // back too — no LLM turn, but its re-render/re-test is a cycle and its run
        // needs its own number, or runs/N would be silently overwritten.
        if (outcome.Trigger is ForgeTrigger.RepairNeeded or ForgeTrigger.RefineRequested
            or ForgeTrigger.BlueprintEdited or ForgeTrigger.RetryRequested)
        {
            if (!run.Budget.CanStartIteration)
                return run.FinishBudgetExhausted(ForgeBudgetDimension.Iterations);

            run.Budget.RegisterIteration();
            _session.Document.Iteration = run.Budget.ConsumedIterations;
        }

        if (outcome.Trigger == ForgeTrigger.Fail)
        {
            return run.Fail(outcome.FailureCode ?? CodeStageFailed,
                outcome.Detail ?? "The stage reported an unrecoverable error.");
        }

        if (!run.Machine.TryFire(outcome.Trigger, out _))
        {
            return run.Fail(CodeInvalidTransition,
                $"'{outcome.Trigger}' is not a legal move from '{ForgeEventWriter.Spell(state)}'.");
        }

        _session.AppendHistory(state, outcome.Trigger, run.Machine.CurrentState, _clock.GetUtcNow());
        _session.SetState(run.Machine.CurrentState);
        run.Checkpoint();
        return null;
    }

    internal static string Spell(ForgeBudgetDimension dimension) => dimension switch
    {
        ForgeBudgetDimension.Iterations => "iteration",
        ForgeBudgetDimension.Tokens => "token",
        _ => "wall-time",
    };

    /// <summary>
    /// One run of the cycle: the state machine, the budget, the wall-time base — and the
    /// four ways a run ends, each of them saving the session before it closes the protocol.
    /// </summary>
    private sealed class ForgeRun
    {
        private readonly ForgeEngine _engine;
        private readonly DateTimeOffset _startedAt;
        private readonly long _wallBase;

        public ForgeRun(ForgeEngine engine)
        {
            _engine = engine;
            Machine = ForgeStateMachineFactory.Create(engine._session.State);
            Budget = engine._session.Document.Budget;

            // Wall time is charged as an absolute delta from the run's start on top of what
            // earlier runs consumed: per-checkpoint deltas would truncate sub-second stages
            // to zero and undercount a whole session one stage at a time.
            _startedAt = engine._clock.GetUtcNow();
            _wallBase = Budget.ConsumedWallSeconds;
        }

        /// <summary>The map of legal moves this run walks.</summary>
        public StateMachine<ForgeState, ForgeTrigger> Machine { get; }

        /// <summary>The session's budget, charged as the run goes.</summary>
        public ForgeBudget Budget { get; }

        /// <summary>A terminal state closes the run with the status it stands for.</summary>
        public ForgeEngineResult Finish(ForgeState state)
        {
            var (status, wireStatus, outcome, exitCode) = state switch
            {
                ForgeState.Promoted => (ForgeSessionStatus.Promoted, "ready", ForgeEngineOutcome.Promoted, 0),
                ForgeState.Abandoned => (ForgeSessionStatus.Abandoned, "abandoned", ForgeEngineOutcome.Abandoned, 0),
                _ => (ForgeSessionStatus.Failed, "failed", ForgeEngineOutcome.Failed, 2),
            };

            _engine._session.SetStatus(status);
            Checkpoint();
            _engine._events.SessionFinished(wireStatus, exitCode);
            return new ForgeEngineResult(outcome, exitCode);
        }

        /// <summary>A dimension ran out: hard stop, session resumable with a raised budget.</summary>
        public ForgeEngineResult FinishBudgetExhausted(ForgeBudgetDimension dimension)
        {
            _engine._session.SetStatus(ForgeSessionStatus.BudgetExhausted);
            Checkpoint();
            _engine._events.Error(CodeBudgetExhausted,
                $"The session's {Spell(dimension)} budget is exhausted; resume with a raised budget to continue.",
                recoverable: true,
                terminal: true);
            _engine._events.SessionFinished("abandoned", 0);
            return new ForgeEngineResult(ForgeEngineOutcome.BudgetExhausted, 0);
        }

        /// <summary>An unrecoverable error, wherever it came from, reported the same way.</summary>
        public ForgeEngineResult Fail(string code, string message)
        {
            Machine.TryFire(ForgeTrigger.Fail, out _);
            _engine._session.SetState(ForgeState.Failed);
            _engine._session.SetStatus(ForgeSessionStatus.Failed);
            _engine._session.Document.Error = $"{code}: {message}";
            Checkpoint();
            _engine._events.Error(code, message, recoverable: false, terminal: true);
            _engine._events.SessionFinished("failed", 2);
            return new ForgeEngineResult(ForgeEngineOutcome.Failed, 2);
        }

        /// <summary>Charges wall time and saves — after every step, so a kill loses one stage at most.</summary>
        public void Checkpoint()
        {
            var now = _engine._clock.GetUtcNow();
            Budget.ConsumedWallSeconds = _wallBase + (long)(now - _startedAt).TotalSeconds;
            _engine._session.Save(now);
        }
    }
}
