namespace HedgehogPanel.Application.Services;

/// <summary>Turns passwords into stored hashes and checks passwords against them.</summary>
public interface IPasswordHasher
{
    /// <summary>Hashes <paramref name="password"/> with the current settings.</summary>
    string Hash(string password);

    /// <summary>
    /// Checks <paramref name="password"/> against <paramref name="storedHash"/>. A hash made with
    /// older or weaker settings still verifies, and the result asks for it to be replaced.
    /// </summary>
    PasswordCheck Verify(string password, string storedHash);

    /// <summary>
    /// Spends about as long as checking a real password, without a real hash. Used when the
    /// account does not exist, so the time a login takes does not reveal whether it does.
    /// </summary>
    void VerifyAgainstDummy(string password);
}

public enum PasswordCheck
{
    /// <summary>The password does not match, or the hash cannot be checked.</summary>
    Failed,

    /// <summary>The password matches and the hash is up to date.</summary>
    Succeeded,

    /// <summary>The password matches, but the hash should be replaced by <see cref="IPasswordHasher.Hash"/>.</summary>
    SucceededNeedsRehash
}
