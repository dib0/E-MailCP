namespace EMailCP.Core.Data;

/// <summary>Audit record for each attempt by an AI client to send mail. The body is deliberately not stored.</summary>
public sealed class SentMailLog
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }

    /// <summary>No foreign key: the record must outlive the mail account.</summary>
    public Guid MailAccountId { get; set; }
    public string FromAddress { get; set; } = "";
    public string Recipients { get; set; } = "";
    public string Subject { get; set; } = "";

    /// <summary>Names of the attached files, separated by commas.</summary>
    public string Attachments { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
}
