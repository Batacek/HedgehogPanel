using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Gives short addresses to accounts, servers and services that have none yet when the panel
/// starts: ones from before short addresses, the demo data, and any whose numbering failed or was
/// changed directly in the database. A failure is logged and does not stop the panel.
/// </summary>
public sealed class LocalIdBackfill : IHostedService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(LocalIdBackfill));

    private readonly ILocalIdRegistry _registry;

    public LocalIdBackfill(ILocalIdRegistry registry)
    {
        _registry = registry;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _registry.EnsureAllAsync();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not bring the short addresses up to date; addresses may be missing until the next start.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
