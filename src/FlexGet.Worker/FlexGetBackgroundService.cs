using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexGet.Worker
{
    /// <summary>
    /// Worker lifetime scaffold. Scheduling will be activated after configuration and
    /// task compatibility are verified; no downloads are initiated automatically.
    /// </summary>
    public sealed class FlexGetBackgroundService(ILogger<FlexGetBackgroundService> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.LogInformation("FlexGet background worker started in safe mode (scheduler disabled)");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            logger.LogInformation("FlexGet background worker stopped");
        }
    }
}
