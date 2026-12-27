using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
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
        Assert.Equal(0, settings.IdleTimeoutMinutes);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    [InlineData("1440", 1440)]
    [InlineData("4", 0)]
    [InlineData("1441", 0)]
    [InlineData("-15", 0)]
    [InlineData("soon", 0)]
    public async Task AStoredIdleTimeout_IsUsed_UnlessItIsOutOfBounds(string stored, int expected)
    {
        var settings = Settings(new() { [PanelSettings.IdleTimeoutKey] = stored });

        await settings.LoadAsync();

        Assert.Equal(expected, settings.IdleTimeoutMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(1440)]
    public async Task AValidIdleTimeout_IsStoredAndUsed_AndStaysWhenNoneIsGiven(int minutes)
    {
        var settings = Settings(new() { [PanelSettings.IdleTimeoutKey] = "30" });
        await settings.LoadAsync();

        await settings.SetSessionSettingsAsync(8, true, null, minutes);
        await settings.SetSessionSettingsAsync(9, true, null);

        Assert.Equal(minutes, settings.IdleTimeoutMinutes);
        _repository.Verify(r => r.SetAsync(PanelSettings.IdleTimeoutKey, It.IsAny<string>(), It.IsAny<Guid?>()), Times.Once);
        _repository.Verify(r => r.SetAsync(PanelSettings.IdleTimeoutKey, minutes.ToString(), null), Times.Once);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(1441)]
    [InlineData(-1)]
    public async Task AnIdleTimeoutOutOfBounds_IsRefused_AndNothingChanges(int minutes)
    {
        var settings = Settings();

        await Assert.ThrowsAsync<ValidationException>(() => settings.SetSessionSettingsAsync(8, false, null, minutes));

        Assert.Equal(PanelSettings.DefaultSessionLifetimeHours, settings.SessionLifetimeHours);
        Assert.True(settings.StaySignedInAllowed);
        Assert.Equal(0, settings.IdleTimeoutMinutes);
        _repository.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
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

    private PanelSettings WithConfiguredMinimum(int configured, Dictionary<string, string>? stored = null)
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(stored ?? new Dictionary<string, string>());
        var config = new HedgehogConfig();
        config.Security.Passwords.MinLength = configured;
        return new PanelSettings(_repository.Object, config);
    }

    [Fact]
    public async Task PasswordsNeedTwelveCharacters_ByDefault()
    {
        var settings = Settings();

        await settings.LoadAsync();

        Assert.Equal(12, settings.PasswordMinLength);
        Assert.Equal(12, settings.DefaultPasswordMinLength);
        Assert.False(settings.PasswordMinLengthIsSet);
    }

    [Fact]
    public async Task TheMinimumSetInThePanel_WinsOverTheConfiguredOne()
    {
        var configuredOnly = WithConfiguredMinimum(20);
        await configuredOnly.LoadAsync();
        Assert.Equal(20, configuredOnly.PasswordMinLength);
        Assert.False(configuredOnly.PasswordMinLengthIsSet);

        var both = WithConfiguredMinimum(20, new() { [PanelSettings.PasswordMinLengthKey] = "9" });
        await both.LoadAsync();
        Assert.Equal(9, both.PasswordMinLength);
        Assert.Equal(20, both.DefaultPasswordMinLength);
        Assert.True(both.PasswordMinLengthIsSet);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("twelve")]
    public async Task AStoredMinimumOutOfBounds_IsIgnoredForTheConfiguredOne_AndCanBeRemoved(string stored)
    {
        var settings = WithConfiguredMinimum(15, new() { [PanelSettings.PasswordMinLengthKey] = stored });

        await settings.LoadAsync();

        Assert.Equal(15, settings.PasswordMinLength);
        Assert.True(settings.PasswordMinLengthIsSet);
        await settings.SetPasswordMinLengthAsync(null, null);
        Assert.False(settings.PasswordMinLengthIsSet);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(64)]
    public async Task AValidMinimum_IsStoredAndUsed_AndGoingBackDeletesIt(int length)
    {
        var settings = WithConfiguredMinimum(15);
        var admin = Guid.NewGuid();

        await settings.SetPasswordMinLengthAsync(length, admin);
        Assert.Equal(length, settings.PasswordMinLength);
        Assert.True(settings.PasswordMinLengthIsSet);
        _repository.Verify(r => r.SetAsync(PanelSettings.PasswordMinLengthKey, length.ToString(), admin), Times.Once);

        await settings.SetPasswordMinLengthAsync(null, admin);
        Assert.Equal(15, settings.PasswordMinLength);
        Assert.False(settings.PasswordMinLengthIsSet);
        _repository.Verify(r => r.RemoveAsync(PanelSettings.PasswordMinLengthKey), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    [InlineData(int.MaxValue)]
    public async Task AMinimumOutOfBounds_IsRefused_InThePanelAndInTheConfiguration(int length)
    {
        var settings = WithConfiguredMinimum(15);

        await Assert.ThrowsAsync<ValidationException>(() => settings.SetPasswordMinLengthAsync(length, null));
        var configured = Assert.Throws<InvalidOperationException>(() => WithConfiguredMinimum(length));

        Assert.Equal(15, settings.PasswordMinLength);
        _repository.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
        Assert.Contains("Security.Passwords.MinLength", configured.Message);
        Assert.Contains("from 1 to 64", configured.Message);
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
