using System.Collections.Concurrent;
using EMailCP.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EMailCP.Core.Mail;

public enum SyncOutcome
{
    Success,
    Failed,
    AlreadyRunning,
    NotFound,
}

/// <summary>Remembers which accounts are being checked, so the worker and the "check now" button cannot collide.</summary>
public sealed class SyncLocks
{
    private readonly ConcurrentDictionary<Guid, byte> _busy = new();

    public bool TryEnter(Guid accountId) => _busy.TryAdd(accountId, 0);

    public void Exit(Guid accountId) => _busy.TryRemove(accountId, out _);
}

/// <summary>Brings the cache of one account in line with its mail server.</summary>
public sealed partial class MailSyncService(
    AppDbContext db,
    IMailReceiver receiver,
    SyncLocks locks,
    IOptions<MailOptions> options,
    TimeProvider time,
    ILogger<MailSyncService> logger)
{
    private const int MaxBackoffMinutes = 60;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<Guid>> DueAccountsAsync(CancellationToken ct)
    {
        var now = Now;
        return await db.MailAccounts
            .Where(a => a.IsEnabled && !a.User!.IsDisabled && a.NextCheckUtc <= now)
            .OrderBy(a => a.NextCheckUtc)
            .Select(a => a.Id)
            .ToListAsync(ct);
    }

    /// <summary>Removes expired mail from every account, including disabled ones that are no longer checked.</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken ct)
    {
        var total = 0;
        foreach (var days in await db.MailAccounts.Select(a => a.RetentionDays).Distinct().ToListAsync(ct))
        {
            var cutoff = Now.AddDays(-days);
            total += await db.Messages
                .Where(m => m.MailAccount!.RetentionDays == days && m.ReceivedUtc < cutoff)
                .ExecuteDeleteAsync(ct);
        }

        return total;
    }

    public async Task<SyncOutcome> SyncAsync(Guid accountId, CancellationToken ct)
    {
        if (!locks.TryEnter(accountId))
        {
            return SyncOutcome.AlreadyRunning;
        }

        try
        {
            var account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);
            if (account is null)
            {
                return SyncOutcome.NotFound;
            }

            string? error;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.CheckTimeoutSeconds));
                error = await FetchAndStoreAsync(account, timeout.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One broken account must never stop the worker. The log has the details, the portal a short message.
                LogFailed(logger, ex, accountId);
                error = MailErrors.Describe(ex);
            }

            await SaveStatusAsync(account, error, ct);
            return error is null ? SyncOutcome.Success : SyncOutcome.Failed;
        }
        finally
        {
            db.ChangeTracker.Clear();
            locks.Exit(accountId);
        }
    }

    private async Task<string?> FetchAndStoreAsync(MailAccount account, CancellationToken ct)
    {
        var cutoff = Now.AddDays(-account.RetentionDays);
        var folders = account.FolderList();

        // Expired mail goes first, so it disappears on time even when the server cannot be reached.
        await db.Messages
            .Where(m => m.MailAccountId == account.Id && (m.ReceivedUtc < cutoff || !folders.Contains(m.Folder)))
            .ExecuteDeleteAsync(ct);

        var cached = await db.Messages
            .Where(m => m.MailAccountId == account.Id)
            .Select(m => new { m.Id, m.Folder, m.RemoteId, m.IsRead })
            .ToListAsync(ct);
        var results = await receiver.FetchAsync(account, cutoff, cached.ToLookup(c => c.Folder, c => c.RemoteId), ct);

        // The user may have changed or removed the account meanwhile; then this result belongs to another mailbox.
        var unchanged = await db.MailAccounts.AnyAsync(a => a.Id == account.Id
            && a.Protocol == account.Protocol
            && a.IncomingHost == account.IncomingHost
            && a.IncomingUsername == account.IncomingUsername, ct);
        if (!unchanged)
        {
            return null;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var result in results)
        {
            foreach (var message in result.New)
            {
                message.Id = Guid.NewGuid();
                message.MailAccountId = account.Id;
                db.Messages.Add(message);
            }

            if (result.ReadState is { } state)
            {
                var inFolder = cached.Where(c => c.Folder == result.Folder).ToList();
                var gone = inFolder.Where(c => !state.ContainsKey(c.RemoteId)).Select(c => c.Id).ToList();
                var nowRead = inFolder.Where(c => !c.IsRead && state.GetValueOrDefault(c.RemoteId)).Select(c => c.Id).ToList();
                var nowUnread = inFolder
                    .Where(c => c.IsRead && state.TryGetValue(c.RemoteId, out var read) && !read).Select(c => c.Id).ToList();

                await db.Messages.Where(m => gone.Contains(m.Id)).ExecuteDeleteAsync(ct);
                await SetReadAsync(nowRead, true, ct);
                await SetReadAsync(nowUnread, false, ct);
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var errors = results.Where(r => r.Error is not null).Select(r => r.Error).ToList();
        return errors.Count == 0 ? null : string.Join(' ', errors);
    }

    private Task<int> SetReadAsync(List<Guid> ids, bool read, CancellationToken ct) =>
        db.Messages.Where(m => ids.Contains(m.Id)).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, read), ct);

    private async Task SaveStatusAsync(MailAccount account, string? error, CancellationToken ct)
    {
        var now = Now;
        var failures = error is null ? 0 : account.ConsecutiveFailures + 1;
        var next = now.AddMinutes(NextDelayMinutes(account.CheckIntervalMinutes, failures));
        var success = error is null ? now : account.LastSuccessUtc;
        var text = error is { Length: > 500 } ? error[..500] : error;

        // Only the status columns, and only if the account was not edited during the check (saving sets NextCheckUtc).
        await db.MailAccounts
            .Where(a => a.Id == account.Id && a.NextCheckUtc == account.NextCheckUtc)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastCheckUtc, now)
                .SetProperty(a => a.LastSuccessUtc, success)
                .SetProperty(a => a.LastError, text)
                .SetProperty(a => a.ConsecutiveFailures, failures)
                .SetProperty(a => a.NextCheckUtc, next), ct);
    }

    /// <summary>Waits longer after each failure, because repeated failed sign-ins make providers block an account.</summary>
    internal static int NextDelayMinutes(int interval, int failures)
    {
        if (failures <= 1)
        {
            return interval;
        }

        var backoff = interval * (1 << Math.Min(failures - 1, 6));
        return Math.Max(interval, Math.Min(backoff, MaxBackoffMinutes));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking mail account {AccountId} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid accountId);
}
