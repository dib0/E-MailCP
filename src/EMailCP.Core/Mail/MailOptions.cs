using System.ComponentModel.DataAnnotations;

namespace EMailCP.Core.Mail;

/// <summary>Server wide safety limits (configuration section "Mail"). Interval and retention are set per account.</summary>
public sealed class MailOptions
{
    public const string Section = "Mail";

    /// <summary>How often the worker looks for accounts that are due.</summary>
    [Range(1, 3600)] public int PollSeconds { get; set; } = 15;
    [Range(1, 32)] public int ParallelChecks { get; set; } = 4;
    [Range(5, 3600)] public int CheckTimeoutSeconds { get; set; } = 120;

    /// <summary>New messages per folder per check. The rest follows at the next check.</summary>
    [Range(1, 5000)] public int MaxNewMessagesPerCheck { get; set; } = 200;

    /// <summary>Larger messages are cached without their body.</summary>
    [Range(1024, 200 * 1024 * 1024)] public long MaxMessageBytes { get; set; } = 25 * 1024 * 1024;
    [Range(1000, 5_000_000)] public int MaxBodyChars { get; set; } = 200_000;

    /// <summary>For one download, and for all attachments of one sent message together. Base64 must fit in a 30 MB request.</summary>
    [Range(1024, 20 * 1024 * 1024)] public int MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;
    [Range(0, 100)] public int MaxAttachments { get; set; } = 10;

    [Range(1, 10_000)] public int MaxSendsPerHour { get; set; } = 30;
    [Range(1, 500)] public int MaxRecipients { get; set; } = 25;
}
