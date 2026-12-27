using System;
using System.IO;
using System.Net;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Extensions;

/// <summary>Marks an endpoint that is refused over plain HTTP. See <see cref="HttpsRequirement"/>.</summary>
public sealed class HttpsRequiredMetadata;

/// <summary>
/// Passwords and codes only over HTTPS: outside Development, plain HTTP gets neither the
/// pages that ask for them nor an answer from the endpoints that take them. The pages matter
/// most, because a password that reaches an endpoint has already travelled in plain text.
/// </summary>
public static class HttpsRequirement
{
    /// <summary>What a refusal is recorded as in the audit log.</summary>
    public const string EventType = "Security.HttpsRequired";

    // Longer than any host name with a port. With AllowedHosts "*" the client chooses the text.
    private const int MaxLoggedHostLength = 255;

    /// <summary>For every endpoint that takes a password or a code, shows a secret, or shows a form for one of them.</summary>
    public static TBuilder RequireHttps<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new HttpsRequiredMetadata());

    /// <summary>
    /// Refuses plain HTTP to the endpoints marked with <see cref="RequireHttps{TBuilder}"/>, before
    /// anything reads the request's body. Needs the forwarded headers to have been applied.
    /// </summary>
    public static WebApplication UseHttpsRequirement(this WebApplication app, HedgehogConfig config)
    {
        if (app.Environment.IsDevelopment()) return app;

        var logger = HedgehogLogger.ForContext(typeof(HttpsRequirement));
        if (!config.Security.Https.RequireHttps)
        {
            logger.Warning("Security.Https.RequireHttps is off: the panel accepts passwords over plain HTTP, where anyone " +
                           "between it and the browser can read them.");
            return app;
        }

        app.Use((context, next) =>
        {
            var refused = context.GetEndpoint()?.Metadata.GetMetadata<HttpsRequiredMetadata>() != null
                          && !context.Request.IsHttps && !StaysOnThisMachine(context.Request);
            return refused ? RefuseAsync(context, logger) : next(context);
        });
        return app;
    }

    /// <summary>
    /// Whether the address in the browser names the machine it runs on, so nothing goes over a
    /// network. The Host header says that; the client's address does not, because Docker passes on
    /// even <c>http://localhost:5050</c> from the gateway of the containers' network.
    /// </summary>
    private static bool StaysOnThisMachine(HttpRequest request)
    {
        // A trusted proxy said that its client used plain HTTP. It may have replaced the Host
        // header with its own address for the panel, so that one says nothing about the client. The
        // forwarded headers middleware leaves this header behind when it takes the scheme from a
        // trusted proxy; a client that sends it itself only does without the exception.
        return !request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalProtoHeaderName) && NamesThisMachine(request.Host);
    }

    private static bool NamesThisMachine(HostString host) =>
        host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>
    /// 403, not 426 Upgrade Required: that one has to carry an Upgrade header, which older versions
    /// of nginx, such as 1.28, pass on over HTTP/2, where some browsers then reject the whole response.
    /// </summary>
    private static async Task RefuseAsync(HttpContext context, ILoggerService logger)
    {
        await ReportAsync(context, logger);

        var response = context.Response;
        response.StatusCode = StatusCodes.Status403Forbidden;
        // Not to be shown again once the address or the proxy is right.
        response.Headers.CacheControl = "no-store";

        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await response.WriteAsJsonAsync(new
            {
                error = "The panel accepts passwords only over HTTPS. Open its address with https://. If it already starts " +
                        "with that, the panel's operator has to check the reverse proxy: X-Forwarded-Proto and Security__TrustedProxies.",
                httpsRequired = true
            });
            return;
        }

        var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var page = await File.ReadAllTextAsync(Path.Combine(env.ContentRootPath, "Web", "wwwroot", "error-pages", "https-required.html"));
        response.ContentType = "text/html; charset=utf-8";
        await response.WriteAsync(page.Replace("<!-- https-link -->", HttpsLink(context.Request.Host)));
    }

    /// <summary>
    /// A link to the same host over HTTPS, without the port, which was the one for plain HTTP. None
    /// when a proxy replaced the host with its own address for the panel, which leads nowhere.
    /// </summary>
    private static string HttpsLink(HostString host) =>
        !host.HasValue || NamesThisMachine(host)
            ? ""
            : $"<a class=\"err-btn primary\" href=\"https://{HtmlEncoder.Default.Encode(host.Host)}/\">Open with HTTPS</a>";

    /// <summary>
    /// Tells the operator what to change: once per client and window, in the log file as in the
    /// audit log, since a client can cause this with every request.
    /// </summary>
    private static async Task ReportAsync(HttpContext context, ILoggerService logger)
    {
        var request = context.Request;
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        // The route instead of the requested path, which may hold whatever the client puts into it.
        var path = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var refusal = new SecurityEvent(EventType, null, null, ip, request.Headers.UserAgent, false,
            new { path, signal = "Plain HTTP" });
        if (!context.RequestServices.GetRequiredService<SecurityEventThrottle>().ShouldRecord(refusal)) return;

        var host = request.Host.ToString();
        if (host.Length > MaxLoggedHostLength) host = host[..MaxLoggedHostLength];
        // The middleware removes what it believed, so a header that is still there was not believed.
        var advice = request.Headers.ContainsKey(ForwardedHeadersDefaults.XForwardedProtoHeaderName)
            ? "The request has an X-Forwarded-Proto header, but it came from an address the panel does not trust. If that address is your reverse proxy, add it to Security__TrustedProxies."
            : request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalProtoHeaderName)
                ? "The reverse proxy says that it was asked over plain HTTP. If something in front of it takes the HTTPS connections, it has to pass on the X-Forwarded-Proto it gets."
                : "The request has no X-Forwarded-Proto header. If it came through a reverse proxy that people reach over HTTPS, the proxy has to send one.";

        logger.Warning("Refused {Method} {Path} over plain HTTP. Host={Host}, IP={IP}. {Advice}", request.Method, path ?? "", host, ip, advice);
        await logger.LogSecurityEventAsync(refusal);
    }
}
