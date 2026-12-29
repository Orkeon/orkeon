namespace Orkeon.Host.Gateway;

/// <summary>
/// Reads the files of one Telegram message through the Bot API (<c>getFile</c>, then the file's download). Telegram's
/// servers hand a bot 20 MB at most: a larger file is refused before it is asked for.
/// </summary>
internal sealed class TelegramAttachmentSource : IAttachmentSource
{
    /// <summary>The largest file Telegram lets a bot download.</summary>
    public const long MaxDownloadBytes = 20L * 1000 * 1000;

    private readonly Func<ITelegramBotApi> _api;
    private readonly IReadOnlyDictionary<string, string> _fileIds;

    /// <summary>Builds the source over the API and the Telegram file id of each file, by its identifier.</summary>
    public TelegramAttachmentSource(Func<ITelegramBotApi> api, IReadOnlyDictionary<string, string> fileIds)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _fileIds = fileIds ?? throw new ArgumentNullException(nameof(fileIds));
    }

    /// <inheritdoc />
    public async Task<Stream> OpenAsync(InboundAttachment attachment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (!_fileIds.TryGetValue(attachment.Id, out var fileId))
            throw new IOException("The file is not one of this message.");
        if (attachment.Size > MaxDownloadBytes)
            throw new AttachmentRefusedException("Telegram lets a bot download 20 MB at most");

        try
        {
            return await _api().OpenFileAsync(fileId, ct).ConfigureAwait(false);
        }
        catch (TelegramApiException ex) when (ex.Code == 400 && ex.Description.Contains("too big", StringComparison.OrdinalIgnoreCase))
        {
            throw new AttachmentRefusedException("Telegram lets a bot download 20 MB at most");
        }
    }
}
