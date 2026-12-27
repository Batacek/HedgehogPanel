using System;
using System.Globalization;
using System.Security.Cryptography;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Extensions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.API.Auth;

/// <summary>A sign-in whose password was right and that still needs a code.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="Stamp">The <see cref="SessionStamp"/> of the account as it was when the password was checked.</param>
/// <param name="StaySignedIn">Whether the user asked to stay signed in.</param>
public sealed record PendingSignIn(Guid AccountId, string Stamp, bool StaySignedIn);

/// <summary>
/// Remembers between the two steps of signing in that the password was right, in a cookie of the
/// browser that typed it. The cookie is encrypted and lasts a few minutes. It is no session: only the
/// second step reads it, and there it stands for the password, never for the code.
/// </summary>
public sealed class PendingSignIns
{
    /// <summary>Long enough to find the phone.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Longer than the cookie ever is; anything beyond is not worth decrypting.</summary>
    private const int MaxCookieLength = 1024;

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;
    private readonly bool _secure;
    private readonly string _cookieName;

    public PendingSignIns(IDataProtectionProvider dataProtection, TimeProvider time, IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(dataProtection);
        // A purpose of its own: no other cookie of the panel can pass for this one, nor the other way round.
        _protector = dataProtection.CreateProtector("HedgehogPanel.PendingSignIn.v1");
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _secure = !environment.IsDevelopment();
        _cookieName = HedgehogStartupExtensions.CookieName(environment, "HedgehogSignIn");
    }

    /// <summary>Gives the browser the cookie, once the password of <paramref name="account"/> was right.</summary>
    public void Begin(HttpContext ctx, AccountSessionState account, bool staySignedIn)
    {
        var now = _time.GetUtcNow();
        var content = string.Join('|', account.Id.ToString("N"), now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            staySignedIn ? "stay" : "leave", SessionStamp.Of(account));
        ctx.Response.Cookies.Append(_cookieName, _protector.Protect(content), Options(now + Lifetime));
    }

    /// <summary>What the browser's cookie says, or null when there is none that the panel made in the last minutes.</summary>
    public PendingSignIn? Find(HttpContext ctx)
    {
        if (ctx.Request.Cookies[_cookieName] is not { Length: > 0 and <= MaxCookieLength } cookie) return null;

        string[] parts;
        try
        {
            parts = _protector.Unprotect(cookie).Split('|');
        }
        catch (CryptographicException)
        {
            // Made up, changed, or from before the keys were replaced.
            return null;
        }

        return parts.Length == 4 && Guid.TryParse(parts[0], out var account) && SessionPolicy.TryParseStarted(parts[1], out var began)
               && _time.GetUtcNow() < began + Lifetime
            ? new PendingSignIn(account, parts[3], parts[2] == "stay")
            : null;
    }

    /// <summary>Takes the cookie away, once the sign-in is over in one way or the other.</summary>
    public void End(HttpContext ctx) => ctx.Response.Cookies.Delete(_cookieName, Options(null));

    private CookieOptions Options(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = _secure,
        Path = "/",
        Expires = expires,
        IsEssential = true
    };
}
