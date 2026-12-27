using Orkeon.Tools.Chat.Configuration;
using Orkeon.Tools.Chat.Constants;
using Orkeon.Tools.Chat.Places;
using Orkeon.Tools.Chat.Providers;

namespace Orkeon.Tools.Chat.Accounts;

/// <summary>
/// The gate every tool goes through: it resolves the account, checks that the account grants the
/// right the operation needs, then that the place is one it may use.
/// </summary>
internal sealed class ChatAccess
{
    private readonly IChatAccountRegistry _accounts;
    private readonly ChatSessions _sessions;

    /// <summary>Creates the gate.</summary>
    public ChatAccess(IChatAccountRegistry accounts, ChatSessions sessions)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(sessions);
        _accounts = accounts;
        _sessions = sessions;
    }

    /// <summary>The session of the account named <paramref name="account"/>, checked for one of <paramref name="rights"/>.</summary>
    public ChatSession Authorize(string? account, params ReadOnlySpan<ChatRights> rights)
    {
        var resolved = _accounts.Resolve(account);
        var wanted = rights.ToArray();
        if (wanted.Any(resolved.Grants))
            return _sessions.Get(resolved);

        throw new ChatToolException(
            ChatErrorCode.RightMissing,
            $"Chat account '{resolved.Name}' does not grant the {string.Join(" or ", wanted)} right (it grants: {resolved.Rights}). " +
            $"An operator adds it under {ChatDefaults.SectionName}:Accounts:{resolved.Name}:Rights.");
    }

    /// <summary>Whether the account a call names, or the default one, is a Telegram bot; false when none resolves.</summary>
    public bool IsTelegram(string? account)
    {
        try
        {
            return _accounts.Resolve(account).IsTelegram;
        }
        catch (ChatToolException)
        {
            // Authorize says what is wrong with it.
            return false;
        }
    }

    /// <summary>The place a call writes, in the forms of <paramref name="account"/>'s service; a refusal that shows them when it is not one.</summary>
    public static PlaceReference Place(string? place, ResolvedChatAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return PlaceReference.TryParse(place, out var parsed, account.Provider)
            ? parsed
            : throw new ChatToolException(ChatErrorCode.InvalidRequest, $"`place` is not a place for chat account '{account.Name}': {PlaceReference.SyntaxOf(account.Provider)}");
    }

    /// <summary>Refuses, before any request, what a Telegram bot cannot do: the Bot API serves no history and no search.</summary>
    public static void DemandHistory(ResolvedChatAccount account, string what)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.IsTelegram)
        {
            throw new ChatToolException(
                ChatErrorCode.NotSupportedByAccount,
                $"Chat account '{account.Name}' is a Telegram bot, and the Bot API lets a bot {what} no chat: it receives messages as they come, which orkeon-host's Telegram channel does.");
        }
    }

    /// <summary>Refuses to read transcripts the administrator has not opened, before any request.</summary>
    public static void DemandMeetings(ResolvedChatAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.IsGranted(ChatAdminGrants.Meetings))
            return;
        throw new ChatToolException(
            ChatErrorCode.ConsentMissing,
            $"Reading meeting transcripts needs {ChatScopes.TranscriptRead}, which a tenant administrator grants to the application. Once granted, an operator adds " +
            $"Meetings under {ChatDefaults.SectionName}:Accounts:{account.Name}:Auth:AdminGranted and runs `orkeon chat login {account.Name}` again.");
    }

    /// <summary>Refuses to edit or delete in a channel the administrator has not opened for it, before any request: the author is read first.</summary>
    public static void DemandChannelEdit(ResolvedChatAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!account.IsGranted(ChatAdminGrants.ChannelEdit))
        {
            throw new ChatToolException(
                ChatErrorCode.ConsentMissing,
                $"Editing or deleting in a channel needs {ChatScopes.ChannelMessageReadWrite}, which a tenant administrator grants to the application. Once granted, an operator adds " +
                $"ChannelEdit under {ChatDefaults.SectionName}:Accounts:{account.Name}:Auth:AdminGranted and runs `orkeon chat login {account.Name}` again. Chats need no administrator.");
        }

        DemandChannelMessages(account);
    }

    /// <summary>Refuses to read a channel's messages the administrator has not opened, before any request.</summary>
    public static void DemandChannelMessages(ResolvedChatAccount account) =>
        Demand(account, ChatAdminGrants.ChannelMessages, "Reading the messages of a channel", ChatScopes.ChannelMessageRead);

    /// <summary>Refuses to list a channel's members the administrator has not opened, before any request.</summary>
    public static void DemandChannelMembers(ResolvedChatAccount account) =>
        Demand(account, ChatAdminGrants.ChannelMembers, "Listing the members of a channel", ChatScopes.ChannelMemberRead);

    private static void Demand(ResolvedChatAccount account, ChatAdminGrants grant, string what, string permission)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.IsGranted(grant))
            return;
        throw new ChatToolException(
            ChatErrorCode.ConsentMissing,
            $"{what} needs {permission}, which a tenant administrator grants to the application. Once granted, an operator adds " +
            $"{grant} under {ChatDefaults.SectionName}:Accounts:{account.Name}:Auth:AdminGranted and runs `orkeon chat login {account.Name}` again. Chats need no administrator.");
    }
}
