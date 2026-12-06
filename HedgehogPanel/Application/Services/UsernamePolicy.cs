namespace HedgehogPanel.Application.Services;

/// <summary>The rules for usernames, the same ones the login form accepts.</summary>
public static class UsernamePolicy
{
    public const int MaxLength = 64;

    /// <summary>Returns why <paramref name="username"/> is not acceptable, or null when it is.</summary>
    public static string? Check(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return "Username is required.";

        var trimmed = username.Trim();
        if (trimmed.Length > MaxLength)
            return $"Username must not exceed {MaxLength} characters.";

        foreach (var ch in trimmed)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-'))
                return "Username can only contain letters, digits, dots, underscores, and hyphens.";
        }

        return null;
    }
}
