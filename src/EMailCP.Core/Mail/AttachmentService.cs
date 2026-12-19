using System.Globalization;
using System.Text;
using EMailCP.Core.Data;
using MailKit;
using MailKit.Net.Pop3;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace EMailCP.Core.Mail;

/// <param name="Text">The decoded text for text files, otherwise null.</param>
public sealed record AttachmentFile(string Name, string ContentType, ReadOnlyMemory<byte> Content, string? Text);

/// <summary>
/// Downloads one attachment from the mail server when somebody asks for it. Nothing is stored here and nothing
/// changes in the mailbox. The message must be in the cache of the user, which decides what is accessible.
/// </summary>
public sealed partial class AttachmentService(
    MailQueryService query, MailConnector connector, IOptions<MailOptions> options, ILogger<AttachmentService> logger)
{
    private const int MaxNameLength = 150;
    private const int MaxParallel = 4;
    private const string Gone = "The message is no longer in the mailbox.";

    // Content is held in memory, and mail providers limit the number of connections.
    private static readonly SemaphoreSlim Slots = new(MaxParallel);

    private readonly MailOptions _options = options.Value;

    /// <param name="number">Position in the list of attachments of the message, starting at 1.</param>
    /// <exception cref="MailRuleException">The attachment does not exist, is too large or cannot be downloaded.</exception>
    public async Task<AttachmentFile> GetAsync(Guid userId, Guid messageId, int number, CancellationToken ct)
    {
        var message = await query.FindAsync(userId, messageId, ct)
            ?? throw new MailRuleException("This message does not exist, or is no longer in the cache.");
        var count = message.AttachmentList().Length;
        if (number < 1 || number > count)
        {
            throw new MailRuleException(count == 0
                ? "This message has no attachments."
                : $"This message has no attachment {number}. Use a number from 1 to {count}.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.CheckTimeoutSeconds));
        try
        {
            await Slots.WaitAsync(timeout.Token);
            try
            {
                return message.MailAccount!.Protocol == IncomingProtocol.Pop3
                    ? await FromPop3Async(message, number - 1, timeout.Token)
                    : await FromImapAsync(message, number - 1, timeout.Token);
            }
            finally
            {
                Slots.Release();
            }
        }
        catch (Exception ex) when (ex is not MailRuleException && !ct.IsCancellationRequested)
        {
            LogFailed(logger, ex, message.MailAccountId);
            throw new MailRuleException("The attachment could not be downloaded. " + (ex is FormatException
                || ex.InnerException is FormatException ? "The message is damaged." : MailErrors.Describe(ex)));
        }
    }

    private async Task<AttachmentFile> FromImapAsync(CachedMessage message, int index, CancellationToken ct)
    {
        using var imap = await connector.ImapAsync(message.MailAccount!, ct);
        var folder = await MailReceiver.FolderAsync(imap, message.Folder, ct);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        // After a change of UIDVALIDITY the same number can be another message.
        var key = message.RemoteId.Split(':');
        if (key.Length != 2 || key[0] != folder.UidValidity.ToString(CultureInfo.InvariantCulture)
            || !UniqueId.TryParse(key[1], out var uid))
        {
            throw new MailRuleException(Gone);
        }

        var found = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, ct);
        var part = found.FirstOrDefault(i => i.UniqueId == uid)?.Attachments.ElementAtOrDefault(index)
            ?? throw new MailRuleException(Gone);

        // The size on the server includes the transfer encoding; base64 with line ends adds 37%.
        if (part.Octets > _options.MaxAttachmentBytes * 1.4)
        {
            throw TooLarge();
        }

        using var entity = await folder.GetBodyPartAsync(uid, part, ct);
        var file = await ReadAsync(entity, part.FileName, ct);
        await imap.DisconnectAsync(true, ct);
        return file;
    }

    private async Task<AttachmentFile> FromPop3Async(CachedMessage message, int index, CancellationToken ct)
    {
        using var pop = await connector.Pop3Async(message.MailAccount!, ct);
        var position = pop.Count == 0 ? -1 : (await pop.GetMessageUidsAsync(ct)).IndexOf(message.RemoteId);
        if (position < 0)
        {
            throw new MailRuleException(Gone);
        }

        if (await pop.GetMessageSizeAsync(position, ct) > _options.MaxMessageBytes)
        {
            throw TooLarge();
        }

        // POP3 can only transfer whole messages.
        using var full = await pop.GetMessageAsync(position, ct);
        var entity = full.Attachments.ElementAtOrDefault(index) ?? throw new MailRuleException(Gone);
        var file = await ReadAsync(entity, null, ct);
        await pop.DisconnectAsync(true, ct);
        return file;
    }

    private async Task<AttachmentFile> ReadAsync(MimeEntity entity, string? name, CancellationToken ct)
    {
        using var content = new MemoryStream();
        if (entity is MessagePart { Message: { } attached })
        {
            await attached.WriteToAsync(content, ct);
        }
        else if (entity is MimePart { Content: { } encoded })
        {
            await encoded.DecodeToAsync(content, ct);
        }

        if (content.Length > _options.MaxAttachmentBytes)
        {
            throw TooLarge();
        }

        var bytes = content.ToArray();
        var type = entity.ContentType.MimeType.ToLowerInvariant();
        var text = entity is TextPart part
            ? part.Text
            : type is "application/json" or "application/xml" or "message/rfc822" ? Encoding.UTF8.GetString(bytes) : null;
        return new AttachmentFile(
            CleanName(name ?? entity.ContentDisposition?.FileName ?? entity.ContentType.Name), type, bytes, text);
    }

    private MailRuleException TooLarge() =>
        new($"The attachment is larger than the limit of {_options.MaxAttachmentBytes / 1024} KB.");

    /// <summary>
    /// Names come from strangers or from a model: no folders, and no invisible characters, which can make
    /// "fdp.exe" look like "exe.pdf".
    /// </summary>
    internal static string CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)
            && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
        clean = clean[(clean.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        if (clean.Length > MaxNameLength)
        {
            // Keep the end: that is where the file type is.
            clean = clean[^MaxNameLength..];
        }

        return clean.Trim('.', ' ').Length == 0 ? "unnamed" : clean;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Downloading an attachment from mail account {AccountId} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid accountId);
}
