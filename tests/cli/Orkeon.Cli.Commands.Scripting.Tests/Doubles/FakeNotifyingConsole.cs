using System.Text;
using Orkeon.Cli.Abstractions.Console;

namespace Orkeon.Cli.Commands.Scripting.Tests.Doubles;

/// <summary>
/// An output-only <see cref="IConsoleAdapter"/> that raises <see cref="Written"/> after each write, so a test waits for
/// a line on an event instead of polling the output.
/// </summary>
internal sealed class FakeNotifyingConsole : IConsoleAdapter
{
    private readonly StringBuilder _output = new();
    private readonly Lock _lock = new();

    /// <summary>Raised after each write, on the writing thread.</summary>
    public event Action? Written;

    public string Output
    {
        get { lock (_lock) return _output.ToString(); }
    }

    public void Write(string text)
    {
        lock (_lock) _output.Append(text);
        Written?.Invoke();
    }

    public void WriteLine(string text)
    {
        lock (_lock) _output.AppendLine(text);
        Written?.Invoke();
    }

    public string? ReadLine() => null;

    public ConsoleKeyInfo ReadKey(bool intercept = false) => default;

    public void Clear()
    {
        lock (_lock) _output.Clear();
    }
}
