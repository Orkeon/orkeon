using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types;

namespace Orkeon.Host.Gateway;

/// <summary>
/// The Telegram adapter (#554): a bot, the third channel of <c>orkeon-host</c>.
/// <para>
/// It receives by long polling (<c>getUpdates</c>, no public address) or by webhook (its own listener, behind a reverse
/// proxy that terminates TLS). A private chat is a conversation, a forum topic is one, and a group without topics is one
/// or holds one per chain of replies (<see cref="TelegramConversations"/>). As on the other channels, authorization,
/// routing and the acknowledgement live in the gateway: this class translates.
/// </para>
/// <para>
/// In a group, a message from someone the allow list does not name is answered only when it is addressed to the bot (a
/// command, a reply to the bot, a mention): with privacy mode off the bot reads every message of the group, and a refusal
/// under each of them would be noise.
/// </para>
/// </summary>
internal sealed partial class TelegramChannel : IChatChannel, IAsyncDisposable, IDisposable
{
    /// <summary>How long one <c>getUpdates</c> waits for an update.</summary>
    internal static readonly TimeSpan PollWait = TimeSpan.FromSeconds(50);

    /// <summary>The longest pause after a failed poll.</summary>
    internal static readonly TimeSpan MaxPollPause = TimeSpan.FromMinutes(1);

    /// <summary>How long the first file of an album waits for the others.</summary>
    internal static readonly TimeSpan AlbumWait = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan s_teardown = TimeSpan.FromSeconds(5);

    private readonly TelegramChannelOptions _options;
    private readonly ILogger<TelegramChannel> _logger;
    private readonly TimeProvider _time;
    private readonly bool _fileCommands;
    private readonly HashSet<string> _allowed;
    private readonly HttpClient? _http;
    private readonly TelegramConversations _conversations;
    private readonly TelegramResponder _replies;
    private readonly ConcurrentDictionary<long, Task> _work = new();
    private readonly ConcurrentDictionary<(long Chat, string Group), List<Message>> _albums = new();
    private readonly Func<string, ITelegramBotApi> _createApi;
    private TelegramWebhookListener? _webhook;
    private ITelegramBotApi? _api;
    private TelegramBotIdentity? _me;
    private long _sequence;

    /// <summary>Builds the channel over its configuration.</summary>
    /// <param name="options">The configuration, validated by the caller.</param>
    /// <param name="logger">Where the channel logs.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="api">Builds the Bot API over the token; a fake in the tests, <see cref="TelegramBotApi"/> otherwise.</param>
    /// <param name="fileCommands">Whether the host keeps the conversations' files.</param>
    /// <param name="spacing">How long the messages of one chat are spaced out; one second unless a test says.</param>
    public TelegramChannel(
        IOptions<TelegramChannelOptions> options,
        ILogger<TelegramChannel> logger,
        TimeProvider? timeProvider = null,
        Func<string, ITelegramBotApi>? api = null,
        bool fileCommands = false,
        TimeSpan? spacing = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = timeProvider ?? TimeProvider.System;
        _fileCommands = fileCommands;
        _allowed = new HashSet<string>(_options.AllowedUserIds, StringComparer.Ordinal);
        if (api is null)
        {
            _http = NewHttpClient();
            var http = _http;
            api = token => new TelegramBotApi(token, _options.ApiBaseUrl, http);
        }

        _createApi = api;
        _conversations = new TelegramConversations(_options.GroupConversations);
        _replies = new TelegramResponder(Api, _conversations, _time, logger, spacing);
        Responder = new ThrottledResponder(_replies, _options.ProgressInterval, _time);
    }

    /// <summary>
    /// The client of the Bot API. No redirect, and no diagnostic activity: the token is part of every address, and a
    /// span of the request would carry it to the traces (<c>url.full</c>). The timeout holds a long poll and a 50 MB upload.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "The HttpClient owns its handler; the caller disposes the client.")]
    internal static HttpClient NewHttpClient() => new(DiscordAttachmentSource.NewHandler()) { Timeout = TimeSpan.FromMinutes(10) };

    /// <inheritdoc />
    public string Name => "telegram";

    /// <inheritdoc />
    public IChatResponder Responder { get; }

    /// <inheritdoc />
    public event Func<CommandInvocation, Task<CommandReply>>? CommandInvoked;

    /// <summary>The commands the channel registers: what a person's client offers when they type <c>/</c>.</summary>
    internal static IReadOnlyList<(string Name, string Description)> Commands(bool files) =>
    [
        (ChatCommands.Status, "What this conversation is running, and since when."),
        (ChatCommands.Stop, "Stops this conversation's run."),
        .. files
            ? new[]
            {
                (ChatCommands.Files, "The files of this conversation, and the folders its crew opens."),
                (ChatCommands.Get, "Sends you a file: /get /outbox/report.csv"),
                (ChatCommands.Put, "Leaves the file sent with it in a folder of the crew: /put folder"),
            }
            : [],
    ];

    /// <summary>In webhook mode, takes the port, so that a port already held refuses the start of the host.</summary>
    /// <exception cref="HostConfigurationException">The prefix could not be bound.</exception>
    public void Bind()
    {
        if (_options.Mode != TelegramReceiveMode.Webhook || _webhook is not null)
            return;
        var secret = _options.Webhook.ReadSecret()
            ?? throw new HostConfigurationException(
                $"The Telegram channel receives by webhook but the environment variable '{_options.Webhook.SecretEnvironmentVariable}' is empty or unset.");
        _webhook = new TelegramWebhookListener(_options.Webhook.Prefix, secret, _logger);
        _webhook.Bind();
    }

    /// <inheritdoc />
    public async Task RunAsync(Func<InboundMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        var token = _options.ReadToken()
            ?? throw new HostConfigurationException(
                $"The Telegram channel is enabled but the environment variable '{_options.TokenEnvironmentVariable}' is empty or unset.");
        _api = _createApi(token);

        try
        {
            _me = await _api.GetMeAsync(ct).ConfigureAwait(false);
        }
        catch (TelegramApiException ex) when (ex.Code is 401 or 404)
        {
            throw new HostConfigurationException(
                $"Telegram refused the bot token of '{_options.TokenEnvironmentVariable}' ({ex.Code}): BotFather gives it, and revokes it.");
        }

        LogConnected(_me.Username);
        await RegisterCommandsAsync(ct).ConfigureAwait(false);

        try
        {
            if (_options.Mode == TelegramReceiveMode.Webhook)
            {
                Bind();
                var secret = _options.Webhook.ReadSecret()!;
                await _api.SetWebhookAsync(_options.Webhook.PublicUrl!, secret, ct).ConfigureAwait(false);
                await _webhook!.ListenAsync(update => Track(() => HandleAsync(update, onMessage, ct)), ct).ConfigureAwait(false);
            }
            else
            {
                // getUpdates answers 409 while a webhook is set: a deployment that left webhook mode starts cleanly.
                await _api.DeleteWebhookAsync(ct).ConfigureAwait(false);
                await PollAsync(_api, onMessage, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected: this is how the host stops us.
        }
        finally
        {
            // A moment for the answers being sent; a run that ignores its cancellation does not hold the stop.
            await Task.WhenAny(Task.WhenAll(_work.Values), Task.Delay(s_teardown, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    /// <summary>Completes once the updates handed over so far are handled: what a test waits for before it counts.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_work.Values);

    private ITelegramBotApi Api() => _api ?? throw new InvalidOperationException("The Telegram channel is not running.");

    private async Task PollAsync(ITelegramBotApi api, Func<InboundMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var offset = 0;
        var pause = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            IReadOnlyList<Update> updates;
            try
            {
                updates = await api.GetUpdatesAsync(offset, PollWait, ct).ConfigureAwait(false);
                pause = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (TelegramApiException ex) when (ex.Code is 401 or 404)
            {
                throw new HostConfigurationException(
                    $"Telegram refused the bot token of '{_options.TokenEnvironmentVariable}' ({ex.Code}): BotFather gives it, and revokes it.");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // 409 is another process polling with the same token, or a webhook set since: said, and tried again.
                if (ex is TelegramApiException { RetryAfter: { } asked } && asked > pause)
                    pause = asked;
                LogPollFailed(ex, pause);
                await Task.Delay(pause, _time, ct).ConfigureAwait(false);
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, MaxPollPause.Ticks));
                continue;
            }

            foreach (var update in updates)
            {
                offset = Math.Max(offset, update.Id + 1);
                Track(() => HandleAsync(update, onMessage, ct));
            }
        }
    }

    /// <summary>One update: a message or a press of the stop button; anything else is not asked for, and ignored.</summary>
    internal Task HandleAsync(Update update, Func<InboundMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Message is { } message)
            return OnMessageAsync(message, onMessage, ct);
        if (update.CallbackQuery is { } query)
            return OnButtonAsync(query, ct);
        return Task.CompletedTask;
    }

    private async Task OnMessageAsync(Message message, Func<InboundMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        if (message.From is not { IsBot: false } sender || _me is not { } me)
            return;

        var text = message.Text ?? message.Caption ?? string.Empty;
        var files = FilesOf(message);

        // Files sent together arrive one update each: the first waits for the others, which join it, and the album is one
        // message, as the person sent it.
        if (message.MediaGroupId is { } group)
        {
            if (await AlbumOfAsync(message, group, ct).ConfigureAwait(false) is not { } album)
                return;
            text = album.Select(m => m.Caption).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? string.Empty;
            files = [.. album.SelectMany(FilesOf)];
        }

        // A sticker, a join, a pinned message: nothing to work on, and nothing to say.
        if (text.Length == 0 && files.Count == 0)
            return;

        var typed = CommandOf(text, me.Username);
        if (typed is { ForAnotherBot: true })
            return;

        var senderId = sender.Id.ToString(CultureInfo.InvariantCulture);
        var inGroup = TelegramConversations.IsGroup(message.Chat);

        // In a group, a stranger is answered only when they address the bot: a command that names it, a reply to it, a
        // mention. A bare /stop may be meant for another bot of the group.
        if (inGroup && !_allowed.Contains(senderId) && !(typed is { NamesTheBot: true } || IsAddressed(message, text, me)))
            return;

        var source = new TelegramAttachmentSource(Api, files.ToDictionary(f => f.Attachment.Id, f => f.FileId, StringComparer.Ordinal));
        var room = message.Chat.Id.ToString(CultureInfo.InvariantCulture);
        if (typed is { Name: { } command })
        {
            await RunCommandAsync(message, command, typed.Argument, senderId, room, files, source, ct).ConfigureAwait(false);
            return;
        }

        await onMessage(Inbound(message, _conversations.Of(message), senderId, room, WithoutMention(text, me.Username), files, source), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The messages of an album, to the first of them once the others had <see cref="AlbumWait"/> to arrive; null to the
    /// others, which joined it.
    /// </summary>
    private async Task<IReadOnlyList<Message>?> AlbumOfAsync(Message message, string group, CancellationToken ct)
    {
        var key = (message.Chat.Id, group);
        var album = new List<Message> { message };
        var held = _albums.GetOrAdd(key, album);
        if (!ReferenceEquals(held, album))
        {
            lock (held)
                held.Add(message);
            return null;
        }

        await Task.Delay(AlbumWait, _time, ct).ConfigureAwait(false);
        _albums.TryRemove(key, out _);
        lock (album)
            return [.. album.OrderBy(m => m.Id)];
    }

    private TelegramInboundMessage Inbound(
        Message message, string conversation, string senderId, string room, string text, IReadOnlyList<TelegramFile> files, IAttachmentSource source) => new()
    {
        Channel = Name,
        ConversationId = conversation,
        RoomId = room,
        SenderId = senderId,
        Text = text,
        ReceivedAt = _time.GetUtcNow(),
        Attachments = [.. files.Select(f => f.Attachment)],
        AttachmentSource = source,
        Place = TelegramConversations.PlaceOf(message),
        MessageId = message.Id,
        InGroup = TelegramConversations.IsGroup(message.Chat),
    };

    /// <summary>
    /// A command, answered in the chat: Telegram has no message for one person alone. Its files go with the answer, as on
    /// Teams.
    /// </summary>
    private async Task RunCommandAsync(
        Message message, string command, string argument, string senderId, string room, IReadOnlyList<TelegramFile> files, IAttachmentSource source, CancellationToken ct)
    {
        var conversation = _conversations.Find(message);
        var inbound = Inbound(message, conversation ?? room, senderId, room, string.Empty, files, source) with { AnswersJoin = conversation is not null };
        if (conversation is null)
        {
            await _replies.CompleteAsync(
                inbound,
                "In this group a conversation is a chain of replies: send the command as a reply to a message of it.",
                ct).ConfigureAwait(false);
            return;
        }

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        if (argument.Length > 0 && ArgumentOf(command) is { } name)
            arguments[name] = argument;
        var reply = await AskAsync(new CommandInvocation(command, conversation, senderId)
        {
            RoomId = room,
            Arguments = arguments,
            Attachments = inbound.Attachments,
            AttachmentSource = source,
        }).ConfigureAwait(false);

        var text = reply.Text;
        if (reply.Files.Count > 0)
        {
            var refused = (await _replies.SendFilesAsync(inbound, reply.Files, ct).ConfigureAwait(false))
                .Where(r => r.Outcome != FileSendOutcome.Sent)
                .ToList();
            if (refused.Count > 0)
                text += "\n" + FileNotices.NotSent(refused);
        }

        await _replies.CompleteAsync(inbound, text, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The stop button: <c>/stop</c> with a different finger, same invocation, same authorization. It stops the run it was
    /// posted for, and nothing else: a button left behind (an edit that failed, a restart) answers that its run has ended.
    /// </summary>
    private async Task OnButtonAsync(CallbackQuery query, CancellationToken ct)
    {
        var conversation = query.Message is { } pressed
            && StopTriggerOf(query.Data) is { } trigger
            && _replies.IsRunning(pressed.Chat.Id, trigger)
                ? _conversations.Find(pressed)
                : null;
        var answer = conversation is null
            ? "This run has ended."
            : (await AskAsync(new CommandInvocation(
                ChatCommands.Stop, conversation, query.From.Id.ToString(CultureInfo.InvariantCulture))
            {
                RoomId = query.Message!.Chat.Id.ToString(CultureInfo.InvariantCulture),
            }).ConfigureAwait(false)).Text;

        try
        {
            // Shown to the person who pressed it alone, and 200 characters at most.
            await Api().AnswerCallbackAsync(query.Id, FileNotices.Inline(answer, 200), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException)
        {
            LogButtonNotAnswered(ex);
        }
    }

    /// <summary>The message that started the run a stop button belongs to, or null when the data is no stop button's.</summary>
    internal static int? StopTriggerOf(string? data) =>
        data is not null
        && data.StartsWith(TelegramBotApi.StopPrefix, StringComparison.Ordinal)
        && int.TryParse(data.AsSpan(TelegramBotApi.StopPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var trigger)
            ? trigger
            : null;

    private async Task<CommandReply> AskAsync(CommandInvocation invocation)
    {
        var answering = CommandInvoked?.Invoke(invocation);
        return answering is null ? new CommandReply("The host is not listening to commands.") : await answering.ConfigureAwait(false);
    }

    /// <summary>A command typed, and its argument: the rest of the text as it was typed.</summary>
    /// <param name="Name">The command, or null for a command addressed to another bot.</param>
    /// <param name="Argument">What follows it.</param>
    /// <param name="ForAnotherBot">Whether it names another bot (<c>/stop@other_bot</c>): not this one's to answer.</param>
    /// <param name="NamesTheBot">Whether it names this bot (<c>/stop@orkeon_bot</c>).</param>
    internal sealed record TypedCommand(string? Name, string Argument, bool ForAnotherBot, bool NamesTheBot = false);

    /// <summary>
    /// The command a text opens with, null when it opens with none this channel offers: an unknown <c>/word</c> is a
    /// prompt like any other. <c>/start</c>, which a client sends when a person opens the bot, and <c>/help</c> answer as
    /// <c>/status</c> does.
    /// </summary>
    internal static TypedCommand? CommandOf(string text, string botUsername)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.StartsWith('/'))
            return null;
        var end = text.AsSpan().IndexOfAny(" \t\r\n\u00a0");
        var (word, rest) = end < 0 ? (text[1..], string.Empty) : (text[1..end], text[end..].Trim());
        var at = word.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            if (!string.Equals(word[(at + 1)..], botUsername, StringComparison.OrdinalIgnoreCase))
                return new TypedCommand(null, string.Empty, ForAnotherBot: true);
            word = word[..at];
        }

        var named = at >= 0;

        string? name = word.ToUpperInvariant() switch
        {
            "STATUS" or "START" or "HELP" => ChatCommands.Status,
            "STOP" => ChatCommands.Stop,
            "FILES" => ChatCommands.Files,
            "GET" => ChatCommands.Get,
            "PUT" => ChatCommands.Put,
            _ => null,
        };
        return name is null ? null : new TypedCommand(name, rest, ForAnotherBot: false, named);
    }

    private static string? ArgumentOf(string command) => command switch
    {
        ChatCommands.Files or ChatCommands.Put => "folder",
        ChatCommands.Get => "path",
        _ => null,
    };

    /// <summary>Whether a group message is addressed to the bot: a reply to it, or a mention of it.</summary>
    private static bool IsAddressed(Message message, string text, TelegramBotIdentity me) =>
        message.ReplyToMessage?.From?.Id == me.Id || WithoutMention(text, me.Username).Length != text.Length;

    /// <summary>The text without the mention of the bot it opens with.</summary>
    internal static string WithoutMention(string text, string botUsername)
    {
        ArgumentNullException.ThrowIfNull(text);
        var mention = "@" + botUsername;
        return botUsername.Length > 0
            && text.StartsWith(mention, StringComparison.OrdinalIgnoreCase)
            && (text.Length == mention.Length || char.IsWhiteSpace(text[mention.Length]))
            ? text[mention.Length..].TrimStart()
            : text;
    }

    /// <summary>A file of a message: what the gateway is told, and the Telegram id it is read by.</summary>
    internal sealed record TelegramFile(InboundAttachment Attachment, string FileId);

    /// <summary>The files of a message: its document, or its photo at the largest size Telegram made of it.</summary>
    internal static IReadOnlyList<TelegramFile> FilesOf(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Document is { } document)
        {
            return
            [
                new TelegramFile(
                    new InboundAttachment
                    {
                        Id = document.FileUniqueId,
                        Name = string.IsNullOrWhiteSpace(document.FileName) ? "document" : document.FileName,
                        ContentType = document.MimeType,
                        Size = document.FileSize,
                    },
                    document.FileId),
            ];
        }

        if (message.Photo is { Length: > 0 } sizes)
        {
            var photo = sizes.MaxBy(p => p.FileSize ?? (long)p.Width * p.Height)!;
            return [File(photo.FileId, photo.FileUniqueId, $"photo-{photo.FileUniqueId}.jpg", "image/jpeg", photo.FileSize)];
        }

        // Sounds and videos are files like any other: the crew decides what it can do with them.
        if (message.Audio is { } audio)
            return [File(audio.FileId, audio.FileUniqueId, audio.FileName ?? $"audio-{audio.FileUniqueId}.mp3", audio.MimeType, audio.FileSize)];
        if (message.Voice is { } voice)
            return [File(voice.FileId, voice.FileUniqueId, $"voice-{voice.FileUniqueId}.ogg", voice.MimeType ?? "audio/ogg", voice.FileSize)];
        if (message.Video is { } video)
            return [File(video.FileId, video.FileUniqueId, video.FileName ?? $"video-{video.FileUniqueId}.mp4", video.MimeType, video.FileSize)];
        if (message.VideoNote is { } note)
            return [File(note.FileId, note.FileUniqueId, $"video-note-{note.FileUniqueId}.mp4", "video/mp4", note.FileSize)];
        if (message.Animation is { } animation)
            return [File(animation.FileId, animation.FileUniqueId, animation.FileName ?? $"animation-{animation.FileUniqueId}.mp4", animation.MimeType, animation.FileSize)];
        return [];
    }

    private static TelegramFile File(string fileId, string uniqueId, string name, string? type, long? size) => new(
        new InboundAttachment { Id = uniqueId, Name = string.IsNullOrWhiteSpace(name) ? "file" : name, ContentType = type, Size = size },
        fileId);

    private async Task RegisterCommandsAsync(CancellationToken ct)
    {
        try
        {
            await Api().SetCommandsAsync(Commands(_fileCommands), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException)
        {
            // The commands still work typed; a client only offers them less.
            LogCommandRegistrationFailed(ex);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Fault barrier for detached handlers: an exception here has no caller left to reach, so it is logged instead of lost.")]
    private void Track(Func<Task> work)
    {
        var id = Interlocked.Increment(ref _sequence);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _work[id] = done.Task;
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The host is stopping.
            }
            catch (Exception ex)
            {
                LogHandlerFailed(ex);
            }
            finally
            {
                _work.TryRemove(id, out _);
                done.SetResult();
            }
        });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _webhook?.Dispose();
        _http?.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Telegram channel connected as @{Username}")]
    private partial void LogConnected(string username);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram did not answer the poll; trying again in {Pause}")]
    private partial void LogPollFailed(Exception ex, TimeSpan pause);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Telegram stop button could not be answered")]
    private partial void LogButtonNotAnswered(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Telegram commands could not be registered; they still work typed")]
    private partial void LogCommandRegistrationFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "A Telegram handler failed; the message it served gets no reply")]
    private partial void LogHandlerFailed(Exception ex);
}
