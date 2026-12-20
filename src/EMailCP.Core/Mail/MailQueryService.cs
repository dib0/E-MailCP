using EMailCP.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Core.Mail;

public sealed record MailQuery
{
    public Guid? AccountId { get; init; }
    public string? Folder { get; init; }
    public string? Text { get; init; }
    public string? From { get; init; }
    public bool UnreadOnly { get; init; }
    public DateTime? SinceUtc { get; init; }
    public DateTime? BeforeUtc { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 25;
}

/// <summary>Read side for AI clients: only the cache, only active accounts, only the caller's own mail.</summary>
public sealed class MailQueryService(AppDbContext db)
{
    public const int MaxLimit = 100;
    public const int MaxConversation = 25;
    private const int MaxTerms = 10;

    public async Task<IReadOnlyList<MailAccount>> AccountsAsync(Guid userId, CancellationToken ct) =>
        await db.MailAccounts.AsNoTracking().Where(a => a.UserId == userId && a.IsEnabled)
            .OrderBy(a => a.DisplayName).ThenBy(a => a.Id).ToListAsync(ct);

    public async Task<(int Total, IReadOnlyList<CachedMessage> Items)> SearchAsync(
        Guid userId, MailQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var messages = Visible(userId);
        if (query.AccountId is { } accountId)
        {
            messages = messages.Where(m => m.MailAccountId == accountId);
        }

        if (!string.IsNullOrWhiteSpace(query.Folder))
        {
            var folder = Escape(query.Folder.Trim());
            messages = messages.Where(m => EF.Functions.Like(m.Folder, folder, "\\"));
        }

        if (!string.IsNullOrWhiteSpace(query.From))
        {
            var from = $"%{Escape(query.From.Trim())}%";
            messages = messages.Where(m => EF.Functions.Like(m.From, from, "\\"));
        }

        if (query.UnreadOnly)
        {
            messages = messages.Where(m => !m.IsRead);
        }

        if (query.SinceUtc is { } since)
        {
            messages = messages.Where(m => m.ReceivedUtc >= since);
        }

        if (query.BeforeUtc is { } before)
        {
            messages = messages.Where(m => m.ReceivedUtc < before);
        }

        // Every word must occur somewhere in the message.
        foreach (var term in (query.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(MaxTerms))
        {
            var like = $"%{Escape(term)}%";
            messages = messages.Where(m => EF.Functions.Like(m.Subject, like, "\\")
                || EF.Functions.Like(m.From, like, "\\")
                || EF.Functions.Like(m.To, like, "\\")
                || EF.Functions.Like(m.Cc, like, "\\")
                || EF.Functions.Like(m.Body, like, "\\"));
        }

        var total = await messages.CountAsync(ct);
        var items = await messages
            .OrderByDescending(m => m.ReceivedUtc).ThenBy(m => m.Id)
            .Skip(Math.Max(0, query.Offset))
            .Take(Math.Clamp(query.Limit, 1, MaxLimit))
            .ToListAsync(ct);
        return (total, items);
    }

    public Task<CachedMessage?> FindAsync(Guid userId, Guid messageId, CancellationToken ct) =>
        Visible(userId).FirstOrDefaultAsync(m => m.Id == messageId, ct);

    /// <summary>
    /// The message and everything it is connected to by replies, oldest first. Only within its own account. Of a very
    /// long conversation the latest messages are returned.
    /// </summary>
    /// <returns>Null when the message does not exist.</returns>
    public async Task<(int Total, IReadOnlyList<CachedMessage> Items)?> ConversationAsync(
        Guid userId, Guid messageId, CancellationToken ct)
    {
        if (await FindAsync(userId, messageId, ct) is not { } start)
        {
            return null;
        }

        var all = await db.Messages.AsNoTracking().Where(m => m.MailAccountId == start.MailAccountId)
            .Select(m => new { m.Id, m.InternetMessageId, m.References }).ToListAsync(ct);
        var links = all.ToDictionary(m => m.Id, m => Links(m.InternetMessageId, m.References));
        var messages = links.SelectMany(m => m.Value.Select(link => (link, m.Key))).ToLookup(p => p.link, p => p.Key);

        // Replies name the messages before them, also when those are no longer here. So follow the names, both ways.
        var found = new HashSet<Guid> { start.Id };
        var followed = new HashSet<string>();
        var queue = new Queue<Guid>(found);
        while (queue.TryDequeue(out var id))
        {
            foreach (var other in links.GetValueOrDefault(id, []).Where(followed.Add).SelectMany(link => messages[link]).Where(found.Add))
            {
                queue.Enqueue(other);
            }
        }

        var items = await Visible(userId).Where(m => found.Contains(m.Id))
            .OrderByDescending(m => m.ReceivedUtc).ThenBy(m => m.Id).Take(MaxConversation).ToListAsync(ct);
        items.Reverse();
        return (found.Count, items);
    }

    private static string[] Links(string? id, string? references) =>
        $"{id} {references}".Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();

    private IQueryable<CachedMessage> Visible(Guid userId) =>
        db.Messages.AsNoTracking().Include(m => m.MailAccount)
            .Where(m => m.MailAccount!.UserId == userId && m.MailAccount.IsEnabled);

    private static string Escape(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
