using System;
using System.Threading.RateLimiting;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// The request limit every client is held to, per address. The panel's static files have an
/// allowance of their own: one page load fetches some twenty of them, so counting them against
/// the general limit locked people out after a few reloads.
/// </summary>
public static class RequestRateLimits
{
    /// <summary>Where the panel serves the files in its web root.</summary>
    public static readonly PathString StaticFilesPath = "/html";

    /// <summary>The allowance per minute when rate limiting is switched off: high, but not unlimited.</summary>
    public const int DisabledPerMinute = 10_000;

    public static PartitionedRateLimiter<HttpContext> Create(RateLimitConfig config, IFileProvider webRoot)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(webRoot);

        return PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var address = ClientNetwork.KeyOf(context.Connection.RemoteIpAddress, config);
            var isStatic = IsStaticFile(context.Request, webRoot);

            // Read when a client's partition is created, so the settings apply as configured at that moment.
            var perMinute = !config.Enabled ? DisabledPerMinute
                : isStatic ? config.StaticFilesPerMinute
                : config.RequestsPerMinute;

            return RateLimitPartition.GetSlidingWindowLimiter((isStatic ? "static:" : "global:") + address,
                _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, perMinute),
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 4,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
        });
    }

    /// <summary>
    /// Whether the request reads a file that exists in the web root. Only such requests draw on
    /// the static allowance: a path that names no file counts against the general limit, so
    /// probing for files is not free. The file provider refuses paths that leave the web root
    /// and hidden files, as it does when serving them.
    /// </summary>
    public static bool IsStaticFile(HttpRequest request, IFileProvider webRoot)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        if (!request.Path.StartsWithSegments(StaticFilesPath, out var rest) || !rest.HasValue) return false;

        var file = webRoot.GetFileInfo(rest.Value!);
        return file.Exists && !file.IsDirectory;
    }
}
