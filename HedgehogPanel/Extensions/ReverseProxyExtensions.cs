using System;
using System.Linq;
using System.Net;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace HedgehogPanel.Extensions;

/// <summary>
/// Running behind a reverse proxy that terminates TLS: which proxies are believed about the
/// client's address and scheme, and how the panel insists on HTTPS.
/// </summary>
public static class ReverseProxyExtensions
{
    /// <summary>
    /// Configures forwarded headers from <see cref="SecurityConfig.TrustedProxies"/> and HSTS
    /// from <see cref="HttpsConfig"/>.
    /// </summary>
    public static IServiceCollection AddReverseProxySupport(this IServiceCollection services, HedgehogConfig config, ILoggerService logger)
    {
        var (proxies, networks) = ParseTrustedProxies(config.Security.TrustedProxies);

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            // Not X-Forwarded-Host: the Host header is what AllowedHosts checks.
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // Walk the chain of proxies from the nearest one and stop at the first address that
            // is not trusted, so a client cannot claim to be someone else by sending the header itself.
            options.ForwardLimit = null;

            if (proxies.Length > 0 || networks.Length > 0)
            {
                options.KnownProxies.Clear();
                options.KnownNetworks.Clear();
                foreach (var proxy in proxies) options.KnownProxies.Add(proxy);
                foreach (var network in networks) options.KnownNetworks.Add(network);
            }
            // Otherwise the framework's defaults stay: only loopback, a proxy on the same machine.
        });

        if (proxies.Length > 0 || networks.Length > 0)
        {
            logger.Information("Trusting forwarded headers from: {Proxies}", config.Security.TrustedProxies);
        }
        else
        {
            logger.Information("Trusting forwarded headers only from this machine (loopback). Set " +
                               "Security__TrustedProxies when the panel runs behind a proxy elsewhere.");
        }

        services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(config.Security.Https.HstsMaxAgeDays);
            // Not IncludeSubDomains or Preload: they reach beyond the panel's own host.
        });

        services.AddHttpsRedirection(options =>
        {
            // The panel itself listens on plain HTTP behind the proxy, so it cannot discover the
            // HTTPS port; the proxy serves the standard one.
            options.HttpsPort = 443;
            options.RedirectStatusCode = 308;
        });

        return services;
    }

    /// <summary>
    /// Applies forwarded headers first, so everything after them (HTTPS checks, rate limits,
    /// lockout, the audit log) sees the client rather than the proxy. Then HSTS and the
    /// optional redirect to HTTPS, outside Development.
    /// </summary>
    public static IApplicationBuilder UseReverseProxySupport(this IApplicationBuilder app, HedgehogConfig config, bool isDevelopment)
    {
        app.UseForwardedHeaders();

        if (isDevelopment) return app;

        if (config.Security.Https.Hsts)
        {
            // Only HTTPS responses carry the header, and never for localhost.
            app.UseHsts();
        }

        if (config.Security.Https.RedirectToHttps)
        {
            app.UseHttpsRedirection();
        }

        return app;
    }

    /// <summary>Splits <c>10.0.0.5;172.18.0.0/16</c> into proxy addresses and networks.</summary>
    public static (IPAddress[] Proxies, IPNetwork[] Networks) ParseTrustedProxies(string? value)
    {
        var entries = (value ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var proxies = entries.Where(e => !e.Contains('/')).Select(ParseAddress).ToArray();
        var networks = entries.Where(e => e.Contains('/')).Select(ParseNetwork).ToArray();
        return (proxies, networks);
    }

    private static IPAddress ParseAddress(string entry) =>
        IPAddress.TryParse(entry, out var address)
            ? address
            : throw new InvalidOperationException(
                $"Security.TrustedProxies contains '{entry}', which is not an IP address or a CIDR network.");

    private static IPNetwork ParseNetwork(string entry)
    {
        var slash = entry.IndexOf('/');
        if (IPAddress.TryParse(entry[..slash], out var prefix) &&
            int.TryParse(entry[(slash + 1)..], out var length) &&
            length >= 0 && length <= (prefix.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32))
        {
            return new IPNetwork(prefix, length);
        }

        throw new InvalidOperationException(
            $"Security.TrustedProxies contains '{entry}', which is not a valid CIDR network such as 10.0.0.0/8.");
    }
}
