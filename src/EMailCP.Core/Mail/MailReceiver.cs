using System.Globalization;
using EMailCP.Core.Data;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Search;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;

namespace EMailCP.Core.Mail;

/// <param name="New">Messages that were not in the cache yet.</param>
/// <param name="ReadState">
/// For IMAP: every message still on the server within the window, with its read flag. Null for POP3, which has
/// no flags and where other clients usually empty the mailbox; there the cache keeps messages until they expire.
/// </param>
public sealed record FolderResult(
    string Folder,
    IReadOnlyList<CachedMessage> New,
    IReadOnlyDictionary<string, bool>? ReadState,
    string? Error = null);

public interface IMailReceiver
{
    /// <summary>Reads messages received since <paramref name="cutoffUtc"/>. Never changes anything on the server.</summary>
    Task<IReadOnlyList<FolderResult>> FetchAsync(
        MailAccount account, DateTime cutoffUtc, ILookup<string, string> knownByFolder, CancellationToken ct);
}

public sealed class MailReceiver(MailConnector connector, IOptions<MailOptions> options, TimeProvider time) : IMailReceiver
{
    private const string TooLarge = "(The message is too large; its body was not downloaded.)";
    private const string Unreadable = "(The message is damaged; its body could not be read.)";

    // POP3 lists are normally oldest to newest. After this many old messages in a row, the rest is older too.
    private const int Pop3OldInARow = 10;

    private readonly MailOptions _options = options.Value;

    public async Task<IReadOnlyList<FolderResult>> FetchAsync(
        MailAccount account, DateTime cutoffUtc, ILookup<string, string> knownByFolder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(knownByFolder);

        if (account.Protocol == IncomingProtocol.Pop3)
        {
            using var pop = await connector.Pop3Async(account, ct);
            var result = await FetchPop3Async(pop, cutoffUtc, knownByFolder["INBOX"].ToHashSet(), ct);
            await pop.DisconnectAsync(true, ct);
            return [result];
        }

        using var imap = await connector.ImapAsync(account, ct);
        var results = new List<FolderResult>();
        foreach (var name in account.FolderList())
        {
            try
            {
                var folder = await FolderAsync(imap, name, ct);
                results.Add(await FetchFolderAsync(folder, name, cutoffUtc, knownByFolder[name].ToHashSet(), ct));
            }
            catch (Exception ex) when (ex is FolderNotFoundException or ImapCommandException)
            {
                // One bad folder name must not stop the others.
                results.Add(new FolderResult(name, [], null, MailErrors.Describe(ex)));
            }
        }

        await imap.DisconnectAsync(true, ct);
        return results;
    }

    internal static async Task<IMailFolder> FolderAsync(ImapClient imap, string name, CancellationToken ct) =>
        name.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
            ? imap.Inbox ?? throw new FolderNotFoundException(name)
            : await imap.GetFolderAsync(name, ct);

    private async Task<FolderResult> FetchFolderAsync(
        IMailFolder folder, string name, DateTime cutoffUtc, HashSet<string> known, CancellationToken ct)
    {
        // Read-only: the server will refuse any change, including marking messages as read.
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        // IMAP searches by whole days in the server's time zone, so ask for a day extra and filter precisely below.
        var uids = await folder.SearchAsync(SearchQuery.DeliveredAfter(cutoffUtc.Date.AddDays(-1)), ct);
        var state = new Dictionary<string, bool>();
        var added = new List<CachedMessage>();
        if (uids.Count > 0)
        {
            var light = await folder.FetchAsync(
                uids, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate | MessageSummaryItems.Flags, ct);
            var fresh = new List<UniqueId>();
            foreach (var item in light.Where(i => i.InternalDate?.UtcDateTime >= cutoffUtc))
            {
                var key = Key(folder, item.UniqueId);
                state[key] = IsRead(item);
                if (!known.Contains(key))
                {
                    fresh.Add(item.UniqueId);
                }
            }

            var batch = fresh.OrderByDescending(u => u.Id).Take(_options.MaxNewMessagesPerCheck).ToList();
            if (batch.Count > 0)
            {
                var full = await folder.FetchAsync(batch,
                    MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate
                    | MessageSummaryItems.Flags | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure
                    | MessageSummaryItems.References, ct);
                foreach (var item in full)
                {
                    added.Add(await ToCachedAsync(folder, name, item, ct));
                }
            }
        }

        await folder.CloseAsync(false, ct);
        return new FolderResult(name, added, state);
    }

    private async Task<CachedMessage> ToCachedAsync(
        IMailFolder folder, string name, IMessageSummary item, CancellationToken ct)
    {
        var body = await BodyAsync(folder, item, ct);
        var envelope = item.Envelope ?? new Envelope();
        return Build(name, Key(folder, item.UniqueId), envelope.MessageId, item.References, envelope.Subject,
            envelope.From, envelope.ReplyTo, envelope.To, envelope.Cc,
            item.InternalDate?.UtcDateTime ?? time.GetUtcNow().UtcDateTime, IsRead(item), item.Size ?? 0, body,
            item.Attachments.Select(a => Describe(a.FileName, a.ContentType.MimeType, a.Octets)));
    }

    private async Task<string> BodyAsync(IMailFolder folder, IMessageSummary item, CancellationToken ct)
    {
        // Only the text part is downloaded; attachments stay on the server.
        var part = item.TextBody ?? item.HtmlBody;
        if (part is null)
        {
            return "";
        }

        if (part.Octets > _options.MaxMessageBytes)
        {
            return TooLarge;
        }

        try
        {
            return await folder.GetBodyPartAsync(item.UniqueId, part, ct) is TextPart text
                ? text.IsHtml ? HtmlToText.Convert(text.Text) : text.Text
                : "";
        }
        catch (FormatException)
        {
            // One damaged message must not block all other mail of the account.
            return Unreadable;
        }
    }

    private async Task<FolderResult> FetchPop3Async(
        Pop3Client pop, DateTime cutoffUtc, HashSet<string> known, CancellationToken ct)
    {
        if (!pop.Capabilities.Contains(Pop3Capability.UIDL))
        {
            throw new NotSupportedException("The POP3 server does not support UIDL.");
        }

        var ids = pop.Count == 0 ? [] : await pop.GetMessageUidsAsync(ct);
        var sizes = pop.Count == 0 ? [] : await pop.GetMessageSizesAsync(ct);
        var canPeek = pop.Capabilities.Contains(Pop3Capability.Top);
        var added = new List<CachedMessage>();
        var old = 0;

        // A damaged message can also end the connection. What was received so far is kept; the next check continues.
        for (var i = ids.Count - 1;
            i >= 0 && old < Pop3OldInARow && added.Count < _options.MaxNewMessagesPerCheck && pop.IsConnected;
            i--)
        {
            if (known.Contains(ids[i]))
            {
                old = 0;
                continue;
            }

            // Not every server has TOP. Without it the only way to see the date is to download the message.
            var tooLarge = sizes[i] > _options.MaxMessageBytes;
            if (!canPeek && tooLarge)
            {
                continue;
            }

            CachedMessage? cached;
            try
            {
                cached = await DownloadAsync(pop, i, ids[i], sizes[i], canPeek, tooLarge, cutoffUtc, ct);
            }
            catch (Pop3ProtocolException ex) when (ex.InnerException is FormatException)
            {
                // Remember the damaged message, so it is not downloaded again at every check.
                cached = Build("INBOX", ids[i], null, null, "(damaged message)", null, null, null, null,
                    time.GetUtcNow().UtcDateTime, isRead: false, sizes[i], Unreadable, []);
            }

            if (cached is null)
            {
                old++;
                continue;
            }

            old = 0;
            added.Add(cached);
        }

        return new FolderResult("INBOX", added, null);
    }

    /// <summary>Returns null when the message is older than the cutoff.</summary>
    private async Task<CachedMessage?> DownloadAsync(Pop3Client pop, int index, string uid, long size,
        bool canPeek, bool tooLarge, DateTime cutoffUtc, CancellationToken ct)
    {
        MimeMessage? message = null;
        try
        {
            var headers = canPeek
                ? await pop.GetMessageHeadersAsync(index, ct)
                : (message = await pop.GetMessageAsync(index, ct)).Headers;
            var received = ReceivedDate(headers, time.GetUtcNow().UtcDateTime);
            if (received < cutoffUtc)
            {
                return null;
            }

            message ??= tooLarge ? new MimeMessage(headers) : await pop.GetMessageAsync(index, ct);
            var body = tooLarge ? TooLarge : message.TextBody ?? HtmlToText.Convert(message.HtmlBody);
            return Build("INBOX", uid, message.MessageId, message.References, message.Subject,
                message.From, message.ReplyTo, message.To, message.Cc, received, isRead: false, size, body,
                message.Attachments.Select(a => Describe(
                    a.ContentDisposition?.FileName ?? a.ContentType.Name, a.ContentType.MimeType, null)));
        }
        finally
        {
            message?.Dispose();
        }
    }

    /// <summary>
    /// POP3 has no delivery date. The topmost Received header was written by the user's own server, which makes it
    /// more reliable than the Date header, because that one is chosen by the sender.
    /// </summary>
    internal static DateTime ReceivedDate(HeaderList headers, DateTime nowUtc)
    {
        var received = headers[HeaderId.Received];
        var text = received is null ? "" : received[(received.LastIndexOf(';') + 1)..].Trim();
        if (!DateUtils.TryParse(text, out var date) && !DateUtils.TryParse(headers[HeaderId.Date] ?? "", out date))
        {
            return nowUtc;
        }

        // A date in the future would keep the message in the cache for too long.
        return date.UtcDateTime > nowUtc ? nowUtc : date.UtcDateTime;
    }

    private CachedMessage Build(string folder, string remoteId, string? messageId, IEnumerable<string>? references,
        string? subject, InternetAddressList? from, InternetAddressList? replyTo, InternetAddressList? to,
        InternetAddressList? cc, DateTime receivedUtc, bool isRead, long size, string body, IEnumerable<string> attachments)
    {
        var truncated = body.Length > _options.MaxBodyChars;
        return new CachedMessage
        {
            Folder = folder,
            RemoteId = remoteId,
            InternetMessageId = messageId,
            References = references is null ? null : string.Join(' ', references),
            Subject = subject ?? "",
            From = from?.ToString() ?? "",
            ReplyTo = replyTo is { Count: > 0 } ? replyTo.ToString() : null,
            To = to?.ToString() ?? "",
            Cc = cc?.ToString() ?? "",
            ReceivedUtc = receivedUtc,
            IsRead = isRead,
            SizeBytes = size,
            Body = truncated ? body[.._options.MaxBodyChars] : body,
            BodyTruncated = truncated,
            Attachments = string.Join('\n', attachments),
        };
    }

    private static string Describe(string? name, string type, uint? octets)
    {
        type = type.ToLowerInvariant();
        var clean = string.IsNullOrWhiteSpace(name) ? "unnamed" : name.ReplaceLineEndings(" ");
        return octets is null
            ? $"{clean} ({type})"
            : string.Create(CultureInfo.InvariantCulture, $"{clean} ({type}, {octets} bytes)");
    }

    private static bool IsRead(IMessageSummary item) => item.Flags?.HasFlag(MessageFlags.Seen) == true;

    private static string Key(IMailFolder folder, UniqueId uid) =>
        string.Create(CultureInfo.InvariantCulture, $"{folder.UidValidity}:{uid.Id}");
}
