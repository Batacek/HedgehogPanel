using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Logging;

/// <summary>Keeping events a client causes with every request from flooding the audit log.</summary>
public class SecurityEventThrottleTests
{
    private static SecurityEvent Refused(string ip = "203.0.113.7", string type = "Security.RateLimited") =>
        new(type, null, null, ip, "agent", false, new { path = "/api/me" });

    private static JsonElement Details(SecurityEvent summary) =>
        JsonSerializer.SerializeToElement(summary.Metadata);

    [Fact]
    public void TheFirstEventOfAClient_IsRecorded_TheRestOfTheWindowIsCounted()
    {
        var throttle = new SecurityEventThrottle();

        Assert.True(throttle.ShouldRecord(Refused()));
        for (var i = 0; i < 500; i++)
            Assert.False(throttle.ShouldRecord(Refused()));

        var summary = Assert.Single(throttle.Roll());
        Assert.Equal(SecurityEventThrottle.SummaryEventType, summary.EventType);
        Assert.Equal("203.0.113.7", summary.IpAddress);
        Assert.False(summary.Success);
        var details = Details(summary);
        Assert.Equal("Security.RateLimited", details.GetProperty("type").GetString());
        Assert.Equal(500, details.GetProperty("count").GetInt64());
        Assert.Equal("1", details.GetProperty("addresses").GetString());
        Assert.Equal(60, details.GetProperty("windowSeconds").GetInt32());
    }

    [Fact]
    public void OtherClients_Kinds_AndSubjects_AreRecordedEachOnce()
    {
        var throttle = new SecurityEventThrottle();

        Assert.True(throttle.ShouldRecord(Refused("203.0.113.7")));
        Assert.True(throttle.ShouldRecord(Refused("203.0.113.8")));
        Assert.True(throttle.ShouldRecord(Refused("203.0.113.7", "Security.UnauthorizedAccessAttempt"), "alice"));
        Assert.True(throttle.ShouldRecord(Refused("203.0.113.7", "Security.UnauthorizedAccessAttempt"), "bob"));
        Assert.False(throttle.ShouldRecord(Refused("203.0.113.7", "Security.UnauthorizedAccessAttempt"), "alice"));
    }

    [Fact]
    public void WithIpv6NetworksGrouped_AddressesOfOneNetworkAreOneClient()
    {
        var config = new HedgehogConfig();
        config.Security.RateLimit.GroupIpv6Networks = true;
        var grouped = new SecurityEventThrottle(config);
        var separate = new SecurityEventThrottle();

        Assert.True(grouped.ShouldRecord(Refused("2001:db8:1:2::1")));
        Assert.False(grouped.ShouldRecord(Refused("2001:db8:1:2::2")));
        Assert.True(grouped.ShouldRecord(Refused("2001:db8:1:3::1")));
        Assert.True(separate.ShouldRecord(Refused("2001:db8:1:2::1")));
        Assert.True(separate.ShouldRecord(Refused("2001:db8:1:2::2")));
        // The summary still counts the addresses themselves.
        Assert.Equal("1", Details(Assert.Single(grouped.Roll())).GetProperty("addresses").GetString());
    }

    [Fact]
    public void AfterTheWindow_EachClientIsRecordedAgain()
    {
        var throttle = new SecurityEventThrottle();
        Assert.True(throttle.ShouldRecord(Refused()));
        Assert.False(throttle.ShouldRecord(Refused()));

        throttle.Roll();

        Assert.True(throttle.ShouldRecord(Refused()));
        Assert.Empty(throttle.Roll()); // nothing was left out this time
    }

    [Fact]
    public void ManyClientsAtOnce_AreCappedForAllTogether_AndSummarised()
    {
        var throttle = new SecurityEventThrottle();

        // A spread-out flood: every request from another address.
        var recorded = Enumerable.Range(0, 5_000).Count(i => throttle.ShouldRecord(Refused($"10.0.{i / 256}.{i % 256}")));

        Assert.Equal(SecurityEventThrottle.MaxRecordedPerWindow, recorded);
        var summary = Assert.Single(throttle.Roll());
        Assert.Equal("various", summary.IpAddress);
        Assert.Equal(5_000 - SecurityEventThrottle.MaxRecordedPerWindow, Details(summary).GetProperty("count").GetInt64());
        Assert.Equal($"{SecurityEventThrottle.MaxCountedAddresses}+", Details(summary).GetProperty("addresses").GetString());
    }

    [Fact]
    public void EachKindGetsItsOwnSummary()
    {
        var throttle = new SecurityEventThrottle();
        foreach (var type in new[] { "Security.RateLimited", "Security.UnauthorizedAccessAttempt" })
            for (var i = 0; i < 3; i++)
                throttle.ShouldRecord(Refused(type: type));

        var types = throttle.Roll().Select(s => Details(s).GetProperty("type").GetString()).OrderBy(t => t).ToArray();

        Assert.Equal(new[] { "Security.RateLimited", "Security.UnauthorizedAccessAttempt" }, types);
    }

    [Fact]
    public async Task ParallelRequests_RecordEachKeyOnce_AndLoseNoCount()
    {
        var throttle = new SecurityEventThrottle();

        var results = await Task.WhenAll(Enumerable.Range(0, 2_000).Select(i =>
            Task.Run(() => throttle.ShouldRecord(Refused($"192.0.2.{i % 10}")))));

        Assert.Equal(10, results.Count(r => r));
        Assert.Equal(1_990, Details(Assert.Single(throttle.Roll())).GetProperty("count").GetInt64());
    }

    [Fact]
    public void ASummary_ShowsItsDetailsInTheAuditLog()
    {
        var throttle = new SecurityEventThrottle();
        throttle.ShouldRecord(Refused());
        throttle.ShouldRecord(Refused());

        var shown = AuditEventDetails.From(JsonSerializer.Serialize(Assert.Single(throttle.Roll()).Metadata));

        Assert.Equal("Security.RateLimited", shown["type"]);
        Assert.Equal(1L, shown["count"]);
        Assert.Equal("1", shown["addresses"]);
        Assert.Equal(60L, shown["windowSeconds"]);
    }
}
