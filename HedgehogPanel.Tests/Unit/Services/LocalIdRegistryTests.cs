using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class LocalIdRegistryTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid ServerGuid = Guid.NewGuid();

    private readonly Mock<ILocalIdRepository> _repository = new();
    private readonly TestTimeProvider _time = new();

    private static LocalIdEntries Entries(string serverLabel = "db1") => new(
        new[] { new UserLocalId(User, 1, "alice") },
        new[] { new ServerLocalId(User, ServerGuid, 22, serverLabel, false) },
        Array.Empty<ServiceLocalId>());

    private LocalIdRegistry Registry(bool keepInMemory, int refreshSeconds = 300)
    {
        var config = new HedgehogConfig { LocalIds = { KeepInMemory = keepInMemory, RefreshSeconds = refreshSeconds } };
        return new LocalIdRegistry(_repository.Object, config, _time);
    }

    [Fact]
    public async Task WithoutTheCopyInMemory_EveryLookupAsksTheDatabase()
    {
        var registry = Registry(keepInMemory: false);

        await registry.FindServerAsync(User, AddressPart.Of(22));
        await registry.FindServerAsync(User, AddressPart.Of(22));

        _repository.Verify(r => r.FindServerAsync(User, AddressPart.Of(22)), Times.Exactly(2));
        _repository.Verify(r => r.LoadAllAsync(), Times.Never);
    }

    [Fact]
    public async Task WithTheCopyInMemory_LookupsAreServedFromIt()
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(Entries());
        var registry = Registry(keepInMemory: true);

        Assert.Equal(ServerGuid, (await registry.FindServerAsync(User, AddressPart.Of(22)))!.ServerGuid);
        Assert.Equal(ServerGuid, (await registry.FindServerAsync(User, AddressPart.Of("db1")))!.ServerGuid);
        Assert.Equal(User, (await registry.FindUserAsync(AddressPart.Of(1)))!.UserGuid);
        Assert.Equal(User, (await registry.FindUserAsync(AddressPart.Of("alice")))!.UserGuid);
        Assert.Null(await registry.FindServerAsync(User, AddressPart.Of(23)));
        Assert.Null(await registry.FindServerAsync(Guid.NewGuid(), AddressPart.Of(22)));
        Assert.Single(await registry.ListServersAsync(User));
        Assert.Empty(await registry.ListServicesAsync(User, ServerGuid));

        _repository.Verify(r => r.LoadAllAsync(), Times.Once);
        _repository.Verify(r => r.FindServerAsync(It.IsAny<Guid>(), It.IsAny<AddressPart>()), Times.Never);
    }

    [Fact]
    public async Task AChange_DropsTheCopy()
    {
        _repository.SetupSequence(r => r.LoadAllAsync()).ReturnsAsync(Entries("db1")).ReturnsAsync(Entries("renamed"));
        _repository.Setup(r => r.GetVisibleServerAsync(User, false, ServerGuid)).ReturnsAsync(new VisibleTarget(ServerGuid, "DB", null));
        _repository.Setup(r => r.SetServerAsync(User, ServerGuid, null, "renamed"))
            .ReturnsAsync(new ServerLocalId(User, ServerGuid, 22, "renamed", false));
        var registry = Registry(keepInMemory: true);
        await registry.FindServerAsync(User, AddressPart.Of(22));

        await registry.SetServerAsync(User, false, ServerGuid, null, "renamed");

        Assert.Equal("renamed", (await registry.FindServerAsync(User, AddressPart.Of(22)))!.LocalDn);
        _repository.Verify(r => r.LoadAllAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task AFailedChange_DropsTheCopyToo()
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(Entries());
        _repository.Setup(r => r.GetVisibleServerAsync(User, false, ServerGuid)).ReturnsAsync(new VisibleTarget(ServerGuid, "DB", null));
        _repository.Setup(r => r.SetServerAsync(User, ServerGuid, 5, null)).ThrowsAsync(new TimeoutException());
        var registry = Registry(keepInMemory: true);
        await registry.FindServerAsync(User, AddressPart.Of(22));

        await Assert.ThrowsAsync<TimeoutException>(() => registry.SetServerAsync(User, false, ServerGuid, 5, null));
        await registry.FindServerAsync(User, AddressPart.Of(22));

        _repository.Verify(r => r.LoadAllAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task TheCopy_IsReadAgainAfterTheRefreshTime()
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(Entries());
        var registry = Registry(keepInMemory: true, refreshSeconds: 60);

        await registry.GetUserAsync(User);
        _time.Advance(TimeSpan.FromSeconds(59));
        await registry.GetUserAsync(User);
        _time.Advance(TimeSpan.FromSeconds(1));
        await registry.GetUserAsync(User);

        _repository.Verify(r => r.LoadAllAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task Invalidate_DropsTheCopy()
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(Entries());
        var registry = Registry(keepInMemory: true);

        await registry.GetUserAsync(User);
        registry.Invalidate();
        await registry.GetUserAsync(User);

        _repository.Verify(r => r.LoadAllAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task EnsuringWithoutChanges_KeepsTheCopy()
    {
        _repository.Setup(r => r.LoadAllAsync()).ReturnsAsync(Entries());
        _repository.Setup(r => r.EnsureAsync(User)).ReturnsAsync(false);
        var registry = Registry(keepInMemory: true);

        await registry.GetUserAsync(User);
        await registry.EnsureAsync(User);
        await registry.GetUserAsync(User);

        _repository.Verify(r => r.LoadAllAsync(), Times.Once);
    }

    [Fact]
    public async Task EnsureAll_CoversEveryUser()
    {
        var other = Guid.NewGuid();
        _repository.Setup(r => r.ListUserGuidsAsync()).ReturnsAsync(new[] { User, other });

        await Registry(keepInMemory: false).EnsureAllAsync();

        _repository.Verify(r => r.EnsureAsync(User), Times.Once);
        _repository.Verify(r => r.EnsureAsync(other), Times.Once);
    }

    [Fact]
    public async Task SettingAServerTheUserMayNotSee_ChangesNothing()
    {
        _repository.Setup(r => r.GetVisibleServerAsync(User, false, ServerGuid)).ReturnsAsync((VisibleTarget?)null);

        var result = await Registry(keepInMemory: false).SetServerAsync(User, false, ServerGuid, 5, null);

        Assert.Null(result);
        _repository.Verify(r => r.SetServerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<byte?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SettingAServiceTheUserMayNotSee_ChangesNothing()
    {
        var service = Guid.NewGuid();
        _repository.Setup(r => r.GetVisibleServiceAsync(User, true, service)).ReturnsAsync((VisibleTarget?)null);

        var result = await Registry(keepInMemory: false).SetServiceAsync(User, true, service, 5, null);

        Assert.Null(result);
        _repository.Verify(r => r.SetServiceAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<byte?>(), It.IsAny<string?>()), Times.Never);
    }
}
