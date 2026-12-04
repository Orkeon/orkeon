using System.Text;
using Orkeon.Hosting;

namespace Orkeon.Scripting.Cli.Tests.Doubles;

/// <summary>
/// An <see cref="IRunnerConsole"/> whose standard output refuses every write (a closed pipe), its errors kept in
/// <see cref="Stderr"/>: what a verb does when the console it writes its answer to fails.
/// </summary>
internal sealed class StubRunnerConsole : IRunnerConsole, IDisposable
{
    private readonly StringWriter _error = new();

    /// <summary>What was written to standard error.</summary>
    public string Stderr => _error.ToString();

    /// <inheritdoc />
    public TextWriter Output { get; } = new BrokenWriter();

    /// <inheritdoc />
    public TextWriter ErrorOutput => _error;

    /// <inheritdoc />
    public TextReader Input { get; } = new StringReader(string.Empty);

    /// <inheritdoc />
    public bool IsInputRedirected => true;

    /// <inheritdoc />
    public IDisposable OnInterrupt(Func<bool> handler) => new Registration();

    /// <inheritdoc />
    public void Dispose()
    {
        _error.Dispose();
        Output.Dispose();
        Input.Dispose();
    }

    private sealed class Registration : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class BrokenWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => throw new IOException("the output pipe is closed.");

        public override void Write(string? value) => throw new IOException("the output pipe is closed.");

        public override void WriteLine(string? value) => throw new IOException("the output pipe is closed.");

        public override Task WriteLineAsync(string? value) => throw new IOException("the output pipe is closed.");

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("the output pipe is closed.");
    }
}
