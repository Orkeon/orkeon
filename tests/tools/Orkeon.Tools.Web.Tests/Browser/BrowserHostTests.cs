using Microsoft.Extensions.Logging;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tools.Web.Browser;
using Orkeon.Tools.Web.Firefox;
using Orkeon.Tools.Web.Tests.Doubles;

namespace Orkeon.Tools.Web.Tests.Browser;

public sealed class BrowserHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_StartAnEngineWithoutAWindowHeadless_WhateverHeadlessSays(bool configured)
    {
        var engine = new FakeBrowserEngine { DisplayName = "Nowindow", Capabilities = new() { HeadlessOnly = true } };
        var logger = new FakeLogger();

        var headless = BrowserHost.ResolveHeadless(
            engine, new FirefoxToolOptions { Headless = configured }, needsDisplay: true, _ => ":0", logger);

        Assert.True(headless);
        if (configured)
        {
            Assert.Empty(logger.Entries);
        }
        else
        {
            var ignored = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, ignored.Level);
            Assert.Contains("Nowindow", ignored.Message, StringComparison.Ordinal);
            Assert.Contains("Headless false is ignored", ignored.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Should_StartAnEngineWithAWindowWithIt_When_HeadlessIsFalseAndADisplayIsSet()
    {
        var engine = new FakeBrowserEngine { DisplayName = "Windowed" };
        var logger = new FakeLogger();

        var headless = BrowserHost.ResolveHeadless(
            engine, new FirefoxToolOptions { Headless = false }, needsDisplay: true, _ => ":0", logger);

        Assert.False(headless);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Should_FailTheStartWithABrowserError_WithoutThePath_When_TheEndpointCannotBeRead()
    {
        var announced = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The publication itself ends cleanly: the start awaits it last, and its error would replace the start's own.
        await BrowserHost.PublishAsync(
            "Obscura",
            _ => throw new UnauthorizedAccessException("Access to the path '/host/secret/ready.json' is denied."),
            announced,
            Ct);

        var refused = await Assert.ThrowsAsync<FirefoxException>(() => announced.Task);
        Assert.Contains("Obscura", refused.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(UnauthorizedAccessException), refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("/host/secret", refused.Message, StringComparison.Ordinal);
    }
}
