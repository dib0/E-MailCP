namespace EMailCP.Core.Data;

/// <summary>Local copy of a message. Can always be rebuilt from the mail server, which stays the source of truth.</summary>
public sealed class CachedMessage
{
    public Guid Id { get; set; }
    public Guid MailAccountId { get; set; }
    public MailAccount? MailAccount { get; set; }

    public string Folder { get; set; } = "INBOX";

    /// <summary>Stable server side key: "uidvalidity:uid" for IMAP, the UIDL for POP3.</summary>
    public string RemoteId { get; set; } = "";

    public string? InternetMessageId { get; set; }
    public string? References { get; set; }
    public string Subject { get; set; } = "";
    public string From { get; set; } = "";
    public string? ReplyTo { get; set; }
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public DateTime ReceivedUtc { get; set; }
    public bool IsRead { get; set; }
    public long SizeBytes { get; set; }
    public string Body { get; set; } = "";
    public bool BodyTruncated { get; set; }

    /// <summary>One "name (type, size)" line per attachment. The content is not stored.</summary>
    public string Attachments { get; set; } = "";

    public string[] AttachmentList() => Attachments.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
