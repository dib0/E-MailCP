using EMailCP.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;

namespace EMailCP.Core.Mail;

public sealed record SendRequest
{
    public required Guid AccountId { get; init; }
    public IReadOnlyList<string> To { get; init; } = [];
    public IReadOnlyList<string> Cc { get; init; } = [];
    public IReadOnlyList<string> Bcc { get; init; } = [];
    public string? Subject { get; init; }
    public required string Body { get; init; }
    public Guid? ReplyToMessageId { get; init; }
    public IReadOnlyList<OutgoingAttachment> Attachments { get; init; } = [];
    public string ClientName { get; init; } = "";
}

/// <summary>Either new content with a name, or a reference to an attachment of a received message.</summary>
public sealed record OutgoingAttachment
{
    public string? FileName { get; init; }
    public string? ContentType { get; init; }
    public ReadOnlyMemory<byte>? Content { get; init; }
    public Guid? FromMessageId { get; init; }
    public int Number { get; init; }
}

public sealed record SentMessage(
    string From, IReadOnlyList<string> Recipients, string Subject, string MessageId, IReadOnlyList<string> Attachments,
    string? Warning = null);

public sealed record SavedDraft(string Folder, string Subject, IReadOnlyList<string> Recipients, IReadOnlyList<string> Attachments);

/// <summary>Sends plain text mail for AI clients, or saves it as a draft. All rules are enforced here, whatever the caller claims.</summary>
public sealed partial class MailSender(
    AppDbContext db,
    MailConnector connector,
    AttachmentService attachments,
    MailboxWriter mailbox,
    ChangeRecorder recorder,
    IOptions<MailOptions> options,
    TimeProvider time,
    ILogger<MailSender> logger)
{
    private const int MaxSubjectLength = 500;
    private const int MaxReferences = 50;

    // Serialises "count, then register", so parallel calls cannot slip past the hourly limit.
    private static readonly SemaphoreSlim RegisterLock = new(1);

    private readonly MailOptions _options = options.Value;

    /// <summary>True when the user allows sending for at least one active account.</summary>
    public Task<bool> AnySendableAsync(Guid userId, CancellationToken ct) =>
        db.MailAccounts.AnyAsync(a => a.UserId == userId && a.IsEnabled && a.SendEnabled, ct);

    /// <summary>True when the user allows drafts for at least one active account.</summary>
    public Task<bool> AnyDraftableAsync(Guid userId, CancellationToken ct) =>
        db.MailAccounts.AnyAsync(a => a.UserId == userId && a.IsEnabled && a.DraftsEnabled, ct);

    /// <summary>Saves a message that the user can finish and send. Nobody receives anything.</summary>
    /// <exception cref="RuleException">The request is refused or the mail server did not accept it.</exception>
    public async Task<SavedDraft> SaveDraftAsync(Guid userId, SendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await AccountAsync(userId, request, ct);
        if (!account.DraftsEnabled)
        {
            throw new MailRuleException("Drafts are turned off for this account. The user can turn them on in the portal.");
        }

        using var message = await BuildAsync(account, request, isDraft: true, ct);
        var folder = "";
        var change = new Change(userId, account.Id, request.ClientName, "Draft saved", account.EmailAddress, message.Subject ?? "");
        await recorder.RunAsync(change, _options.MaxSendsPerHour, async () =>
        {
            try
            {
                folder = await mailbox.SaveDraftAsync(account, message, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogFailed(logger, ex, account.Id);
                throw new MailRuleException($"The draft was not saved. {MailErrors.Describe(ex)}");
            }
        }, ct);
        return new SavedDraft(folder, message.Subject ?? "", Recipients(message), Files(message));
    }

    /// <exception cref="MailRuleException">The request is refused or the mail server did not accept it.</exception>
    public async Task<SentMessage> SendAsync(Guid userId, SendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var account = await AccountAsync(userId, request, ct);
        if (!account.SendEnabled)
        {
            throw new MailRuleException("Sending is turned off for this account. The user can turn it on in the portal.");
        }

        using var message = await BuildAsync(account, request, isDraft: false, ct);
        var files = Files(message);
        var recipients = Recipients(message);
        if (recipients.Find(r => !account.MaySendTo(r)) is { } refused)
        {
            throw new MailRuleException($"The user does not allow sending to {refused} from this account. Nobody received the message.");
        }

        var logId = await RegisterAsync(userId, account, message.Subject ?? "", recipients, files, request.ClientName, ct);

        try
        {
            await TransmitAsync(account, message, ct);
        }
        catch (Exception ex)
        {
            LogFailed(logger, ex, account.Id);
            var reason = MailErrors.Describe(ex);
            await FinishAsync(logId, false, reason);
            throw new MailRuleException($"The message was not sent. {reason}");
        }

        await FinishAsync(logId, true, null);
        return new SentMessage(account.EmailAddress, recipients, message.Subject ?? "", message.MessageId ?? "", files,
            account.SaveSentCopy ? await SaveCopyAsync(account, message) : null);
    }

    private async Task<MailAccount> AccountAsync(Guid userId, SendRequest request, CancellationToken ct) =>
        await db.MailAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == request.AccountId && a.UserId == userId && a.IsEnabled, ct)
            ?? throw new MailRuleException("Unknown mail account.");

    private static List<string> Recipients(MimeMessage message) =>
        message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes).Select(m => m.Address).ToList();

    private static List<string> Files(MimeMessage message) =>
        message.Attachments.Select(a => a.ContentDisposition?.FileName ?? "").ToList();

    /// <summary>
    /// The mail is already sent, so a problem here is only a warning. An error would make the client send it again.
    /// </summary>
    private async Task<string?> SaveCopyAsync(MailAccount account, MimeMessage message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.CheckTimeoutSeconds));
        try
        {
            await mailbox.SaveSentAsync(account, message, timeout.Token);
            return null;
        }
        catch (Exception ex)
        {
            LogCopyFailed(logger, ex, account.Id);
            return $"The message was sent, but there is no copy in the Sent folder. {MailErrors.Describe(ex)}";
        }
    }

    private async Task TransmitAsync(MailAccount account, MimeMessage message, CancellationToken ct)
    {
        using var smtp = await connector.SmtpAsync(account, ct);

        // With a plain SendRequest one refused recipient stops the whole message, so a retry never sends duplicates.
        await smtp.SendAsync(new MailKit.SendRequest(message), ct);
        try
        {
            await smtp.DisconnectAsync(true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException or MailKit.CommandException)
        {
            // The mail is already accepted. Reporting an error now would make the client send it twice.
            LogDisconnect(logger, ex, account.Id);
        }
    }

    private async Task<MimeMessage> BuildAsync(
        MailAccount account, SendRequest request, bool isDraft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > _options.MaxBodyChars)
        {
            throw new MailRuleException($"The body must have between 1 and {_options.MaxBodyChars} characters.");
        }

        var message = new MimeMessage();
        try
        {
            message.From.Add(new MailboxAddress(account.DisplayName, account.EmailAddress));
            AddRecipients(message.To, request.To);
            AddRecipients(message.Cc, request.Cc);
            AddRecipients(message.Bcc, request.Bcc);
            var count = message.To.Count + message.Cc.Count + message.Bcc.Count;
            if ((count == 0 && !isDraft) || count > _options.MaxRecipients)
            {
                throw new MailRuleException($"Give between 1 and {_options.MaxRecipients} recipients.");
            }

            var subject = (request.Subject ?? "").ReplaceLineEndings(" ").Trim();
            if (request.ReplyToMessageId is { } replyTo)
            {
                var original = await db.Messages.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == replyTo && m.MailAccountId == account.Id, ct)
                    ?? throw new MailRuleException("The message to reply to is not in the cache of this account.");
                if (IsSafeId(original.InternetMessageId))
                {
                    message.InReplyTo = original.InternetMessageId;
                    message.References.AddRange((original.References ?? "").Split(' ').Where(IsSafeId).TakeLast(MaxReferences));
                    message.References.Add(original.InternetMessageId!);
                }

                if (subject.Length == 0)
                {
                    subject = original.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                        ? original.Subject
                        : $"Re: {original.Subject}";
                }
            }

            if (subject.Length is 0 or > MaxSubjectLength)
            {
                throw new MailRuleException($"The subject must have between 1 and {MaxSubjectLength} characters.");
            }

            message.Subject = subject;
            message.Date = time.GetUtcNow();
            message.Body = await BodyAsync(account.UserId, request, ct);
            return message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    /// <summary>Ids come from received mail. Anything unusual could break out of the header of the reply.</summary>
    private static bool IsSafeId(string? id) =>
        id is { Length: > 0 and <= 500 }
        && id.All(c => c is > ' ' and <= '~' and not ('<' or '>'))
        && MimeUtils.ParseMessageId($"<{id}>") == id;

    private async Task<MimeEntity> BodyAsync(Guid userId, SendRequest request, CancellationToken ct)
    {
        var text = new TextPart("plain") { Text = request.Body };
        var wanted = request.Attachments ?? [];
        if (wanted.Count == 0)
        {
            return text;
        }

        if (wanted.Count > _options.MaxAttachments)
        {
            throw new MailRuleException($"Attach at most {_options.MaxAttachments} files.");
        }

        var body = new Multipart("mixed") { text };
        try
        {
            long total = 0;
            foreach (var item in wanted)
            {
                var (name, type, content) = await ResolveAsync(userId, item, ct);
                total += content.Length;
                if (total > _options.MaxAttachmentBytes)
                {
                    throw new MailRuleException($"The attachments are larger than the limit of {_options.MaxAttachmentBytes / 1024} KB.");
                }

                body.Add(new MimePart(type)
                {
                    Content = new MimeContent(new MemoryStream(content.ToArray(), writable: false)),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    FileName = name,
                });
            }

            return body;
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private async Task<(string Name, ContentType Type, ReadOnlyMemory<byte> Content)> ResolveAsync(
        Guid userId, OutgoingAttachment? item, CancellationToken ct)
    {
        if (item is null || item.Content is null == item.FromMessageId is null)
        {
            throw new MailRuleException("Give each attachment either content or the message to take it from, not both.");
        }

        if (item.FromMessageId is { } messageId)
        {
            // Goes through the same checks as reading, so only the user's own mail can be forwarded.
            var file = await attachments.GetAsync(userId, messageId, item.Number, ct);
            var newName = string.IsNullOrWhiteSpace(item.FileName) ? file.Name : AttachmentService.CleanName(item.FileName);
            return (newName, SafeType(file.ContentType, newName), file.Content);
        }

        if (string.IsNullOrWhiteSpace(item.FileName))
        {
            throw new MailRuleException("Give each attachment a file name.");
        }

        var name = AttachmentService.CleanName(item.FileName);
        return (name, SafeType(item.ContentType, name), item.Content!.Value);
    }

    private static ContentType SafeType(string? wanted, string fileName)
    {
        var value = string.IsNullOrWhiteSpace(wanted) ? MimeTypes.GetMimeType(fileName) : wanted;

        // Containers have a structure of their own and may not be sent as a plain file.
        return ContentType.TryParse(value, out var type) && type.MediaType.ToLowerInvariant() is not ("multipart" or "message")
            ? new ContentType(type.MediaType, type.MediaSubtype)
            : new ContentType("application", "octet-stream");
    }

    private static void AddRecipients(InternetAddressList list, IReadOnlyList<string>? addresses)
    {
        foreach (var address in addresses ?? [])
        {
            list.Add(ParseAddress(address)
                ?? throw new MailRuleException("One of the recipients is not a valid e-mail address."));
        }
    }

    /// <summary>Null when the text is not exactly one address.</summary>
    internal static MailboxAddress? ParseAddress(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && !text.AsSpan().ContainsAny('\r', '\n')
        && MailboxAddress.TryParse(text, out var mailbox)
        && mailbox.Address.IndexOf('@', StringComparison.Ordinal) > 0
        && !mailbox.Address.EndsWith('@') ? mailbox : null;

    /// <summary>Writes the audit record before sending, so an attempt is on file even if the server crashes halfway.</summary>
    private async Task<long> RegisterAsync(Guid userId, MailAccount account, string subject,
        List<string> recipients, List<string> files, string clientName, CancellationToken ct)
    {
        await RegisterLock.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            var hourAgo = now.AddHours(-1);
            if (await db.SentMail.CountAsync(s => s.MailAccountId == account.Id && s.CreatedUtc > hourAgo, ct)
                >= _options.MaxSendsPerHour)
            {
                throw new MailRuleException($"The limit of {_options.MaxSendsPerHour} messages per hour is reached.");
            }

            var log = new SentMailLog
            {
                UserId = userId,
                MailAccountId = account.Id,
                FromAddress = account.EmailAddress,
                Recipients = string.Join(", ", recipients),
                Subject = subject,
                Attachments = string.Join(", ", files),
                ClientName = clientName,
                CreatedUtc = now,
                Error = "Interrupted before the result was known.",
            };
            db.SentMail.Add(log);
            await db.SaveChangesAsync(ct);
            return log.Id;
        }
        finally
        {
            RegisterLock.Release();
        }
    }

    // No cancellation here: the outcome must be recorded even when the client has gone away.
    private Task<int> FinishAsync(long id, bool succeeded, string? error) =>
        db.SentMail.Where(s => s.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(l => l.Succeeded, succeeded)
            .SetProperty(l => l.Error, error), CancellationToken.None);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending from mail account {AccountId} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving a copy of sent mail of account {AccountId} failed")]
    private static partial void LogCopyFailed(ILogger logger, Exception exception, Guid accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "SMTP server of account {AccountId} closed the connection early")]
    private static partial void LogDisconnect(ILogger logger, Exception exception, Guid accountId);
}
