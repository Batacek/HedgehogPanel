using Xunit;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;

namespace HedgehogPanel.Tests.Unit.Services;

public class ServerServiceTests
{
    private readonly Mock<IServerRepository> _mockRepo;
    private readonly Mock<ILocalIdRegistry> _localIds = new();
    private readonly ServerService _service;

    public ServerServiceTests()
    {
        _mockRepo = new Mock<IServerRepository>();
        _service = new ServerService(_mockRepo.Object, _localIds.Object);
    }

    [Fact]
    public async Task AssignServerToUserAsync_NumbersTheServerForItsNewOwner()
    {
        var server = Guid.NewGuid();
        var user = Guid.NewGuid();
        _mockRepo.Setup(r => r.AssignToUserAsync(server, user)).ReturnsAsync(true);

        Assert.True(await _service.AssignServerToUserAsync(server, user));

        _localIds.Verify(l => l.EnsureAsync(user), Times.Once);
    }

    [Fact]
    public async Task AssignServerToUserAsync_WhenNothingWasAssigned_NumbersNothing()
    {
        _mockRepo.Setup(r => r.AssignToUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync(false);

        Assert.False(await _service.AssignServerToUserAsync(Guid.NewGuid(), Guid.NewGuid()));

        _localIds.Verify(l => l.EnsureAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task AssignServerToUserAsync_WhenNumberingFails_KeepsTheAssignment()
    {
        _mockRepo.Setup(r => r.AssignToUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync(true);
        _localIds.Setup(l => l.EnsureAsync(It.IsAny<Guid>())).ThrowsAsync(new InvalidOperationException("database down"));

        Assert.True(await _service.AssignServerToUserAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task DeleteServerAsync_DropsTheShortAddressesKeptInMemory()
    {
        var server = Guid.NewGuid();
        _mockRepo.Setup(r => r.DeleteAsync(server)).ReturnsAsync(true);

        await _service.DeleteServerAsync(server);

        _localIds.Verify(l => l.Invalidate(), Times.Once);
    }

    [Fact]
    public async Task CreateServerAsync_WithValidInputs_ReturnsCreatedServer()
    {
        // Arrange
        var name = "TestServer";
        var hostname = "test.hedgehog.batacek.eu";
        var port = 22;
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Server>())).ReturnsAsync(true);

        // Act
        var result = await _service.CreateServerAsync(name, hostname, port);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(name, result.Name);
        Assert.Equal(hostname, result.Hostname);
        Assert.Equal(port, result.DaemonPort);
        _mockRepo.Verify(r => r.CreateAsync(It.Is<Server>(s => 
            s.Name == name && s.Hostname == hostname && s.DaemonPort == port)), Times.Once);
    }

    [Fact]
    public async Task CreateServerAsync_WhenRepoFails_ThrowsException()
    {
        // Arrange
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Server>())).ReturnsAsync(false);

        // Act & Assert
        var exception = await Assert.ThrowsAsync<Exception>(() => 
            _service.CreateServerAsync("server", "host.hedgehog.batacek.eu", 22));
        Assert.Equal("Failed to create server", exception.Message);
    }

    [Fact]
    public async Task CreateServerAsync_StoresTheDescription()
    {
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Server>())).ReturnsAsync(true);

        var result = await _service.CreateServerAsync(" web ", "", 22, " first line\nsecond line ");

        Assert.Equal("web", result.Name);
        Assert.Equal("first line\nsecond line", result.Description);
        _mockRepo.Verify(r => r.CreateAsync(result), Times.Once);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("we\u001bb", null)]
    [InlineData("web", "a\u202eb")]
    public async Task CreateServerAsync_WithUnacceptableText_StoresNothing(string name, string? description)
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.CreateServerAsync(name, "", 22, description));
        _mockRepo.Verify(r => r.CreateAsync(It.IsAny<Server>()), Times.Never);
    }

    [Fact]
    public async Task UpdateServerAsync_ChecksOnlyTheTextThatChanges()
    {
        // Stored before the rules for names and descriptions.
        var id = Guid.NewGuid();
        var oldName = new string('n', TextPolicy.MaxServerNameLength + 1);
        _mockRepo.Setup(r => r.GetByGuidAsync(id)).ReturnsAsync(new Server(id, oldName, "old.hedgehog.batacek.eu", 22, description: "a\0b"));
        _mockRepo.Setup(r => r.UpdateAsync(It.IsAny<Server>())).ReturnsAsync(true);

        Assert.True(await _service.UpdateServerAsync(new Server(id, oldName, "new.hedgehog.batacek.eu", 22, description: "a\0b")));

        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateServerAsync(new Server(id, oldName + "n", "old.hedgehog.batacek.eu", 22, description: "a\0b")));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateServerAsync(new Server(id, oldName, "old.hedgehog.batacek.eu", 22, description: "c\0d")));
        _mockRepo.Verify(r => r.UpdateAsync(It.IsAny<Server>()), Times.Once);
    }

    [Fact]
    public async Task GetServerByIdAsync_CallsRepository()
    {
        // Arrange
        var guid = Guid.NewGuid();
        var expectedServer = new Server(guid, "TestServer", "test.hedgehog.batacek.eu", 22);
        _mockRepo.Setup(r => r.GetByGuidAsync(guid)).ReturnsAsync(expectedServer);

        // Act
        var result = await _service.GetServerByIdAsync(guid);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(guid, result.Guid);
        Assert.Equal("TestServer", result.Name);
        _mockRepo.Verify(r => r.GetByGuidAsync(guid), Times.Once);
    }

    [Fact]
    public async Task GetServerByIdAsync_WhenNotFound_ReturnsNull()
    {
        // Arrange
        var guid = Guid.NewGuid();
        _mockRepo.Setup(r => r.GetByGuidAsync(guid)).ReturnsAsync((Server?)null);

        // Act
        var result = await _service.GetServerByIdAsync(guid);

        // Assert
        Assert.Null(result);
        _mockRepo.Verify(r => r.GetByGuidAsync(guid), Times.Once);
    }

    [Fact]
    public async Task ListServersAsync_CallsRepository()
    {
        // Arrange
        var servers = new List<Server>
        {
            new Server(Guid.NewGuid(), "Server1", "host1.hedgehog.batacek.eu", 22),
            new Server(Guid.NewGuid(), "Server2", "host2.hedgehog.batacek.eu", 22)
        };
        _mockRepo.Setup(r => r.ListAsync(100, 0)).ReturnsAsync(servers);

        // Act
        var result = await _service.ListServersAsync(100, 0);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal("Server1", result[0].Name);
        Assert.Equal("Server2", result[1].Name);
        _mockRepo.Verify(r => r.ListAsync(100, 0), Times.Once);
    }

    [Fact]
    public async Task UpdateServerAsync_CallsRepositoryReturnsTrue()
    {
        // Arrange
        var server = new Server(Guid.NewGuid(), "UpdatedServer", "updated.hedgehog.batacek.eu", 2222);
        _mockRepo.Setup(r => r.UpdateAsync(server)).ReturnsAsync(true);

        // Act
        var result = await _service.UpdateServerAsync(server);

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.UpdateAsync(server), Times.Once);
    }

    [Fact]
    public async Task UpdateServerAsync_WhenRepoFails_ReturnsFalse()
    {
        // Arrange
        var server = new Server(Guid.NewGuid(), "Server", "host.hedgehog.batacek.eu", 22);
        _mockRepo.Setup(r => r.UpdateAsync(server)).ReturnsAsync(false);

        // Act
        var result = await _service.UpdateServerAsync(server);

        // Assert
        Assert.False(result);
        _mockRepo.Verify(r => r.UpdateAsync(server), Times.Once);
    }

    [Fact]
    public async Task DeleteServerAsync_CallsRepositoryReturnsTrue()
    {
        // Arrange
        var guid = Guid.NewGuid();
        _mockRepo.Setup(r => r.DeleteAsync(guid)).ReturnsAsync(true);

        // Act
        var result = await _service.DeleteServerAsync(guid);

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.DeleteAsync(guid), Times.Once);
    }

    [Fact]
    public async Task DeleteServerAsync_WhenNotFound_ReturnsFalse()
    {
        // Arrange
        var guid = Guid.NewGuid();
        _mockRepo.Setup(r => r.DeleteAsync(guid)).ReturnsAsync(false);

        // Act
        var result = await _service.DeleteServerAsync(guid);

        // Assert
        Assert.False(result);
        _mockRepo.Verify(r => r.DeleteAsync(guid), Times.Once);
    }

    [Fact]
    public async Task ListServersByOwnerAsync_CallsRepository()
    {
        // Arrange
        var ownerGuid = Guid.NewGuid();
        var servers = new List<Server>
        {
            new Server(Guid.NewGuid(), "OwnedServer1", "host1.hedgehog.batacek.eu", 22),
            new Server(Guid.NewGuid(), "OwnedServer2", "host2.hedgehog.batacek.eu", 22)
        };
        _mockRepo.Setup(r => r.ListByOwnerAsync(ownerGuid, 100, 0)).ReturnsAsync(servers);

        // Act
        var result = await _service.ListServersByOwnerAsync(ownerGuid, 100, 0);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal("OwnedServer1", result[0].Name);
        _mockRepo.Verify(r => r.ListByOwnerAsync(ownerGuid, 100, 0), Times.Once);
    }

    [Fact]
    public async Task ListUnownedServersAsync_CallsRepository()
    {
        // Arrange
        var servers = new List<Server>
        {
            new Server(Guid.NewGuid(), "UnownedServer", "host.hedgehog.batacek.eu", 22)
        };
        _mockRepo.Setup(r => r.ListUnownedAsync(100, 0)).ReturnsAsync(servers);

        // Act
        var result = await _service.ListUnownedServersAsync(100, 0);

        // Assert
        Assert.Single(result);
        Assert.Equal("UnownedServer", result[0].Name);
        _mockRepo.Verify(r => r.ListUnownedAsync(100, 0), Times.Once);
    }

    [Fact]
    public async Task GetServerOwnerUsernameAsync_CallsRepository()
    {
        // Arrange
        var serverGuid = Guid.NewGuid();
        var ownerUsername = "testowner";
        _mockRepo.Setup(r => r.GetOwnerUsernameAsync(serverGuid)).ReturnsAsync(ownerUsername);

        // Act
        var result = await _service.GetServerOwnerUsernameAsync(serverGuid);

        // Assert
        Assert.Equal(ownerUsername, result);
        _mockRepo.Verify(r => r.GetOwnerUsernameAsync(serverGuid), Times.Once);
    }

    [Fact]
    public async Task GetServerOwnerUsernameAsync_WhenNoOwner_ReturnsNull()
    {
        // Arrange
        var serverGuid = Guid.NewGuid();
        _mockRepo.Setup(r => r.GetOwnerUsernameAsync(serverGuid)).ReturnsAsync((string?)null);

        // Act
        var result = await _service.GetServerOwnerUsernameAsync(serverGuid);

        // Assert
        Assert.Null(result);
        _mockRepo.Verify(r => r.GetOwnerUsernameAsync(serverGuid), Times.Once);
    }

    [Fact]
    public async Task AssignServerToUserAsync_CallsRepositoryReturnsTrue()
    {
        // Arrange
        var serverGuid = Guid.NewGuid();
        var userGuid = Guid.NewGuid();
        _mockRepo.Setup(r => r.AssignToUserAsync(serverGuid, userGuid)).ReturnsAsync(true);

        // Act
        var result = await _service.AssignServerToUserAsync(serverGuid, userGuid);

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.AssignToUserAsync(serverGuid, userGuid), Times.Once);
    }

    [Fact]
    public async Task AssignServerToUserAsync_WhenFails_ReturnsFalse()
    {
        // Arrange
        var serverGuid = Guid.NewGuid();
        var userGuid = Guid.NewGuid();
        _mockRepo.Setup(r => r.AssignToUserAsync(serverGuid, userGuid)).ReturnsAsync(false);

        // Act
        var result = await _service.AssignServerToUserAsync(serverGuid, userGuid);

        // Assert
        Assert.False(result);
        _mockRepo.Verify(r => r.AssignToUserAsync(serverGuid, userGuid), Times.Once);
    }
}
