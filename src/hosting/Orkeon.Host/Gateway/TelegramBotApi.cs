using System.IO.Pipelines;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Orkeon.Host.Gateway;

/// <summary>Where a message goes in Telegram: a chat, and a forum topic of it when there is one.</summary>
/// <param name="ChatId">The chat: a person's private chat, a group, a supergroup.</param>
/// <param name="ThreadId">The forum topic, or null outside one.</param>
internal readonly record struct TelegramPlace(long ChatId, int? ThreadId);

/// <summary>The bot the token belongs to.</summary>
/// <param name="Id">Its user id.</param>
/// <param name="Username">Its <c>@username</c>, without the <c>@</c>.</param>
internal sealed record TelegramBotIdentity(long Id, string Username);

/// <summary>
/// Telegram refused a request, with its code and its own words. Never the address of the request: the token is part of
/// it.
/// </summary>
internal sealed class TelegramApiException : IOException
{
    public TelegramApiException()
    {
    }

    public TelegramApiException(string message)
        : base(message)
    {
    }

    public TelegramApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>A refusal, with Telegram's code and description, and how long to wait on a 429.</summary>
    public TelegramApiException(int code, string description, int? retryAfterSeconds = null)
        : base(FormattableString.Invariant($"Telegram answered {code}: {description}"))
    {
        Code = code;
        Description = description;
        RetryAfter = retryAfterSeconds is > 0 ? TimeSpan.FromSeconds(retryAfterSeconds.Value) : null;
    }

    /// <summary>How long Telegram asks to wait before the next request (a 429); null when it asks nothing.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The code Telegram answered with: 400, 401, 403, 409, 429…</summary>
    public int Code { get; }

    /// <summary>Telegram's own description of the refusal.</summary>
    public string Description { get; } = string.Empty;

    /// <summary>Whether the HTML of a text was refused, which plain text would not be.</summary>
    public bool IsMarkupRefused => Code == 400 && Description.Contains("can't parse entities", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an edit changed nothing, which is no failure.</summary>
    public bool IsNotModified => Code == 400 && Description.Contains("message is not modified", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The part of the Bot API the Telegram channel uses, so a hand-written fake stands for Telegram in the tests. The
/// implementation over <c>Telegram.Bot</c> is <see cref="TelegramBotApi"/>.
/// </summary>
internal interface ITelegramBotApi
{
    /// <summary>Which bot the token is (<c>getMe</c>).</summary>
    Task<TelegramBotIdentity> GetMeAsync(CancellationToken ct);

    /// <summary>Removes a webhook, without dropping the updates waiting (<c>deleteWebhook</c>).</summary>
    Task DeleteWebhookAsync(CancellationToken ct);

    /// <summary>Has Telegram call <paramref name="url"/> with <paramref name="secret"/> (<c>setWebhook</c>).</summary>
    Task SetWebhookAsync(string url, string secret, CancellationToken ct);

    /// <summary>The updates after <paramref name="offset"/>, waiting up to <paramref name="wait"/> for one (<c>getUpdates</c>).</summary>
    Task<IReadOnlyList<Update>> GetUpdatesAsync(int offset, TimeSpan wait, CancellationToken ct);

    /// <summary>The commands a person's client offers (<c>setMyCommands</c>).</summary>
    Task SetCommandsAsync(IReadOnlyList<(string Name, string Description)> commands, CancellationToken ct);

    /// <summary>
    /// Sends a text, in Telegram's HTML or plain, with a stop button carrying <paramref name="stopData"/> when there is
    /// one; the answer is the message's id (<c>sendMessage</c>).
    /// </summary>
    Task<int> SendTextAsync(TelegramPlace place, string text, bool html, int? replyTo, string? stopData, CancellationToken ct);

    /// <summary>Changes the text of a message the bot sent, and its stop button (<c>editMessageText</c>).</summary>
    Task EditTextAsync(long chatId, int messageId, string text, bool html, string? stopData, CancellationToken ct);

    /// <summary>Answers a button press, to the person who pressed it alone (<c>answerCallbackQuery</c>).</summary>
    Task AnswerCallbackAsync(string callbackId, string text, CancellationToken ct);

    /// <summary>Opens a file a person sent (<c>getFile</c>, then its download); the caller disposes the stream.</summary>
    Task<Stream> OpenFileAsync(string fileId, CancellationToken ct);

    /// <summary>Sends a file as a document (<c>sendDocument</c>); the stream is the caller's.</summary>
    Task SendDocumentAsync(TelegramPlace place, Stream content, string name, int? replyTo, CancellationToken ct);
}

/// <summary>
/// <see cref="ITelegramBotApi"/> over <c>Telegram.Bot</c>. Every failure leaves as a <see cref="TelegramApiException"/>
/// or an <see cref="IOException"/> of its own words: an exception of the transport may hold the address, and the address
/// holds the token.
/// </summary>
internal sealed class TelegramBotApi : ITelegramBotApi
{
    /// <summary>What the bot asks Telegram for: messages and button presses, nothing else.</summary>
    internal static readonly UpdateType[] Updates = [UpdateType.Message, UpdateType.CallbackQuery];

    /// <summary>How the data of a stop button opens; the id of the message that started its run follows.</summary>
    internal const string StopPrefix = "stop:";

    /// <summary>How long a download may send nothing before it is given up.</summary>
    internal static readonly TimeSpan DownloadIdle = TimeSpan.FromSeconds(30);

    private static readonly LinkPreviewOptions s_noPreview = new() { IsDisabled = true };

    private readonly TelegramBotClient _client;

    /// <summary>Builds the client over the token, the server and a transport the caller owns.</summary>
    public TelegramBotApi(string token, string apiBaseUrl, HttpClient http)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentNullException.ThrowIfNull(http);
        var server = string.Equals(apiBaseUrl.TrimEnd('/'), TelegramChannelOptions.DefaultApiBaseUrl, StringComparison.OrdinalIgnoreCase)
            ? null
            : apiBaseUrl.TrimEnd('/');

        // A 429 is waited out by the library, as long as Telegram asks up to five minutes, three times at most.
        _client = new TelegramBotClient(new TelegramBotClientOptions(token, server) { RetryThreshold = 300, RetryCount = 3 }, http);
    }

    /// <inheritdoc />
    public Task<TelegramBotIdentity> GetMeAsync(CancellationToken ct) => CallAsync(async () =>
    {
        var me = await _client.GetMe(ct).ConfigureAwait(false);
        return new TelegramBotIdentity(me.Id, me.Username ?? string.Empty);
    });

    /// <inheritdoc />
    public Task DeleteWebhookAsync(CancellationToken ct) =>
        CallAsync(() => _client.DeleteWebhook(dropPendingUpdates: false, ct));

    /// <inheritdoc />
    public Task SetWebhookAsync(string url, string secret, CancellationToken ct) =>
        CallAsync(() => _client.SetWebhook(url, allowedUpdates: Updates, dropPendingUpdates: false, secretToken: secret, cancellationToken: ct));

    /// <inheritdoc />
    public Task<IReadOnlyList<Update>> GetUpdatesAsync(int offset, TimeSpan wait, CancellationToken ct) => CallAsync<IReadOnlyList<Update>>(async () =>
        await _client.GetUpdates(offset, limit: 100, timeout: (int)wait.TotalSeconds, allowedUpdates: Updates, ct).ConfigureAwait(false));

    /// <inheritdoc />
    public Task SetCommandsAsync(IReadOnlyList<(string Name, string Description)> commands, CancellationToken ct) =>
        CallAsync(() => _client.SetMyCommands(commands.Select(c => new BotCommand { Command = c.Name, Description = c.Description }), cancellationToken: ct));

    /// <inheritdoc />
    public Task<int> SendTextAsync(TelegramPlace place, string text, bool html, int? replyTo, string? stopData, CancellationToken ct) => CallAsync(async () =>
    {
        var sent = await _client.SendMessage(
            place.ChatId,
            text,
            parseMode: html ? ParseMode.Html : ParseMode.None,
            replyParameters: ReplyTo(replyTo),
            replyMarkup: StopButton(stopData),
            linkPreviewOptions: s_noPreview,
            messageThreadId: place.ThreadId,
            cancellationToken: ct).ConfigureAwait(false);
        return sent.Id;
    });

    /// <inheritdoc />
    public Task EditTextAsync(long chatId, int messageId, string text, bool html, string? stopData, CancellationToken ct) =>
        CallAsync(() => _client.EditMessageText(
            chatId,
            messageId,
            text,
            parseMode: html ? ParseMode.Html : ParseMode.None,
            replyMarkup: StopButton(stopData),
            linkPreviewOptions: s_noPreview,
            cancellationToken: ct));

    /// <inheritdoc />
    public Task AnswerCallbackAsync(string callbackId, string text, CancellationToken ct) =>
        CallAsync(() => _client.AnswerCallbackQuery(callbackId, text, cancellationToken: ct));

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The stream returned owns the source, and disposes it.")]
    public async Task<Stream> OpenFileAsync(string fileId, CancellationToken ct)
    {
        var file = await CallAsync(() => _client.GetFile(fileId, ct)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(file.FilePath))
            throw new AttachmentRefusedException("Telegram did not say where the file is");

        // The library writes the file into a stream; the reader takes it from the other end of a pipe, as it comes. The
        // download stops when the reader is disposed, and a download that sends nothing for a while is given up.
        var pipe = new Pipe();
        var download = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await CallAsync(() => _client.DownloadFile(file.FilePath, pipe.Writer.AsStream(leaveOpen: true), download.Token)).ConfigureAwait(false);
                    await pipe.Writer.CompleteAsync().ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The failure goes to the reader, which owns the stream.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    await pipe.Writer.CompleteAsync(ex).ConfigureAwait(false);
                }
            },
            CancellationToken.None);
        return new DownloadStream(pipe.Reader.AsStream(), download, DownloadIdle);
    }

    /// <summary>The reading end of a download: given up when it sends nothing for a while, stopped when disposed.</summary>
    private sealed class DownloadStream(Stream content, CancellationTokenSource download, TimeSpan idle) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(idle);
            try
            {
                return await content.ReadAsync(buffer, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Telegram stopped sending the file.");
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                download.Cancel();
                download.Dispose();
                content.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <inheritdoc />
    public Task SendDocumentAsync(TelegramPlace place, Stream content, string name, int? replyTo, CancellationToken ct) =>
        CallAsync(() => _client.SendDocument(
            place.ChatId,
            InputFile.FromStream(content, name),
            replyParameters: ReplyTo(replyTo),
            messageThreadId: place.ThreadId,
            disableContentTypeDetection: true,
            cancellationToken: ct));

    private static ReplyParameters? ReplyTo(int? messageId) =>
        messageId is { } id ? new ReplyParameters { MessageId = id, AllowSendingWithoutReply = true } : null;

    private static InlineKeyboardMarkup? StopButton(string? data) =>
        data is null ? null : new(InlineKeyboardButton.WithCallbackData("Stop", data));

    private static async Task CallAsync(Func<Task> call) =>
        await CallAsync(async () =>
        {
            await call().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ApiRequestException ex)
        {
            throw new TelegramApiException(ex.ErrorCode, ex.Message, ex.Parameters?.RetryAfter);
        }
        catch (RequestException ex)
        {
            // Not the exception itself: its message, or the one it wraps, may hold the address, and so the token.
            throw new IOException(ex.InnerException is HttpRequestException http
                ? $"Telegram could not be reached ({http.HttpRequestError})."
                : "Telegram could not be reached.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Telegram could not be reached ({ex.HttpRequestError}).");
        }
    }
}
