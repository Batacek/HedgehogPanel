using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Counts down in the console while the first-run setup can still be started without a code,
/// and says when that window closes and which code to use instead.
/// </summary>
public sealed class SetupAnnouncer : BackgroundService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SetupAnnouncer));

    private readonly FirstRunSetup _setup;
    private readonly TimeProvider _time;

    public SetupAnnouncer(FirstRunSetup setup, TimeProvider time)
    {
        _setup = setup;
        _time = time;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var openUntil = _setup.OpenUntil;
            if (!_setup.IsRequired || openUntil is null) return;

            var left = openUntil.Value - _time.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                Logger.Warning("The first-run setup can no longer be started without a code. Use the setup code {Code}, " +
                               "which is also in {CodeFile}.", _setup.DisplayCode, _setup.CodeFile);
                return;
            }

            var minutes = (int)Math.Ceiling(left.TotalMinutes);
            Logger.Information("The first-run setup can be started without a code for {Minutes} more minute(s).", minutes);

            // Wake on the next whole minute of what is left, or when the window closes.
            var wait = left - TimeSpan.FromMinutes(minutes - 1);
            try
            {
                await Task.Delay(wait, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
