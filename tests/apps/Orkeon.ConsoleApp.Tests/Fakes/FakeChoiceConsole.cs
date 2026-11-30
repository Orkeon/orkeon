using Orkeon.Cli.Abstractions.Console;

namespace Orkeon.ConsoleApp.Tests.Fakes;

/// <summary>A console with panels: answers what it is configured to and records what it is asked.</summary>
internal sealed class FakeChoiceConsole : IConsoleAdapter, IChoiceConsole
{
    public bool CanChoose { get; set; } = true;

    public bool CanAskForms { get; set; } = true;

    public ConsoleChoiceAnswer? Answer { get; set; }

    public ConsoleChoiceRequest? Request { get; private set; }

    /// <summary>The reads made for a script's own question.</summary>
    public int AnswerReads { get; private set; }

    public Task<string?> ReadAnswerAsync(CancellationToken cancellationToken)
    {
        AnswerReads++;
        return Task.FromResult<string?>(null);
    }

    public Task<ConsoleChoiceAnswer?> ChooseAsync(ConsoleChoiceRequest request, CancellationToken cancellationToken)
    {
        Request = request;
        return Task.FromResult(Answer);
    }

    /// <summary>The form asked last; null until one is.</summary>
    public ConsoleFormRequest? FormRequest { get; private set; }

    /// <summary>What a form answers; null leaves it.</summary>
    public IReadOnlyList<ConsoleFormAnswer>? FormAnswers { get; set; }

    /// <summary>
    /// When set, a form stays open until its token cancels, then completes with null, as the REPL's panel does.
    /// </summary>
    public bool WaitsForCancellation { get; set; }

    /// <summary>Completes once a form is open.</summary>
    public TaskCompletionSource FormOpened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IReadOnlyList<ConsoleFormAnswer>?> AskFormAsync(ConsoleFormRequest request, CancellationToken cancellationToken)
    {
        FormRequest = request;
        if (!WaitsForCancellation)
        {
            FormOpened.TrySetResult();
            return FormAnswers;
        }

        var closed = new TaskCompletionSource<IReadOnlyList<ConsoleFormAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => closed.TrySetResult(null));
        FormOpened.TrySetResult();
        return await closed.Task.ConfigureAwait(false);
    }

    /// <summary>The lines written.</summary>
    public List<string> Lines { get; } = [];

    public void Write(string text)
    {
    }

    public void WriteLine(string text) => Lines.Add(text);

    public string? ReadLine() => null;

    public ConsoleKeyInfo ReadKey(bool intercept = false) => default;

    public void Clear()
    {
    }
}
