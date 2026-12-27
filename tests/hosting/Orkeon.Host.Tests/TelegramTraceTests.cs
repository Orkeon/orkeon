using System.Diagnostics;
using Orkeon.Host.Gateway;
using Orkeon.Tests.Shared.Network;
using Orkeon.Tests.Shared.Telemetry;

namespace Orkeon.Host.Tests;

/// <summary>
/// The bot token is part of every address of the Bot API: no span of <c>System.Net.Http</c>, the source the OpenTelemetry
/// HTTP instrumentation exports, may carry it (#554).
/// </summary>
public sealed class TelegramTraceTests
{
    private const string HttpSource = "System.Net.Http";

    [Fact]
    public async Task ShouldTraceNoRequest_WhenTheChannelCallsTheBotApi()
    {
        var token = NewToken();
        using var http = TelegramChannel.NewHttpClient();

        var spans = await CallAsync(http, token);

        Assert.Empty(spans);
    }

    [Fact]
    public async Task ShouldCarryTheToken_WhenAClientKeepsItsDiagnostics()
    {
        // The control: the recorder hears a request, and a span of it would hold the token.
        var token = NewToken();
        using var http = new HttpClient();

        var spans = await CallAsync(http, token);

        Assert.Contains(spans, span => Carries(span, token));
    }

    private static string NewToken() => $"123456:{Guid.NewGuid():N}";

    private static async Task<IReadOnlyList<Activity>> CallAsync(HttpClient http, string token)
    {
        using var port = LoopbackPorts.Refusing();
        using var recorder = new ActivityRecorder(HttpSource);
        var api = new TelegramBotApi(token, LoopbackPorts.BaseAddress(port.Port).ToString(), http);
        ActivityTraceId trace;
        using (var root = new Activity(nameof(TelegramTraceTests)))
        {
            root.Start();
            trace = root.TraceId;
            await Assert.ThrowsAnyAsync<IOException>(() => api.GetMeAsync(TestContext.Current.CancellationToken));
        }

        return recorder.Snapshot(trace);
    }

    private static bool Carries(Activity span, string token) =>
        span.DisplayName.Contains(token, StringComparison.Ordinal)
        || span.TagObjects.Any(tag => tag.Value?.ToString()?.Contains(token, StringComparison.Ordinal) == true);
}
