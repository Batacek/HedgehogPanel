using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using HedgehogPanel.Application.Repositories;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// A fingerprint of what a session depends on: the account, its username, its password hash,
/// whether it is an administrator and its two-factor authentication. It is stored in the session cookie at sign-in and
/// compared with the account's current state on every request, so a change to any of these
/// ends the sessions from before it. The cookie is encrypted, so the fingerprint never
/// reaches the browser in readable form.
/// </summary>
public static class SessionStamp
{
    /// <summary>The claim the fingerprint is stored in.</summary>
    public const string ClaimType = "session_stamp";

    private const string Context = "hedgehog-session-stamp-v1";

    /// <summary>The fingerprint of <paramref name="state"/>.</summary>
    public static string Of(AccountSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Each part with its length first, so no two different states give the same input.
        Append(hash, Context);
        Append(hash, state.Id.ToString("N"));
        Append(hash, state.Username);
        Append(hash, state.PasswordHash);
        Append(hash, state.IsAdmin ? "admin" : "user");
        // Left out while it is off, so sessions from before there was such a thing go on.
        if (state.TwoFactorId is { } twoFactor) Append(hash, twoFactor.ToString("N"));
        return Base64Url.EncodeToString(hash.GetHashAndReset());
    }

    /// <summary>Whether <paramref name="stamp"/> is the fingerprint of <paramref name="state"/>, compared in constant time.</summary>
    public static bool Matches(string? stamp, AccountSessionState state)
    {
        if (string.IsNullOrEmpty(stamp))
            return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stamp), Encoding.ASCII.GetBytes(Of(state)));
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
