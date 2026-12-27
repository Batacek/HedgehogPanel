using System;
using System.Globalization;
using System.Security.Cryptography;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Microsoft.AspNetCore.DataProtection;

namespace HedgehogPanel.API.Auth;

/// <summary>A secret that somebody was shown, but that nothing uses until a code proves that their app has it.</summary>
/// <param name="AccountId">Whose it is to be.</param>
/// <param name="SessionId">The session that asked for it.</param>
/// <param name="Stamp">The <see cref="SessionStamp"/> of the account as it was when the password was checked.</param>
/// <param name="Secret">The secret.</param>
public sealed record TwoFactorSetup(Guid AccountId, Guid SessionId, string Stamp, byte[] Secret);

/// <summary>
/// Hands a new secret to the page that shows it, along with an encrypted copy that the page sends back
/// with the first code. So nothing is stored for somebody who only looks, and nobody can turn it on
/// without having given the password, or with a secret the panel did not make.
/// </summary>
public sealed class TwoFactorSetups
{
    /// <summary>Long enough to install an app first.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;

    public TwoFactorSetups(IDataProtectionProvider dataProtection, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(dataProtection);
        _protector = dataProtection.CreateProtector("HedgehogPanel.TwoFactorSetup.v1");
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public string Seal(AccountSessionState account, Guid sessionId, byte[] secret) =>
        _protector.Protect(string.Join('|', account.Id.ToString("N"), sessionId.ToString("N"),
            _time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), SessionStamp.Of(account), Convert.ToBase64String(secret)));

    /// <summary>Reads what <see cref="Seal"/> made for this session, or null when it is something else or too old.</summary>
    public TwoFactorSetup? Open(string? sealedSetup, Guid accountId, Guid sessionId)
    {
        if (string.IsNullOrEmpty(sealedSetup)) return null;

        string[] parts;
        try
        {
            parts = _protector.Unprotect(sealedSetup).Split('|');
        }
        catch (CryptographicException)
        {
            return null;
        }

        return parts.Length == 5 && Guid.TryParse(parts[0], out var account) && account == accountId
               && Guid.TryParse(parts[1], out var session) && session == sessionId
               && SessionPolicy.TryParseStarted(parts[2], out var began) && _time.GetUtcNow() < began + Lifetime
            ? new TwoFactorSetup(account, session, parts[3], Convert.FromBase64String(parts[4]))
            : null;
    }
}
