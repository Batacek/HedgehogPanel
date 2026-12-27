using System;
using System.Collections.Generic;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The well-known accounts and sample servers of a demo panel. Their passwords are public,
/// so a production panel locks these accounts whenever they still use them.
/// </summary>
public static class DefaultAccounts
{
    /// <summary>
    /// Stored in place of a password hash to lock an account without deleting it or what it
    /// owns. No password verifies against it.
    /// </summary>
    public const string LockedHashPrefix = "locked$";

    /// <summary>The marker for an account locked because it still used its public default password.</summary>
    public const string LockedForDefaultPassword = LockedHashPrefix + "default-password";

    public const string AdminGroup = "admin";
    public const string UserGroup = "default";

    public static readonly IReadOnlyList<DefaultAccount> All =
    [
        new("admin", "admin123", "admin@example.batacek.eu", "Admin", "User", AdminGroup, 100),
        new("default_user", "user123", "default@example.batacek.eu", "Default", "User", UserGroup, 0)
    ];

    public static DefaultAccount Admin => All[0];

    /// <summary>
    /// Whether <paramref name="username"/> is the built-in administrator, who cannot be deleted. White
    /// space around the name and letter case do not matter, so every way of writing it is covered.
    /// </summary>
    public static bool IsAdminUser(string? username) =>
        string.Equals(username?.Trim(), Admin.Username, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is the group of administrators, which cannot be deleted, however it is written.</summary>
    public static bool IsAdminGroup(string? name) =>
        string.Equals(name?.Trim(), AdminGroup, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sample servers, owned by the demo administrator.</summary>
    public static readonly IReadOnlyList<SampleServer> Servers =
    [
        new("Main Server", "Primary production server", "main.hedgehog.batacek.eu", 50051),
        new("Backup Server", "Backup and redundancy server", "backup.hedgehog.batacek.eu", 50051),
        new("Development Server", "Development and testing environment", "dev.hedgehog.batacek.eu", 50051)
    ];
}

public sealed record DefaultAccount(
    string Username,
    string Password,
    string Email,
    string FirstName,
    string LastName,
    string Group,
    int GroupPriority);

public sealed record SampleServer(string Name, string Description, string Hostname, int DaemonPort);
