using EMailCP.Core.Data;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;

namespace EMailCP.Core.Mail;

/// <summary>
/// Adds messages to the Drafts or Sent folder. The only code that writes to a mailbox: it never changes, moves or
/// deletes what is already there.
/// </summary>
public sealed class MailboxWriter(MailConnector connector)
{
    private static readonly string[] DraftNames = ["Drafts", "INBOX.Drafts", "INBOX/Drafts"];
    private static readonly string[] SentNames = ["Sent", "INBOX.Sent", "INBOX/Sent", "Sent Items", "Sent Messages"];

    /// <returns>The full name of the folder.</returns>
    public Task<string> SaveDraftAsync(MailAccount account, MimeMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        return AppendAsync(account, message, account.DraftsFolder, SpecialFolder.Drafts, DraftNames,
            MessageFlags.Draft | MessageFlags.Seen, ct);
    }

    /// <returns>The full name of the folder.</returns>
    public Task<string> SaveSentAsync(MailAccount account, MimeMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        return AppendAsync(account, message, account.SentFolder, SpecialFolder.Sent, SentNames, MessageFlags.Seen, ct);
    }

    private async Task<string> AppendAsync(MailAccount account, MimeMessage message, string? configured,
        SpecialFolder kind, string[] usualNames, MessageFlags flags, CancellationToken ct)
    {
        using var imap = await connector.ImapAsync(account, ct);
        var folder = await FindAsync(imap, configured, kind, usualNames, ct)
            ?? throw new MailRuleException($"The folder for {(kind == SpecialFolder.Drafts ? "drafts" : "sent mail")} was not found. "
                + "The user can enter its name at the mail account.");
        await folder.AppendAsync(message, flags, ct);
        await imap.DisconnectAsync(true, ct);
        return folder.FullName;
    }

    private static async Task<IMailFolder?> FindAsync(
        ImapClient imap, string? configured, SpecialFolder kind, string[] usualNames, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return await MailReceiver.FolderAsync(imap, configured, ct);
        }

        // Most servers tell which folder it is, whatever language its name is in.
        if ((imap.Capabilities.Contains(ImapCapability.SpecialUse) || imap.Capabilities.Contains(ImapCapability.XList))
            && imap.GetFolder(kind) is { } special)
        {
            return special;
        }

        foreach (var name in usualNames)
        {
            try
            {
                return await imap.GetFolderAsync(name, ct);
            }
            catch (FolderNotFoundException)
            {
                // Try the next name.
            }
        }

        return null;
    }
}
