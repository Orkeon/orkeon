using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Orkeon.Host.Gateway;

/// <summary>A message from Telegram, with where to answer it.</summary>
internal sealed record TelegramInboundMessage : InboundMessage
{
    /// <summary>Its chat, and its topic when it was posted in one.</summary>
    public required TelegramPlace Place { get; init; }

    /// <summary>Its id in its chat.</summary>
    public required int MessageId { get; init; }

    /// <summary>Whether it was sent in a group, where the answers reply to it so people see what they answer.</summary>
    public bool InGroup { get; init; }

    /// <summary>
    /// Whether the answers join its conversation, so the replies to them stay there (a reply chain). False for an answer
    /// that belongs to no conversation.
    /// </summary>
    public bool AnswersJoin { get; init; } = true;
}

/// <summary>
/// Spaces the messages of one chat out: Telegram takes about one a second in a chat, and a 429 beyond it. A slot is
/// taken under a lock and waited for outside it, so the messages of a chat leave in the order they asked.
/// </summary>
internal sealed class TelegramPacing(TimeProvider time, TimeSpan spacing)
{
    private const int SweepAbove = 1024;
    private readonly Lock _lock = new();
    private readonly Dictionary<long, DateTimeOffset> _next = [];

    /// <summary>Waits for the chat's next slot.</summary>
    public Task WaitAsync(long chat, CancellationToken ct)
    {
        DateTimeOffset slot;
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_next.Count > SweepAbove)
            {
                foreach (var idle in _next.Where(n => n.Value < now).Select(n => n.Key).ToList())
                    _next.Remove(idle);
            }

            slot = _next.TryGetValue(chat, out var next) && next > now ? next : now;
            _next[chat] = slot + spacing;
        }

        return slot > now ? Task.Delay(slot - now, time, ct) : Task.CompletedTask;
    }
}

/// <summary>
/// Sends the gateway's replies to Telegram (#554). The acknowledgement carries the stop button and is the message
/// progress edits, where Discord posts one message per update; the final answer is a new message, so the person is
/// notified, and the button leaves the acknowledgement then.
/// </summary>
internal sealed partial class TelegramResponder : IChatResponder
{
    /// <summary>The largest file a bot sends: 50 MB.</summary>
    public const long MaxUploadBytes = 50L * 1000 * 1000;

    /// <summary>How long an answer is before the gateway cuts it: four messages.</summary>
    private const int AnswerLimit = 4 * TelegramMarkdown.MessageLimit;

    /// <summary>How much of a progress line the acknowledgement shows.</summary>
    private const int ProgressLimit = 3000;

    private readonly Func<ITelegramBotApi> _api;
    private readonly TelegramConversations _conversations;
    private readonly TelegramPacing _pacing;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<(long Chat, int Message), Acknowledgement> _acks = new();

    /// <summary>How long the messages of one chat are spaced out by default.</summary>
    internal static readonly TimeSpan DefaultSpacing = TimeSpan.FromSeconds(1);

    /// <summary>Builds the responder over the API, which exists once the channel runs.</summary>
    /// <param name="api">The Bot API.</param>
    /// <param name="conversations">Where the messages sent are remembered.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">Where failures are said.</param>
    /// <param name="spacing">How long the messages of one chat are spaced out; <see cref="DefaultSpacing"/> unless a test says.</param>
    public TelegramResponder(Func<ITelegramBotApi> api, TelegramConversations conversations, TimeProvider time, ILogger logger, TimeSpan? spacing = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        _pacing = new TelegramPacing(time ?? throw new ArgumentNullException(nameof(time)), spacing ?? DefaultSpacing);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public int MaxTextLength => AnswerLimit;

    /// <inheritdoc />
    public bool TakesFileCommands => true;

    /// <inheritdoc />
    public async Task AcknowledgeAsync(InboundMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not TelegramInboundMessage telegram)
            return;

        var stop = StopData(telegram.MessageId);
        if (await SendAsync(telegram, TelegramMarkdown.ToMessages(text)[0], stop).ConfigureAwait(false) is { } id)
            _acks[(telegram.Place.ChatId, telegram.MessageId)] = new Acknowledgement(id, text, stop);
    }

    /// <summary>The data of the stop button of the run <paramref name="trigger"/> started: what a press is checked against.</summary>
    internal static string StopData(int trigger) =>
        TelegramBotApi.StopPrefix + trigger.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the run the message <paramref name="trigger"/> of <paramref name="chat"/> started still runs here.</summary>
    public bool IsRunning(long chat, int trigger) => _acks.ContainsKey((chat, trigger));

    /// <inheritdoc />
    public async Task ProgressAsync(InboundMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not TelegramInboundMessage telegram)
            return;

        // Progress belongs to a run's acknowledgement. Without one (a message refused while a run goes on, whose reply
        // carries the run's last line) it would be a message of its own, notifying everyone for a line of progress.
        if (!_acks.TryGetValue((telegram.Place.ChatId, telegram.MessageId), out var ack))
            return;

        // A progress line coalesced already: one that finds the acknowledgement being edited is dropped, not queued.
        if (!ack.Gate.Wait(0, CancellationToken.None))
            return;
        try
        {
            if (ack.Closed)
                return;
            var shown = $"{ack.Text}\n\n{FileNotices.Inline(text, ProgressLimit)}";
            await EditAsync(telegram.Place.ChatId, ack.MessageId, shown, ack.StopData).ConfigureAwait(false);
            ack.Shown = shown;
        }
        finally
        {
            ack.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CompleteAsync(InboundMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not TelegramInboundMessage telegram)
            return;

        if (_acks.TryRemove((telegram.Place.ChatId, telegram.MessageId), out var ack))
        {
            ack.Closed = true;
            await ack.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // The button leaves the acknowledgement: nothing runs any more.
                await EditAsync(telegram.Place.ChatId, ack.MessageId, ack.Shown, stopData: null).ConfigureAwait(false);
            }
            finally
            {
                ack.Gate.Release();
            }
        }

        // A message not sent leaves the rest unsent: they would read as the whole answer.
        foreach (var html in TelegramMarkdown.ToMessages(text))
        {
            if (await SendAsync(telegram, html, stopData: null).ConfigureAwait(false) is null)
                return;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FileSendResult>> SendFilesAsync(InboundMessage message, IReadOnlyList<OutboundFile> files, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(files);
        if (message is not TelegramInboundMessage telegram)
            return await FileSendResult.NoneSent(files).ConfigureAwait(false);

        var results = new List<FileSendResult>(files.Count);
        foreach (var file in files)
            results.Add(await SendFileAsync(telegram, file, ct).ConfigureAwait(false));
        return results;
    }

    private async Task<FileSendResult> SendFileAsync(TelegramInboundMessage message, OutboundFile file, CancellationToken ct)
    {
        if (file.Size > MaxUploadBytes)
        {
            return new FileSendResult(file.Name, FileSendOutcome.TooLarge, string.Create(
                CultureInfo.InvariantCulture, $"it is {file.Size} bytes, and Telegram takes {MaxUploadBytes} bytes from a bot"));
        }

        Stream content;
        try
        {
            content = await file.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A file that cannot be opened must not keep the others.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFileNotSent(ex);
            return new FileSendResult(file.Name, FileSendOutcome.Refused, "it is being written, or is gone: try again");
        }

        await using (content.ConfigureAwait(false))
        {
            try
            {
                await _pacing.WaitAsync(message.Place.ChatId, ct).ConfigureAwait(false);
                await _api().SendDocumentAsync(message.Place, content, file.Name, ReplyTo(message), ct).ConfigureAwait(false);
                return new FileSendResult(file.Name, FileSendOutcome.Sent);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TelegramApiException ex) when (ex.Code == 413)
            {
                return new FileSendResult(file.Name, FileSendOutcome.TooLarge, "Telegram did not take a file this large");
            }
#pragma warning disable CA1031 // The channel answers for each file; what it could not send is said, not thrown.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFileNotSent(ex);
                return new FileSendResult(file.Name, FileSendOutcome.Refused, ex is TelegramApiException { Code: 403 }
                    ? "the bot may not send files here"
                    : "Telegram did not take it");
            }
        }
    }

    /// <summary>
    /// Sends one message of HTML and remembers it in its conversation; null when it was not sent. A text Telegram refuses
    /// as HTML is sent again as the plain text it shows. The stop of the host does not cut it: an answer being sent is
    /// sent, in the time the host gives its channels, and the transport stops it beyond.
    /// </summary>
    private async Task<int?> SendAsync(TelegramInboundMessage message, string html, string? stopData)
    {
        var ct = CancellationToken.None;
        try
        {
            await _pacing.WaitAsync(message.Place.ChatId, ct).ConfigureAwait(false);
            int id;
            try
            {
                id = await _api().SendTextAsync(message.Place, html, html: true, ReplyTo(message), stopData, ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex) when (ex.IsMarkupRefused)
            {
                id = await _api()
                    .SendTextAsync(message.Place, TelegramMarkdown.ToPlain(html), html: false, ReplyTo(message), stopData, ct)
                    .ConfigureAwait(false);
            }

            if (message.AnswersJoin)
                _conversations.Remember(message.Place.ChatId, id, message.ConversationId);
            return id;
        }
#pragma warning disable CA1031 // A chat that refuses a reply must not fail the run.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogSendFailed(ex, message.Place.ChatId);
            return null;
        }
    }

    private async Task EditAsync(long chat, int messageId, string text, string? stopData)
    {
        var ct = CancellationToken.None;
        try
        {
            await _pacing.WaitAsync(chat, ct).ConfigureAwait(false);
            var html = TelegramMarkdown.ToMessages(text)[0];
            try
            {
                await _api().EditTextAsync(chat, messageId, html, html: true, stopData, ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex) when (ex.IsMarkupRefused)
            {
                await _api().EditTextAsync(chat, messageId, TelegramMarkdown.ToPlain(html), html: false, stopData, ct).ConfigureAwait(false);
            }
        }
        catch (TelegramApiException ex) when (ex.IsNotModified)
        {
            // The same words again: nothing to change.
        }
#pragma warning disable CA1031 // A progress line that cannot be shown must not fail the run.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogSendFailed(ex, chat);
        }
    }

    private static int? ReplyTo(TelegramInboundMessage message) => message.InGroup ? message.MessageId : null;

    /// <summary>The acknowledgement of a run: the message progress edits.</summary>
    private sealed class Acknowledgement(int messageId, string text, string stopData)
    {
        public string StopData { get; } = stopData;

        public int MessageId { get; } = messageId;

        public string Text { get; } = text;

        public string Shown { get; set; } = text;

        public bool Closed { get; set; }

        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send a Telegram message to chat {ChatId}")]
    private partial void LogSendFailed(Exception ex, long chatId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file could not be sent to Telegram")]
    private partial void LogFileNotSent(Exception ex);
}
