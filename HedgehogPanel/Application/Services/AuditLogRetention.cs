using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Deletes security events older than the retention set in the panel, every hour. Each run
/// that deletes something says so in the audit log itself, with how many and up to when.
/// </summary>
public sealed class AuditLogRetention : BackgroundService
{
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>Events deleted per statement, so the table is never held for long.</summary>
    public const int BatchSize = 5_000;

    /// <summary>The most batches per run; a large backlog is worked off over several runs.</summary>
    public const int MaxBatchesPerRun = 200;

    private readonly ISecurityEventRepository _events;
    private readonly IPanelSettings _settings;
    private readonly TimeProvider _time;

    /// <summary>Where the runs are logged and recorded; replaceable so tests record nothing elsewhere.</summary>
    public ILoggerService Logger { get; init; } = HedgehogLogger.ForContext(typeof(AuditLogRetention));

    public AuditLogRetention(ISecurityEventRepository events, IPanelSettings settings, TimeProvider time)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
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
                    await PruneOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Typically the database being unreachable; the next run tries again.
                    Logger.Error(ex, "Could not delete old security events.");
                }

                await Task.Delay(Interval, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Deletes what is older than the retention. Returns how many events were deleted.</summary>
    public async Task<long> PruneOnceAsync(CancellationToken cancellationToken = default)
    {
        var days = _settings.AuditRetentionDays;
        if (days <= 0)
            return 0;

        var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-days);
        long deleted = 0;
        for (var batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await _events.DeleteOlderThanAsync(cutoff, BatchSize);
            deleted += count;
            if (count < BatchSize)
                break;
        }

        if (deleted > 0)
        {
            Logger.Information("Deleted {Count} security events from before {Cutoff:o} (retention {Days} days).", deleted, cutoff, days);
            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "Audit.Pruned",
                null,
                null,
                "panel",
                null,
                true,
                new { count = deleted, retentionDays = days, before = cutoff.ToString("o", CultureInfo.InvariantCulture) }));
        }

        return deleted;
    }
}
