using System.Globalization;
using Orkeon.Constants.Configuration;

namespace Orkeon.Host.Gateway;

/// <summary>How the Telegram channel receives its updates.</summary>
internal enum TelegramReceiveMode
{
    /// <summary>The channel asks Telegram (<c>getUpdates</c>): no public address, works behind NAT.</summary>
    LongPolling,

    /// <summary>Telegram calls the channel's own listener, through a reverse proxy that terminates TLS.</summary>
    Webhook,
}

/// <summary>What a conversation is in a Telegram group without topics.</summary>
internal enum TelegramGroupConversations
{
    /// <summary>The whole group is one conversation.</summary>
    Group,

    /// <summary>
    /// A message that is not a reply within a conversation already open opens one; the replies to its messages, the bot's
    /// and the people's, stay in it.
    /// </summary>
    ReplyChain,
}

/// <summary>The webhook mode of the Telegram channel.</summary>
internal sealed record TelegramWebhookOptions
{
    /// <summary>The listener's prefix: scheme, host, port, a path and a closing slash.</summary>
    public string Prefix { get; init; } = "http://127.0.0.1:8088/telegram/";

    /// <summary>
    /// The address Telegram calls, given to <c>setWebhook</c>: HTTPS, on port 443, 80, 88 or 8443, the reverse proxy that
    /// forwards to <see cref="Prefix"/>.
    /// </summary>
    public string? PublicUrl { get; init; }

    /// <summary>
    /// Name of the environment variable holding the secret Telegram sends back in the
    /// <c>X-Telegram-Bot-Api-Secret-Token</c> header of each update; a request without it is refused.
    /// </summary>
    public string SecretEnvironmentVariable { get; init; } = EnvironmentVariableNames.TelegramWebhookSecret;

    /// <summary>Reads the secret from the environment, or null when the variable is unset.</summary>
    public string? ReadSecret() =>
        Environment.GetEnvironmentVariable(SecretEnvironmentVariable) is { Length: > 0 } secret ? secret : null;
}

/// <summary>
/// The Telegram channel's configuration (#554).
/// <para>
/// **The token is named, never written.** <see cref="TokenEnvironmentVariable"/> holds the *name* of an environment
/// variable, as the Discord channel's token does: a bot token reads every message sent to the bot.
/// </para>
/// </summary>
internal sealed record TelegramChannelOptions
{
    /// <summary>Configuration section this binds to.</summary>
    public const string SectionName = "Orkeon:Host:Telegram";

    /// <summary>The Bot API Telegram serves.</summary>
    public const string DefaultApiBaseUrl = "https://api.telegram.org";

    /// <summary>The ports Telegram calls a webhook on.</summary>
    internal static readonly int[] WebhookPorts = [443, 80, 88, 8443];

    /// <summary>Whether the channel is switched on. Off unless a deployment says otherwise.</summary>
    public bool Enabled { get; init; }

    /// <summary>Name of the environment variable holding the bot token BotFather gave.</summary>
    public string TokenEnvironmentVariable { get; init; } = EnvironmentVariableNames.TelegramToken;

    /// <summary>
    /// Telegram numeric user ids allowed to talk to the bot, never <c>@usernames</c>, which change hands. **Empty denies
    /// everyone**, and an enabled channel refuses the start. In a group the sender is checked, not the group.
    /// </summary>
    public IReadOnlyList<string> AllowedUserIds { get; init; } = [];

    /// <summary>How updates arrive: <see cref="TelegramReceiveMode.LongPolling"/> unless the deployment says otherwise.</summary>
    public TelegramReceiveMode Mode { get; init; } = TelegramReceiveMode.LongPolling;

    /// <summary>The webhook mode's listener and public address; read only in that mode.</summary>
    public TelegramWebhookOptions Webhook { get; init; } = new();

    /// <summary>
    /// The Bot API server: Telegram's, or one the operator hosts (<c>tdlib/telegram-bot-api</c>, without its
    /// <c>--local</c> mode). Plain http is taken on the loopback only: the token is part of every address.
    /// </summary>
    public string ApiBaseUrl { get; init; } = DefaultApiBaseUrl;

    /// <summary>
    /// How long progress updates are spaced out. Progress edits one message, and a bot may send 20 messages a minute in a
    /// group.
    /// </summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Which crew each chat reaches: a numeric chat id (negative for a group) mapped to a hosted crew's name. Every other
    /// chat reaches <see cref="DefaultCrew"/>.
    /// </summary>
    public Dictionary<string, string> Routes { get; init; } = [];

    /// <summary>
    /// The crew a chat without a route reaches. Unset, it is the first crew declared under <c>Orkeon:Host:Crews</c>; set,
    /// it must name one of them.
    /// </summary>
    public string? DefaultCrew { get; init; }

    /// <summary>What a conversation is in a group without topics: the whole group unless the deployment says otherwise.</summary>
    public TelegramGroupConversations GroupConversations { get; init; } = TelegramGroupConversations.Group;

    /// <summary>Reads the token from the environment, or null when the variable is unset.</summary>
    public string? ReadToken() =>
        Environment.GetEnvironmentVariable(TokenEnvironmentVariable) is { Length: > 0 } token ? token : null;

    /// <summary>Whether <paramref name="id"/> is a Telegram chat id: an integer, negative for a group or a channel.</summary>
    internal static bool IsChatId(string? id) =>
        long.TryParse(id, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) && value != 0
        && string.Equals(value.ToString(CultureInfo.InvariantCulture), id, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="id"/> is a Telegram user id: a positive integer.</summary>
    internal static bool IsUserId(string? id) =>
        IsChatId(id) && id![0] != '-';

    /// <summary>Refuses what cannot work, each refusal a sentence naming the key to fix.</summary>
    /// <exception cref="HostConfigurationException">The configuration is refused.</exception>
    public void Validate()
    {
        if (AllowedUserIds.Count == 0)
            throw new HostConfigurationException(
                "The Telegram channel is enabled but Telegram:AllowedUserIds is empty — it would answer nobody.");

        if (AllowedUserIds.FirstOrDefault(id => !IsUserId(id)) is { } badId)
            throw new HostConfigurationException(
                $"Telegram:AllowedUserIds contains '{badId}', which is not a Telegram user id (a positive number). "
                + "An @username is not taken: it can change hands.");

        if (ReadToken() is null)
            throw new HostConfigurationException(
                $"The Telegram channel is enabled but the environment variable '{TokenEnvironmentVariable}' is empty or unset.");

        if (ProgressInterval <= TimeSpan.Zero)
            throw new HostConfigurationException($"Telegram:ProgressInterval must be positive; got {ProgressInterval}.");

        if (!Enum.IsDefined(Mode))
            throw new HostConfigurationException($"Telegram:Mode is '{Mode}': write LongPolling or Webhook.");

        if (!Enum.IsDefined(GroupConversations))
            throw new HostConfigurationException($"Telegram:GroupConversations is '{GroupConversations}': write Group or ReplyChain.");

        ValidateApiBaseUrl();
        if (Mode == TelegramReceiveMode.Webhook)
            ValidateWebhook();
    }

    private void ValidateApiBaseUrl()
    {
        if (!Uri.TryCreate(ApiBaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw new HostConfigurationException(
                $"Telegram:ApiBaseUrl is '{ApiBaseUrl}': write the address of a Bot API server, scheme, host and port without a "
                + $"path, such as '{DefaultApiBaseUrl}'.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            throw new HostConfigurationException(
                $"Telegram:ApiBaseUrl is '{ApiBaseUrl}': plain http is taken on the loopback only, since the bot token is part "
                + "of every request. Put the Bot API server behind a reverse proxy that terminates TLS.");
    }

    private void ValidateWebhook()
    {
        var prefix = Webhook.Prefix ?? string.Empty;
        if (!prefix.EndsWith('/')
            || !Uri.TryCreate(prefix, UriKind.Absolute, out var listen)
            || (listen.Scheme != Uri.UriSchemeHttp && listen.Scheme != Uri.UriSchemeHttps)
            || listen.Query.Length > 0
            || listen.Fragment.Length > 0
            || listen.UserInfo.Length > 0)
        {
            throw new HostConfigurationException(
                $"Telegram:Webhook:Prefix is '{prefix}': write a listener prefix such as 'http://127.0.0.1:8088/telegram/' "
                + "(http, a host, a port, a path, a closing slash).");
        }

        if (listen.Scheme == Uri.UriSchemeHttps && !OperatingSystem.IsWindows())
            throw new HostConfigurationException(
                $"Telegram:Webhook:Prefix is '{prefix}': the listener serves https on Windows only. "
                + "Listen on http behind a reverse proxy that terminates TLS.");

        if (!Uri.TryCreate(Webhook.PublicUrl, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || url.UserInfo.Length > 0
            || url.Fragment.Length > 0
            || !WebhookPorts.Contains(url.Port))
        {
            throw new HostConfigurationException(
                $"Telegram:Webhook:PublicUrl is '{Webhook.PublicUrl}': write the https address Telegram calls, such as "
                + "'https://bot.example.org/telegram'. Telegram calls ports 443, 80, 88 and 8443 only.");
        }

        if (Webhook.ReadSecret() is not { } secret)
            throw new HostConfigurationException(
                $"The Telegram channel receives by webhook but the environment variable '{Webhook.SecretEnvironmentVariable}' "
                + "is empty or unset.");

        if (secret.Length > 256 || !secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new HostConfigurationException(
                $"The environment variable '{Webhook.SecretEnvironmentVariable}' holds a secret Telegram does not take: "
                + "1 to 256 letters, digits, '_' or '-'.");
    }
}
