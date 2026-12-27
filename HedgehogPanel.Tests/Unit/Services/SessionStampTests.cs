using System;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>The fingerprint a session cookie carries of the account it was signed in with.</summary>
public class SessionStampTests
{
    private static readonly AccountSessionState State =
        new(Guid.Parse("6f1c2d3e-4b5a-4978-8a6b-5c4d3e2f1a0b"), "alice", "hh1$$2a$12$abcdefghijklmnopqrstuv", IsAdmin: true);

    [Fact]
    public void TheSameState_GivesTheSameStamp()
    {
        Assert.Equal(SessionStamp.Of(State), SessionStamp.Of(State with { }));
        Assert.True(SessionStamp.Matches(SessionStamp.Of(State), State));
    }

    [Fact]
    public void AChangeToAnyPart_GivesAnotherStamp()
    {
        var stamp = SessionStamp.Of(State);

        Assert.NotEqual(stamp, SessionStamp.Of(State with { Id = Guid.NewGuid() }));
        Assert.NotEqual(stamp, SessionStamp.Of(State with { Username = "alice2" }));
        Assert.NotEqual(stamp, SessionStamp.Of(State with { PasswordHash = State.PasswordHash + "x" }));
        Assert.NotEqual(stamp, SessionStamp.Of(State with { IsAdmin = false }));
        Assert.NotEqual(stamp, SessionStamp.Of(State with { TwoFactorId = Guid.NewGuid() }));
        // Off and on again is a change too.
        Assert.NotEqual(SessionStamp.Of(State with { TwoFactorId = Guid.NewGuid() }), SessionStamp.Of(State with { TwoFactorId = Guid.NewGuid() }));
    }

    [Fact]
    public void WithoutTwoFactorAuthentication_TheStampIsTheOneFromBeforeThereWasAny()
    {
        // Otherwise updating the panel would sign everybody out.
        Assert.Equal("daOTAYZa_fpC7rz7fdWhPGTYn_JyLg3T-6pcDdxSpRU", SessionStamp.Of(State));
    }

    [Fact]
    public void PartsCannotBeShiftedIntoEachOther()
    {
        // The same characters split differently between username and password hash.
        var a = State with { Username = "ab", PasswordHash = "c" };
        var b = State with { Username = "a", PasswordHash = "bc" };

        Assert.NotEqual(SessionStamp.Of(a), SessionStamp.Of(b));
    }

    [Fact]
    public void TheStamp_DoesNotContainThePasswordHashOrUsername()
    {
        var stamp = SessionStamp.Of(State);

        Assert.DoesNotContain("abcdefghij", stamp);
        Assert.DoesNotContain("alice", stamp);
        Assert.Equal(43, stamp.Length); // SHA-256 in base64url without padding
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-stamp")]
    public void AnythingElse_DoesNotMatch(string? stamp)
    {
        Assert.False(SessionStamp.Matches(stamp, State));
    }

    [Fact]
    public void TheStampOfAnotherState_DoesNotMatch()
    {
        Assert.False(SessionStamp.Matches(SessionStamp.Of(State with { IsAdmin = false }), State));
    }
}
