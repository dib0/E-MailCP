using EMailCP.Core.Mail;
using Microsoft.Extensions.Options;

namespace EMailCP.Web.Workers;

/// <summary>Checks every account whose interval has passed.</summary>
public sealed partial class MailSyncWorker(
    IServiceScopeFactory scopes, IOptions<MailOptions> options, ILogger<MailSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollSeconds));
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // For example a temporarily locked database. Try again at the next tick.
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        IReadOnlyList<Guid> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<MailSyncService>().DueAccountsAsync(ct);
        }

        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Value.ParallelChecks, CancellationToken = ct };
        await Parallel.ForEachAsync(due, parallel, async (id, token) =>
        {
            // A database context is not thread safe, so every account gets its own scope.
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MailSyncService>().SyncAsync(id, token);
        });
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail check round failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
