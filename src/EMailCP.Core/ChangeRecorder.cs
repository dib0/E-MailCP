using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EMailCP.Core;

/// <summary>What an AI client is about to change. The texts are shown to the user.</summary>
public sealed record Change(Guid UserId, Guid AccountId, string ClientName, string Action, string Target, string Title);

/// <summary>Keeps the audit trail of changes and limits their number, so a misled model cannot do endless damage.</summary>
public sealed partial class ChangeRecorder(AppDbContext db, TimeProvider time, ILogger<ChangeRecorder> logger)
{
    private const int MaxText = 500;

    // Serialises "count, then register", so parallel calls cannot slip past the hourly limit.
    private static readonly SemaphoreSlim RegisterLock = new(1);

    /// <summary>Writes the record first, so an attempt is on file even if the server crashes halfway.</summary>
    /// <exception cref="RuleException">The limit is reached, or the change itself was refused.</exception>
    public async Task RunAsync(Change change, int maxPerHour, Func<Task> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(action);
        var id = await RegisterAsync(change, maxPerHour, ct);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            LogFailed(logger, ex, change.AccountId);
            var reason = ex is RuleException ? ex.Message : "Interrupted before the result was known.";
            await FinishAsync(id, false, reason);
            throw;
        }

        await FinishAsync(id, true, null);
    }

    private async Task<long> RegisterAsync(Change change, int maxPerHour, CancellationToken ct)
    {
        await RegisterLock.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            var hourAgo = now.AddHours(-1);
            if (await db.Changes.CountAsync(c => c.AccountId == change.AccountId && c.CreatedUtc > hourAgo, ct) >= maxPerHour)
            {
                throw new RuleException($"The limit of {maxPerHour} changes per hour is reached.");
            }

            var log = new ChangeLog
            {
                UserId = change.UserId,
                AccountId = change.AccountId,
                ClientName = change.ClientName,
                Action = change.Action,
                Target = change.Target,
                Title = change.Title.Length > MaxText ? change.Title[..MaxText] : change.Title,
                CreatedUtc = now,
                Error = "Interrupted before the result was known.",
            };
            db.Changes.Add(log);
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
        db.Changes.Where(c => c.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Succeeded, succeeded)
            .SetProperty(c => c.Error, error), CancellationToken.None);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A change in account {AccountId} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid accountId);
}
