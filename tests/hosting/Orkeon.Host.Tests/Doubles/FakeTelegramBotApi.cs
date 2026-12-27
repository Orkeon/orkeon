using System.Collections.Concurrent;
using System.Threading.Channels;
using Orkeon.Host.Gateway;
using Telegram.Bot.Types;

namespace Orkeon.Host.Tests.Doubles;

/// <summary>
/// Telegram's Bot API, by hand: what the channel sends is recorded, the updates it polls are what a test queues, and a
/// test may make any call fail.
/// </summary>
internal sealed class FakeTelegramBotApi : ITelegramBotApi
{
    /// <summary>One text sent.</summary>
    public sealed record SentText(int Id, TelegramPlace Place, string Text, bool Html, int? ReplyTo, string? StopData);

    /// <summary>One edit.</summary>
    public sealed record EditedText(long ChatId, int MessageId, string Text, bool Html, string? StopData);

    /// <summary>One document sent, with its bytes.</summary>
    public sealed record SentDocument(TelegramPlace Place, string Name, byte[] Content, int? ReplyTo);

    private readonly Channel<Update> _updates = Channel.CreateUnbounded<Update>();
    private int _nextId = 1000;

    public TelegramBotIdentity Me = new(42, "orkeon_bot");

    public ConcurrentQueue<SentText> Texts { get; } = new();

    public ConcurrentQueue<EditedText> Edits { get; } = new();

    public ConcurrentQueue<SentDocument> Documents { get; } = new();

    public ConcurrentQueue<(string Id, string Text)> CallbackAnswers { get; } = new();

    public ConcurrentQueue<int> Offsets { get; } = new();

    public ConcurrentQueue<string> Calls { get; } = new();

    public IReadOnlyList<(string Name, string Description)> Commands = [];

    public (string Url, string Secret)? Webhook;

    /// <summary>The files a person sent, by Telegram file id.</summary>
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>Thrown by <see cref="GetMeAsync"/> when set.</summary>
    public Exception? GetMeFailure;

    /// <summary>Thrown by <see cref="SendTextAsync"/> for the texts it matches, when set.</summary>
    public Func<string, bool, Exception?> SendFailure = (_, _) => null;

    /// <summary>Thrown by <see cref="EditTextAsync"/> for the texts it matches, when set.</summary>
    public Func<string, bool, Exception?> EditFailure = (_, _) => null;

    /// <summary>Thrown by the next polls, one each, before updates are given again.</summary>
    public ConcurrentQueue<Exception> PollFailures { get; } = new();

    /// <summary>Thrown by <see cref="OpenFileAsync"/> when set.</summary>
    public Exception? OpenFailure;

    /// <summary>Queues an update for the next poll.</summary>
    public void Queue(Update update) => _updates.Writer.TryWrite(update);

    public Task<TelegramBotIdentity> GetMeAsync(CancellationToken ct)
    {
        Calls.Enqueue("getMe");
        return GetMeFailure is { } failure ? Task.FromException<TelegramBotIdentity>(failure) : Task.FromResult(Me);
    }

    public Task DeleteWebhookAsync(CancellationToken ct)
    {
        Calls.Enqueue("deleteWebhook");
        return Task.CompletedTask;
    }

    public Task SetWebhookAsync(string url, string secret, CancellationToken ct)
    {
        Calls.Enqueue("setWebhook");
        Webhook = (url, secret);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<Update>> GetUpdatesAsync(int offset, TimeSpan wait, CancellationToken ct)
    {
        Calls.Enqueue("getUpdates");
        Offsets.Enqueue(offset);
        if (PollFailures.TryDequeue(out var failure))
            throw failure;
        var first = await _updates.Reader.ReadAsync(ct);
        var batch = new List<Update> { first };
        while (_updates.Reader.TryRead(out var next))
            batch.Add(next);
        return batch;
    }

    public Task SetCommandsAsync(IReadOnlyList<(string Name, string Description)> commands, CancellationToken ct)
    {
        Calls.Enqueue("setMyCommands");
        Commands = commands;
        return Task.CompletedTask;
    }

    public Task<int> SendTextAsync(TelegramPlace place, string text, bool html, int? replyTo, string? stopData, CancellationToken ct)
    {
        if (SendFailure(text, html) is { } failure)
            return Task.FromException<int>(failure);
        var id = Interlocked.Increment(ref _nextId);
        Texts.Enqueue(new SentText(id, place, text, html, replyTo, stopData));
        return Task.FromResult(id);
    }

    public Task EditTextAsync(long chatId, int messageId, string text, bool html, string? stopData, CancellationToken ct)
    {
        if (EditFailure(text, html) is { } failure)
            return Task.FromException(failure);
        Edits.Enqueue(new EditedText(chatId, messageId, text, html, stopData));
        return Task.CompletedTask;
    }

    public Task AnswerCallbackAsync(string callbackId, string text, CancellationToken ct)
    {
        CallbackAnswers.Enqueue((callbackId, text));
        return Task.CompletedTask;
    }

    public Task<Stream> OpenFileAsync(string fileId, CancellationToken ct)
    {
        if (OpenFailure is { } failure)
            return Task.FromException<Stream>(failure);
        if (!Files.TryGetValue(fileId, out var bytes))
            return Task.FromException<Stream>(new TelegramApiException(400, "Bad Request: invalid file_id"));

        // The caller owns the stream and disposes it.
        Stream stream = new MemoryStream(bytes);
        return Task.FromResult(stream);
    }

    public async Task SendDocumentAsync(TelegramPlace place, Stream content, string name, int? replyTo, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        Documents.Enqueue(new SentDocument(place, name, copy.ToArray(), replyTo));
    }
}
