using System;
using System.Security.Cryptography;
using System.Text;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;
using BCryptNet = BCrypt.Net.BCrypt;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Hashes passwords with bcrypt in the panel itself, so passwords never travel to the database.
/// </summary>
/// <remarks>
/// <para>A stored hash names how it was made:</para>
/// <list type="bullet">
/// <item><c>hh1$</c> + bcrypt: the password is first run through HMAC-SHA256 with a fixed key,
/// so passwords longer than bcrypt's 72-byte limit are not cut short.</item>
/// <item><c>hh1p$</c> + bcrypt: the same, with the pepper as the HMAC key.</item>
/// <item><c>$2a$</c>… with no prefix: a hash written by PostgreSQL's <c>crypt()</c> before the
/// panel hashed passwords itself. It still verifies and is replaced at the next sign-in.</item>
/// <item><c>locked$</c>…: no hash at all, but a locked account (see <see cref="DefaultAccounts"/>).</item>
/// </list>
/// <para>A hash is replaced at sign-in whenever it is weaker than the current settings: a lower
/// work factor, no pepper while one is configured, or the old format.</para>
/// </remarks>
public sealed class BcryptPasswordHasher : IPasswordHasher
{
    public const string HashPrefix = "hh1$";
    public const string PepperedHashPrefix = PasswordPepper.PepperedHashPrefix;
    public const int MinimumProductionWorkFactor = 10;

    // Domain separation for hashes without a pepper: a plain SHA-256 of a password leaked
    // somewhere else cannot be tried against these hashes directly.
    private static readonly byte[] UnpepperedKey = Encoding.UTF8.GetBytes("HedgehogPanel password v1");

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(BcryptPasswordHasher));

    private readonly int _workFactor;
    private readonly PasswordPepper _pepper;
    private readonly Lazy<string> _dummyHash;

    public BcryptPasswordHasher(HedgehogConfig config, PasswordPepper pepper, IHostEnvironment environment)
    {
        _workFactor = config.Security.Passwords.WorkFactor;
        _pepper = pepper;

        if (_workFactor is < 4 or > 31)
        {
            throw new InvalidOperationException(
                $"Security.Passwords.WorkFactor is {_workFactor}; bcrypt accepts 4 to 31.");
        }

        if (_workFactor < MinimumProductionWorkFactor && !environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                $"Security.Passwords.WorkFactor is {_workFactor}; outside Development it has to be at least " +
                $"{MinimumProductionWorkFactor}. The default is 12.");
        }

        // Made on first use, with the same settings as real hashes, so checking it costs the same.
        _dummyHash = new Lazy<string>(() => Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));
    }

    public string Hash(string password)
    {
        var key = _pepper.Key;
        var prefix = key == null ? HashPrefix : PepperedHashPrefix;
        return prefix + BCryptNet.HashPassword(Prehash(password, key ?? UnpepperedKey), _workFactor);
    }

    public PasswordCheck Verify(string password, string storedHash)
    {
        if (storedHash.StartsWith(DefaultAccounts.LockedHashPrefix, StringComparison.Ordinal))
        {
            // A locked account: nothing verifies, and that is expected rather than worth a warning.
            return PasswordCheck.Failed;
        }

        if (storedHash.StartsWith(PepperedHashPrefix, StringComparison.Ordinal))
        {
            var key = _pepper.Key;
            if (key == null)
            {
                Logger.Error("A password hashed with a pepper was checked while no pepper is configured; " +
                             "the account cannot sign in until Security.Passwords.UsePepper is on again.");
                return PasswordCheck.Failed;
            }

            var bcrypt = storedHash[PepperedHashPrefix.Length..];
            return Check(Prehash(password, key), bcrypt, upToDate: !NeedsStrongerWork(bcrypt));
        }

        if (storedHash.StartsWith(HashPrefix, StringComparison.Ordinal))
        {
            var bcrypt = storedHash[HashPrefix.Length..];
            return Check(Prehash(password, UnpepperedKey), bcrypt,
                upToDate: _pepper.Key == null && !NeedsStrongerWork(bcrypt));
        }

        if (storedHash.StartsWith("$2", StringComparison.Ordinal))
        {
            // Written by PostgreSQL's crypt(), which hashed the password as it was.
            return Check(password, storedHash, upToDate: false);
        }

        Logger.Warning("A stored password hash is in a format the panel does not know; the sign-in is refused.");
        return PasswordCheck.Failed;
    }

    public void VerifyAgainstDummy(string password) => Verify(password, _dummyHash.Value);

    private static PasswordCheck Check(string input, string bcrypt, bool upToDate)
    {
        bool matches;
        try
        {
            matches = BCryptNet.Verify(input, bcrypt);
        }
        catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
        {
            Logger.Warning("A stored password hash could not be read; the sign-in is refused.");
            return PasswordCheck.Failed;
        }

        if (!matches) return PasswordCheck.Failed;
        return upToDate ? PasswordCheck.Succeeded : PasswordCheck.SucceededNeedsRehash;
    }

    private bool NeedsStrongerWork(string bcrypt)
    {
        try
        {
            return BCryptNet.PasswordNeedsRehash(bcrypt, _workFactor);
        }
        catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// HMAC-SHA256 of the password, as Base64: always 44 ASCII characters, well under bcrypt's
    /// 72-byte limit and free of the NUL bytes bcrypt stops at.
    /// </summary>
    private static string Prehash(string password, byte[] key)
    {
        using var hmac = new HMACSHA256(key);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(password)));
    }
}
