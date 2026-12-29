using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Orkeon.Host.Gateway;

/// <summary>
/// The listener of the Telegram channel's webhook mode: its own, as the Teams channel's, not the run API's. It answers
/// <c>POST</c> on the prefix's path, takes a request only with the secret <c>setWebhook</c> gave, reads a bounded body,
/// and hands the update over once Telegram has its answer.
/// </summary>
internal sealed partial class TelegramWebhookListener : IDisposable
{
    /// <summary>The header Telegram sends the secret in.</summary>
    public const string SecretHeader = "X-Telegram-Bot-Api-Secret-Token";

    /// <summary>The largest update read: a message is 4,096 characters, an update a few kilobytes.</summary>
    internal const int MaxBodyBytes = 1 << 20;

    /// <summary>The requests handled at once; one more is asked to come back.</summary>
    internal const int MaxRequests = 32;

    private const int MaxAcceptFailures = 10;
    private static readonly TimeSpan s_bodyDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_acceptPause = TimeSpan.FromMilliseconds(200);

    /// <summary>The least time between two warnings about refused requests: their senders are not authenticated.</summary>
    private static readonly long s_refusalLogInterval = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    private readonly string _prefix;
    private readonly string _path;
    private readonly byte[] _secret;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _slots = new(MaxRequests, MaxRequests);
    [SuppressMessage("Usage", "CA2213", Justification = "Aborted: Close() after Stop() binds the port again for an instant.")]
    private HttpListener? _listener;
    private long _refusalLoggedAt = long.MinValue / 2;

    /// <summary>Builds the listener over its prefix and the secret Telegram must send.</summary>
    public TelegramWebhookListener(string prefix, string secret, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        _prefix = prefix;
        _path = new Uri(prefix.Replace("://+", "://any.invalid", StringComparison.Ordinal)
            .Replace("://*", "://any.invalid", StringComparison.Ordinal)).AbsolutePath;
        _secret = Encoding.UTF8.GetBytes(secret);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Takes the port, so that a port already held refuses the start of the host.</summary>
    /// <exception cref="HostConfigurationException">The prefix could not be bound.</exception>
    public void Bind()
    {
        if (_listener is not null)
            return;

        var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add(_prefix);
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Abort();
            throw new HostConfigurationException(
                $"The Telegram channel could not listen on '{_prefix}': {ex.Message}. Another process holds the port, or, under "
                + "Windows, the URL is not reserved for the service's account (netsh http add urlacl).", ex);
        }

        _listener = listener;
    }

    /// <summary>Answers until <paramref name="ct"/> is cancelled, handing each update accepted to <paramref name="onUpdate"/>.</summary>
    public async Task ListenAsync(Action<Update> onUpdate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onUpdate);
        Bind();
        var listener = _listener ?? throw new InvalidOperationException("The Telegram listener was not bound.");
        LogListening(_prefix);
        await using var stop = ct.Register(listener.Stop).ConfigureAwait(false);
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception ex) when (ct.IsCancellationRequested && (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException))
                {
                    return;
                }
                catch (HttpListenerException ex) when (listener.IsListening && ++failures < MaxAcceptFailures)
                {
                    // One client's connection, not the listener: a caller must not be able to stop the host.
                    LogAcceptFailed(ex);
                    await Task.Delay(s_acceptPause, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                if (!_slots.Wait(0, CancellationToken.None))
                {
                    Answer(context, HttpStatusCode.ServiceUnavailable);
                    continue;
                }

                _ = HandleAsync(context, onUpdate, ct);
            }
        }
        finally
        {
            listener.Abort();
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Fault barrier for one request: the listener answers the next.")]
    private async Task HandleAsync(HttpListenerContext context, Action<Update> onUpdate, CancellationToken ct)
    {
        Update? update = null;
        var status = HttpStatusCode.InternalServerError;
        try
        {
            (status, update) = await ReceiveAsync(context.Request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
        {
            status = HttpStatusCode.ServiceUnavailable;
        }
        catch (Exception ex)
        {
            LogRequestFailed(ex);
        }
        finally
        {
            Answer(context, status);
            _slots.Release();
        }

        // Handed over once Telegram has its answer: a crew takes minutes, and Telegram sends the update again when it waits.
        if (update is not null)
            onUpdate(update);
    }

    /// <summary>One request, from the door to the update. Nothing of the body is read before the secret was accepted.</summary>
    internal async Task<(HttpStatusCode Status, Update? Update)> ReceiveAsync(HttpListenerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Url?.AbsolutePath ?? string.Empty;
        if (!string.Equals(path, _path, StringComparison.Ordinal) && !string.Equals(path + "/", _path, StringComparison.Ordinal))
            return (HttpStatusCode.NotFound, null);
        if (request.HttpMethod != HttpMethod.Post.Method)
            return (HttpStatusCode.MethodNotAllowed, null);
        if (!IsSecret(request.Headers[SecretHeader]))
        {
            if (MayLogRefusal())
                LogSecretRefused();
            return (HttpStatusCode.Forbidden, null);
        }

        var body = await ReadBodyAsync(request.InputStream, request.ContentLength64, ct).ConfigureAwait(false);
        if (body is null)
            return (HttpStatusCode.RequestEntityTooLarge, null);
        return Parse(body) is { } update ? (HttpStatusCode.OK, update) : (HttpStatusCode.BadRequest, null);
    }

    private bool MayLogRefusal()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _refusalLoggedAt);
        return now - last >= s_refusalLogInterval && Interlocked.CompareExchange(ref _refusalLoggedAt, now, last) == last;
    }

    /// <summary>Whether the header holds the secret, compared in constant time.</summary>
    internal bool IsSecret(string? header) =>
        header is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header), _secret);

    /// <summary>The update of a body, or null when it is none.</summary>
    internal static Update? Parse(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize<Update>(body, JsonBotAPI.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(Stream input, long announced, CancellationToken ct)
    {
        if (announced > MaxBodyBytes)
            return null;

        using var deadline = new CancellationTokenSource(s_bodyDeadline);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(chunk, either.Token).AsTask().WaitAsync(either.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
                return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return buffer.ToArray();
    }

    [SuppressMessage("Design", "CA1031", Justification = "The client is gone: there is nobody to answer.")]
    private static void Answer(HttpListenerContext context, HttpStatusCode status)
    {
        try
        {
            context.Response.StatusCode = (int)status;
            if (status != HttpStatusCode.OK)
                context.Response.KeepAlive = false;
            context.Response.ContentLength64 = 0;
            context.Response.Close();
        }
        catch (Exception)
        {
            try
            {
                context.Response.Abort();
            }
            catch (Exception)
            {
                // Aborting a connection already gone is the last thing there is to try.
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _listener?.Abort();
        _slots.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Telegram webhook listening on {Prefix}")]
    private partial void LogListening(string prefix);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A Telegram webhook connection failed")]
    private partial void LogAcceptFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a request to the Telegram webhook: it does not carry the secret (said once a minute at most)")]
    private partial void LogSecretRefused();

    [LoggerMessage(Level = LogLevel.Warning, Message = "A request to the Telegram webhook failed")]
    private partial void LogRequestFailed(Exception ex);
}
