using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using System.Net;
using Orkeon.Domain.Constants.Resilience;
using Orkeon.Infrastructure.LLMs.Profiles;

namespace Orkeon.Infrastructure.Resilience;

/// <summary>
/// The Polly policies on the execution path: the LLM HTTP retry policy every provider runs
/// under, and the Redis retry policy of <c>RedisMemoryProvider</c>.
/// </summary>
public static class ResiliencePolicies
{
    /// <summary>
    /// True when <paramref name="exception"/> is what <see cref="HttpClient"/> throws once its
    /// <see cref="HttpClient.Timeout"/> elapses: a <see cref="TaskCanceledException"/> nesting
    /// a <see cref="TimeoutException"/> (since .NET 5). A caller's own cancellation nests none.
    /// </summary>
    /// <remarks>
    /// The token is no discriminator: HttpClient cancels its own linked source on a timeout,
    /// so the exception's <see cref="OperationCanceledException.CancellationToken"/> reads as
    /// cancelled in both cases. The retry clause written as
    /// <c>!ex.CancellationToken.IsCancellationRequested</c> therefore never fired on a real
    /// timeout — every timeout looked like a cancellation and failed on its first attempt,
    /// whatever <c>Llm:MaxRetries</c> said (LLM-11).
    /// </remarks>
    /// <param name="exception">The exception a send failed with.</param>
    public static bool IsHttpClientTimeout(Exception? exception) =>
        exception is TaskCanceledException { InnerException: TimeoutException }
            or HttpRequestException { InnerException: Polly.Timeout.TimeoutRejectedException };

    /// <summary>
    /// The transient failures: a request error, and the statuses <see cref="LlmFailureClassifier.IsTransientStatus"/>
    /// names (5xx, 408, 429), the same list a profile's fallback chain takes over once these retries are spent.
    /// </summary>
    /// <remarks>A 429 the <see cref="BalanceExhaustionProbe"/> recognised as an exhausted balance is not transient: it fails at once.</remarks>
    private static PolicyBuilder<HttpResponseMessage> HandleTransientHttpStatusOrRequestError()
    {
        return Policy<HttpResponseMessage>
            .Handle<HttpRequestException>()
            .OrResult(r => LlmFailureClassifier.IsTransientStatus(r.StatusCode) && !BalanceExhaustedAnswers.TryGetValue(r, out _));
    }

    /// <summary>The answers the probe found to be an exhausted balance; Polly's result predicate is synchronous and cannot read a body.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpResponseMessage, object> BalanceExhaustedAnswers = [];

    /// <summary>
    /// True when <paramref name="response"/> is a 429 whose body names an exhausted balance or quota
    /// (<see cref="LlmFailureClassifier.IsBalanceExhausted"/>). The body is buffered first, so the
    /// provider still reads it to build its error. Any other 429 whose body names its wait gets it as
    /// <c>Retry-After</c> (<see cref="RateLimitResetHeaders.AdoptBodyDelay"/>), which the retry then follows.
    /// </summary>
    /// <remarks>
    /// A body that cannot be read leaves no caller holding the answer unless this method returns, so
    /// the read failures split in two. A transport failure (<see cref="HttpRequestException"/>,
    /// <see cref="IOException"/>) counts as "not exhausted": the answer stays a plain 429 and follows
    /// the rate-limit path it took before issue #328 (retried, then disposed by its owner). Any other
    /// failure, a cancellation first, disposes the answer, since nobody else will, and rethrows.
    /// </remarks>
    /// <param name="response">The answer to inspect.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static async Task<bool> IsBalanceExhaustedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return false;
        try
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (LlmFailureClassifier.IsBalanceExhausted(response.StatusCode, body))
                return true;
            RateLimitResetHeaders.AdoptBodyDelay(response, body);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates an exponential backoff retry policy for Redis operations, handling connection and timeout errors.
    /// </summary>
    /// <param name="logger">Optional logger for retry diagnostics.</param>
    /// <param name="maxRetryAttempts">Maximum retry attempts.</param>
    /// <returns>An async retry policy for Redis operations.</returns>
    public static IAsyncPolicy GetRedisRetryPolicy(ILogger? logger = null, int maxRetryAttempts = 3)
    {
        var safeLogger = logger ?? NullLogger.Instance;
        return Policy
            .Handle<StackExchange.Redis.RedisException>()
            .Or<StackExchange.Redis.RedisTimeoutException>()
            .Or<StackExchange.Redis.RedisConnectionException>()
            .WaitAndRetryAsync(maxRetryAttempts,
                retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                onRetry: (exception, timespan, retryCount, context) => { ResiliencePoliciesLog.LogRedisRetry(safeLogger, retryCount, timespan.TotalMilliseconds, exception.Message); });
    }

    private const string RateLimitWindowKey = "rate-limit-window";
    private const string CallerTokenKey = "caller-token";

    /// <summary>
    /// Creates a specialized retry policy for LLM API calls with aggressive backoff and Retry-After header support.
    /// </summary>
    /// <param name="logger">Optional logger for retry diagnostics.</param>
    /// <param name="maxRetryAttempts">Maximum retry attempts; defaults to <see cref="Orkeon.Domain.Constants.Llm.LlmDefaults.DefaultMaxRetries"/>.</param>
    /// <param name="baseDelay">Base delay between retries; defaults to 1 second.</param>
    /// <param name="onRetry">Optional per-retry notification hook: (retry number, effective delay, reason). Must not throw.</param>
    /// <param name="delay">Delay seam for rate-limit windows; defaults to <see cref="System.Threading.Tasks.Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    /// <param name="maxRateLimitWait">Longest rate-limit window waited out; defaults to <see cref="ResilienceDefaults.DefaultMaxRateLimitWait"/>. A longer one throws <see cref="Orkeon.Domain.Exceptions.LlmRateLimitException"/>.</param>
    /// <returns>An async retry policy for LLM API HTTP calls.</returns>
    public static IAsyncPolicy<HttpResponseMessage> GetLlmApiPolicy(
        ILogger? logger = null,
        int maxRetryAttempts = Orkeon.Domain.Constants.Llm.LlmDefaults.DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        Action<int, TimeSpan, string>? onRetry = null,
        Func<TimeSpan, CancellationToken, System.Threading.Tasks.Task>? delay = null,
        TimeSpan? maxRateLimitWait = null)
    {
        var ladderBase = baseDelay ?? ResilienceDefaults.DefaultRetryInitialDelay;
        var safeLogger = logger ?? NullLogger.Instance;

        var rateLimitCap = maxRateLimitWait ?? ResilienceDefaults.DefaultMaxRateLimitWait;
        var wait = delay ?? System.Threading.Tasks.Task.Delay;

        // The failures that come back in seconds take the whole Llm:MaxRetries budget.
        var transient = HandleTransientHttpStatusOrRequestError()
            .WaitAndRetryAsync(maxRetryAttempts,
                (int retryAttempt, DelegateResult<HttpResponseMessage> outcome, Context context) =>
                {
                    // Each attempt answers for itself: a window replaces the ladder, and the
                    // wait happens in onRetry.
                    context.Remove(RateLimitWindowKey);
                    var window = outcome.Result is { } response
                        ? RateLimitResetHeaders.WindowOf(response, DateTimeOffset.UtcNow, rateLimitCap)
                        : null;
                    if (window is null)
                        return LlmRetryDelay(retryAttempt, ladderBase);
                    context[RateLimitWindowKey] = window.Value;
                    return TimeSpan.Zero;
                },
                onRetryAsync: async (outcome, timespan, retryCount, context) =>
                {
                    var reason = outcome.Result?.StatusCode.ToString() ?? outcome.Exception?.Message ?? "Error";
                    if (context.TryGetValue(RateLimitWindowKey, out var stored) && stored is TimeSpan window)
                    {
                        ResiliencePoliciesLog.LogLlmApiRateLimited(safeLogger, window.TotalSeconds);
                        onRetry?.Invoke(retryCount, window, RateLimitResetHeaders.Reason);
                        var token = context.TryGetValue(CallerTokenKey, out var carried) && carried is CancellationToken ct
                            ? ct
                            : CancellationToken.None;
                        await wait(window, token).ConfigureAwait(false);
                    }
                    else
                    {
                        ResiliencePoliciesLog.LogLlmApiRetry(safeLogger, retryCount, timespan.TotalMilliseconds, reason);
                        onRetry?.Invoke(retryCount, timespan, reason);
                    }
                });

        // A call that hit Llm:TimeoutSeconds costs the whole timeout per attempt, so it gets
        // its own, short budget (ResilienceDefaults.LlmTimeoutRetries) instead of the ladder
        // above — and none at all when the caller turned retries off. The outer policy does
        // not handle the timeout, so a second one surfaces to the provider, whose message
        // then names the setting that elapsed (LLM-11).
        var timeoutRetries = maxRetryAttempts > 0 ? ResilienceDefaults.LlmTimeoutRetries : 0;
        var timedOut = Policy<HttpResponseMessage>
            .Handle<TaskCanceledException>(IsHttpClientTimeout)
            .WaitAndRetryAsync(timeoutRetries,
                retryAttempt => LlmRetryDelay(retryAttempt, ladderBase),
                onRetry: (outcome, timespan, retryCount, context) =>
                {
                    var reason = outcome.Exception?.Message ?? "HTTP timeout";
                    ResiliencePoliciesLog.LogLlmApiRetry(safeLogger, retryCount, timespan.TotalMilliseconds, reason);
                    onRetry?.Invoke(retryCount, timespan, reason);
                });

        return Policy.WrapAsync(new CallerTokenCarrier(), transient, timedOut, new BalanceExhaustionProbe());
    }

    /// <summary>Reads each 429's body once and records the answers that name an exhausted balance (issue #328).</summary>
    private sealed class BalanceExhaustionProbe : AsyncPolicy<HttpResponseMessage>
    {
        protected override async Task<HttpResponseMessage> ImplementationAsync(
            Func<Context, CancellationToken, Task<HttpResponseMessage>> action,
            Context context,
            CancellationToken cancellationToken,
            bool continueOnCapturedContext)
        {
            var response = await action(context, cancellationToken).ConfigureAwait(continueOnCapturedContext);
            if (await IsBalanceExhaustedAsync(response, cancellationToken).ConfigureAwait(continueOnCapturedContext))
                BalanceExhaustedAnswers.AddOrUpdate(response, BalanceExhaustedAnswers);
            return response;
        }
    }

    /// <summary>Hands the caller's token to the retry hooks, which Polly gives none.</summary>
    private sealed class CallerTokenCarrier : AsyncPolicy<HttpResponseMessage>
    {
        protected override Task<HttpResponseMessage> ImplementationAsync(
            Func<Context, CancellationToken, Task<HttpResponseMessage>> action,
            Context context,
            CancellationToken cancellationToken,
            bool continueOnCapturedContext)
        {
            context[CallerTokenKey] = cancellationToken;
            return action(context, cancellationToken);
        }
    }

    /// <summary>
    /// The LLM retry ladder: linear for the first two retries, then base×3^(n−2), every wait
    /// capped at <see cref="ResilienceDefaults.DefaultRetryMaxDelay"/> so a 10-retry budget
    /// (see <see cref="Orkeon.Domain.Constants.Llm.LlmDefaults.DefaultMaxRetries"/>) degrades
    /// to a bounded ~30 s cadence instead of exploding exponentially.
    /// </summary>
    public static TimeSpan LlmRetryDelay(int retryAttempt, TimeSpan baseDelay)
    {
        // Cap in double space BEFORE converting: 3^(n−2) seconds overflows TimeSpan around
        // retry 27, and a caller-configured budget is unbounded.
        var seconds = retryAttempt > 2
            ? baseDelay.TotalSeconds * Math.Pow(3, retryAttempt - 2)
            : baseDelay.TotalSeconds * retryAttempt;
        return seconds >= ResilienceDefaults.DefaultRetryMaxDelay.TotalSeconds
            ? ResilienceDefaults.DefaultRetryMaxDelay
            : TimeSpan.FromSeconds(seconds);
    }
}

internal static partial class ResiliencePoliciesLog
{
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Redis retry {RetryCount} after {Delay}ms. Error: {Error}")]
    public static partial void LogRedisRetry(ILogger logger, int retryCount, double delay, string error);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "LLM API rate limited. Waiting {RetryAfter}s as requested by server")]
    public static partial void LogLlmApiRateLimited(ILogger logger, double retryAfter);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "LLM API retry {RetryCount} after {Delay}ms. Status: {Status}")]
    public static partial void LogLlmApiRetry(ILogger logger, int retryCount, double delay, string status);
}
