using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace HedgehogPanel.Extensions;

/// <summary>
/// The headers that tell browsers what a page of the panel may do and who may use it, error
/// pages included.
/// </summary>
public static class SecurityHeaders
{
    /// <summary>The <see cref="HttpContext.Items"/> entry with the nonce for a page's inline script.</summary>
    public const string NonceItem = "csp-nonce";

    private static string ContentSecurityPolicy(string nonce) =>
        "default-src 'self'; " +
        $"script-src 'self' 'nonce-{nonce}'; " +
        // No inline styles or data: images: every stylesheet and image is a file of the panel's
        // own. Styles that scripts set through the DOM (such as React's style props) still work.
        "style-src 'self'; " +
        "img-src 'self'; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'none'; " +
        "frame-ancestors 'none'; " +
        "form-action 'self';";

    // Devices, sensors, location, payments and the screen: nothing in the panel asks for them, so
    // no script that ends up in a page can either. Browsers warn about names they do not know,
    // so check the browser's console after adding one.
    private const string PermissionsPolicy =
        "accelerometer=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), hid=(), " +
        "magnetometer=(), microphone=(), midi=(), payment=(), serial=(), usb=(), xr-spatial-tracking=()";

    /// <summary>Adds the headers to every response from here on, error pages included.</summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        // Made before the page is, because the page carries it too.
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Items[NonceItem] = nonce;

        var headers = context.Response.Headers;
        var hsts = headers.StrictTransportSecurity;

        // Set only when the response is about to go out: the exception handler empties the
        // response before it writes an error, and headers set by then would be gone. That goes
        // for HSTS too, which was set before this middleware.
        context.Response.OnStarting(() =>
        {
            if (hsts.Count > 0) headers.StrictTransportSecurity = hsts;
            headers.ContentSecurityPolicy = ContentSecurityPolicy(nonce);
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["Permissions-Policy"] = PermissionsPolicy;
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            return Task.CompletedTask;
        });

        return next(context);
    });
}
