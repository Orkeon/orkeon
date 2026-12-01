using Orkeon.Application.Crew;
using Orkeon.Application.Interfaces.Checkpointing;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Infrastructure.HumanInput;
using Orkeon.Infrastructure.Tests.Doubles;
using Orkeon.Tests.Shared.Timing;

namespace Orkeon.Infrastructure.Tests.HumanInput;

/// <summary>FWK-23: a question to a human is identified by its task, persisted, and either held for or suspended on.</summary>
public sealed class DurableHumanInputProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldDeriveADeterministicRequestId_WhenATaskAsksTwice()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun("ask#1");

        var first = await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("one?"), Ct));
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "a", Ct);
        fx.LeaveRun();
        fx.EnterRun();
        await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("one?"), Ct);
        var second = await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("two?"), Ct));

        Assert.Equal("ask#1.1", first.RequestId);
        Assert.Equal("ask#1.2", second.RequestId);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldAskAgain_WhenTheSameTaskRunsAgainAndOnlyItsFirstInvocationWasAnswered()
    {
        // A graph cycle runs one task twice: its invocations are t#1 and t#2, and each has its own questions.
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun("t#1");
        var first = await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("again?"), Ct));
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "first answer", Ct);
        fx.LeaveRun();
        fx.EnterRun("t#1");
        Assert.Equal("first answer", await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("again?"), Ct));
        fx.EnterTask("t#2");

        var second = await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("again?"), Ct));

        Assert.Equal("t#1.1", first.RequestId);
        Assert.Equal("t#2.1", second.RequestId);
        var state = await fx.StateAsync();
        Assert.Equal("t#2.1", state!.PendingInput!.RequestId);
        Assert.Equal("t#2", state.PendingInput.TaskKey);
        Assert.Equal("first answer", state.AnsweredInputs["t#1.1"].Answer);
        Assert.DoesNotContain("t#2.1", state.AnsweredInputs.Keys);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldStopOnAPersistedQuestion_AndAnswerIt_WhenTwoTasksAskAtOnce()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun("unused#1");
        async System.Threading.Tasks.Task<string?> AskAs(string task)
        {
            await System.Threading.Tasks.Task.Yield();
            using var scope = Orkeon.Infrastructure.Checkpointing.TaskInputScope.Enter(task);
            try
            {
                return await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask($"{task}?"), Ct);
            }
            catch (RunSuspendedException)
            {
                return null;
            }
        }

        // Two tasks of one wave ask together: both stop, on a question the store holds, and the run names it.
        var together = await System.Threading.Tasks.Task.WhenAll(AskAs("a#1"), AskAs("b#1"));
        Assert.All(together, answer => Assert.Null(answer));
        var stopped = fx.Run!.Suspension!;
        var persisted = (await fx.StateAsync())!;
        Assert.Contains(persisted.PendingInputs, p => p.RequestId == stopped.RequestId);
        Assert.Equal(stopped.RequestId, persisted.SuspendedOn);
        var other = stopped.TaskKey == "a#1" ? "b#1" : "a#1";
        var otherId = other + ".1";

        // The answer that names no question goes to the one the run stopped on; on the resume the other is asked again.
        var answer = await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "first", Ct);
        Assert.Equal(stopped.RequestId, answer.RequestId);
        fx.LeaveRun();
        fx.EnterRun("unused#1");
        var answered = await AskAs(stopped.TaskKey!);
        var again = await AskAs(other);

        Assert.Equal("first", answered);
        Assert.Null(again);
        var state = await fx.StateAsync();
        Assert.Equal(otherId, Assert.Single(state!.PendingInputs).RequestId);
        Assert.DoesNotContain(otherId, state.AnsweredInputs.Keys);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldStopOnThePersistedQuestionOfTheFirstToSuspend_WhenTheLaterAskerSuspendsFirst()
    {
        // A persists its question, then is held at a gate; B asks meanwhile, persists its own question and suspends the run
        // first. Both questions stay open and the run stops on B, a question the store holds and an answer can reach.
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        var gated = new GatedPendingInputStore(fx.Manager) { HeldRequestId = "a#1.1" };
        var provider = new DurableHumanInputProvider(
            fx.Inner, fx.Scope, gated, fx.Broker, Microsoft.Extensions.Options.Options.Create(fx.Options), fx.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DurableHumanInputProvider>.Instance);
        fx.EnterRun("unused#1");
        async System.Threading.Tasks.Task<RunSuspendedException> AskAs(string task)
        {
            await System.Threading.Tasks.Task.Yield();
            using var scope = Orkeon.Infrastructure.Checkpointing.TaskInputScope.Enter(task);
            return await Assert.ThrowsAsync<RunSuspendedException>(() => provider.GetInputAsync(DurableHumanInputFixture.Ask($"{task}?"), Ct));
        }

        var a = AskAs("a#1");
        await gated.Persisted;
        var b = await AskAs("b#1");
        gated.Release();
        var aThrown = await a;

        var state = await fx.StateAsync();
        Assert.Equal("b#1.1", b.RequestId);
        Assert.Equal("b#1.1", aThrown.RequestId);
        Assert.Equal("b#1.1", fx.Run!.Suspension!.RequestId);
        Assert.Equal("b#1.1", state!.SuspendedOn);
        Assert.Equal(["a#1.1", "b#1.1"], state.PendingInputs.Select(p => p.RequestId).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldPersistTheQuestionAndSuspendTheRun_WhenThePolicyIsSuspend()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();

        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct));

        var state = await fx.StateAsync();
        Assert.Equal(SessionPhase.WaitingForInput, state!.Phase);
        Assert.Equal("Which colour?", state.PendingInput!.Prompt);
        Assert.Equal(PendingInputKind.Text, state.PendingInput.Kind);
        Assert.Equal("ask#1", state.PendingInput.TaskKey);
        Assert.Equal("ask#1.1", fx.Run!.Suspension!.RequestId);
        Assert.Equal(0, fx.Inner.GetInputCallCount);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldTellTheObserversTheRequestId_WhenSuspending()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();

        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct));

        var notice = Assert.Single(fx.Notices);
        Assert.Equal(HumanInputNoticeKind.Needed, notice.Kind);
        Assert.Equal("ask#1.1", notice.Request.RequestId);
        Assert.True(notice.Suspending);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldReturnTheStoredAnswerWithoutAskingAnyone_WhenAResumedTaskAsksAgain()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();
        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct));
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "green", Ct);
        fx.LeaveRun();
        fx.EnterRun(startSession: true);

        var answer = await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct);

        Assert.Equal("green", answer);
        Assert.Null(fx.Run!.Suspension);
        Assert.Equal(0, fx.Inner.GetInputCallCount);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldReadAConfirmationFromTheAnswer_WhenTheKindIsConfirm()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();
        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetConfirmationAsync(DurableHumanInputFixture.Ask("Sure?", "approval"), Ct));
        Assert.Equal(PendingInputKind.Confirm, (await fx.StateAsync())!.PendingInput!.Kind);
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "oui", Ct);
        fx.LeaveRun();
        fx.EnterRun();

        Assert.True(await fx.Provider.GetConfirmationAsync(DurableHumanInputFixture.Ask("Sure?", "approval"), Ct));
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldReadSeveralChoicesFromTheAnswer_WhenTheKindIsMultiChoice()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();
        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetMultiChoiceAsync(DurableHumanInputFixture.Ask("Which?", "multi", "a", "b", "c"), Ct));
        var pending = (await fx.StateAsync())!.PendingInput!;
        Assert.Equal(PendingInputKind.MultiChoice, pending.Kind);
        Assert.Equal(["a", "b", "c"], pending.Choices);
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "[\"a\",\"c\"]", Ct);
        fx.LeaveRun();
        fx.EnterRun();

        var answer = await fx.Provider.GetMultiChoiceAsync(DurableHumanInputFixture.Ask("Which?", "multi", "a", "b", "c"), Ct);

        Assert.Equal(["a", "c"], answer);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldDelegateToTheInnerProvider_WhenNoTaskIsRunning()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.Inner.SetInputResult("from inner");

        var answer = await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("anything?"), Ct);

        Assert.Equal("from inner", answer);
        Assert.Equal(1, fx.Inner.GetInputCallCount);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldRecordTheAnswerAndRunAgain_WhenTheBrokerAnswersAHeldQuestion()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold);
        fx.EnterRun();

        var call = fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct);
        await fx.Needed.Task.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.Equal("ask#1.1", fx.Broker.HeldRequestId(fx.Id.ToString()));
        Assert.True(fx.Broker.TryComplete(fx.Id.ToString(), "ask#1.1", "red"));
        var answer = await call.WaitAsync(Polling.DefaultTimeout, Ct);

        Assert.Equal("red", answer);
        var state = await fx.StateAsync();
        Assert.Equal(SessionPhase.Running, state!.Phase);
        Assert.Equal("red", state.AnsweredInputs["ask#1.1"].Answer);
        Assert.Null(fx.Run!.Suspension);
        Assert.Contains(fx.Notices, n => n.Kind == HumanInputNoticeKind.Given && n.Request.RequestId == "ask#1.1");
        Assert.False(fx.Notices.First().Suspending);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldAskTheInnerProviderAndRecordItsAnswer_WhenTheInnerAsksAPerson()
    {
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold);
        fx.Inner.AsksAPerson = true;
        fx.Inner.SetInputResult("typed");
        fx.EnterRun();

        var answer = await fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask("Which colour?"), Ct);

        Assert.Equal("typed", answer);
        Assert.Equal("ask#1.1", fx.Inner.LastGetInputContext!.Metadata[HumanInputPauseMetadata.RequestId]);
        Assert.Equal("typed", (await fx.StateAsync())!.AnsweredInputs["ask#1.1"].Answer);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldPersistEveryHeldQuestionAndStopOnOneOfThem_WhenTheHoldTimeoutExpiresForTwoTasks()
    {
        var limit = TimeSpan.FromMinutes(30);
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold, limit);
        fx.EnterRun("unused#1");
        async System.Threading.Tasks.Task<RunSuspendedException> AskAs(string task)
        {
            await System.Threading.Tasks.Task.Yield();
            using var scope = Orkeon.Infrastructure.Checkpointing.TaskInputScope.Enter(task);
            return await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetInputAsync(DurableHumanInputFixture.Ask($"{task}?"), Ct));
        }

        var a = AskAs("a#1");
        var b = AskAs("b#1");
        await Polling.WaitUntilAsync(() =>
        {
            lock (fx.Notices)
                return System.Threading.Tasks.Task.FromResult(fx.Notices.Count(n => n.Kind == Orkeon.Application.Crew.HumanInputNoticeKind.Needed) == 2);
        }, Polling.DefaultTimeout);
        fx.Clock.Advance(limit + TimeSpan.FromSeconds(1));
        var thrown = await System.Threading.Tasks.Task.WhenAll(a, b).WaitAsync(Polling.DefaultTimeout, Ct);

        // Both stop on the question the run stopped on, which the store holds; the other question is kept too.
        var stopped = fx.Run!.Suspension!.RequestId;
        Assert.All(thrown, ex => Assert.Equal(stopped, ex.RequestId));
        var state = (await fx.StateAsync())!;
        Assert.Equal(["a#1.1", "b#1.1"], state.PendingInputs.Select(p => p.RequestId).Order());
        Assert.Equal(stopped, state.SuspendedOn);
        Assert.Equal(stopped, state.PendingInput!.RequestId);
    }

    private static Orkeon.Domain.HumanInput.HumanInputContext TwoTextQuestions() => new()
    {
        Prompt = "Form",
        InputType = "form",
        Questions =
        [
            new Orkeon.Domain.HumanInput.HumanInputQuestion { Id = "one", Prompt = "One?" },
            new Orkeon.Domain.HumanInput.HumanInputQuestion { Id = "two", Prompt = "Two?" },
        ],
    };

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldGiveTheWholeFormToTheInnerProvider_WhenNoTaskIsRunning()
    {
        // Arrange
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        var expected = new Orkeon.Domain.HumanInput.HumanInputFormResult { Cancelled = true };
        fx.Inner.FormResult = expected;

        // Act
        var result = await fx.Provider.GetFormAsync(TwoTextQuestions(), Ct);

        // Assert
        Assert.Same(expected, result);
        Assert.Equal(1, fx.Inner.GetFormCallCount);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldAskEachQuestionAsADurableQuestion_WhenATaskAsksAForm()
    {
        // Arrange
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold);
        fx.Inner.AsksAPerson = true;
        fx.Inner.SetInputResult("typed");
        fx.EnterRun();

        // Act
        var result = await fx.Provider.GetFormAsync(TwoTextQuestions(), Ct);

        // Assert
        Assert.Equal(["typed", "typed"], result.Answers.Select(a => a.Other));
        Assert.Equal((0, 2), (fx.Inner.GetFormCallCount, fx.Inner.GetInputCallCount));
        var state = await fx.StateAsync();
        Assert.Equal("typed", state!.AnsweredInputs["ask#1.1"].Answer);
        Assert.Equal("typed", state.AnsweredInputs["ask#1.2"].Answer);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldSayNobodyAnsweredTheForm_WhenThePersonsChannelStaysSilentOnAHeldForm()
    {
        // Arrange: the person's provider gets no reply and falls back (#519)
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold);
        fx.Inner.AsksAPerson = true;
        fx.Inner.SetInputResult("fallback");
        fx.Inner.OnGetInput = HumanInputForms.NoteNoReply;
        fx.EnterRun();

        // Act
        var result = await fx.Provider.GetFormAsync(TwoTextQuestions(), Ct);

        // Assert
        Assert.True(result.WasDefault);
        Assert.All(result.Answers, a => Assert.False(a.Answered));
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldKeepTheHeldAnswer_WhenThePersonsChannelNotesNoReplyAfterTheBrokerAnswered()
    {
        // Arrange: the person's provider waits, the broker answers, then the provider notes silence late
        using var fx = new DurableHumanInputFixture(HumanInputPause.Hold);
        fx.Inner.AsksAPerson = true;
        fx.Inner.SetInputResult("typed");
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Inner.PendingInput = pending;
        fx.EnterRun();
        var one = new Orkeon.Domain.HumanInput.HumanInputContext
        {
            Prompt = "Form",
            InputType = "form",
            Questions = [new Orkeon.Domain.HumanInput.HumanInputQuestion { Id = "one", Prompt = "One?" }],
        };

        // Act
        var call = fx.Provider.GetFormAsync(one, Ct);
        await fx.Inner.InputEntered.Task.WaitAsync(Polling.DefaultTimeout, Ct);
        Assert.True(fx.Broker.TryComplete(fx.Id.ToString(), "ask#1.1", "red"));
        var result = await call.WaitAsync(Polling.DefaultTimeout, Ct);
        fx.Inner.OnGetInput = HumanInputForms.NoteNoReply;
        pending.TrySetResult("fallback");

        // Assert
        Assert.False(result.WasDefault);
        Assert.Equal("red", Assert.Single(result.Answers).Other);
    }

    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldUseTheStoredAnswerAndAskOnlyTheNextQuestion_WhenAHalfAnsweredFormResumes()
    {
        // Arrange: the first question answered, the run resumed and stopped on the second
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        fx.EnterRun();
        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetFormAsync(TwoTextQuestions(), Ct));
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "first", Ct);
        fx.LeaveRun();
        fx.EnterRun(startSession: true);
        await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetFormAsync(TwoTextQuestions(), Ct));
        var pending = (await fx.StateAsync())!.PendingInput!;
        await fx.Manager.AnswerAsync(fx.Id.ToString(), null, "second", Ct);
        fx.LeaveRun();
        fx.EnterRun(startSession: true);

        // Act
        var result = await fx.Provider.GetFormAsync(TwoTextQuestions(), Ct);

        // Assert
        Assert.Equal(("ask#1.2", "Form - Two?"), (pending.RequestId, pending.Prompt));
        Assert.Equal(["first", "second"], result.Answers.Select(a => a.Other));
        Assert.Equal(0, fx.Inner.GetInputCallCount);
        Assert.Equal(1, fx.Notices.Count(n => n.Request.RequestId == "ask#1.1"));
    }
    [Fact]
    [Trait("BR", "FWK-23")]
    public async System.Threading.Tasks.Task ShouldNotAskTheFreeAnswerAgain_WhenAFormResumesAfterItsOtherFollowUpWasStored()
    {
        // Arrange: Q1 asked as a choice and answered "Other...", its free answer asked next, then Q2
        var form = new Orkeon.Domain.HumanInput.HumanInputContext
        {
            Prompt = "Form",
            InputType = "form",
            Questions =
            [
                new Orkeon.Domain.HumanInput.HumanInputQuestion { Id = "db", Prompt = "Which?", Options = [new("sqlite"), new("postgres")] },
                new Orkeon.Domain.HumanInput.HumanInputQuestion { Id = "why", Prompt = "Why?" },
            ],
        };
        using var fx = new DurableHumanInputFixture(HumanInputPause.Suspend);
        var asked = new List<string>();
        foreach (var answer in new[] { "Other...", "oracle", "speed" })
        {
            fx.EnterRun(startSession: true);
            await Assert.ThrowsAsync<RunSuspendedException>(() => fx.Provider.GetFormAsync(form, Ct));
            asked.Add((await fx.StateAsync())!.PendingInput!.RequestId);
            await fx.Manager.AnswerAsync(fx.Id.ToString(), null, answer, Ct);
            fx.LeaveRun();
        }
        fx.EnterRun(startSession: true);

        // Act
        var result = await fx.Provider.GetFormAsync(form, Ct);

        // Assert
        Assert.Equal(["ask#1.1", "ask#1.2", "ask#1.3"], asked);
        Assert.Equal(("oracle", "speed"), (result.Answers[0].Other, result.Answers[1].Other));
        Assert.Empty(result.Answers[0].Values);
        Assert.Equal((0, 0), (fx.Inner.GetInputCallCount, fx.Inner.GetChoiceCallCount));
        Assert.Equal(1, fx.Notices.Count(n => n.Request.RequestId == "ask#1.2" && n.Kind == HumanInputNoticeKind.Needed));
    }
}
