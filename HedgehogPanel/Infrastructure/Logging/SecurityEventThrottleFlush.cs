using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Infrastructure.Logging;

/// <summary>
/// Ends each window of the <see cref="SecurityEventThrottle"/> on time: records what it left
/// out and lets each client's next event through again.
/// </summary>
public sealed class SecurityEventThrottleFlush : BackgroundService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SecurityEventThrottleFlush));

    private readonly SecurityEventThrottle _throttle;

    public SecurityEventThrottleFlush(SecurityEventThrottle throttle)
    {
        _throttle = throttle ?? throw new ArgumentNullException(nameof(throttle));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SecurityEventThrottle.Window);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await _throttle.FlushAsync();
                }
                catch (Exception ex)
                {
                    // The window has already moved on; only its summary is lost.
                    Logger.Error(ex, "Could not record the summary of left-out security events.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
