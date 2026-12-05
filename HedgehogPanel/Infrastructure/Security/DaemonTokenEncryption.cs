using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Loads the secret key at startup and encrypts daemon tokens left in plain text by earlier
/// versions.
/// </summary>
/// <remarks>
/// A missing key is created, unless tokens are already encrypted with one: then the key was
/// lost or not mounted, and a new key could not read them, so startup stops with an
/// explanation instead. Runs before the background checks of daemons start.
/// </remarks>
public sealed class DaemonTokenEncryption : IHostedService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(DaemonTokenEncryption));

    private readonly SecretKey _key;
    private readonly INodeRepository _nodes;

    public DaemonTokenEncryption(SecretKey key, INodeRepository nodes)
    {
        _key = key;
        _nodes = nodes;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_key.TryLoad())
        {
            var encrypted = await _nodes.CountProtectedTokensAsync();
            if (encrypted > 0)
            {
                throw new InvalidOperationException(
                    $"{encrypted} node(s) have daemon tokens encrypted with a secret key, but '{_key.File}' does not exist " +
                    "and Security.SecretKey is empty. Restore the key file from a backup. If it is lost, the nodes have " +
                    "to be paired again: clear their tokens (UPDATE nodes SET daemon_token = NULL) and start the panel.");
            }

            _key.Create();
            Logger.Warning("Generated a new secret key in {SecretKeyFile} for the daemon tokens. Back it up together with " +
                           "the database and the panel identity.", _key.File);
        }

        var protectedCount = await _nodes.ProtectPlainTokensAsync();
        if (protectedCount > 0)
        {
            Logger.Information("Encrypted {Count} daemon token(s) that were stored in plain text.", protectedCount);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
