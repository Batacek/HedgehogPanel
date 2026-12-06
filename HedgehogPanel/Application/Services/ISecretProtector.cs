namespace HedgehogPanel.Application.Services;

/// <summary>Encrypts secrets the panel has to keep in the database and be able to read back.</summary>
public interface ISecretProtector
{
    /// <summary>
    /// Encrypts <paramref name="secret"/> for the record named by <paramref name="context"/>.
    /// The result only decrypts with the same context, so it cannot be copied to another record.
    /// </summary>
    string Protect(string secret, string context);

    /// <summary>
    /// Decrypts what <see cref="Protect"/> stored. A value stored before encryption existed is
    /// returned as it is. Returns null when the value cannot be decrypted (another key, or changed).
    /// </summary>
    string? Unprotect(string stored, string context);

    /// <summary>Whether <paramref name="stored"/> is encrypted rather than an old plain value.</summary>
    bool IsProtected(string stored);
}
