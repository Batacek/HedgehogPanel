using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Deletes stored sessions that are over because of their age, every hour. A session that was
/// signed out or ended otherwise stays until then, so that its reason is known if its cookie is
/// used again. Deleting a session cannot bring it back: a cookie without one is refused.
/// </summary>
public sealed class SessionCleanup : BackgroundService
{
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>Sessions deleted per statement, so the table is never held for long.</summary>
    public const int BatchSize = 5_000;

    /// <summary>The most batches per run; a large backlog is worked off over several runs.</summary>
    public const int MaxBatchesPerRun = 200;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SessionCleanup));

    private readonly IUserSessionRepository _sessions;
    private readonly IPanelSettings _settings;
    private readonly TimeProvider _time;

    public SessionCleanup(IUserSessionRepository sessions, IPanelSettings settings, TimeProvider time)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRunDelay, _time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CleanUpOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Typically the database being unreachable; the next run tries again.
                    Logger.Error(ex, "Could not delete old sessions.");
                }

                await Task.Delay(Interval, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Deletes the sessions whose lifetime is over. Returns how many were deleted.</summary>
    public async Task<long> CleanUpOnceAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = SessionPolicy.StartOfSessionsEndingAt(_time.GetUtcNow(), _settings);
        long deleted = 0;
        for (var batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await _sessions.DeleteStartedUpToAsync(cutoff, BatchSize);
            deleted += count;
            if (count < BatchSize)
                break;
        }

        if (deleted > 0)
            Logger.Information("Deleted {Count} sessions started before {Cutoff:o}.", deleted, cutoff);
        return deleted;
    }
}
