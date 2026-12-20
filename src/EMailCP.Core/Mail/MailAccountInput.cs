using System.ComponentModel.DataAnnotations;
using EMailCP.Core.Data;

namespace EMailCP.Core.Mail;

/// <summary>What the user can fill in for a mail account. Validated by the portal and again by the service.</summary>
public sealed class MailAccountInput : IValidatableObject
{
    [Required, StringLength(100)]
    [Display(Name = "Name")]
    public string DisplayName { get; set; } = "";

    [Required, EmailAddress, StringLength(254)]
    [Display(Name = "E-mail address")]
    public string EmailAddress { get; set; } = "";

    [EnumDataType(typeof(IncomingProtocol))]
    [Display(Name = "Protocol")]
    public IncomingProtocol Protocol { get; set; } = IncomingProtocol.Imap;

    [Required, StringLength(253)]
    [Display(Name = "Server")]
    public string IncomingHost { get; set; } = "";

    [Range(1, 65535)]
    [Display(Name = "Port")]
    public int IncomingPort { get; set; } = 993;

    [EnumDataType(typeof(ConnectionSecurity))]
    [Display(Name = "Encryption")]
    public ConnectionSecurity IncomingSecurity { get; set; } = ConnectionSecurity.Tls;

    [Required, StringLength(254)]
    [Display(Name = "User name")]
    public string IncomingUsername { get; set; } = "";

    /// <summary>Empty when editing means: keep the stored password.</summary>
    [StringLength(1024), DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string? IncomingPassword { get; set; }

    /// <summary>The provider where the user signed in. Only shown, never stored.</summary>
    public string? SignedInWith { get; set; }

    [StringLength(1000)]
    [Display(Name = "Folders")]
    public string? Folders { get; set; } = "INBOX";

    [StringLength(253)]
    [Display(Name = "Server")]
    public string? SmtpHost { get; set; }

    [Range(1, 65535)]
    [Display(Name = "Port")]
    public int SmtpPort { get; set; } = 465;

    [EnumDataType(typeof(ConnectionSecurity))]
    [Display(Name = "Encryption")]
    public ConnectionSecurity SmtpSecurity { get; set; } = ConnectionSecurity.Tls;

    [StringLength(254)]
    [Display(Name = "User name")]
    public string? SmtpUsername { get; set; }

    [StringLength(1024), DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string? SmtpPassword { get; set; }

    [Display(Name = "Allow AI clients to send mail from this account")]
    public bool SendEnabled { get; set; }

    [StringLength(4000)]
    [Display(Name = "Only to these recipients")]
    public string? AllowedRecipients { get; set; }

    [Display(Name = "Put a copy of sent mail in the Sent folder")]
    public bool SaveSentCopy { get; set; }

    [Display(Name = "Allow AI clients to save drafts in this account")]
    public bool DraftsEnabled { get; set; }

    [StringLength(200)]
    [Display(Name = "Drafts folder")]
    public string? DraftsFolder { get; set; }

    [StringLength(200)]
    [Display(Name = "Sent folder")]
    public string? SentFolder { get; set; }

    [Display(Name = "Account is active")]
    public bool IsEnabled { get; set; } = true;

    [Range(1, 1440)]
    [Display(Name = "Check every (minutes)")]
    public int CheckIntervalMinutes { get; set; } = MailAccount.DefaultCheckIntervalMinutes;

    [Range(1, 90)]
    [Display(Name = "Keep mail for (days)")]
    public int RetentionDays { get; set; } = MailAccount.DefaultRetentionDays;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsHost(IncomingHost))
        {
            yield return new ValidationResult("Enter a host name or IP address, without http:// or a port.", [nameof(IncomingHost)]);
        }

        if (!string.IsNullOrWhiteSpace(SmtpHost) && !IsHost(SmtpHost))
        {
            yield return new ValidationResult("Enter a host name or IP address, without http:// or a port.", [nameof(SmtpHost)]);
        }

        if (SendEnabled && string.IsNullOrWhiteSpace(SmtpHost))
        {
            yield return new ValidationResult("Enter an outgoing server before you allow sending.", [nameof(SmtpHost)]);
        }

        if (Protocol == IncomingProtocol.Pop3 && (DraftsEnabled || SaveSentCopy))
        {
            yield return new ValidationResult("Drafts and copies of sent mail need IMAP. POP3 has no folders.", [nameof(Protocol)]);
        }

        var recipients = new MailAccount { AllowedRecipients = AllowedRecipients ?? "" }.RecipientList();
        if (recipients.FirstOrDefault(r => !IsRecipient(r)) is { } wrong)
        {
            yield return new ValidationResult(
                $"\"{wrong}\" is not an address such as ann@example.com or a domain such as example.com.", [nameof(AllowedRecipients)]);
        }
    }

    private static bool IsRecipient(string value)
    {
        var at = value.LastIndexOf('@');
        var domain = value[(at + 1)..];
        return domain.Contains('.', StringComparison.Ordinal) && Uri.CheckHostName(domain) == UriHostNameType.Dns
            && (at <= 0 || !value[..at].Contains('@', StringComparison.Ordinal));
    }

    private static bool IsHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host.Trim()) != UriHostNameType.Unknown;

    public static MailAccountInput From(MailAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new MailAccountInput
        {
            DisplayName = account.DisplayName,
            EmailAddress = account.EmailAddress,
            Protocol = account.Protocol,
            IncomingHost = account.IncomingHost,
            IncomingPort = account.IncomingPort,
            IncomingSecurity = account.IncomingSecurity,
            IncomingUsername = account.IncomingUsername,
            SignedInWith = account.Login?.Provider,
            Folders = account.Folders,
            SmtpHost = account.SmtpHost,
            SmtpPort = account.SmtpPort,
            SmtpSecurity = account.SmtpSecurity,
            SmtpUsername = account.SmtpUsername,
            SendEnabled = account.SendEnabled,
            AllowedRecipients = account.AllowedRecipients,
            SaveSentCopy = account.SaveSentCopy,
            DraftsEnabled = account.DraftsEnabled,
            DraftsFolder = account.DraftsFolder,
            SentFolder = account.SentFolder,
            IsEnabled = account.IsEnabled,
            CheckIntervalMinutes = account.CheckIntervalMinutes,
            RetentionDays = account.RetentionDays,
        };
    }
}
