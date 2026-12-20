namespace EMailCP.Core.Data;

public enum IncomingProtocol
{
    Imap = 0,
    Pop3 = 1,
}

public enum ConnectionSecurity
{
    /// <summary>TLS from the first byte (ports 993, 995, 465).</summary>
    Tls = 0,

    /// <summary>Plain connection that must upgrade to TLS; fails if the server does not support it.</summary>
    StartTls = 1,

    /// <summary>No encryption. Only meant for servers on a trusted local network.</summary>
    None = 2,
}

/// <summary>A mailbox that belongs to one user: how to read it and, optionally, how to send from it.</summary>
public sealed class MailAccount
{
    public const int DefaultCheckIntervalMinutes = 5;
    public const int DefaultRetentionDays = 2;

    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }

    public string DisplayName { get; set; } = "";
    public string EmailAddress { get; set; } = "";

    public IncomingProtocol Protocol { get; set; }
    public string IncomingHost { get; set; } = "";
    public int IncomingPort { get; set; }
    public ConnectionSecurity IncomingSecurity { get; set; }
    public string IncomingUsername { get; set; } = "";

    /// <summary>Encrypted with the data protection keys; never shown in the portal or over MCP.</summary>
    public string IncomingPasswordProtected { get; set; } = "";

    /// <summary>Set when the user signed in at the provider. There is no password then, and the servers are fixed.</summary>
    public Guid? LoginId { get; set; }
    public ExternalLogin? Login { get; set; }

    /// <summary>IMAP folders to check, separated by commas. Ignored for POP3.</summary>
    public string Folders { get; set; } = "INBOX";

    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; }
    public ConnectionSecurity SmtpSecurity { get; set; }

    /// <summary>Empty means: use the incoming user name and password.</summary>
    public string? SmtpUsername { get; set; }
    public string? SmtpPasswordProtected { get; set; }

    /// <summary>Off by default. AI clients can only send from this account when the user turns this on.</summary>
    public bool SendEnabled { get; set; }

    /// <summary>Addresses and domains AI clients may send to, separated by commas. Empty means everyone.</summary>
    public string AllowedRecipients { get; set; } = "";

    /// <summary>Off by default. Lets AI clients add messages to the Drafts folder (IMAP only).</summary>
    public bool DraftsEnabled { get; set; }

    /// <summary>Puts a copy of mail sent by AI clients in the Sent folder (IMAP only). Some providers do this themselves.</summary>
    public bool SaveSentCopy { get; set; }

    /// <summary>Empty means: find the folder automatically.</summary>
    public string? DraftsFolder { get; set; }
    public string? SentFolder { get; set; }

    /// <summary>When false the account is not checked and is invisible to AI clients.</summary>
    public bool IsEnabled { get; set; } = true;

    public int CheckIntervalMinutes { get; set; } = DefaultCheckIntervalMinutes;
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    public DateTime NextCheckUtc { get; set; }
    public DateTime? LastCheckUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }

    public List<CachedMessage> Messages { get; } = [];

    public IReadOnlyList<string> RecipientList() => AllowedRecipients
        .Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>True when AI clients may send to this address. A domain in the list does not include its subdomains.</summary>
    public bool MaySendTo(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var allowed = RecipientList();
        var domain = address[(address.LastIndexOf('@') + 1)..];
        return allowed.Count == 0 || allowed.Any(a => a.LastIndexOf('@') > 0
            ? a.Equals(address, StringComparison.OrdinalIgnoreCase)
            : a.TrimStart('@').Equals(domain, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> FolderList()
    {
        if (Protocol == IncomingProtocol.Pop3)
        {
            return ["INBOX"];
        }

        var folders = (Folders ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return folders.Length == 0 ? ["INBOX"] : folders;
    }
}
