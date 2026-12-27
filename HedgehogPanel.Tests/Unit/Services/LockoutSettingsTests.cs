using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>The settings for failed sign-ins: defaults, bounds, and the panel's values over the configured ones.</summary>
public class LockoutSettingsTests
{
    private readonly Mock<IPanelSettingsRepository> _repository = new();

    private PanelSettings Settings(LockoutConfig? configured = null, Dictionary<string, string>? stored = null)
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(stored ?? new Dictionary<string, string>());
        var config = new HedgehogConfig();
        if (configured != null) config.Security.Lockout = configured;
        return new PanelSettings(_repository.Object, config);
    }

    private static Dictionary<LockoutSetting, object> Values(params (string Name, object Value)[] values) =>
        values.ToDictionary(v => LockoutSettings.Find(v.Name)!, v => v.Value);

    [Fact]
    public async Task TheDefaults_AreWhatThePanelAlwaysDid_WithKnownClientsLeftAlone()
    {
        var settings = Settings();
        await settings.LoadAsync();

        Assert.Equal(new LockoutConfig
        {
            Mode = LockoutMode.Lock, WindowMinutes = 15, MaxFailedAttempts = 5, LockoutMinutes = 5,
            AccountLimitEnabled = true, AccountMaxFailedAttempts = 15, AccountLockoutMinutes = 15,
            DelaySeconds = 2, MaxDelaySeconds = 300, TrustKnownAddresses = true, KnownAddressDays = 30,
            TrustDevices = true, DeviceDays = 90, DeviceMaxFailedAttempts = 5, DeviceLockoutMinutes = 15
        }, settings.Lockout);
        Assert.False(settings.LockoutIsSet);
    }

    [Fact]
    public void EveryValueOfTheConfiguration_CanBeChangedInThePanel_UnderItsOwnName()
    {
        Assert.Equal(typeof(LockoutConfig).GetProperties().Select(p => p.Name).Order(),
            LockoutSettings.All.Select(s => char.ToUpperInvariant(s.Name[0]) + s.Name[1..]).Order());
        Assert.Equal(LockoutSettings.All.Count, LockoutSettings.All.Select(s => s.Key).Distinct().Count());

        foreach (var setting in LockoutSettings.All)
        {
            // Another value than the default is read back from that property, and changes nothing else.
            var property = typeof(LockoutConfig).GetProperty(char.ToUpperInvariant(setting.Name[0]) + setting.Name[1..])!;
            object other = setting.Get(new LockoutConfig()) switch { int n => n + 1, bool b => !b, _ => LockoutMode.Delay };
            var changed = setting.With(new LockoutConfig(), other);
            Assert.Equal(other, property.GetValue(changed));
            Assert.Equal(other, setting.Parse(setting.Format(changed)));
            Assert.Equal(new LockoutConfig(), setting.With(changed, setting.Get(new LockoutConfig())));
        }
    }

    [Fact]
    public async Task ThePanelsValues_WinOverTheConfiguredOnes_OneByOne()
    {
        var configured = new LockoutConfig { MaxFailedAttempts = 8, LockoutMinutes = 20 };
        var settings = Settings(configured, new() { ["lockout.minutes"] = "7", ["lockout.mode"] = "delay", ["lockout.trust_devices"] = "false" });

        await settings.LoadAsync();

        Assert.Equal(configured with { LockoutMinutes = 7, Mode = LockoutMode.Delay, TrustDevices = false }, settings.Lockout);
        Assert.Equal(configured, settings.DefaultLockout);
        Assert.True(settings.LockoutIsSet);
    }

    [Theory]
    [InlineData("lockout.max_failed_attempts", "0")]
    [InlineData("lockout.max_failed_attempts", "101")]
    [InlineData("lockout.max_failed_attempts", "five")]
    [InlineData("lockout.minutes", "1441")]
    [InlineData("lockout.mode", "1")]
    [InlineData("lockout.mode", "off")]
    [InlineData("lockout.trust_devices", "yes")]
    public async Task AStoredValueThatCannotBe_IsIgnoredForTheConfiguredOne(string key, string value)
    {
        var settings = Settings(stored: new() { [key] = value, ["lockout.window_minutes"] = "30" });

        await settings.LoadAsync();

        Assert.Equal(new LockoutConfig { WindowMinutes = 30 }, settings.Lockout);
    }

    [Fact]
    public async Task Values_AreStoredTogether_AndUsedAtOnce_AndGoingBackDeletesThem()
    {
        var settings = Settings(new LockoutConfig { MaxFailedAttempts = 8 });
        var admin = Guid.NewGuid();

        await settings.SetLockoutAsync(Values(("maxFailedAttempts", 3), ("mode", LockoutMode.Delay), ("accountLimitEnabled", false)), admin);

        Assert.Equal(new LockoutConfig { MaxFailedAttempts = 3, Mode = LockoutMode.Delay, AccountLimitEnabled = false }, settings.Lockout);
        Assert.True(settings.LockoutIsSet);
        _repository.Verify(r => r.SetAsync(It.Is<IReadOnlyDictionary<string, string>>(v => v.Count == 3
            && v["lockout.max_failed_attempts"] == "3" && v["lockout.mode"] == "delay" && v["lockout.account_limit_enabled"] == "false"), admin), Times.Once);

        await settings.ResetLockoutAsync();

        Assert.Equal(new LockoutConfig { MaxFailedAttempts = 8 }, settings.Lockout);
        Assert.False(settings.LockoutIsSet);
        _repository.Verify(r => r.RemoveAsync(It.Is<string[]>(keys => keys.SequenceEqual(LockoutSettings.All.Select(s => s.Key)))), Times.Once);
    }

    [Fact]
    public async Task ValuesOutOfBounds_AreRefused_InThePanelAndInTheConfiguration()
    {
        var settings = Settings();
        foreach (var setting in LockoutSettings.All.Where(s => s.IsNumber))
        {
            foreach (var number in new[] { setting.Min - 1, setting.Max + 1, int.MinValue, int.MaxValue })
            {
                await Assert.ThrowsAsync<ValidationException>(() => settings.SetLockoutAsync(Values((setting.Name, number)), null));
                var ex = Assert.Throws<InvalidOperationException>(() => Settings(setting.With(new LockoutConfig(), number)));
                Assert.Contains($"Security.Lockout.{char.ToUpperInvariant(setting.Name[0])}{setting.Name[1..]} is {number}", ex.Message);
            }
        }
        Assert.Throws<InvalidOperationException>(() => Settings(new LockoutConfig { Mode = (LockoutMode)7 }));

        Assert.Equal(new LockoutConfig(), settings.Lockout);
        _repository.Verify(r => r.SetAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task TheLongestWait_CannotBeShorterThanTheFirst()
    {
        var settings = Settings();

        await Assert.ThrowsAsync<ValidationException>(() => settings.SetLockoutAsync(Values(("maxDelaySeconds", 1)), null));
        await Assert.ThrowsAsync<ValidationException>(() => settings.SetLockoutAsync(Values(("delaySeconds", 301)), null));
        Assert.Contains("MaxDelaySeconds is 5", Assert.Throws<InvalidOperationException>(() => Settings(new LockoutConfig { DelaySeconds = 6, MaxDelaySeconds = 5 })).Message);

        await settings.SetLockoutAsync(Values(("delaySeconds", 400), ("maxDelaySeconds", 400)), null);
        Assert.Equal(400, settings.Lockout.DelaySeconds);
    }

    [Fact]
    public async Task WhenStoringFails_NothingChanges()
    {
        var settings = Settings();
        _repository.Setup(r => r.SetAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Guid?>())).ThrowsAsync(new Exception("down"));

        await Assert.ThrowsAsync<Exception>(() => settings.SetLockoutAsync(Values(("maxFailedAttempts", 3)), null));

        Assert.Equal(new LockoutConfig(), settings.Lockout);
        Assert.False(settings.LockoutIsSet);
    }

    [Theory]
    [InlineData("maxFailedAttempts", "7", 7)]
    [InlineData("maxFailedAttempts", "\"7\"", null)]
    [InlineData("maxFailedAttempts", "7.5", null)]
    [InlineData("maxFailedAttempts", "1e1", null)]
    [InlineData("maxFailedAttempts", "99999999999", null)]
    [InlineData("maxFailedAttempts", "null", null)]
    [InlineData("maxFailedAttempts", "true", null)]
    [InlineData("trustDevices", "false", false)]
    [InlineData("trustDevices", "0", null)]
    [InlineData("trustDevices", "\"false\"", null)]
    [InlineData("mode", "\"delay\"", LockoutMode.Delay)]
    [InlineData("mode", "1", null)]
    [InlineData("mode", "\"none\"", null)]
    public void Json_IsTakenOnlyAsWhatTheSettingIs(string name, string json, object? expected)
    {
        Assert.Equal(expected, LockoutSettings.Find(name)!.Parse(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void EveryValue_IsShownInTheAuditLog_WithTheOneBefore()
    {
        foreach (var name in LockoutSettings.All.Select(s => s.Name))
        {
            var previous = "previous" + char.ToUpperInvariant(name[0]) + name[1..];
            var details = AuditEventDetails.From(JsonSerializer.Serialize(new Dictionary<string, object> { [name] = 1, [previous] = 2 }));
            Assert.Equal((1L, 2L), (details[name], details[previous]));
        }
    }
}
