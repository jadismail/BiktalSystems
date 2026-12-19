namespace Biktal.WebMVC.Services;

/// <summary>
/// Checks hourly for cancelled repair tickets that have passed the one-week retention.
/// </summary>
public sealed class CancelledRepairCleanupHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<CancelledRepairCleanupHostedService> _logger;

    public CancelledRepairCleanupHostedService(
        IServiceScopeFactory scopes,
        ILogger<CancelledRepairCleanupHostedService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var cleanup = scope.ServiceProvider.GetRequiredService<CancelledRepairCleanupService>();
                await cleanup.PurgeExpiredAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cancelled repair ticket cleanup failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
