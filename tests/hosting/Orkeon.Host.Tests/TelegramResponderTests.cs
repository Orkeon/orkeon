using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Host.Gateway;
using Orkeon.Host.Tests.Doubles;

namespace Orkeon.Host.Tests;

/// <summary>What the Telegram channel sends back: one acknowledgement progress edits, then a new message (#554).</summary>
public sealed class TelegramResponderTests
{
    private const long Group = -1001234567890;

    private readonly FakeTelegramBotApi _api = new();
    private readonly TelegramResponder _responder;

    public TelegramResponderTests() => _responder = new TelegramResponder(
        () => _api, new TelegramConversations(TelegramGroupConversations.Group), TimeProvider.System, NullLogger.Instance, TimeSpan.Zero);

    private static TelegramInboundMessage Message(bool inGroup = true, int id = 7) => new()
    {
        Channel = "telegram",
        ConversationId = inGroup ? "-1001234567890" : "123",
        SenderId = "123",
        Text = "go",
        ReceivedAt = DateTimeOffset.UtcNow,
        Place = new TelegramPlace(inGroup ? Group : 123, null),
        MessageId = id,
        InGroup = inGroup,
    };

    [Fact]
    public async Task ShouldEditTheAcknowledgement_WhenARunReportsProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var message = Message();

        await _responder.AcknowledgeAsync(message, "Working on it", ct);
        await _responder.ProgressAsync(message, "reading the files", ct);

        var ack = Assert.Single(_api.Texts);
        Assert.True(ack.StopButton);
        Assert.Equal(7, ack.ReplyTo);
        var edit = Assert.Single(_api.Edits);
        Assert.Equal((Group, ack.Id, true), (edit.ChatId, edit.MessageId, edit.StopButton));
        Assert.Equal("Working on it\n\nreading the files", edit.Text);
    }

    [Fact]
    public async Task ShouldSendANewMessageAndDropTheButton_WhenTheRunCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        var message = Message();

        await _responder.AcknowledgeAsync(message, "Working on it", ct);
        await _responder.CompleteAsync(message, "**Done.**", ct);

        Assert.Equal(2, _api.Texts.Count);
        var answer = _api.Texts.Last();
        Assert.Equal("<b>Done.</b>", answer.Text);
        Assert.False(answer.StopButton);
        var edit = Assert.Single(_api.Edits);
        Assert.False(edit.StopButton);
        Assert.Equal(_api.Texts.First().Id, edit.MessageId);
    }

    [Fact]
    public async Task ShouldLeaveTheRunningAcknowledgement_WhenAnotherMessageIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;

        await _responder.AcknowledgeAsync(Message(id: 7), "Working on it", ct);
        await _responder.CompleteAsync(Message(id: 8), "This conversation is already running.", ct);
        await _responder.ProgressAsync(Message(id: 7), "still going", ct);

        Assert.Single(_api.Edits, e => e.StopButton && e.Text.EndsWith("still going", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShouldReplyToNothing_WhenTheChatIsPrivate()
    {
        await _responder.CompleteAsync(Message(inGroup: false), "hi", TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(_api.Texts).ReplyTo);
    }

    [Fact]
    public async Task ShouldSendPlainText_WhenTelegramRefusesTheHtml()
    {
        _api.SendFailure = (_, html) => html ? new TelegramApiException(400, "Bad Request: can't parse entities") : null;

        await _responder.CompleteAsync(Message(), "**a** < b", TestContext.Current.CancellationToken);

        var sent = Assert.Single(_api.Texts);
        Assert.False(sent.Html);
        Assert.Equal("a < b", sent.Text);
    }

    [Fact]
    public async Task ShouldSendSeveralMessages_WhenTheAnswerIsLongerThanOne()
    {
        var answer = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"Line {i} of a long answer."));

        await _responder.CompleteAsync(Message(), answer, TestContext.Current.CancellationToken);

        Assert.True(_api.Texts.Count > 1);
        Assert.All(_api.Texts, t => Assert.InRange(t.Text.Length, 1, TelegramMarkdown.MessageLimit));
    }

    [Fact]
    public async Task ShouldSendFilesAsDocuments_WhenTheyAreUnderTheLimit()
    {
        var opened = 0;
        OutboundFile File(string name, long size) => new()
        {
            Name = name,
            Size = size,
            OpenAsync = _ =>
            {
                opened++;
                return Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
            },
        };

        var results = await _responder.SendFilesAsync(
            Message(), [File("a.csv", 3), File("huge.bin", TelegramResponder.MaxUploadBytes + 1)], TestContext.Current.CancellationToken);

        Assert.Equal([FileSendOutcome.Sent, FileSendOutcome.TooLarge], results.Select(r => r.Outcome));
        Assert.Equal(1, opened);
        var document = Assert.Single(_api.Documents);
        Assert.Equal(("a.csv", 3), (document.Name, document.Content.Length));
    }
}
