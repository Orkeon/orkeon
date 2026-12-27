using System.Collections.Concurrent;
using Orkeon.Tools.Chat.Auth;
using Orkeon.Tools.Chat.Configuration;
using Orkeon.Tools.Chat.Places;
using Orkeon.Tools.Chat.Providers.Teams;
using Orkeon.Tools.Chat.Providers.TeamsWebhook;
using Orkeon.Tools.Chat.Providers.Telegram;

namespace Orkeon.Tools.Chat.Providers;

/// <summary>An account in use: its provider and its resolved places.</summary>
internal sealed record ChatSession(ResolvedChatAccount Account, IChatProvider Provider, PlaceGate Gate);

/// <summary>Opens each account once and keeps it: the allowed places are resolved at its first use.</summary>
internal sealed class ChatSessions : IDisposable
{
    private readonly Func<ResolvedChatAccount, IChatProvider> _open;
    private readonly ConcurrentDictionary<string, Lazy<ChatSession>> _sessions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the sessions over the providers <paramref name="open"/> returns.</summary>
    public ChatSessions(Func<ResolvedChatAccount, IChatProvider> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        _open = open;
    }

    /// <summary>
    /// Sessions over the provider each account declares. A webhook and a bot carry their secret in the address they
    /// call: they go through <paramref name="webhookHttp"/>, whose requests are not logged.
    /// </summary>
    public static ChatSessions Over(ChatCredentialProvider credentials, Func<HttpClient> http, TimeProvider time, Func<HttpClient>? webhookHttp = null) =>
        new(account => account.Provider switch
        {
            ChatProvider.TeamsWebhook => new TeamsWebhookProvider(webhookHttp ?? http, account, credentials, time),
            ChatProvider.Telegram => new TelegramChatProvider(webhookHttp ?? http, account, credentials, time),
            _ => new TeamsProvider(new GraphClient(http, account, credentials, time)),
        });

    /// <summary>The session of <paramref name="account"/>.</summary>
    public ChatSession Get(ResolvedChatAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return _sessions.GetOrAdd(account.Name, _ => new Lazy<ChatSession>(() =>
        {
            var provider = _open(account);
            return new ChatSession(account, provider, new PlaceGate(account, provider));
        })).Value;
    }

    /// <summary>Forgets the session of an account that signed in or out: another user may be there now.</summary>
    public void Forget(ResolvedChatAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _sessions.TryRemove(account.Name, out _);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var session in _sessions.Values.Where(session => session.IsValueCreated))
            session.Value.Gate.Dispose();
    }
}
