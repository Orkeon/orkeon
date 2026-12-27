using System.Globalization;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Orkeon.Host.Gateway;

/// <summary>
/// Which conversation a Telegram message belongs to (#554). A private chat is one; in a forum, each topic is one; a
/// group without topics is one, or, with <see cref="TelegramGroupConversations.ReplyChain"/>, holds one per chain of
/// replies.
/// <para>
/// A chain is remembered message by message, the bot's and the people's, in memory and up to a bound: a reply to a
/// message the host no longer knows (it restarted, or the chain is old) opens a new conversation, which is what a person
/// replying to an old message means anyway.
/// </para>
/// </summary>
internal sealed class TelegramConversations
{
    /// <summary>The messages remembered at most; the oldest are forgotten first.</summary>
    internal const int Capacity = 20_000;

    private readonly TelegramGroupConversations _groups;
    private readonly Lock _lock = new();
    private readonly Dictionary<(long Chat, int Message), string> _chains = [];
    private readonly Queue<(long Chat, int Message)> _order = new();

    /// <summary>Maps conversations for groups without topics as <paramref name="groups"/> says.</summary>
    public TelegramConversations(TelegramGroupConversations groups) => _groups = groups;

    /// <summary>Whether a chat is a group, where the bot answers the message it was asked in.</summary>
    public static bool IsGroup(Chat chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return chat.Type is ChatType.Group or ChatType.Supergroup;
    }

    /// <summary>The place of <paramref name="message"/>: its chat, and its topic when it was posted in one.</summary>
    public static TelegramPlace PlaceOf(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new TelegramPlace(message.Chat.Id, message.IsTopicMessage ? message.MessageThreadId : null);
    }

    /// <summary>The conversation of a message a person sent, opened when it is the first of its chain.</summary>
    public string Of(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Fixed(message) is { } known)
            return known;

        lock (_lock)
        {
            var conversation = Chained(message)
                ?? string.Create(CultureInfo.InvariantCulture, $"{message.Chat.Id}/reply:{message.Id}");
            RememberLocked(message.Chat.Id, message.Id, conversation);
            return conversation;
        }
    }

    /// <summary>
    /// The conversation a command or a button press acts on: that of the message it is, or answers. Null in a reply
    /// chain group when it is no reply within a chain: there it opens none.
    /// </summary>
    public string? Find(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Fixed(message) is { } known)
            return known;

        lock (_lock)
            return _chains.TryGetValue((message.Chat.Id, message.Id), out var own) ? own : Chained(message);
    }

    /// <summary>Remembers that a message the bot sent belongs to a conversation, so the replies to it stay there.</summary>
    public void Remember(long chat, int message, string conversation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversation);
        if (_groups != TelegramGroupConversations.ReplyChain)
            return;
        lock (_lock)
            RememberLocked(chat, message, conversation);
    }

    /// <summary>The conversation that needs no memory: a private chat, a topic, a whole group.</summary>
    private string? Fixed(Message message)
    {
        var chat = message.Chat.Id.ToString(CultureInfo.InvariantCulture);
        if (!IsGroup(message.Chat))
            return chat;
        if (message.IsTopicMessage && message.MessageThreadId is { } topic)
            return string.Create(CultureInfo.InvariantCulture, $"{chat}/topic:{topic}");
        return _groups == TelegramGroupConversations.Group ? chat : null;
    }

    private string? Chained(Message message) =>
        message.ReplyToMessage is { } answered && _chains.TryGetValue((message.Chat.Id, answered.Id), out var chain) ? chain : null;

    private void RememberLocked(long chat, int message, string conversation)
    {
        if (_chains.TryAdd((chat, message), conversation))
        {
            _order.Enqueue((chat, message));
            while (_order.Count > Capacity)
                _chains.Remove(_order.Dequeue());
        }
    }
}
