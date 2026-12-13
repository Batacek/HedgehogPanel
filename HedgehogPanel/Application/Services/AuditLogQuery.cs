using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Linq;
using HedgehogPanel.Application.Repositories;

namespace HedgehogPanel.Application.Services;

/// <summary>A checked request for one page of the audit log.</summary>
public sealed record AuditLogQuery(SecurityEventFilter Filter, int PageSize)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    /// <summary>As long as the <c>event_type</c> column allows.</summary>
    public const int MaxEventTypeLength = 100;

    /// <summary>The most event types one request may name.</summary>
    public const int MaxEventTypes = 25;

    /// <summary>As long as the <c>ip_address</c> column allows.</summary>
    public const int MaxIpAddressLength = 45;

    // 8 bytes of time and 16 of id, in base64url without padding.
    private const int CursorBytes = 24;
    private const int CursorLength = 32;

    /// <summary>
    /// Checks the query string values of an audit log request. An empty value counts as not
    /// given. On failure, <paramref name="error"/> says what is wrong.
    /// </summary>
    public static bool TryParse(
        string? eventType, string? userId, string? username, string? success,
        string? from, string? to, string? ipAddress, string? limit, string? cursor,
        out AuditLogQuery query, out string error)
    {
        query = new AuditLogQuery(new SecurityEventFilter(), DefaultPageSize);
        var filter = new SecurityEventFilter();

        if (Given(eventType, out var typeList))
        {
            // One type, or several separated by commas: an event of any of them matches.
            var types = typeList.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (types.Length > MaxEventTypes)
                return Fail($"eventType must not name more than {MaxEventTypes} types.", out error);
            if (types.Any(t => t.Length > MaxEventTypeLength))
                return Fail($"Each eventType must not exceed {MaxEventTypeLength} characters.", out error);
            if (types.Length > 0)
                filter = filter with { EventTypes = types };
        }

        if (Given(userId, out var userIdText))
        {
            if (!Guid.TryParse(userIdText, out var guid))
                return Fail("userId must be a GUID.", out error);
            filter = filter with { UserId = guid };
        }

        if (Given(username, out var name))
        {
            if (name.Length > UsernamePolicy.MaxLength)
                return Fail($"username must not exceed {UsernamePolicy.MaxLength} characters.", out error);
            filter = filter with { Username = name };
        }

        if (Given(success, out var successText))
        {
            if (!bool.TryParse(successText, out var value))
                return Fail("success must be true or false.", out error);
            filter = filter with { Success = value };
        }

        if (Given(from, out var fromText))
        {
            if (!TryParseTime(fromText, out var value))
                return Fail(TimeError("from"), out error);
            filter = filter with { FromUtc = value };
        }

        if (Given(to, out var toText))
        {
            if (!TryParseTime(toText, out var value))
                return Fail(TimeError("to"), out error);
            filter = filter with { ToUtc = value };
        }

        if (filter.FromUtc > filter.ToUtc)
            return Fail("from must not be later than to.", out error);

        if (Given(ipAddress, out var ip))
        {
            if (ip.Length > MaxIpAddressLength)
                return Fail($"ipAddress must not exceed {MaxIpAddressLength} characters.", out error);
            filter = filter with { IpAddress = ip };
        }

        var pageSize = DefaultPageSize;
        if (Given(limit, out var limitText))
        {
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out pageSize)
                || pageSize < 1 || pageSize > MaxPageSize)
                return Fail($"limit must be a whole number from 1 to {MaxPageSize}.", out error);
        }

        if (Given(cursor, out var cursorText))
        {
            if (!TryDecodeCursor(cursorText, out var position))
                return Fail("cursor is not valid; use the nextCursor of an earlier page.", out error);
            filter = filter with { Before = position };
        }

        query = new AuditLogQuery(filter, pageSize);
        error = string.Empty;
        return true;
    }

    /// <summary>The cursor that continues after <paramref name="position"/>.</summary>
    public static string EncodeCursor(SecurityEventCursor position)
    {
        Span<byte> bytes = stackalloc byte[CursorBytes];
        BinaryPrimitives.WriteInt64BigEndian(bytes, position.OccurredAtUtc.Ticks);
        position.Id.TryWriteBytes(bytes[8..], bigEndian: true, out _);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Reads a cursor made by <see cref="EncodeCursor"/>; anything else is refused.</summary>
    public static bool TryDecodeCursor(string value, out SecurityEventCursor position)
    {
        position = new SecurityEventCursor(default, Guid.Empty);
        if (value.Length != CursorLength)
            return false;

        Span<byte> bytes = stackalloc byte[CursorBytes];
        if (Base64Url.DecodeFromChars(value, bytes, out var consumed, out var written) != System.Buffers.OperationStatus.Done
            || consumed != CursorLength || written != CursorBytes)
            return false;

        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return false;

        position = new SecurityEventCursor(new DateTime(ticks, DateTimeKind.Utc), new Guid(bytes[8..], bigEndian: true));
        return true;
    }

    private static bool Given(string? value, out string trimmed)
    {
        trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length > 0;
    }

    // ISO 8601 only, so a date such as 07/12/2026 is never read the wrong way round. K is
    // the offset: Z, +01:00, or nothing for UTC.
    private static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd"
    ];

    /// <summary>
    /// An ISO 8601 time, taken as UTC when it has no offset. Whitespace is refused: an
    /// unencoded "+01:00" in a query string arrives as " 01:00", and must not be read as
    /// something else.
    /// </summary>
    private static bool TryParseTime(string value, out DateTime utc)
    {
        utc = default;
        if (!DateTimeOffset.TryParseExact(value, TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed))
            return false;

        utc = parsed.UtcDateTime;
        return true;
    }

    private static string TimeError(string name) =>
        $"{name} must be an ISO 8601 time such as 2026-12-07T10:00:00Z; write + in an offset as %2B.";

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }
}
