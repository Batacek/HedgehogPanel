using System;
using System.Linq;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Checking the query string of an audit log request and the page cursor.</summary>
public class AuditLogQueryTests
{
    private static bool Parse(out AuditLogQuery query, out string error,
        string? eventType = null, string? userId = null, string? username = null, string? success = null,
        string? from = null, string? to = null, string? ipAddress = null, string? limit = null, string? cursor = null) =>
        AuditLogQuery.TryParse(eventType, userId, username, success, from, to, ipAddress, limit, cursor, out query, out error);

    private static AuditLogQuery Accepted(
        string? eventType = null, string? userId = null, string? username = null, string? success = null,
        string? from = null, string? to = null, string? ipAddress = null, string? limit = null, string? cursor = null)
    {
        Assert.True(Parse(out var query, out var error, eventType, userId, username, success, from, to, ipAddress, limit, cursor), error);
        return query;
    }

    private static string Refused(
        string? eventType = null, string? userId = null, string? username = null, string? success = null,
        string? from = null, string? to = null, string? ipAddress = null, string? limit = null, string? cursor = null)
    {
        Assert.False(Parse(out _, out var error, eventType, userId, username, success, from, to, ipAddress, limit, cursor));
        Assert.False(string.IsNullOrWhiteSpace(error));
        return error;
    }

    [Fact]
    public void NothingGiven_MeansEverything_OnAPageOfTheDefaultSize()
    {
        var query = Accepted();

        Assert.Equal(new SecurityEventFilter(), query.Filter);
        Assert.Equal(AuditLogQuery.DefaultPageSize, query.PageSize);
    }

    [Fact]
    public void EmptyValues_CountAsNotGiven()
    {
        var query = Accepted(eventType: "", userId: " ", username: "", success: "", from: "", to: "", ipAddress: "", limit: "", cursor: "");

        Assert.Equal(new SecurityEventFilter(), query.Filter);
        Assert.Equal(AuditLogQuery.DefaultPageSize, query.PageSize);
    }

    [Fact]
    public void EveryFilter_IsTakenOver()
    {
        var user = Guid.NewGuid();

        var query = Accepted(eventType: " User.Login.Failed ", userId: user.ToString(), username: "alice", success: "False",
            from: "2026-12-01T00:00:00Z", to: "2026-12-07T10:30:00+01:00", ipAddress: "203.0.113.7", limit: "25");

        Assert.Equal(new[] { "User.Login.Failed" }, query.Filter.EventTypes);
        Assert.Equal(user, query.Filter.UserId);
        Assert.Equal("alice", query.Filter.Username);
        Assert.False(query.Filter.Success);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), query.Filter.FromUtc);
        Assert.Equal(new DateTime(2026, 12, 7, 9, 30, 0, DateTimeKind.Utc), query.Filter.ToUtc);
        Assert.Equal("203.0.113.7", query.Filter.IpAddress);
        Assert.Equal(25, query.PageSize);
    }

    [Theory]
    [InlineData("2026-12-07", "2026-12-07T00:00:00")]
    [InlineData("2026-12-07T10:00", "2026-12-07T10:00:00")]
    [InlineData("2026-12-07T10:00:00", "2026-12-07T10:00:00")]
    [InlineData("2026-12-07T10:00:00.123456Z", "2026-12-07T10:00:00.123456")]
    [InlineData("2026-12-07T10:00:00-05:30", "2026-12-07T15:30:00")]
    public void Times_AreReadAsIso8601_AndUtcWithoutAnOffset(string given, string utc)
    {
        var query = Accepted(from: given);

        Assert.Equal(DateTimeKind.Utc, query.Filter.FromUtc!.Value.Kind);
        Assert.Equal(DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), query.Filter.FromUtc.Value);
    }

    [Theory]
    [InlineData("07/12/2026")]                  // not ISO 8601: day and month could be either way round
    [InlineData("2026-12-07T10:00:00 01:00")]   // an unencoded + arrives as a space
    [InlineData("yesterday")]
    [InlineData("2026-13-01")]
    [InlineData("1767225600")]
    public void OtherTimes_AreRefused(string given)
    {
        Assert.Contains("from", Refused(from: given));
        Assert.Contains("to", Refused(to: given));
    }

    [Fact]
    public void SeveralEventTypes_SeparatedByCommas_AreAllTaken_OnceEach()
    {
        var query = Accepted(eventType: "User.Login.Failed, User.Login.Blocked,,User.Login.Failed ,");

        Assert.Equal(new[] { "User.Login.Failed", "User.Login.Blocked" }, query.Filter.EventTypes);
        Assert.Null(Accepted(eventType: " , ,").Filter.EventTypes);
    }

    [Fact]
    public void TooManyEventTypes_OrOneTooLong_AreRefused()
    {
        var many = string.Join(",", Enumerable.Range(0, AuditLogQuery.MaxEventTypes + 1).Select(i => $"Type.{i}"));
        Assert.Contains("eventType", Refused(eventType: many));
        Accepted(eventType: string.Join(",", Enumerable.Range(0, AuditLogQuery.MaxEventTypes).Select(i => $"Type.{i}")));
        Assert.Contains("eventType", Refused(eventType: "User.Login.Failed," + new string('E', AuditLogQuery.MaxEventTypeLength + 1)));
    }

    [Fact]
    public void FromLaterThanTo_IsRefused_ButTheSameInstantIsNot()
    {
        Refused(from: "2026-12-07T10:00:01Z", to: "2026-12-07T10:00:00Z");
        Accepted(from: "2026-12-07T10:00:00Z", to: "2026-12-07T11:00:00+01:00");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("201")]
    [InlineData("-1")]
    [InlineData("+5")]
    [InlineData("1e2")]
    [InlineData("10.0")]
    [InlineData("99999999999")]
    [InlineData("many")]
    public void APageSizeOutsideTheBounds_IsRefused(string limit)
    {
        Assert.Contains("limit", Refused(limit: limit));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("200", 200)]
    public void ThePageSizeBounds_AreAccepted(string limit, int expected)
    {
        Assert.Equal(expected, Accepted(limit: limit).PageSize);
    }

    [Fact]
    public void ValuesTooLongForTheirColumns_AreRefused()
    {
        Refused(eventType: new string('E', AuditLogQuery.MaxEventTypeLength + 1));
        Refused(username: new string('u', UsernamePolicy.MaxLength + 1));
        Refused(ipAddress: new string('1', AuditLogQuery.MaxIpAddressLength + 1));

        Accepted(eventType: new string('E', AuditLogQuery.MaxEventTypeLength),
            username: new string('u', UsernamePolicy.MaxLength),
            ipAddress: new string('1', AuditLogQuery.MaxIpAddressLength));
    }

    [Theory]
    [InlineData("userId", "not-a-guid")]
    [InlineData("success", "yes")]
    [InlineData("success", "1")]
    public void MalformedValues_AreRefused(string name, string value)
    {
        var error = name == "userId" ? Refused(userId: value) : Refused(success: value);
        Assert.Contains(name, error);
    }

    [Fact]
    public void TextThatLooksLikeSql_IsKeptAsAPlainValue()
    {
        var query = Accepted(eventType: "x' OR '1'='1", username: "a'--", ipAddress: "1;DROP");

        Assert.Equal(new[] { "x' OR '1'='1" }, query.Filter.EventTypes);
        Assert.Equal("a'--", query.Filter.Username);
        Assert.Equal("1;DROP", query.Filter.IpAddress);
    }

    [Fact]
    public void ACursor_SurvivesTheRoundTrip_ExactlyToTheTick()
    {
        var position = new SecurityEventCursor(new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234560), Guid.NewGuid());

        var encoded = AuditLogQuery.EncodeCursor(position);
        var query = Accepted(cursor: encoded);

        Assert.Equal(32, encoded.Length);
        Assert.Equal(position, query.Filter.Before);
        Assert.Equal(DateTimeKind.Utc, query.Filter.Before!.OccurredAtUtc.Kind);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]          // too long
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]            // padding is not part of the format
    [InlineData("!AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]            // not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/")]            // base64, not base64url
    [InlineData("_________________________________")]           // 33 characters
    public void AnythingButACursorMadeByThePanel_IsRefused(string cursor)
    {
        Assert.Contains("cursor", Refused(cursor: cursor));
    }

    [Fact]
    public void ACursorWithATimeOutOfRange_IsRefused()
    {
        // 0xFF... as ticks is negative; 0x7F... is beyond DateTime.MaxValue.
        Assert.False(AuditLogQuery.TryDecodeCursor("__________8AAAAAAAAAAAAAAAAAAAAA", out _));
        Assert.False(AuditLogQuery.TryDecodeCursor("f_________8AAAAAAAAAAAAAAAAAAAAA", out _));
    }
}
