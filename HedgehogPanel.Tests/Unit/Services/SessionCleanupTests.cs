using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Deleting stored sessions whose lifetime is over.</summary>
public class SessionCleanupTests
{
    private readonly Mock<IUserSessionRepository> _sessions = new();
    private readonly Mock<IPanelSettings> _settings = new();
    private readonly TestTimeProvider _time = new();

    private SessionCleanup Cleanup(int lifetimeHours)
    {
        _settings.SetupGet(s => s.SessionLifetimeHours).Returns(lifetimeHours);
        return new SessionCleanup(_sessions.Object, _settings.Object, _time);
    }

    [Fact]
    public async Task SessionsOlderThanTheLifetime_AreDeletedInBatches_UntilNoneAreLeft()
    {
        var cutoff = _time.GetUtcNow().AddHours(-168);
        _sessions.SetupSequence(s => s.DeleteStartedUpToAsync(cutoff, SessionCleanup.BatchSize))
            .ReturnsAsync(SessionCleanup.BatchSize)
            .ReturnsAsync(17);

        Assert.Equal(SessionCleanup.BatchSize + 17, await Cleanup(168).CleanUpOnceAsync());

        _sessions.Verify(s => s.DeleteStartedUpToAsync(cutoff, SessionCleanup.BatchSize), Times.Exactly(2));
    }

    [Fact]
    public async Task AHugeBacklog_IsWorkedOffOverSeveralRuns()
    {
        _sessions.Setup(s => s.DeleteStartedUpToAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>())).ReturnsAsync(SessionCleanup.BatchSize);

        await Cleanup(1).CleanUpOnceAsync();

        _sessions.Verify(s => s.DeleteStartedUpToAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>()), Times.Exactly(SessionCleanup.MaxBatchesPerRun));
    }

    [Fact]
    public async Task TheLifetimeInForceAtEachRun_IsUsed()
    {
        var cleanup = Cleanup(168);
        await cleanup.CleanUpOnceAsync();
        _settings.SetupGet(s => s.SessionLifetimeHours).Returns(2);
        _time.Advance(TimeSpan.FromHours(1));
        await cleanup.CleanUpOnceAsync();

        _sessions.Verify(s => s.DeleteStartedUpToAsync(_time.GetUtcNow().AddHours(-2), It.IsAny<int>()), Times.Once);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(168)]
    [InlineData(2160)]
    public void WhatTheCleanupDeletes_IsExactlyWhatIsOver(int lifetimeHours)
    {
        _settings.SetupGet(s => s.SessionLifetimeHours).Returns(lifetimeHours);
        var now = _time.GetUtcNow();

        var cutoff = SessionPolicy.StartOfSessionsEndingAt(now, _settings.Object);

        Assert.True(now >= SessionPolicy.EndsAt(cutoff, _settings.Object));
        Assert.False(now >= SessionPolicy.EndsAt(cutoff.AddTicks(1), _settings.Object));
    }
}
