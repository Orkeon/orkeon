using Orkeon.Host.Gateway;

namespace Orkeon.Host.Tests;

/// <summary>
/// The Bot API adapter against Telegram itself (#554), when a test bot is given: <c>ORKEON_TELEGRAM_TEST_TOKEN</c>, and
/// <c>ORKEON_TELEGRAM_TEST_CHAT</c> for a chat it may write to (a person who started it, or a group it belongs to).
/// </summary>
[Trait("Category", "Integration")]
public sealed class TelegramBotApiIntegrationTests : IDisposable
{
    private readonly HttpClient _http = new(DiscordAttachmentSource.NewHandler()) { Timeout = TimeSpan.FromMinutes(2) };

    public void Dispose() => _http.Dispose();

    private static string? Token => Environment.GetEnvironmentVariable("ORKEON_TELEGRAM_TEST_TOKEN") is { Length: > 0 } token ? token : null;

    [Fact]
    public async Task ShouldNameTheBot_WhenTheTokenHolds()
    {
        Assert.SkipWhen(Token is null, "ORKEON_TELEGRAM_TEST_TOKEN is not set.");
        var api = new TelegramBotApi(Token!, TelegramChannelOptions.DefaultApiBaseUrl, _http);

        var me = await api.GetMeAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(me.Username);
        Assert.True(me.Id > 0);
    }

    [Fact]
    public async Task ShouldRefuseWithoutTheToken_WhenTheTokenIsWrong()
    {
        Assert.SkipWhen(Token is null, "ORKEON_TELEGRAM_TEST_TOKEN is not set.");
        var api = new TelegramBotApi("1:not-a-token", TelegramChannelOptions.DefaultApiBaseUrl, _http);

        var refusal = await Assert.ThrowsAsync<TelegramApiException>(() => api.GetMeAsync(TestContext.Current.CancellationToken));

        Assert.Equal(401, refusal.Code);
        Assert.DoesNotContain("not-a-token", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldSendEditAndAttach_WhenATestChatIsGiven()
    {
        var chat = Environment.GetEnvironmentVariable("ORKEON_TELEGRAM_TEST_CHAT");
        Assert.SkipWhen(Token is null || !long.TryParse(chat, out _), "ORKEON_TELEGRAM_TEST_TOKEN or ORKEON_TELEGRAM_TEST_CHAT is not set.");
        var ct = TestContext.Current.CancellationToken;
        var api = new TelegramBotApi(Token!, TelegramChannelOptions.DefaultApiBaseUrl, _http);
        var place = new TelegramPlace(long.Parse(chat!, System.Globalization.CultureInfo.InvariantCulture), null);

        var id = await api.SendTextAsync(place, TelegramMarkdown.ToMessages("**Orkeon** integration test")[0], html: true, replyTo: null, stopData: TelegramResponder.StopData(1), ct);
        await api.EditTextAsync(place.ChatId, id, "<b>Orkeon</b> integration test, edited", html: true, stopData: null, ct);
        using var content = new MemoryStream("a,b\n1,2\n"u8.ToArray());
        await api.SendDocumentAsync(place, content, "orkeon-test.csv", id, ct);

        Assert.True(id > 0);
    }
}
