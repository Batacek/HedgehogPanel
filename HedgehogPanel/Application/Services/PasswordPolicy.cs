namespace HedgehogPanel.Application.Services;

/// <summary>The rules every new password has to follow, wherever it is set.</summary>
public static class PasswordPolicy
{
    public const int MinLength = 8;
    public const int MaxLength = 256;

    /// <summary>Returns why <paramref name="password"/> is not acceptable, or null when it is.</summary>
    public static string? Check(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return "Password is required.";

        if (password.Length < MinLength)
            return $"Password must be at least {MinLength} characters long.";

        if (password.Length > MaxLength)
            return $"Password must not exceed {MaxLength} characters.";

        return null;
    }
}
