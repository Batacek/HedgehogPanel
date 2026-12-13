using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Repositories;

/// <summary>
/// The position of an event in the audit log, newest first: the next page starts with the
/// events strictly older than this one.
/// </summary>
public sealed record SecurityEventCursor(DateTime OccurredAtUtc, Guid Id);

/// <summary>
/// Which security events to list. Every condition that is set must hold; an unset one matches
/// everything.
/// </summary>
public sealed record SecurityEventFilter
{
    /// <summary>Exact event types, such as <c>User.Login.Failed</c>; an event of any of them matches.</summary>
    public IReadOnlyList<string>? EventTypes { get; init; }

    /// <summary>Events about this user or performed by them.</summary>
    public Guid? UserId { get; init; }

    /// <summary>
    /// Events about or by the account with this username, and events that name it, such as a
    /// failed sign-in with it. Usernames match exactly.
    /// </summary>
    public string? Username { get; init; }

    public bool? Success { get; init; }

    /// <summary>The earliest time, inclusive.</summary>
    public DateTime? FromUtc { get; init; }

    /// <summary>The latest time, exclusive.</summary>
    public DateTime? ToUtc { get; init; }

    /// <summary>The client address exactly as it was recorded.</summary>
    public string? IpAddress { get; init; }

    /// <summary>Only events older than this one, to continue from an earlier page.</summary>
    public SecurityEventCursor? Before { get; init; }
}

/// <summary>
/// One recorded security event with the usernames of the accounts it names, where they still
/// exist. <see cref="MetadataJson"/> is the raw stored metadata, not meant to be shown as it is.
/// </summary>
public sealed record SecurityEventRecord(
    Guid Id,
    DateTime OccurredAtUtc,
    string EventType,
    bool Success,
    Guid? UserId,
    string? Username,
    Guid? ActorUserId,
    string? ActorUsername,
    string IpAddress,
    string? UserAgent,
    string? MetadataJson);

public interface ISecurityEventRepository
{
    /// <summary>The most a single call may return, so no caller reads the whole log at once.</summary>
    public const int MaxLimit = 500;

    /// <summary>The longest user agent returned; a longer one is cut off.</summary>
    public const int MaxUserAgentLength = 512;

    /// <summary>
    /// Lists the events matching <paramref name="filter"/>, newest first, at most
    /// <paramref name="limit"/> of them (1 to <see cref="MaxLimit"/>).
    /// </summary>
    Task<IReadOnlyList<SecurityEventRecord>> ListAsync(SecurityEventFilter filter, int limit);

    /// <summary>
    /// Deletes the oldest events from before <paramref name="cutoffUtc"/>, at most
    /// <paramref name="batchSize"/> of them, so one call never holds the table for long.
    /// </summary>
    /// <returns>How many were deleted; fewer than the batch size means none older are left.</returns>
    Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, int batchSize);
}
