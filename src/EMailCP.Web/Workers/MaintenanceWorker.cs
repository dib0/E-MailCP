using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Web.OAuth;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenIddict.Abstractions;

namespace EMailCP.Web.Workers;

/// <summary>Hourly cleaning: expired mail, old tokens and AI clients that registered but were never approved.</summary>
public sealed partial class MaintenanceWorker(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<MaintenanceWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan TokenHistory = TimeSpan.FromDays(14);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<MailSyncService>().PurgeExpiredAsync(ct);

        var threshold = time.GetUtcNow() - TokenHistory;
        await services.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(threshold, ct);
        await services.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(threshold, ct);
        await services.GetRequiredService<ClientRegistration>().RemoveUnusedAsync(ct);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Maintenance round failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public sealed class DatabaseHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Database is not available.");
}
