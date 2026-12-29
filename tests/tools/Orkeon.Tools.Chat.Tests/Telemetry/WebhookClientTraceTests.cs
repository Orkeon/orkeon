using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orkeon.Tools.Chat.Constants;
using Orkeon.Tools.Chat.DependencyInjection;
using Orkeon.Tests.Shared.Telemetry;
using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace Orkeon.Tools.Chat.Tests.Telemetry;

/// <summary>
/// A Telegram bot's token and a webhook's secret are part of the address they call: no span of <c>System.Net.Http</c>,
/// the source the OpenTelemetry HTTP instrumentation exports, may carry it (#554).
/// </summary>
public sealed class WebhookClientTraceTests
{
    private const string HttpSource = "System.Net.Http";

    [Fact]
    public async Task ShouldTraceNoRequest_WhenATelegramBotCallsThroughTheWebhookClient()
    {
        var token = NewToken();

        var spans = await CallAsync(ChatDefaults.WebhookHttpClientName, token);

        Assert.Empty(spans);
    }

    [Fact]
    public async Task ShouldCarryTheAddress_WhenTheFamilysOtherClientCalls()
    {
        // The control: the recorder hears the family's ordinary client, and its span holds the address.
        var token = NewToken();

        var spans = await CallAsync(ChatDefaults.HttpClientName, token);

        Assert.Contains(spans, span => Carries(span, token));
    }

    private static string NewToken() => $"123456:{Guid.NewGuid():N}";

    private static async Task<IReadOnlyList<Activity>> CallAsync(string clientName, string token)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOrkeonChatTools(new ConfigurationBuilder().AddInMemoryCollection().Build());
        using var provider = services.BuildServiceProvider();
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
        using var port = LoopbackPorts.Refusing();
        using var recorder = new ActivityRecorder(HttpSource);
        var client = new TelegramBotClient(
            new TelegramBotClientOptions(token, LoopbackPorts.BaseAddress(port.Port).ToString().TrimEnd('/')) { RetryThreshold = 0, RetryCount = 0 },
            http);
        ActivityTraceId trace;
        using (var root = new Activity(nameof(WebhookClientTraceTests)))
        {
            root.Start();
            trace = root.TraceId;
            await Assert.ThrowsAsync<RequestException>(() => client.GetMe(TestContext.Current.CancellationToken));
        }

        return recorder.Snapshot(trace);
    }

    private static bool Carries(Activity span, string token) =>
        span.DisplayName.Contains(token, StringComparison.Ordinal)
        || span.TagObjects.Any(tag => tag.Value?.ToString()?.Contains(token, StringComparison.Ordinal) == true);
}
