using System;
using System.Collections.Generic;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>How long wrong codes make a client wait, and what that leaves to somebody who guesses.</summary>
public class WrongCodeLimitTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(10, 32)]
    [InlineData(15, 1024)]
    [InlineData(16, 1440)]
    [InlineData(1000, 1440)]
    public void TheWait_DoublesFromTheFifthWrongCode_UpToADay(int failures, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), WrongCodeLimit.WaitAfter(failures));
    }

    [Theory]
    [InlineData(0)]
    // Taking a break until the first failures no longer count does not pay either.
    [InlineData(16)]
    [InlineData(30)]
    public void AYearOfGuessing_IsNearlyHopeless(int pauseAfter)
    {
        var start = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var failures = new List<DateTimeOffset>();
        var guesses = 0;
        for (var now = start; now < start.AddDays(365);)
        {
            guesses++;
            failures.Add(now);
            failures.RemoveAll(at => at <= now - WrongCodeLimit.CountsFor);
            now += pauseAfter > 0 && failures.Count >= pauseAfter ? WrongCodeLimit.CountsFor : WrongCodeLimit.WaitAfter(failures.Count);
        }

        Assert.InRange(guesses, 100, 380);
        // Three codes of a million are right at any time.
        Assert.True(1 - Math.Pow(1 - (2 * Totp.Tolerance + 1) / 1e6, guesses) < 0.00115);
    }

    [Fact]
    public void AKnownClient_HasAllowancesOfItsOwn_AheadOfTheOneForEverybody()
    {
        var browser = Guid.NewGuid();

        Assert.Equal([WrongCodeLimit.Others], WrongCodeLimit.AllowancesOf(null, false, "203.0.113.5"));
        Assert.Equal([$"browser:{browser:N}", "address:203.0.113.5", WrongCodeLimit.Others], WrongCodeLimit.AllowancesOf(browser, true, "203.0.113.5"));
        // What the longest address takes fits the column it is stored in.
        Assert.True(WrongCodeLimit.AllowancesOf(null, true, new string('x', 64))[0].Length <= 80);
    }
}
