using Orkeon.Host.Gateway;

namespace Orkeon.Host.Tests;

/// <summary>What an enabled Telegram channel refuses at the start, each refusal naming the key to fix (#554).</summary>
public sealed class TelegramChannelOptionsValidationTests : IDisposable
{
    private readonly string _token = $"ORKEON_TEST_TELEGRAM_{Guid.NewGuid():N}";
    private readonly string _secret = $"ORKEON_TEST_TELEGRAM_SECRET_{Guid.NewGuid():N}";

    public TelegramChannelOptionsValidationTests()
    {
        Environment.SetEnvironmentVariable(_token, "123:token");
        Environment.SetEnvironmentVariable(_secret, "good_secret-1");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_token, null);
        Environment.SetEnvironmentVariable(_secret, null);
    }

    private TelegramChannelOptions Valid() => new()
    {
        Enabled = true,
        TokenEnvironmentVariable = _token,
        AllowedUserIds = ["123456789"],
    };

    private TelegramChannelOptions Webhook(string publicUrl = "https://bot.example.org/telegram") => Valid() with
    {
        Mode = TelegramReceiveMode.Webhook,
        Webhook = new TelegramWebhookOptions { PublicUrl = publicUrl, SecretEnvironmentVariable = _secret },
    };

    [Fact]
    public void ShouldAccept_WhenTheConfigurationCanWork()
    {
        Valid().Validate();
        Webhook().Validate();
        (Valid() with { ApiBaseUrl = "http://127.0.0.1:8081" }).Validate();
    }

    [Fact]
    public void ShouldRefuse_WhenTheAllowListIsEmpty() =>
        AssertRefused(Valid() with { AllowedUserIds = [] }, "AllowedUserIds is empty");

    [Theory]
    [InlineData("@ada")]
    [InlineData("-100123")]
    [InlineData("0")]
    public void ShouldRefuse_WhenAnAllowedIdIsNoUserId(string id) =>
        AssertRefused(Valid() with { AllowedUserIds = [id] }, "not a Telegram user id");

    [Fact]
    public void ShouldRefuse_WhenTheTokenVariableIsUnset() =>
        AssertRefused(Valid() with { TokenEnvironmentVariable = "ORKEON_TEST_TELEGRAM_UNSET" }, "ORKEON_TEST_TELEGRAM_UNSET");

    [Fact]
    public void ShouldRefuse_WhenTheBotApiServerIsPlainHttpBeyondTheLoopback() =>
        AssertRefused(Valid() with { ApiBaseUrl = "http://bot-api.internal:8081" }, "plain http");

    [Fact]
    public void ShouldRefuse_WhenTheBotApiServerHasAPath() =>
        AssertRefused(Valid() with { ApiBaseUrl = "https://proxy.example.org/telegram" }, "without a path");

    [Theory]
    [InlineData("http://bot.example.org/telegram")]
    [InlineData("https://bot.example.org:8080/telegram")]
    [InlineData("not an address")]
    public void ShouldRefuse_WhenThePublicUrlIsNoneTelegramCalls(string url) =>
        AssertRefused(Webhook(url), "Webhook:PublicUrl");

    [Fact]
    public void ShouldRefuse_WhenTheWebhookSecretHoldsWhatTelegramRefuses()
    {
        Environment.SetEnvironmentVariable(_secret, "has spaces!");

        AssertRefused(Webhook(), "1 to 256 letters");
    }

    [Fact]
    public void ShouldRefuse_WhenAWebhookHasNoSecret()
    {
        Environment.SetEnvironmentVariable(_secret, null);

        AssertRefused(Webhook(), _secret);
    }

    [Theory]
    [InlineData("@my_group")]
    [InlineData("12ab")]
    [InlineData("+123")]
    public void ShouldRefuseARoute_WhenItsKeyIsNoChatId(string key)
    {
        var options = Valid() with { Routes = new() { [key] = "support" } };

        var refusal = Assert.Throws<HostConfigurationException>(
            () => ChatRoutes.From(options, [new HostedCrewOptions { Name = "support", Path = "/crews/support" }]));

        Assert.Contains("not a Telegram chat id", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRouteAGroup_WhenItsKeyIsItsChatId()
    {
        var options = Valid() with { Routes = new() { ["-1001234567890"] = "billing" } };
        HostedCrewOptions[] crews = [new() { Name = "support", Path = "/a" }, new() { Name = "billing", Path = "/b" }];

        var routes = ChatRoutes.From(options, crews);

        Assert.Equal("billing", routes.Resolve("-1001234567890"));
        Assert.Equal("support", routes.Resolve("123456789"));
    }

    private static void AssertRefused(TelegramChannelOptions options, string words)
    {
        var refusal = Assert.Throws<HostConfigurationException>(options.Validate);
        Assert.Contains(words, refusal.Message, StringComparison.Ordinal);
    }
}
