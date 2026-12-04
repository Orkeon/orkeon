using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Tests.Shared.Doubles;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// Hand-written <see cref="IEmbeddingProvider"/> a test steers batch by batch: it embeds like
/// <see cref="FakeKeywordEmbeddingProvider"/>, but the next batch can be held until the test lets it go (or the
/// caller's token cancels it), or made to throw. Records whether it was disposed, and whether that happened
/// while a batch was still running.
/// </summary>
internal sealed class FakeControlledEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly FakeKeywordEmbeddingProvider _inner = new();
    private int _running;

    /// <summary>When set, the next batch waits for it (or for its token), then clears it.</summary>
    public TaskCompletionSource? Hold;

    /// <summary>When set, the next batch throws it, then clears it.</summary>
    public Exception? Failure;

    /// <summary>Completed when a batch starts.</summary>
    public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Number of batches started.</summary>
    public int Batches;

    /// <summary>Number of <see cref="Dispose"/> calls.</summary>
    public int Disposals;

    /// <summary>Whether <see cref="Dispose"/> ran while a batch was running.</summary>
    public bool DisposedWhileEmbedding;

    /// <inheritdoc />
    public int Dimensions => _inner.Dimensions;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        Interlocked.Increment(ref Batches);
        Interlocked.Increment(ref _running);
        Entered.TrySetResult();
        try
        {
            if (Hold is { } hold)
            {
                Hold = null;
                await hold.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            if (Failure is { } failure)
            {
                Failure = null;
                throw failure;
            }

            return await _inner.EmbedBatchAsync(texts, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Volatile.Read(ref _running) > 0)
            DisposedWhileEmbedding = true;
        Interlocked.Increment(ref Disposals);
        _inner.Dispose();
        if (DisposeFailure is { } failure)
            throw failure;
    }

    /// <summary>When set, every <see cref="Dispose"/> throws it, after counting the call.</summary>
    public Exception? DisposeFailure;
}
