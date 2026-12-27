using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.API.Auth;

/// <summary>How the account that is being signed in to knows the client, if at all.</summary>
/// <param name="KnownAddress">It signed in from this address lately.</param>
/// <param name="Device">The browser, when it signed in in it lately.</param>
public sealed record ClientTrust(bool KnownAddress, Guid? Device);

/// <summary>
/// Remembers where each account signs in: the address, stored in the database, and the browser, which
/// gets a cookie that says so. Failed sign-ins from elsewhere do not lock the account for these
/// clients. That is all the cookie is good for: it signs nobody in, and holds no secret. It is
/// encrypted, belongs to one account and one password, and an account that gets another password
/// forgets its addresses too. The same goes for turning two-factor authentication on: a client that
/// is known has shown the second factor.
/// </summary>
public sealed class TrustedClients
{
    /// <summary>Longer than the cookie ever is; anything beyond is not worth decrypting.</summary>
    private const int MaxCookieLength = 1024;

    private readonly IKnownAddressRepository _addresses;
    private readonly IPanelSettings _settings;
    private readonly TimeProvider _time;
    private readonly IDataProtector _protector;
    private readonly bool _secure;
    private readonly string _cookieName;

    // Made with the instance, which the application's own container creates, so security events go
    // to that application's database.
    private readonly ILoggerService _logger = HedgehogLogger.ForContext(typeof(TrustedClients));

    public TrustedClients(IKnownAddressRepository addresses, IPanelSettings settings, TimeProvider time,
        IDataProtectionProvider dataProtection, IWebHostEnvironment environment)
    {
        _addresses = addresses ?? throw new ArgumentNullException(nameof(addresses));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        // A purpose of its own: no other cookie of the panel can pass for this one, nor the other way round.
        _protector = dataProtection.CreateProtector("HedgehogPanel.DeviceCookie.v1");
        _secure = !environment.IsDevelopment();
        _cookieName = HedgehogStartupExtensions.CookieName(environment, "HedgehogDevice");
    }

    /// <summary>
    /// What the account called <paramref name="username"/> knows about the client. For a name without
    /// an account the answer is that it knows nothing, after the same work.
    /// </summary>
    /// <param name="ctx">The request to sign in.</param>
    /// <param name="username">The name as typed.</param>
    /// <param name="client">The client's address as <see cref="ClientNetwork"/> writes it.</param>
    public async Task<ClientTrust> FindAsync(HttpContext ctx, string username, string client)
    {
        var policy = _settings.Lockout;
        var now = _time.GetUtcNow();
        var device = policy.TrustDevices ? ReadCookie(ctx) : null;
        if (device != null && now >= device.SignedInAt.AddDays(policy.DeviceDays)) device = null;
        // All clients without an address would be known together.
        var byAddress = policy.TrustKnownAddresses && client != ClientNetwork.Unknown;
        if (!byAddress && device == null) return new ClientTrust(false, null);

        SignInHistory history;
        try
        {
            history = await _addresses.FindAsync(username, client, now.AddDays(-policy.KnownAddressDays));
        }
        // Without the database the sign-in fails anyway. Any other failure must not keep people out:
        // the client then counts as one the account does not know.
        catch (Exception ex) when (ex is not DatabaseConnectionException)
        {
            _logger.Error(ex, "Could not look up whether an account knows the client that signs in to it.");
            return new ClientTrust(false, null);
        }

        var known = device != null && device.AccountId == history.AccountId
                    && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(device.Stamp), Encoding.ASCII.GetBytes(StampOf(device.AccountId, history.PasswordHash!, history.TwoFactorId)));
        return new ClientTrust(byAddress && history.KnownAddress, known ? device!.Id : null);
    }

    /// <summary>
    /// Makes the client known to an account it has just signed in to, and records an address that is
    /// new. The sign-in has succeeded, so a failure here is only logged.
    /// </summary>
    /// <param name="ctx">The request to answer.</param>
    /// <param name="account">The account as it was when the password was checked.</param>
    /// <param name="client">The client's address as <see cref="ClientNetwork"/> writes it.</param>
    /// <param name="knownBefore">
    /// Given when the client has not shown the second factor this time: it then stays what it was to the
    /// account, the same browser and the same address, and does not become known as anything else. A
    /// known browser or address may get some codes wrong, so nobody without the second factor gets a new one.
    /// </param>
    public async Task RememberAsync(HttpContext ctx, AccountSessionState account, string client, ClientTrust? knownBefore = null)
    {
        var policy = _settings.Lockout;
        var now = _time.GetUtcNow();

        // A new one every time, so failures counted for a stolen copy are not held against its owner.
        if (policy.TrustDevices && knownBefore is not { Device: null })
            IssueCookie(ctx, account, knownBefore?.Device ?? Guid.NewGuid(), now, policy.DeviceDays);

        if (!policy.TrustKnownAddresses || client == ClientNetwork.Unknown || knownBefore is { KnownAddress: false }) return;
        try
        {
            if (!await _addresses.RememberAsync(account, client, now, now.AddDays(-policy.KnownAddressDays))) return;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Could not remember the address user {Username} signed in from.", account.Username);
            return;
        }

        await _logger.LogSecurityEventAsync(new SecurityEvent(
            "User.AddressRemembered",
            account.Id,
            null,
            ctx.Connection.RemoteIpAddress?.ToString() ?? ClientNetwork.Unknown,
            ctx.Request.Headers["User-Agent"],
            true,
            new { address = client }));
    }

    private sealed record DeviceCookie(Guid AccountId, Guid Id, DateTimeOffset SignedInAt, string Stamp);

    private void IssueCookie(HttpContext ctx, AccountSessionState account, Guid device, DateTimeOffset now, int days)
    {
        var content = string.Join('|', account.Id.ToString("N"), device.ToString("N"),
            now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), StampOf(account.Id, account.PasswordHash, account.TwoFactorId));
        ctx.Response.Cookies.Append(_cookieName, _protector.Protect(content), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = _secure,
            Path = "/",
            Expires = now.AddDays(days),
            IsEssential = true
        });
    }

    /// <summary>What the browser's cookie says, or null when there is none that the panel made.</summary>
    private DeviceCookie? ReadCookie(HttpContext ctx)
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

        return parts.Length == 4 && Guid.TryParse(parts[0], out var account) && Guid.TryParse(parts[1], out var id)
               && SessionPolicy.TryParseStarted(parts[2], out var signedInAt)
            ? new DeviceCookie(account, id, signedInAt, parts[3])
            : null;
    }

    /// <summary>
    /// A fingerprint of the account's password hash and two-factor authentication, so that the cookie is
    /// worth nothing once the account has another password, or a second factor the browser never showed.
    /// Nothing about the password can be told from it.
    /// </summary>
    private static string StampOf(Guid accountId, string passwordHash, Guid? twoFactorId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"hedgehog-device-stamp-v1|{accountId:N}|{passwordHash}{(twoFactorId is { } id ? $"|{id:N}" : "")}")));
}
