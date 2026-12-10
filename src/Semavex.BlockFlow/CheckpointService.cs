using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Semavex.BlockFlow;

/// <summary>How often <see cref="CheckpointService"/> creates checkpoints.</summary>
internal sealed record CheckpointSchedule(TimeSpan Interval);

/// <summary>
/// Creates a checkpoint on a fixed interval while the application runs, skipping intervals in
/// which no ledger changed. Failures are logged and retried at the next interval.
/// </summary>
internal sealed partial class CheckpointService : BackgroundService
{
    private readonly BlockFlowAuditor _auditor;
    private readonly CheckpointSchedule _schedule;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public CheckpointService(
        BlockFlowAuditor auditor,
        CheckpointSchedule schedule,
        TimeProvider timeProvider,
        ILogger<CheckpointService>? logger = null)
    {
        _auditor = auditor;
        _schedule = schedule;
        _timeProvider = timeProvider;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_schedule.Interval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await _auditor.CreateCheckpointAsync(skipIfUnchanged: true, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    LogCheckpointFailed(_logger, exception);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The application is stopping.
        }
    }

    [LoggerMessage(EventId = 2101, Level = LogLevel.Error, Message = "Creating a BlockFlow checkpoint failed; retrying at the next interval")]
    private static partial void LogCheckpointFailed(ILogger logger, Exception exception);
}
