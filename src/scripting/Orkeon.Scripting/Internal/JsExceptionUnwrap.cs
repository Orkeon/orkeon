namespace Orkeon.Scripting.Internal;

/// <summary>
/// Peels Jint promise / Aggregate wrappers off a thrown exception so callers
/// see the actionable inner message (e.g. <c>"tools.fileWrite failed: FQN=...
/// not found"</c>) instead of <c>"Promise was rejected with value
/// System.AggregateException..."</c>.
/// <para>
/// The Jint type names are matched by string so this helper does not pull
/// <c>Jint.Runtime</c> into the public surface of consumers (in particular
/// <c>Orkeon.Scripting.Cli</c>, which deliberately keeps its dependency on the
/// JS engine type-system narrow).
/// </para>
/// </summary>
internal static class JsExceptionUnwrap
{
    /// <summary>
    /// Maximum wrap depth peeled before giving up. The natural depth is
    /// <c>PromiseRejectedException → AggregateException → real</c> (≤ 3);
    /// 16 is a generous ceiling that still terminates if a pathological
    /// cycle exists.
    /// </summary>
    private const int MaxDepth = 16;

    internal static Exception UnwrapToInnermost(Exception ex)
    {
        var current = ex;
        for (var i = 0; i < MaxDepth && current is not null; i++)
        {
            var next = PeelOnce(current);
            if (next is null)
                break;
            current = next;
        }
        return current ?? ex;
    }

    /// <summary>The exception one wrapper layer down, or <c>null</c> when <paramref name="current"/> is not a wrapper.</summary>
    private static Exception? PeelOnce(Exception current)
    {
        if (current is AggregateException agg && agg.InnerExceptions.Count >= 1)
            return agg.InnerExceptions[0];
        // A bridged Error (JsHostError.Wrap) carries the CLR exception on `clr`, thrown or
        // rejected: a host reports that exception, not the Jint wrapper (#364).
        if (current is Jint.Runtime.JavaScriptException thrown && JsHostError.Unwrap(thrown.Error) is { } thrownClr)
            return thrownClr;
        if (current is Jint.Runtime.PromiseRejectedException rejected && JsHostError.Unwrap(rejected.RejectedValue) is { } rejectedClr)
            return rejectedClr;
        if (current.InnerException is null)
            return null;
        var typeName = current.GetType().FullName ?? string.Empty;
        var isWrapper = typeName == "Jint.Runtime.PromiseRejectedException"
            || typeName.EndsWith("RuntimeException", StringComparison.Ordinal)
            || typeName.EndsWith("WrappedException", StringComparison.Ordinal);
        return isWrapper ? current.InnerException : null;
    }
}
