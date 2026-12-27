using System.Collections.Concurrent;
using System.Globalization;
using Orkeon.Tools.Chat.Auth;
using Orkeon.Tools.Chat.Configuration;
using Orkeon.Tools.Chat.Places;
using global::Telegram.Bot;
using global::Telegram.Bot.Exceptions;
using global::Telegram.Bot.Types;
using global::Telegram.Bot.Types.Enums;
using TgChatMember = global::Telegram.Bot.Types.ChatMember;

namespace Orkeon.Tools.Chat.Providers.Telegram;

/// <summary>
/// A Telegram bot, through the Bot API: it posts, rewrites, deletes and reacts, describes a chat and lists a group's
/// administrators. A bot reads no history and searches nothing, and it never asks for updates: those belong to
/// orkeon-host's Telegram channel, which may run the same bot. The token is read for each call; no message, log
/// line or exception of this class carries it, nor what the transport says of a failure, whose address holds it.
/// </summary>
internal sealed class TelegramChatProvider : IChatProvider
{
    /// <summary>The most characters Telegram shows in one message.</summary>
    public const int MaxMessageChars = 4096;

    /// <summary>How long after sending a bot may still delete its message.</summary>
    public static readonly TimeSpan DeleteWindow = TimeSpan.FromHours(48);

    private const int MaxRemembered = 10_000;
    private const string MayHaveBeenPosted = " The message may have been posted all the same: look at the chat before sending it again.";

    private static readonly LinkPreviewOptions NoPreview = new() { IsDisabled = true };

    private readonly Func<HttpClient> _http;
    private readonly ResolvedChatAccount _account;
    private readonly ChatCredentialProvider _credentials;
    private readonly TimeProvider _time;

    // What this process sent, by chat and message: the only messages a bot that reads nothing can tell are its own.
    // A message id is the chat's, whatever its topic: the topic it was sent in is kept, so that a place allowed as one
    // topic reaches none of the others.
    private readonly ConcurrentDictionary<(long Chat, int Message), (DateTimeOffset At, int? Topic)> _sent = new();
    private ChatPerson? _self;

    /// <summary>Creates the provider of <paramref name="account"/>.</summary>
    public TelegramChatProvider(Func<HttpClient> http, ResolvedChatAccount account, ChatCredentialProvider credentials, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(time);
        _http = http;
        _account = account;
        _credentials = credentials;
        _time = time;
    }

    /// <summary>
    /// What stands between the account and each chat <paramref name="places"/> name, one sentence each: a chat the bot
    /// is not in, or that Telegram does not know. Nothing is posted.
    /// </summary>
    public static async Task<IReadOnlyList<string>> UnreachableAsync(IChatProvider provider, IReadOnlyList<PlaceReference> places, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(places);
        var problems = new List<string>();
        foreach (var place in places.Where(place => place.Form is PlaceForm.Chat or PlaceForm.User))
        {
            try
            {
                _ = await provider.GetChatAsync(place.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (ChatToolException ex) when (ex.Code is not (ChatErrorCode.InvalidConfiguration or ChatErrorCode.Throttled))
            {
                problems.Add($"'{place.Text}' cannot be reached: {ex.Message}");
            }
        }

        return problems;
    }

    /// <inheritdoc />
    public async Task<ChatPerson> GetSelfAsync(CancellationToken cancellationToken)
    {
        if (_self is { } known)
            return known;
        var me = await CallAsync(client => client.GetMe(cancellationToken), "be identified").ConfigureAwait(false);
        var self = new ChatPerson(Id(me.Id), me.Username is { Length: > 0 } username ? $"@{username}" : me.FirstName, UserPrincipalName: null, Mail: null);
        _self = self;
        return self;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatTeam>> ListTeamsAsync(CancellationToken cancellationToken) => throw NotSupported("has chats and no teams");

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatChannel>> ListChannelsAsync(string teamId, CancellationToken cancellationToken) => throw NotSupported("has chats and no teams");

    /// <summary>
    /// The chats the account's places name, each described by Telegram: a bot cannot list the chats it is in. A forum
    /// topic is listed as its own place; <c>*</c> names none.
    /// </summary>
    public async Task<ChatPage<ChatConversation>> ListChatsAsync(int top, string? page, CancellationToken cancellationToken)
    {
        var named = _account.ReadPlaces.Concat(_account.SendPlaces)
            .Where(place => place.Form is PlaceForm.Chat or PlaceForm.User)
            .Select(place => place.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var chats = new List<ChatConversation>();
        foreach (var id in named)
        {
            try
            {
                chats.Add(await GetChatAsync(id, cancellationToken).ConfigureAwait(false));
            }
            catch (ChatToolException ex) when (ex.Code is ChatErrorCode.NotFound or ChatErrorCode.PlaceNotAllowed or ChatErrorCode.InvalidRequest)
            {
                // Still a place of the account: `orkeon chat check` tells what Telegram says of it.
                chats.Add(new ChatConversation(id, "unreachable", null, []));
            }
        }

        return new ChatPage<ChatConversation>(chats, null);
    }

    /// <inheritdoc />
    public async Task<ChatConversation> GetChatAsync(string chatId, CancellationToken cancellationToken)
    {
        var (chat, topic) = Place(chatId);
        var info = await CallAsync(client => client.GetChat(chat, cancellationToken), "describe a chat").ConfigureAwait(false);
        var name = info.Title ?? string.Join(' ', new[] { info.FirstName, info.LastName }.Where(part => !string.IsNullOrEmpty(part)));
        if (topic is { } thread)
            name = string.Create(CultureInfo.InvariantCulture, $"{name} (topic {thread})");
        var kind = topic is null ? KindOf(info.Type) : "topic";
        return new ChatConversation(chatId, kind, name.Length == 0 ? null : name, []);
    }

    /// <summary>
    /// A group's administrators, or the person of a private chat: Telegram lists no other member to a bot. A
    /// member's <c>@username</c> stands for an address.
    /// </summary>
    public async Task<IReadOnlyList<ChatMember>> ListMembersAsync(ChatTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (chat, _) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        if (chat > 0)
        {
            var person = await CallAsync(client => client.GetChat(chat, cancellationToken), "describe a chat").ConfigureAwait(false);
            return [new ChatMember(Id(person.Id), NameOf(person.FirstName, person.LastName), Handle(person.Username), [])];
        }

        var admins = await CallAsync(client => client.GetChatAdministrators(chat, cancellationToken: cancellationToken), "list a group's administrators").ConfigureAwait(false);
        return admins.Select(Member).ToList();
    }

    /// <inheritdoc />
    public Task<ChatPerson?> GetPersonAsync(string userId, CancellationToken cancellationToken) => throw NotSupported("has no directory to look a person up in");

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatPerson>> FindByAddressAsync(string address, CancellationToken cancellationToken) => throw NotSupported("has no directory to look a person up in");

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatPerson>> FindByNameAsync(string name, int top, CancellationToken cancellationToken) => throw NotSupported("has no directory to look a person up in");

    /// <inheritdoc />
    public Task<string?> FindDirectChatAsync(string userId, CancellationToken cancellationToken) => throw NotSupported("names a private chat by its user's id: write user:<id>");

    /// <inheritdoc />
    public Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken) => throw NotSupported("cannot write first: a user starts the private chat");

    /// <inheritdoc />
    public Task<ChatPage<ChatMessage>> ReadAsync(ChatTarget target, ChatReadQuery query, CancellationToken cancellationToken) => throw NotSupported("reads no history");

    /// <inheritdoc />
    public async Task<ChatSent> SendAsync(ChatTarget target, ChatOutgoing message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(message);
        var (chat, topic) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        var text = TelegramHtml.FromHtml(message.Html);
        int? replyTo = message.ReplyTo is { } reply ? MessageId(reply) : null;
        if (replyTo is { } answered)
            RequireInTopic(chat, topic, answered, "reply to");
        var sent = await CallAsync(
            client => client.SendMessage(
                chat,
                text,
                parseMode: ParseMode.Html,
                replyParameters: replyTo is { } id ? new ReplyParameters { MessageId = id, AllowSendingWithoutReply = false } : null,
                linkPreviewOptions: NoPreview,
                messageThreadId: topic,
                cancellationToken: cancellationToken),
            "post",
            write: true).ConfigureAwait(false);
        // The 48 hours of a deletion are counted on this host's clock, which the next call reads too.
        Remember(chat, sent.Id, _time.GetUtcNow(), topic);
        return new ChatSent(sent.Id.ToString(CultureInfo.InvariantCulture), new DateTimeOffset(DateTime.SpecifyKind(sent.Date, DateTimeKind.Utc)));
    }

    /// <summary>
    /// A message this process sent, as its own: a bot reads no message, so it tells its own by having sent them. Any
    /// other is refused, a deleted one too.
    /// </summary>
    public async Task<ChatMessage> GetMessageAsync(ChatTarget target, string? thread, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (chat, topic) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        if (!_sent.TryGetValue((chat, MessageId(messageId)), out var sent) || (topic is not null && sent.Topic != topic))
        {
            throw new ChatToolException(
                ChatErrorCode.NotFound,
                $"Message '{messageId}' is not one chat account '{_account.Name}' sent in '{target.Place}' since this process started: a Telegram bot reads no message, so it changes only those it posted. Nothing was changed.");
        }

        var self = await GetSelfAsync(cancellationToken).ConfigureAwait(false);
        return new ChatMessage { Id = messageId, Author = new ChatAuthor(self.Id, self.Name, IsApplication: false, IsExternal: false), Created = sent.At };
    }

    /// <inheritdoc />
    public Task<ChatSearchPage> SearchAsync(ChatSearchQuery query, CancellationToken cancellationToken) => throw NotSupported("searches nothing");

    /// <inheritdoc />
    public async Task EditAsync(ChatTarget target, string? thread, string messageId, ChatOutgoing message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(message);
        var (chat, _) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        var text = TelegramHtml.FromHtml(message.Html);
        var id = MessageId(messageId);
        await CallAsync(
            client => client.EditMessageText(chat, id, text, parseMode: ParseMode.Html, linkPreviewOptions: NoPreview, cancellationToken: cancellationToken),
            "rewrite a message",
            write: true).ConfigureAwait(false);
    }

    /// <summary>Deletes a message for good: Telegram keeps nothing to recover. A bot deletes its own within 48 hours.</summary>
    public async Task DeleteAsync(ChatTarget target, string? thread, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (chat, _) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        var id = MessageId(messageId);
        if (_sent.TryGetValue((chat, id), out var sent) && _time.GetUtcNow() - sent.At >= DeleteWindow)
        {
            throw new ChatToolException(
                ChatErrorCode.NotSupportedByAccount,
                $"Message '{messageId}' was sent more than 48 hours ago, and Telegram lets a bot delete its messages within 48 hours alone. Nothing was changed.");
        }

        await CallAsync(
            async client =>
            {
                await client.DeleteMessage(chat, id, cancellationToken).ConfigureAwait(false);
                return true;
            },
            "delete a message",
            write: true).ConfigureAwait(false);
        _sent.TryRemove((chat, id), out _);
    }

    /// <summary>
    /// An emoji as Telegram's set writes it: without the variation selectors U+FE0E and U+FE0F, which a model or a
    /// keyboard adds ("❤️" is U+2764 U+FE0F, Telegram's heart is U+2764 alone) and Telegram's list never carries.
    /// </summary>
    internal static string TelegramEmoji(string emoji) =>
        emoji.Contains('\uFE0F', StringComparison.Ordinal) || emoji.Contains('\uFE0E', StringComparison.Ordinal)
            ? emoji.Replace("\uFE0F", string.Empty, StringComparison.Ordinal).Replace("\uFE0E", string.Empty, StringComparison.Ordinal)
            : emoji;

    /// <summary>Sets the bot's one reaction on a message, or takes it off. Telegram takes the emoji of its own set alone.</summary>
    public async Task ReactAsync(ChatTarget target, string messageId, string reaction, bool remove, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (chat, topic) = Place(target.ChatId ?? throw NotSupported("has chats and no channels"));
        var id = MessageId(messageId);
        RequireInTopic(chat, topic, id, "react to");
        ReactionType[] reactions = remove ? [] : [new ReactionTypeEmoji { Emoji = TelegramEmoji(reaction) }];
        await CallAsync(
            async client =>
            {
                await client.SetMessageReaction(chat, id, reactions, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            },
            "react to a message",
            write: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ChatMeetingLink?> GetMeetingLinkAsync(string chatId, CancellationToken cancellationToken) => throw NotSupported("has no meetings");

    /// <inheritdoc />
    public Task<ChatMeeting?> FindMeetingAsync(string joinLink, string? organizer, CancellationToken cancellationToken) => throw NotSupported("has no meetings");

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatTranscript>> ListTranscriptsAsync(ChatMeeting meeting, CancellationToken cancellationToken) => throw NotSupported("has no meetings");

    /// <inheritdoc />
    public Task<ChatTranscriptText> ReadTranscriptAsync(ChatMeeting meeting, string transcriptId, CancellationToken cancellationToken) => throw NotSupported("has no meetings");

    private void Remember(long chat, int message, DateTimeOffset at, int? topic)
    {
        _sent[(chat, message)] = (at, topic);
        if (_sent.Count <= MaxRemembered)
            return;
        // The oldest go first: they are the nearest to the end of the 48 hours of a deletion. A snapshot, since other
        // posts add to the record meanwhile.
        var snapshot = _sent.ToArray();
        foreach (var old in snapshot.OrderBy(entry => entry.Value.At).Take(snapshot.Length - MaxRemembered).Select(entry => entry.Key))
            _sent.TryRemove(old, out _);
    }

    /// <summary>
    /// Refuses a message of another topic than the place's: a message id is the group's, and Telegram does not check
    /// that it belongs to the topic. In a topic, a bot that reads nothing knows the messages it sent there alone.
    /// </summary>
    private void RequireInTopic(long chat, int? topic, int message, string what)
    {
        if (topic is null || (_sent.TryGetValue((chat, message), out var sent) && sent.Topic == topic))
            return;
        throw new ChatToolException(
            ChatErrorCode.NotSupportedByAccount,
            string.Create(CultureInfo.InvariantCulture, $"Message '{message}' is not one chat account '{_account.Name}' sent in topic {topic}: a message id is the whole group's, and a bot that reads nothing cannot tell which topic another message is in. In a topic, it may {what} its own messages alone. Nothing was changed."));
    }

    private ChatToolException NotSupported(string what) => new(
        ChatErrorCode.NotSupportedByAccount,
        $"Chat account '{_account.Name}' is a Telegram bot, which {what}.");

    private static (long Chat, int? Topic) Place(string chatId) =>
        ChatIds.TelegramPlace(chatId) ?? throw new ChatToolException(ChatErrorCode.InvalidRequest, $"'{chatId}' is not a Telegram chat: {PlaceReference.TelegramSyntax}");

    private static int MessageId(string messageId) =>
        int.TryParse(messageId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new ChatToolException(ChatErrorCode.InvalidRequest, $"'{messageId}' is not the id of a Telegram message.");

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string NameOf(string? first, string? last) =>
        string.Join(' ', new[] { first, last }.Where(part => !string.IsNullOrEmpty(part)));

    private static string? Handle(string? username) => username is { Length: > 0 } ? $"@{username}" : null;

    private static ChatMember Member(TgChatMember member)
    {
        var roles = member.Status switch
        {
            ChatMemberStatus.Creator => new[] { "owner" },
            ChatMemberStatus.Administrator => ["administrator"],
            _ => [],
        };
        return new ChatMember(
            Id(member.User.Id),
            NameOf(member.User.FirstName, member.User.LastName),
            Handle(member.User.Username),
            member.User.IsBot ? [.. roles, "bot"] : roles);
    }

    private static string KindOf(ChatType type) => type switch
    {
        ChatType.Private => "private",
        ChatType.Group => "group",
        ChatType.Supergroup => "supergroup",
        ChatType.Channel => "channel",
        _ => "chat",
    };

    /// <summary>
    /// Runs a call of the Bot API, its failures told in the family's terms. A write whose answer did not come may have
    /// been done: it is never sent again here, and the message says so.
    /// </summary>
    private async Task<T> CallAsync<T>(Func<ITelegramBotClient, Task<T>> call, string what, bool write = false)
    {
        var client = new TelegramBotClient(
            new TelegramBotClientOptions(_credentials.BotToken(_account)) { RetryThreshold = 0, RetryCount = 0 },
            _http());
        try
        {
            return await call(client).ConfigureAwait(false);
        }
        catch (ApiRequestException ex)
        {
            throw Describe(ex, what, write);
        }
        catch (RequestException ex)
        {
            // Not the exception's message: it, or the one it wraps, may quote the address, and so the token.
            var error = ex.InnerException is HttpRequestException http ? $" ({http.HttpRequestError})" : string.Empty;
            throw new ChatToolException(ChatErrorCode.ServerError, $"Telegram could not be reached{error}.{(write ? MayHaveBeenPosted : string.Empty)}");
        }
        catch (HttpRequestException ex)
        {
            throw new ChatToolException(ChatErrorCode.ServerError, $"Telegram could not be reached ({ex.HttpRequestError}).{(write ? MayHaveBeenPosted : string.Empty)}");
        }
    }

    private ChatToolException Describe(ApiRequestException ex, string what, bool write)
    {
        // Telegram's description names what it refused, never the token.
        var said = string.Create(CultureInfo.InvariantCulture, $"Telegram refused to {what} (HTTP {ex.ErrorCode}: {ex.Message})");
        return ex.ErrorCode switch
        {
            401 or 404 => new ChatToolException(
                ChatErrorCode.InvalidConfiguration,
                $"Telegram refused the bot token of chat account '{_account.Name}': an operator checks the environment variable {_account.BotTokenEnvVar}, or asks BotFather for the token again."),
            429 => new ChatToolException(
                ChatErrorCode.Throttled,
                ex.Parameters?.RetryAfter is int seconds and > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{said}. Retry in {seconds} s. Nothing was changed.")
                    : $"{said}. Nothing was changed."),
            403 => new ChatToolException(
                ChatErrorCode.PlaceNotAllowed,
                $"{said}: the bot is not in that chat, was blocked, or may not write there. A user starts a private chat with a bot; a group adds it. Nothing was changed."),
            400 when ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) => new ChatToolException(ChatErrorCode.NotFound, $"{said}. Nothing was changed."),
            400 => new ChatToolException(ChatErrorCode.InvalidRequest, $"{said}. Nothing was changed."),
            _ => new ChatToolException(ChatErrorCode.ServerError, $"{said}.{(write ? MayHaveBeenPosted : string.Empty)}"),
        };
    }
}
