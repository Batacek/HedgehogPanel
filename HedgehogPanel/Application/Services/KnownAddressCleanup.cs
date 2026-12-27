using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Forgets the addresses accounts signed in from once they have expired, every hour. They stop
/// counting on their own; this only keeps the panel from storing them longer than it uses them.
/// </summary>
public sealed class KnownAddressCleanup : BackgroundService
{
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(KnownAddressCleanup));

    private readonly IKnownAddressRepository _addresses;
    private readonly IPanelSettings _settings;
    private readonly TimeProvider _time;

    public KnownAddressCleanup(IKnownAddressRepository addresses, IPanelSettings settings, TimeProvider time)
    {
        _addresses = addresses ?? throw new ArgumentNullException(nameof(addresses));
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
                    await CleanUpOnceAsync();
                }
                catch (Exception ex)
                {
                    // Typically the database being unreachable; the next run tries again.
                    Logger.Error(ex, "Could not delete expired known addresses.");
                }

                await Task.Delay(Interval, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Deletes the addresses that have expired. Returns how many.</summary>
    public async Task<int> CleanUpOnceAsync()
    {
        var deleted = await _addresses.DeleteLastUsedUpToAsync(_time.GetUtcNow().AddDays(-_settings.Lockout.KnownAddressDays));
        if (deleted > 0)
            Logger.Information("Deleted {Count} known addresses that had expired.", deleted);
        return deleted;
    }
}
