using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Codes that each take the place of the second factor once, for somebody without their phone. The
/// panel shows them when it makes them and keeps only hashes. They are random, so a plain hash is
/// enough: with 80 bits there are too many to try them all.
/// </summary>
public static class RecoveryCodes
{
    /// <summary>How many a user gets at a time.</summary>
    public const int Count = 10;

    /// <summary>With this many left or fewer, the panel says that it is time for new ones.</summary>
    public const int Few = 3;

    // 32 characters, 5 bits each. No 0/O or 1/I, so a code copied from paper is not misread.
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int Length = 16;

    /// <summary>New codes as people see them, <c>XXXX-XXXX-XXXX-XXXX</c>.</summary>
    public static IReadOnlyList<string> NewSet() =>
        Enumerable.Range(0, Count).Select(_ => Display(RandomNumberGenerator.GetString(Alphabet, Length))).ToList();

    /// <summary>A code as typed without dashes, spaces and lower case, or null when it cannot be one.</summary>
    public static string? Read(string? typed)
    {
        var code = string.Concat((typed ?? string.Empty).Where(c => c != '-' && !char.IsWhiteSpace(c))).ToUpperInvariant();
        return code.Length == Length && code.All(Alphabet.Contains) ? code : null;
    }

    /// <summary>What is stored of a code: worth nothing for another account.</summary>
    public static string HashOf(Guid userId, string code)
    {
        var normalized = Read(code) ?? throw new ArgumentException("This is not a recovery code.", nameof(code));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"hedgehog-recovery-code-v1|{userId:N}|{normalized}")));
    }

    private static string Display(string code) => string.Join('-', code.Chunk(4).Select(part => new string(part)));
}
