using System.Globalization;

namespace FlexGet.Api.Execution;

internal sealed class HostedScheduler(ScheduleDispatcher dispatcher, TimeProvider clock, IConfiguration configuration,
    IHostApplicationLifetime lifetime, ILogger<HostedScheduler> logger) : BackgroundService
{
    private TimeSpan interval;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? setting = configuration["FLEXGET_SCHEDULER_POLL_SECONDS"];
        int seconds = 10;
        if (setting is not null && (!int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds is < 1 or > 30))
            throw new InvalidOperationException("scheduler-poll-interval-invalid");
        interval = TimeSpan.FromSeconds(seconds);
        dispatcher.StartObservation();
        logger.LogInformation("Hosted scheduler started with {PollSeconds}s polling; scheduled execution requires verified standing authorization.", seconds);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try
        {
            while (true)
            {
                // Delay after a completed page, not a periodic queue accumulating while execution runs.
                await Task.Delay(interval, clock, stopping.Token).ConfigureAwait(false);
                try { await dispatcher.PollAsync(stopping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                catch (Exception error)
                { logger.LogError("Hosted scheduler discovery failed ({Code}); retrying discovery on the next poll.", ScheduleDispatcher.SafeCode(error)); }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        { logger.LogInformation("Hosted scheduler observed shutdown cancellation."); }
        finally { logger.LogInformation("Hosted scheduler stopped."); }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Hosted scheduler stopping; awaiting admitted dispatch or host shutdown deadline.");
        return base.StopAsync(cancellationToken);
    }
}
