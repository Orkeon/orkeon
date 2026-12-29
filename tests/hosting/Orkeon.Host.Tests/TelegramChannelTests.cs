using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Host.Gateway;
using Orkeon.Host.Tests.Doubles;
using Orkeon.Tests.Shared.Network;
using Orkeon.Tests.Shared.Timing;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TgFile = Telegram.Bot.Types.Document;

namespace Orkeon.Host.Tests;

/// <summary>The Telegram channel of <c>orkeon-host</c> against a hand-written fake of the Bot API (#554).</summary>
public sealed class TelegramChannelTests : IAsyncDisposable
{
    private const long Person = 123456789;
    private const long Stranger = 555;
    private const long Group = -1001234567890;

    private readonly FakeTelegramBotApi _api = new();
    private readonly ConcurrentQueue<InboundMessage> _received = new();
    private readonly ConcurrentQueue<CommandInvocation> _commands = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _tokenVariable = $"ORKEON_TEST_TELEGRAM_{Guid.NewGuid():N}";
    private TelegramChannel? _channel;
    private Task _running = Task.CompletedTask;
    private int _nextMessage = 1;
    private int _nextUpdate = 1;

    public TelegramChannelTests() => Environment.SetEnvironmentVariable(_tokenVariable, "123:token");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running.WaitAsync(Polling.DefaultTimeout, CancellationToken.None);
        _channel?.Dispose();
        _stop.Dispose();
        Environment.SetEnvironmentVariable(_tokenVariable, null);
    }

    private TelegramChannelOptions Options(TelegramGroupConversations groups = TelegramGroupConversations.Group) => new()
    {
        Enabled = true,
        TokenEnvironmentVariable = _tokenVariable,
        AllowedUserIds = [Person.ToString(System.Globalization.CultureInfo.InvariantCulture)],
        GroupConversations = groups,
    };

    private async Task<TelegramChannel> StartAsync(TelegramChannelOptions? options = null, bool files = false)
    {
        _channel = new TelegramChannel(
            Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            NullLogger<TelegramChannel>.Instance,
            api: _ => _api,
            fileCommands: files,
            spacing: TimeSpan.Zero);
        _channel.CommandInvoked += invocation =>
        {
            _commands.Enqueue(invocation);
            return Task.FromResult(new CommandReply($"Answer to {invocation.CommandName}."));
        };
        _running = _channel.RunAsync(
            (message, _) =>
            {
                _received.Enqueue(message);
                return Task.CompletedTask;
            },
            _stop.Token);
        await Polling.WaitUntilAsync(() => _api.Calls.Contains("getUpdates"));
        return _channel;
    }

    private Message Text(string text, long chat, long from = Person, ChatType type = ChatType.Private, int? topic = null, Message? replyTo = null) => new()
    {
        Id = _nextMessage++,
        Chat = new Chat { Id = chat, Type = type, IsForum = topic is not null },
        From = new User { Id = from, IsBot = false, FirstName = "Ada" },
        Text = text,
        Date = DateTime.UtcNow,
        MessageThreadId = topic,
        IsTopicMessage = topic is not null,
        ReplyToMessage = replyTo,
    };

    private void Send(Message message) => _api.Queue(new Update { Id = _nextUpdate++, Message = message });

    private async Task<InboundMessage> ReceivedAsync(int count = 1)
    {
        await Polling.WaitUntilAsync(() => _received.Count >= count);
        return _received.ElementAt(count - 1);
    }

    [Fact]
    public async Task ShouldConnectRegisterAndPoll_WhenStartedInLongPolling()
    {
        await StartAsync(files: true);

        Assert.Equal(["getMe", "setMyCommands", "deleteWebhook", "getUpdates"], _api.Calls.Take(4));
        Assert.Equal(["status", "stop", "files", "get", "put"], _api.Commands.Select(c => c.Name));
    }

    [Fact]
    public async Task ShouldRefuseTheStart_WhenTelegramRefusesTheToken()
    {
        _api.GetMeFailure = new TelegramApiException(401, "Unauthorized");
        _channel = new TelegramChannel(
            Microsoft.Extensions.Options.Options.Create(Options()), NullLogger<TelegramChannel>.Instance, api: _ => _api, spacing: TimeSpan.Zero);

        var refusal = await Assert.ThrowsAsync<HostConfigurationException>(
            () => _channel.RunAsync((_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Contains(_tokenVariable, refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("123:token", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldAskForTheUpdatesAfterTheLast_WhenOnesWereHandled()
    {
        await StartAsync();

        Send(Text("first", Person));
        await ReceivedAsync();
        await Polling.WaitUntilAsync(() => _api.Offsets.Count >= 2);

        Assert.Equal([0, 2], _api.Offsets.Take(2));
    }

    [Fact]
    public async Task ShouldMakeThePrivateChatTheConversation_WhenAPersonWritesToTheBot()
    {
        await StartAsync();

        Send(Text("hello", Person));
        var message = Assert.IsType<TelegramInboundMessage>(await ReceivedAsync());

        Assert.Equal("telegram", message.Channel);
        Assert.Equal("123456789", message.ConversationId);
        Assert.Equal("123456789", message.RoomId);
        Assert.Equal("123456789", message.SenderId);
        Assert.Equal("hello", message.Text);
        Assert.False(message.InGroup);
    }

    [Fact]
    public async Task ShouldMakeEachTopicAConversation_WhenTheGroupIsAForum()
    {
        await StartAsync();

        Send(Text("in a topic", Group, type: ChatType.Supergroup, topic: 42));
        var message = Assert.IsType<TelegramInboundMessage>(await ReceivedAsync());

        Assert.Equal("-1001234567890/topic:42", message.ConversationId);
        Assert.Equal("-1001234567890", message.RoomId);
        Assert.Equal(new TelegramPlace(Group, 42), message.Place);
        Assert.True(message.InGroup);
    }

    [Fact]
    public async Task ShouldMakeTheWholeGroupOneConversation_WhenGroupConversationsIsGroup()
    {
        await StartAsync();

        Send(Text("one", Group, type: ChatType.Supergroup));
        Send(Text("two", Group, type: ChatType.Supergroup));

        await ReceivedAsync(2);
        Assert.All(_received, m => Assert.Equal("-1001234567890", m.ConversationId));
    }

    [Fact]
    public async Task ShouldKeepAChainInOneConversation_WhenGroupConversationsIsReplyChain()
    {
        var channel = await StartAsync(Options(TelegramGroupConversations.ReplyChain));

        var opening = Text("start", Group, type: ChatType.Supergroup);
        Send(opening);
        var first = await ReceivedAsync(1);
        await channel.Responder.AcknowledgeAsync(first, "Working on it", TestContext.Current.CancellationToken);
        var ack = Assert.Single(_api.Texts);

        Send(Text("more", Group, type: ChatType.Supergroup, replyTo: new Message { Id = ack.Id, Chat = opening.Chat }));
        Send(Text("something else", Group, type: ChatType.Supergroup));

        // Updates are handled side by side: the two may arrive in either order.
        await ReceivedAsync(3);
        Assert.Equal($"-1001234567890/reply:{opening.Id}", first.ConversationId);
        Assert.Equal(first.ConversationId, _received.Single(m => m.Text == "more").ConversationId);
        Assert.NotEqual(first.ConversationId, _received.Single(m => m.Text == "something else").ConversationId);
    }

    [Fact]
    public async Task ShouldIgnoreAStranger_WhenTheirGroupMessageIsNotAddressedToTheBot()
    {
        await StartAsync();

        Send(Text("chatting among ourselves", Group, from: Stranger, type: ChatType.Supergroup));
        Send(Text("@orkeon_bot do this", Group, from: Stranger, type: ChatType.Supergroup));

        Send(Text("/stop", Group, from: Stranger, type: ChatType.Supergroup));

        // The second, addressed to the bot, reaches the gateway, which refuses it; the first and the bare command never do.
        var message = await ReceivedAsync();
        await Polling.WaitUntilAsync(() => _api.Offsets.Contains(4));
        await _channel!.WhenIdleAsync();
        Assert.Equal("do this", message.Text);
        Assert.Single(_received);
        Assert.Empty(_commands);
    }

    [Fact]
    public async Task ShouldIgnoreTheMessage_WhenABotOrNothingToWorkOnSentIt()
    {
        await StartAsync();

        var fromBot = Text("loop", Person);
        fromBot.From!.IsBot = true;
        Send(fromBot);
        var sticker = Text("x", Person);
        sticker.Text = null;
        Send(sticker);
        Send(Text("real", Person));

        Assert.Equal("real", (await ReceivedAsync()).Text);
        await Polling.WaitUntilAsync(() => _api.Offsets.Contains(4));
        await _channel!.WhenIdleAsync();
        Assert.Single(_received);
    }

    [Theory]
    [InlineData("/stop", "stop", "")]
    [InlineData("/STOP@Orkeon_Bot", "stop", "")]
    [InlineData("/start", "status", "")]
    [InlineData("/get /outbox/report.csv", "get", "/outbox/report.csv")]
    public void ShouldReadTheCommand_WhenATextOpensWithOne(string text, string command, string argument)
    {
        var typed = TelegramChannel.CommandOf(text, "orkeon_bot");

        Assert.NotNull(typed);
        Assert.Equal(command, typed.Name);
        Assert.Equal(argument, typed.Argument);
        Assert.False(typed.ForAnotherBot);
    }

    [Fact]
    public void ShouldLeaveTheCommand_WhenItNamesAnotherBot()
    {
        Assert.True(TelegramChannel.CommandOf("/stop@other_bot", "orkeon_bot")!.ForAnotherBot);
        Assert.Null(TelegramChannel.CommandOf("/summarize the thread", "orkeon_bot"));
    }

    [Fact]
    public async Task ShouldAnswerInTheChat_WhenACommandIsTyped()
    {
        await StartAsync();

        Send(Text("/status", Group, type: ChatType.Supergroup));
        await Polling.WaitUntilAsync(() => !_api.Texts.IsEmpty);

        var invocation = Assert.Single(_commands);
        Assert.Equal(ChatCommands.Status, invocation.CommandName);
        Assert.Equal("-1001234567890", invocation.ConversationId);
        Assert.Equal("123456789", invocation.SenderId);
        var answer = Assert.Single(_api.Texts);
        Assert.Equal("Answer to status.", answer.Text);
        Assert.NotNull(answer.ReplyTo);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task ShouldAskForAReply_WhenACommandOpensNoChainInAReplyChainGroup()
    {
        await StartAsync(Options(TelegramGroupConversations.ReplyChain));

        Send(Text("/stop", Group, type: ChatType.Supergroup));
        await Polling.WaitUntilAsync(() => !_api.Texts.IsEmpty);

        Assert.Empty(_commands);
        Assert.Contains("reply", Assert.Single(_api.Texts).Text, StringComparison.Ordinal);
    }

    private void Press(Message pressed, string data) => _api.Queue(new Update
    {
        Id = _nextUpdate++,
        CallbackQuery = new CallbackQuery { Id = $"q{_nextUpdate}", From = new User { Id = Stranger, FirstName = "B" }, Message = pressed, Data = data },
    });

    [Fact]
    public async Task ShouldStopTheConversation_WhenItsStopButtonIsPressed()
    {
        var channel = await StartAsync();
        Send(Text("work", Person));
        var trigger = (TelegramInboundMessage)await ReceivedAsync();
        await channel.Responder.AcknowledgeAsync(trigger, "Working on it", TestContext.Current.CancellationToken);
        var ack = Assert.Single(_api.Texts);

        Press(new Message { Id = ack.Id, Chat = new Chat { Id = Person, Type = ChatType.Private } }, ack.StopData!);
        await Polling.WaitUntilAsync(() => !_api.CallbackAnswers.IsEmpty);

        var invocation = Assert.Single(_commands);
        Assert.Equal(ChatCommands.Stop, invocation.CommandName);
        Assert.Equal("123456789", invocation.ConversationId);
        Assert.Equal("555", invocation.SenderId);
        Assert.Equal("Answer to stop.", Assert.Single(_api.CallbackAnswers).Text);
    }

    [Fact]
    public async Task ShouldStopNothing_WhenTheButtonBelongsToARunThatEnded()
    {
        var channel = await StartAsync();
        Send(Text("work", Person));
        var trigger = (TelegramInboundMessage)await ReceivedAsync();
        await channel.Responder.AcknowledgeAsync(trigger, "Working on it", TestContext.Current.CancellationToken);
        await channel.Responder.CompleteAsync(trigger, "Done.", TestContext.Current.CancellationToken);
        var ack = _api.Texts.First();

        Press(new Message { Id = ack.Id, Chat = new Chat { Id = Person, Type = ChatType.Private } }, ack.StopData!);
        Press(new Message { Id = ack.Id, Chat = new Chat { Id = Person, Type = ChatType.Private } }, "stop");
        await Polling.WaitUntilAsync(() => _api.CallbackAnswers.Count == 2);

        Assert.Empty(_commands);
        Assert.All(_api.CallbackAnswers, a => Assert.Equal("This run has ended.", a.Text));
    }

    [Fact]
    public async Task ShouldMakeOneMessageOfAnAlbum_WhenFilesAreSentTogether()
    {
        await StartAsync();
        Message Part(string fileId, string? caption)
        {
            var part = Text(string.Empty, Person);
            part.Text = null;
            part.Caption = caption;
            part.MediaGroupId = "album-1";
            part.Document = new TgFile { FileId = fileId, FileUniqueId = "u-" + fileId, FileName = fileId + ".pdf" };
            return part;
        }

        Send(Part("a", "compare these"));
        Send(Part("b", null));
        Send(Part("c", null));

        var message = await ReceivedAsync();
        await Polling.WaitUntilAsync(() => _api.Offsets.Contains(4));
        await _channel!.WhenIdleAsync();

        Assert.Single(_received);
        Assert.Equal("compare these", message.Text);
        Assert.Equal(["a.pdf", "b.pdf", "c.pdf"], message.Attachments.Select(a => a.Name).Order());
    }

    [Fact]
    public async Task ShouldKeepPolling_WhenTelegramFailsOrAsksToWait()
    {
        _api.PollFailures.Enqueue(new IOException("Telegram could not be reached."));
        _api.PollFailures.Enqueue(new TelegramApiException(409, "Conflict: terminated by other getUpdates request"));
        await StartAsync();

        Send(Text("after the failures", Person));

        Assert.Equal("after the failures", (await ReceivedAsync()).Text);
    }

    [Fact]
    public void ShouldTakeTheVoice_WhenAMessageCarriesOne()
    {
        var message = Text("listen", Person);
        message.Voice = new Voice { FileId = "v1", FileUniqueId = "uv1", Duration = 3, FileSize = 4000 };

        var file = Assert.Single(TelegramChannel.FilesOf(message));

        Assert.Equal(("v1", "voice-uv1.ogg", "audio/ogg"), (file.FileId, file.Attachment.Name, file.Attachment.ContentType));
    }

    [Fact]
    public async Task ShouldTakeTheDocument_WhenAMessageCarriesOne()
    {
        await StartAsync();
        _api.Files["file-1"] = Encoding.UTF8.GetBytes("a,b\n1,2\n");
        var message = Text(string.Empty, Person);
        message.Text = null;
        message.Caption = "summarize";
        message.Document = new TgFile { FileId = "file-1", FileUniqueId = "u1", FileName = "data.csv", MimeType = "text/csv", FileSize = 8 };

        Send(message);
        var received = await ReceivedAsync();

        var attachment = Assert.Single(received.Attachments);
        Assert.Equal(("u1", "data.csv", "text/csv", 8L), (attachment.Id, attachment.Name, attachment.ContentType, attachment.Size!.Value));
        Assert.Equal("summarize", received.Text);
        await using var content = await received.AttachmentSource!.OpenAsync(attachment, TestContext.Current.CancellationToken);
        using var reader = new StreamReader(content);
        Assert.Equal("a,b\n1,2\n", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShouldRefuseTheFile_WhenItIsOverTheTwentyMegabytesABotMayDownload()
    {
        var source = new TelegramAttachmentSource(() => _api, new Dictionary<string, string> { ["u1"] = "file-1" });
        var large = new InboundAttachment { Id = "u1", Name = "big.bin", Size = TelegramAttachmentSource.MaxDownloadBytes + 1 };

        var refusal = await Assert.ThrowsAsync<AttachmentRefusedException>(() => source.OpenAsync(large, TestContext.Current.CancellationToken));

        Assert.Contains("20 MB", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldRefuseTheFile_WhenTelegramSaysItIsTooBigWithoutItsSizeAnnounced()
    {
        _api.OpenFailure = new TelegramApiException(400, "Bad Request: file is too big");
        var source = new TelegramAttachmentSource(() => _api, new Dictionary<string, string> { ["u1"] = "file-1" });

        var refusal = await Assert.ThrowsAsync<AttachmentRefusedException>(
            () => source.OpenAsync(new InboundAttachment { Id = "u1", Name = "big.bin" }, TestContext.Current.CancellationToken));

        Assert.Contains("20 MB", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldTakeTheLargestSize_WhenAMessageCarriesAPhoto()
    {
        var message = Text("look", Person);
        message.Photo =
        [
            new PhotoSize { FileId = "small", FileUniqueId = "s", Width = 90, Height = 90, FileSize = 1000 },
            new PhotoSize { FileId = "large", FileUniqueId = "l", Width = 1280, Height = 1280, FileSize = 90000 },
        ];

        var file = Assert.Single(TelegramChannel.FilesOf(message));

        Assert.Equal("large", file.FileId);
        Assert.Equal("image/jpeg", file.Attachment.ContentType);
    }

    [Fact]
    public async Task ShouldRefuseRequestsWithoutTheSecret_WhenItReceivesByWebhook()
    {
        var secretVariable = $"ORKEON_TEST_TELEGRAM_SECRET_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(secretVariable, "s3cret-value");
        try
        {
            Uri? address = null;
            (_channel, _) = await LoopbackPorts.StartAsync(
                port =>
                {
                    address = new Uri(LoopbackPorts.BaseAddress(port), "telegram/");
                    var channel = new TelegramChannel(
                        Microsoft.Extensions.Options.Options.Create(Options() with
                        {
                            Mode = TelegramReceiveMode.Webhook,
                            Webhook = new TelegramWebhookOptions
                            {
                                Prefix = address.AbsoluteUri,
                                PublicUrl = "https://bot.example.org/telegram",
                                SecretEnvironmentVariable = secretVariable,
                            },
                        }),
                        NullLogger<TelegramChannel>.Instance,
                        api: _ => _api,
                        spacing: TimeSpan.Zero);
                    return channel;
                },
                (channel, _) =>
                {
                    channel.Bind();
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken);
            _running = _channel.RunAsync(
                (message, _) =>
                {
                    _received.Enqueue(message);
                    return Task.CompletedTask;
                },
                _stop.Token);
            await Polling.WaitUntilAsync(() => _api.Webhook is not null);
            Assert.Equal(("https://bot.example.org/telegram", "s3cret-value"), _api.Webhook);

            using var http = new HttpClient();
            var body = """{"update_id":1,"message":{"message_id":5,"date":1700000000,"chat":{"id":123456789,"type":"private"},"from":{"id":123456789,"is_bot":false,"first_name":"Ada"},"text":"by webhook"}}""";

            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var without = await http.PostAsync(address, content, TestContext.Current.CancellationToken);
            using var wrong = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            wrong.Headers.Add(TelegramWebhookListener.SecretHeader, "guess");
            using var refused = await http.SendAsync(wrong, TestContext.Current.CancellationToken);
            using var right = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            right.Headers.Add(TelegramWebhookListener.SecretHeader, "s3cret-value");
            using var accepted = await http.SendAsync(right, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Forbidden, without.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Equal("by webhook", (await ReceivedAsync()).Text);
            Assert.Single(_received);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretVariable, null);
        }
    }
}
