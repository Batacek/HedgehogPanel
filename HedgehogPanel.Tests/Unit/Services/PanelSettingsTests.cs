using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Settings administrators change in the panel: defaults, bounds and reloading.</summary>
public class PanelSettingsTests
{
    private readonly Mock<IPanelSettingsRepository> _repository = new();

    private PanelSettings Settings(Dictionary<string, string>? stored = null)
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(stored ?? new Dictionary<string, string>());
        return new PanelSettings(_repository.Object);
    }

    [Fact]
    public async Task WithNothingStored_TheDefaultsApply()
    {
        var settings = Settings();

        await settings.LoadAsync();

        Assert.Equal(365, settings.AuditRetentionDays);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("30", 30)]
    [InlineData("3650", 3650)]
    public async Task AStoredValue_IsUsed(string stored, int expected)
    {
        var settings = Settings(new() { [PanelSettings.AuditRetentionKey] = stored });

        await settings.LoadAsync();

        Assert.Equal(expected, settings.AuditRetentionDays);
    }

    [Theory]
    [InlineData("1")]        // too short: would erase recent traces
    [InlineData("29")]
    [InlineData("3651")]
    [InlineData("-30")]
    [InlineData("thirty")]
    [InlineData("")]
    public async Task AStoredValueOutOfBounds_IsIgnoredForTheDefault(string stored)
    {
        var settings = Settings(new() { [PanelSettings.AuditRetentionKey] = stored });

        await settings.LoadAsync();

        Assert.Equal(PanelSettings.DefaultAuditRetentionDays, settings.AuditRetentionDays);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(90)]
    [InlineData(3650)]
    public async Task AValidRetention_IsStoredAndUsed(int days)
    {
        var settings = Settings();
        var admin = Guid.NewGuid();

        await settings.SetAuditRetentionDaysAsync(days, admin);

        Assert.Equal(days, settings.AuditRetentionDays);
        _repository.Verify(r => r.SetAsync(PanelSettings.AuditRetentionKey, days.ToString(), admin), Times.Once);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(29)]
    [InlineData(3651)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task ARetentionOutOfBounds_IsRefused_AndNothingChanges(int days)
    {
        var settings = Settings();

        await Assert.ThrowsAsync<ValidationException>(() => settings.SetAuditRetentionDaysAsync(days, null));

        Assert.Equal(PanelSettings.DefaultAuditRetentionDays, settings.AuditRetentionDays);
        _repository.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task WhenStoringFails_TheValueInMemoryStays()
    {
        var settings = Settings();
        _repository.Setup(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>())).ThrowsAsync(new Exception("down"));

        await Assert.ThrowsAsync<Exception>(() => settings.SetAuditRetentionDaysAsync(30, null));

        Assert.Equal(PanelSettings.DefaultAuditRetentionDays, settings.AuditRetentionDays);
    }

    [Fact]
    public async Task SessionsLastSevenDays_AndStayingSignedInIsAllowed_ByDefault()
    {
        var settings = Settings();

        await settings.LoadAsync();

        Assert.Equal(168, settings.SessionLifetimeHours);
        Assert.True(settings.StaySignedInAllowed);
    }

    [Fact]
    public async Task StoredSessionSettings_AreUsed_AndOnesOutOfBoundsIgnored()
    {
        var stored = Settings(new() { [PanelSettings.SessionLifetimeKey] = "8", [PanelSettings.StaySignedInAllowedKey] = "false" });
        var outOfBoundsRepository = new Mock<IPanelSettingsRepository>();
        outOfBoundsRepository.Setup(r => r.LoadAllAsync()).ReturnsAsync(new Dictionary<string, string>
        {
            [PanelSettings.SessionLifetimeKey] = "2161",
            [PanelSettings.StaySignedInAllowedKey] = "yes"
        });
        var outOfBounds = new PanelSettings(outOfBoundsRepository.Object);

        await stored.LoadAsync();
        await outOfBounds.LoadAsync();

        Assert.Equal(8, stored.SessionLifetimeHours);
        Assert.False(stored.StaySignedInAllowed);
        Assert.Equal(PanelSettings.DefaultSessionLifetimeHours, outOfBounds.SessionLifetimeHours);
        Assert.True(outOfBounds.StaySignedInAllowed);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, true)]
    [InlineData(2160, true)]
    public async Task ValidSessionSettings_AreStoredAndUsed(int hours, bool staySignedIn)
    {
        var settings = Settings();

        await settings.SetSessionSettingsAsync(hours, staySignedIn, null);

        Assert.Equal(hours, settings.SessionLifetimeHours);
        Assert.Equal(staySignedIn, settings.StaySignedInAllowed);
        _repository.Verify(r => r.SetAsync(PanelSettings.SessionLifetimeKey, hours.ToString(), null), Times.Once);
        _repository.Verify(r => r.SetAsync(PanelSettings.StaySignedInAllowedKey, staySignedIn ? "true" : "false", null), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2161)]
    public async Task ASessionLifetimeOutOfBounds_IsRefused_AndNothingChanges(int hours)
    {
        var settings = Settings();

        await Assert.ThrowsAsync<ValidationException>(() => settings.SetSessionSettingsAsync(hours, false, null));

        Assert.Equal(PanelSettings.DefaultSessionLifetimeHours, settings.SessionLifetimeHours);
        Assert.True(settings.StaySignedInAllowed);
        _repository.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task AReloadThatStartedBeforeAChange_DoesNotUndoIt()
    {
        var slowLoad = new TaskCompletionSource<IReadOnlyDictionary<string, string>>();
        _repository.Setup(r => r.LoadAllAsync()).Returns(slowLoad.Task);
        var settings = new PanelSettings(_repository.Object);

        var reload = settings.LoadAsync();                  // reads the old value...
        await settings.SetAuditRetentionDaysAsync(30, null);  // ...while an administrator changes it
        slowLoad.SetResult(new Dictionary<string, string> { [PanelSettings.AuditRetentionKey] = "365" });
        await reload;

        Assert.Equal(30, settings.AuditRetentionDays);
    }
}
