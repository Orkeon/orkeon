namespace Orkeon.Tools.Chat.Places;

/// <summary>
/// The shapes of the ids a call may carry into a request path. An id comes from a model: it is
/// checked against its shape, then escaped as one path segment.
/// </summary>
internal static class ChatIds
{
    private const int MaxLength = 400;
    private const string ChannelMarker = "@thread.tacv2";

    /// <summary>Whether <paramref name="value"/> is the id of a directory object (a user, a team).</summary>
    public static bool IsDirectoryId(string value) => Guid.TryParseExact(value, "D", out _);

    /// <summary>Whether <paramref name="value"/> has the shape of a chat or channel id (<c>19:...@thread.v2</c>).</summary>
    public static bool IsConversationId(string value) =>
        value.Length is > 0 and <= MaxLength
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '@' or '.' or '_' or '-');

    /// <summary>
    /// The id of a person, a bot or a member as a result shows it: one a service made up of other characters is text
    /// to the model that reads it, and is left out.
    /// </summary>
    public static string? Shown(string? value) => value is not null && IsConversationId(value) ? value : null;

    /// <summary>Whether <paramref name="value"/> is a channel's id rather than its name.</summary>
    public static bool IsChannelId(string value) =>
        IsConversationId(value) && value.StartsWith("19:", StringComparison.Ordinal) && value.Contains("@thread.", StringComparison.Ordinal);

    /// <summary>Whether <paramref name="value"/> is the id of a chat: a channel's, which Graph may serve as a chat, is not.</summary>
    public static bool IsChatId(string value) =>
        IsConversationId(value) && !value.Contains(ChannelMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="value"/> is a message id: the digits of its time, or of its rank in a Telegram chat.</summary>
    public static bool IsMessageId(string value) => value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);

    /// <summary>The separator of a Telegram forum topic in a chat id: <c>-100123/topic:5</c>.</summary>
    public const string TopicSeparator = "/topic:";

    /// <summary>Whether <paramref name="value"/> is a Telegram chat id: a number, negative for a group or a channel, never 0.</summary>
    public static bool IsTelegramChatId(string value) =>
        value.Length is > 0 and <= 20
        && (value[0] == '-' ? value.Length > 1 && value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 : value.All(char.IsAsciiDigit))
        && long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var id)
        && id != 0
        && string.Equals(id.ToString(System.Globalization.CultureInfo.InvariantCulture), value, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="value"/> is a Telegram user id: a positive number.</summary>
    public static bool IsTelegramUserId(string value) => IsTelegramChatId(value) && value[0] != '-';

    /// <summary>
    /// The chat and the forum topic of a Telegram place's id, <c>-100123</c> or <c>-100123/topic:5</c>; null when it
    /// is neither.
    /// </summary>
    public static (long Chat, int? Topic)? TelegramPlace(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var cut = value.IndexOf(TopicSeparator, StringComparison.OrdinalIgnoreCase);
        var chat = cut < 0 ? value : value[..cut];
        if (!IsTelegramChatId(chat))
            return null;
        var id = long.Parse(chat, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
        if (cut < 0)
            return (id, null);
        var topic = value[(cut + TopicSeparator.Length)..];
        // A topic lives in a group (a negative id), and is a positive message id.
        return id < 0
            && topic.Length is > 0 and <= 10
            && topic.All(char.IsAsciiDigit)
            && int.TryParse(topic, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var thread)
            && thread > 0
            && string.Equals(thread.ToString(System.Globalization.CultureInfo.InvariantCulture), topic, StringComparison.Ordinal)
                ? (id, thread)
                : null;
    }
}
