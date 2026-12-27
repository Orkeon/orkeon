using System.Net;
using System.Text.Json.Nodes;
using Orkeon.Tools.Chat.Configuration;
using Orkeon.Tools.Chat.Providers.Telegram;
using Orkeon.Tools.Chat.Tests.Fixtures;

namespace Orkeon.Tools.Chat.Tests.Providers;

/// <summary>A Telegram bot account: its places by ids, what a bot may do, and a token nobody reads.</summary>
public sealed class TelegramChatProviderTests
{
    private const string Api = "https://api.telegram.org/bot" + TestChatAccounts.BotToken + "/";
    private const string Group = "-1001234567890";
    private const string Person = "42";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ChatFixture Create(
        ChatRights rights = ChatRights.Read | ChatRights.Send | ChatRights.Edit | ChatRights.Delete | ChatRights.React,
        string[]? read = null,
        string[]? send = null,
        bool withToken = true,
        int? maxPerHour = null)
    {
        var options = TestChatAccounts.Telegram(rights, read ?? [$"chat:{Group}"], send ?? [$"chat:{Group}", $"user:{Person}"]);
        options.Send.MaxPerHour = maxPerHour;
        var fixture = new ChatFixture(options);
        if (withToken)
            fixture.Variables[TestChatAccounts.BotVariable] = TestChatAccounts.BotToken;
        fixture.Hook.Map(HttpMethod.Post, Api + "getMe", Ok("""{"id":123456789,"is_bot":true,"first_name":"Orkeon","username":"orkeon_bot"}"""));
        return fixture;
    }

    private static FakeHttpResponse Ok(string result) => FakeHttpResponse.Json($$"""{"ok":true,"result":{{result}}}""");

    private static FakeHttpResponse Refused(HttpStatusCode status, string description, int? retryAfter = null) => new(
        status,
        retryAfter is { } seconds
            ? $$$"""{"ok":false,"error_code":{{{(int)status}}},"description":"{{{description}}}","parameters":{"retry_after":{{{seconds}}}}}"""
            : $$"""{"ok":false,"error_code":{{(int)status}},"description":"{{description}}"}""");

    private static FakeHttpResponse Sent(string chat, int id) =>
        Ok($$"""{"message_id":{{id}},"date":1766800000,"chat":{"id":{{chat}},"type":"supergroup"},"text":"x"}""");

    private static JsonNode Body(RecordedRequest request) => JsonNode.Parse(request.Body!)!;

    private static async Task<string> SendAsync(ChatFixture fixture, string place, int id, params (string Key, object? Value)[] more)
    {
        fixture.Hook.Map(HttpMethod.Post, Api + "sendMessage", Sent(place.StartsWith("user:", StringComparison.Ordinal) ? Person : Group, id));
        var result = await fixture.ResultAsync("chat_send", [("place", place), ("text", "**done**"), .. more]);
        // The pacer spaces the posts of one place: the next call finds its turn.
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        return Assert.IsType<string>(result["message_id"]);
    }

    [Fact]
    public async Task ShouldPostTelegramHtml_WhenTheAgentSendsToAnAllowedGroup()
    {
        using var fixture = Create();

        var id = await SendAsync(fixture, $"chat:{Group}", 7, ("reply_to", "3"));

        var body = Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage")));
        Assert.Equal(("7", long.Parse(Group, System.Globalization.CultureInfo.InvariantCulture), "<b>done</b>", "HTML"),
            (id, (long?)body["chat_id"], (string?)body["text"], ((string?)body["parse_mode"])?.ToUpperInvariant()));
        Assert.Equal(3, (int?)body["reply_parameters"]!["message_id"]);
        Assert.True((bool?)body["link_preview_options"]!["is_disabled"]);
        Assert.Null(body["message_thread_id"]);
    }

    [Fact]
    public async Task ShouldPostInTheTopic_WhenThePlaceIsAForumTopicOfAnAllowedGroup()
    {
        using var fixture = Create();

        await SendAsync(fixture, $"chat:{Group}/topic:5", 8);

        Assert.Equal(5, (int?)Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage")))["message_thread_id"]);
    }

    [Fact]
    public async Task ShouldWriteToTheUsersPrivateChat_WhenThePlaceIsAnAllowedUser()
    {
        using var fixture = Create();

        await SendAsync(fixture, $"user:{Person}", 9);

        Assert.Equal(42L, (long?)Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage")))["chat_id"]);
    }

    [Theory]
    [InlineData("chat:-1009999")]
    [InlineData("user:43")]
    [InlineData("team:Platform")]
    public async Task ShouldPostNothing_WhenThePlaceIsNotAllowedOrNotATelegramOne(string place)
    {
        using var fixture = Create();

        var error = await fixture.ErrorAsync("chat_send", ("place", place), ("text", "x"));

        Assert.True(error.Contains("is not a place", StringComparison.Ordinal), error);
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage"));
    }

    [Fact]
    public async Task ShouldMentionNobody_WhenTheAgentAsksABotTo()
    {
        using var fixture = Create();

        var error = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}"), ("text", "x"), ("mentions", ToolResults.Of(Samples.Ada)));

        Assert.Contains("@username", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.Requests);
    }

    [Fact]
    public async Task ShouldRewriteAndThenDelete_WhenTheMessageIsOneThisProcessSent()
    {
        using var fixture = Create();
        var id = await SendAsync(fixture, $"chat:{Group}", 11);
        fixture.Hook.Map(HttpMethod.Post, Api + "editMessageText", Sent(Group, 11));
        fixture.Hook.Map(HttpMethod.Post, Api + "deleteMessage", Ok("true"));

        await fixture.ResultAsync("chat_edit", ("place", $"chat:{Group}"), ("message_id", id), ("text", "_better_"));
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        await fixture.ResultAsync("chat_delete", ("place", $"chat:{Group}"), ("message_id", id));

        var edit = Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "editMessageText")));
        Assert.Equal((11, "<i>better</i>"), ((int?)edit["message_id"], (string?)edit["text"]));
        Assert.Equal(11, (int?)Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "deleteMessage")))["message_id"]);
    }

    [Theory]
    [InlineData("chat_edit")]
    [InlineData("chat_delete")]
    public async Task ShouldChangeNothing_WhenTheMessageWasNotSentByThisProcess(string tool)
    {
        using var fixture = Create();

        var error = await fixture.ErrorAsync(tool, ("place", $"chat:{Group}"), ("message_id", "99"), ("text", "x"));

        Assert.Contains("reads no message", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "editMessageText"));
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "deleteMessage"));
    }

    [Fact]
    public async Task ShouldDeleteNothing_WhenTheMessageIsOlderThanFortyEightHours()
    {
        using var fixture = Create();
        var id = await SendAsync(fixture, $"chat:{Group}", 12);
        fixture.Time.Advance(TelegramChatProvider.DeleteWindow);

        var error = await fixture.ErrorAsync("chat_delete", ("place", $"chat:{Group}"), ("message_id", id));

        Assert.Contains("48 hours", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "deleteMessage"));
    }

    [Theory]
    [InlineData("\u2764\uFE0F", "\u2764")]
    [InlineData("\U0001F937\u200D\u2642\uFE0F", "\U0001F937\u200D\u2642")]
    [InlineData("\u2603\uFE0E", "\u2603")]
    [InlineData("\U0001F44D", "\U0001F44D")]
    public async Task ShouldReactWithTelegramsOwnEmoji_WhenTheAgentWritesAVariationSelector(string written, string sent)
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "setMessageReaction", Ok("true"));

        await fixture.ResultAsync("chat_react", ("place", $"chat:{Group}"), ("message_id", "5"), ("reaction", written));

        var call = Body(Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "setMessageReaction")));
        Assert.Equal(sent, (string?)call["reaction"]![0]!["emoji"]);
    }

    [Fact]
    public async Task ShouldSetThenTakeOffTheReaction_WhenTheAgentReacts()
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "setMessageReaction", Ok("true"));

        await fixture.ResultAsync("chat_react", ("place", $"chat:{Group}"), ("message_id", "5"), ("reaction", "👍"));
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        await fixture.ResultAsync("chat_react", ("place", $"chat:{Group}"), ("message_id", "5"), ("reaction", "👍"), ("remove", true));

        var calls = fixture.Hook.RequestsTo(HttpMethod.Post, Api + "setMessageReaction").Select(Body).ToList();
        Assert.Equal("👍", (string?)calls[0]["reaction"]![0]!["emoji"]);
        Assert.Empty(calls[1]["reaction"]?.AsArray() ?? []);
    }

    [Theory]
    [InlineData("chat_read")]
    [InlineData("chat_search")]
    [InlineData("chat_meetings")]
    public async Task ShouldReadNothing_WhenTheAccountIsABot(string tool)
    {
        using var fixture = Create();

        var error = await fixture.ErrorAsync(tool, ("place", $"chat:{Group}"), ("text", "x"));

        Assert.Contains("is a Telegram bot", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Rights", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.Requests);
    }

    [Fact]
    public async Task ShouldDescribeTheChatsItsPlacesName_WhenTheAgentListsThem()
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "getChat", request => (long?)Body(request)["chat_id"] == 42
            ? Ok("""{"id":42,"type":"private","first_name":"Ada","last_name":"L","accent_color_id":0,"max_reaction_count":11}""")
            : Ok($$"""{"id":{{Group}},"type":"supergroup","title":"Ops","is_forum":true,"accent_color_id":0,"max_reaction_count":11}"""));

        var result = await fixture.ResultAsync("chat_list");

        var places = ToolResults.Objects(result, "places")
            .Select(place => (place.GetValueOrDefault("place") as string, place.GetValueOrDefault("kind") as string, place.GetValueOrDefault("name") as string))
            .ToList();
        Assert.Equal([($"chat:{Group}", "supergroup", "Ops"), ("chat:42", "private", "Ada L")], places);
    }

    [Fact]
    public async Task ShouldListTheAdministrators_WhenTheAgentAsksForAGroupsMembers()
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "getChatAdministrators", Ok("""
            [{"status":"creator","is_anonymous":false,"user":{"id":1,"is_bot":false,"first_name":"Ada","username":"ada"}},
             {"status":"administrator","is_anonymous":false,"can_be_edited":false,"can_manage_chat":true,"can_delete_messages":true,"can_manage_video_chats":true,
              "can_restrict_members":true,"can_promote_members":false,"can_change_info":true,"can_invite_users":true,"can_post_stories":false,
              "can_edit_stories":false,"can_delete_stories":false,"user":{"id":123456789,"is_bot":true,"first_name":"Orkeon","username":"orkeon_bot"}}]
            """));

        var result = await fixture.ResultAsync("chat_members", ("place", $"chat:{Group}"));

        var members = ToolResults.Objects(result, "members")
            .Select(member => (member.GetValueOrDefault("id") as string, member.GetValueOrDefault("address") as string, member.GetValueOrDefault("owner") as bool?))
            .ToList();
        Assert.Equal([("1", "@ada", true), ("123456789", "@orkeon_bot", null)], members);
    }

    [Fact]
    public async Task ShouldLookNobodyUp_WhenTheAgentAsksABotForAPerson()
    {
        using var fixture = Create();

        var error = await fixture.ErrorAsync("chat_members", ("person", "Ada"));

        Assert.Contains("no directory", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden: bot was blocked by the user", null, "was blocked")]
    [InlineData(HttpStatusCode.TooManyRequests, "Too Many Requests: retry after 7", 7, "Retry in 7 s")]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized", null, TestChatAccounts.BotVariable)]
    public async Task ShouldSayWhatTelegramRefused_WithoutTheToken(HttpStatusCode status, string description, int? retryAfter, string told)
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "sendMessage", Refused(status, description, retryAfter));

        var error = await fixture.ErrorAsync("chat_send", ("place", $"user:{Person}"), ("text", "x"));

        Assert.Contains(told, error, StringComparison.Ordinal);
        Assert.DoesNotContain(TestChatAccounts.BotToken, error, StringComparison.Ordinal);
        Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage"));
    }

    [Fact]
    public async Task ShouldCallNothing_WhenTheTokenVariableIsUnset()
    {
        using var fixture = Create(withToken: false);

        var error = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}"), ("text", "x"));

        Assert.Contains(TestChatAccounts.BotVariable, error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.Requests);
    }

    [Fact]
    public async Task ShouldConnectAndDescribeThePlaces_WhenTheOperatorChecksTheAccount()
    {
        using var fixture = Create(rights: ChatRights.Send, send: [$"chat:{Group}"]);
        fixture.Hook.Map(HttpMethod.Post, Api + "getChat", Refused(HttpStatusCode.BadRequest, "Bad Request: chat not found"));

        var check = await fixture.Administration.CheckAsync("work", Token);

        Assert.Equal("@orkeon_bot", check.User);
        var send = Assert.Single(check.Rights);
        Assert.False(send.Ready);
        Assert.Contains("chat not found", Assert.Single(send.Missing), StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage"));
    }

    [Fact]
    public async Task ShouldSignNothingIn_WhenTheOperatorLogsABotInOrOut()
    {
        using var fixture = Create();

        var login = await Assert.ThrowsAsync<ChatToolException>(() => fixture.Administration.LoginAsync("work", deviceCode: false, new Doubles.FakeOAuthLoginInteraction(), Token));
        var logout = await fixture.Administration.LogoutAsync("work", Token);

        Assert.Contains("nothing to sign in", login.Message, StringComparison.Ordinal);
        Assert.Contains("BotFather", logout.Notice, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.Requests);
    }

    [Fact]
    public async Task ShouldReachNoOtherTopic_WhenOneTopicAloneIsAllowed()
    {
        using var fixture = Create(send: [$"chat:{Group}/topic:5"]);
        fixture.Hook.Map(HttpMethod.Post, Api + "setMessageReaction", Ok("true"));
        var own = await SendAsync(fixture, $"chat:{Group}/topic:5", 20);

        var group = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}"), ("text", "x"));
        var other = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}/topic:9"), ("text", "x"));
        var foreignReply = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}/topic:5"), ("text", "x"), ("reply_to", "99"));
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        var foreignReaction = await fixture.ErrorAsync("chat_react", ("place", $"chat:{Group}/topic:5"), ("message_id", "99"), ("reaction", "👍"));
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        await fixture.ResultAsync("chat_react", ("place", $"chat:{Group}/topic:5"), ("message_id", own), ("reaction", "👍"));

        Assert.Contains("is not a place", group, StringComparison.Ordinal);
        Assert.Contains("is not a place", other, StringComparison.Ordinal);
        Assert.Contains("whole group's", foreignReply, StringComparison.Ordinal);
        Assert.Contains("whole group's", foreignReaction, StringComparison.Ordinal);
        Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "sendMessage"));
        Assert.Single(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "setMessageReaction"));
    }

    [Fact]
    public async Task ShouldChangeNothing_WhenTheMessageWasSentInAnotherChat()
    {
        using var fixture = Create();
        var id = await SendAsync(fixture, $"user:{Person}", 30);

        var error = await fixture.ErrorAsync("chat_delete", ("place", $"chat:{Group}"), ("message_id", id));

        Assert.Contains("reads no message", error, StringComparison.Ordinal);
        Assert.Empty(fixture.Hook.RequestsTo(HttpMethod.Post, Api + "deleteMessage"));
    }

    [Fact]
    public async Task ShouldWarnThatItMayHaveBeenPosted_WhenTelegramFailsAfterTheRequestLeft()
    {
        using var fixture = Create();
        fixture.Hook.Map(HttpMethod.Post, Api + "sendMessage", Refused(HttpStatusCode.BadGateway, "Bad Gateway"));

        var error = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}"), ("text", "x"));

        Assert.Contains("may have been posted", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldTakeNoTurnOfTheHour_WhenTheMessageIsTooLongForTelegram()
    {
        using var fixture = Create(maxPerHour: 1);

        var error = await fixture.ErrorAsync("chat_send", ("place", $"chat:{Group}"), ("text", new string('a', TelegramChatProvider.MaxMessageChars + 1)));
        await SendAsync(fixture, $"chat:{Group}", 40);

        Assert.Contains("4096", error, StringComparison.Ordinal);
    }
}
