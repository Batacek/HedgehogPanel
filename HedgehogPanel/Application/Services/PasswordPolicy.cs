using System;
using System.Linq;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The rules every new password has to follow, wherever it is set. They are not applied when
/// somebody signs in, so a password from before a rule keeps working.
/// </summary>
public sealed class PasswordPolicy
{
    public const int MaxLength = 256;

    private readonly IPanelSettings _settings;
    private readonly IPanelModeProvider _mode;

    public PasswordPolicy(IPanelSettings settings, IPanelModeProvider mode)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _mode = mode ?? throw new ArgumentNullException(nameof(mode));
    }

    /// <summary>The shortest password accepted now.</summary>
    public int MinLength => _settings.PasswordMinLength;

    /// <summary>
    /// Returns why <paramref name="password"/> is not acceptable for the account named
    /// <paramref name="username"/>, or null when it is.
    /// </summary>
    public string? Check(string? username, string? password)
    {
        if (string.IsNullOrEmpty(password))
            return "Password is required.";

        // The sign-in form takes such a password for an empty one.
        if (string.IsNullOrWhiteSpace(password))
            return "Password must not consist of spaces only.";

        var minLength = MinLength;
        if (password.Length < minLength)
            return $"Password must be at least {minLength} characters long.";

        if (password.Length > MaxLength)
            return $"Password must not exceed {MaxLength} characters.";

        // A production panel locks an account with its public default password at the next start.
        if (_mode.Mode == PanelMode.Production && IsPublicDefault(username, password))
            return "This is the account's public default password. Choose another one.";

        return null;
    }

    private static bool IsPublicDefault(string? username, string password) =>
        DefaultAccounts.All.Any(a =>
            string.Equals(a.Username, username?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Password, password, StringComparison.Ordinal));
}
