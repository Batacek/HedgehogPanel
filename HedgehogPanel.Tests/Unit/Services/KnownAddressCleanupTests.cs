using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Deleting known addresses that have expired.</summary>
public class KnownAddressCleanupTests
{
    [Fact]
    public async Task AddressesOlderThanTheTimeSetNow_AreDeleted()
    {
        var time = new TestTimeProvider();
        var policy = new LockoutConfig();
        var settings = new Mock<IPanelSettings>();
        settings.SetupGet(s => s.Lockout).Returns(() => policy);
        var addresses = new Mock<IKnownAddressRepository>();
        addresses.Setup(a => a.DeleteLastUsedUpToAsync(time.GetUtcNow().AddDays(-30))).ReturnsAsync(3);
        addresses.Setup(a => a.DeleteLastUsedUpToAsync(time.GetUtcNow().AddDays(-7))).ReturnsAsync(5);
        var cleanup = new KnownAddressCleanup(addresses.Object, settings.Object, time);

        Assert.Equal(3, await cleanup.CleanUpOnceAsync());
        policy = policy with { KnownAddressDays = 7 };
        Assert.Equal(5, await cleanup.CleanUpOnceAsync());
    }
}
