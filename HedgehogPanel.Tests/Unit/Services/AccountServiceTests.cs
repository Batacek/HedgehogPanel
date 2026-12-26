using Xunit;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;

namespace HedgehogPanel.Tests.Unit.Services;

public class AccountServiceTests
{
    private readonly Mock<IAccountRepository> _mockRepo;
    private readonly Mock<IPasswordHasher> _hasher;
    private readonly Mock<ILocalIdRegistry> _localIds = new();
    private readonly AccountService _service;

    public AccountServiceTests()
    {
        _mockRepo = new Mock<IAccountRepository>();
        _hasher = new Mock<IPasswordHasher>();
        _hasher.Setup(h => h.Hash(It.IsAny<string>())).Returns<string>(p => "hashed:" + p);
        _service = new AccountService(_mockRepo.Object, _hasher.Object, _localIds.Object);
    }

    [Fact]
    public async Task CreateAccountAsync_WithValidInputs_StoresTheHashNotThePassword()
    {
        // Arrange
        var username = "testuser";
        var email = "test@hedgehog.batacek.eu";
        var password = "securepass123";
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>())).ReturnsAsync(true);

        // Act
        var result = await _service.CreateAccountAsync(username, email, password);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(username, result.Username);
        Assert.Equal(email, result.Email);
        _mockRepo.Verify(r => r.CreateAsync(It.Is<Account>(a =>
            a.Username == username && a.Email == email), "hashed:securepass123"), Times.Once);
    }

    [Fact]
    public async Task CreateAccountAsync_GivesTheNewAccountItsShortAddress()
    {
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>())).ReturnsAsync(true);

        var account = await _service.CreateAccountAsync("numbered", "numbered@hedgehog.batacek.eu", "longenough1");

        _localIds.Verify(l => l.EnsureAsync(account.Guid), Times.Once);
    }

    [Fact]
    public async Task CreateAccountAsync_WhenTheShortAddressFails_StillCreatesTheAccount()
    {
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>())).ReturnsAsync(true);
        _localIds.Setup(l => l.EnsureAsync(It.IsAny<Guid>())).ThrowsAsync(new InvalidOperationException("database down"));

        var account = await _service.CreateAccountAsync("unnumbered", "unnumbered@hedgehog.batacek.eu", "longenough1");

        Assert.Equal("unnumbered", account.Username);
    }

    [Fact]
    public async Task CreateAccountAsync_WhenRepoFails_ThrowsException()
    {
        // Arrange
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>())).ReturnsAsync(false);

        // Act & Assert
        var exception = await Assert.ThrowsAsync<Exception>(() => _service.CreateAccountAsync("user", "mail@hedgehog.batacek.eu", "longenough1"));
        Assert.Equal("Failed to create account", exception.Message);
    }

    [Fact]
    public async Task CreateAccountAsync_WithTooShortPassword_IsRefused()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ValidationException>(() => _service.CreateAccountAsync("user", "mail@hedgehog.batacek.eu", "short"));
        _mockRepo.Verify(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AuthenticateAsync_WithEmptyInputs_ReturnsNull()
    {
        // Act & Assert
        Assert.Null(await _service.AuthenticateAsync("", "pass"));
        Assert.Null(await _service.AuthenticateAsync("user", ""));
        Assert.Null(await _service.AuthenticateAsync("", ""));
        _mockRepo.Verify(r => r.GetPasswordHashAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AuthenticateAsync_WithUnknownUser_SpendsAsLongAsARealCheck()
    {
        // Arrange
        _mockRepo.Setup(r => r.GetPasswordHashAsync("ghost")).ReturnsAsync(((Guid, string)?)null);

        // Act
        var result = await _service.AuthenticateAsync("ghost", "anything");

        // Assert
        Assert.Null(result);
        _hasher.Verify(h => h.VerifyAgainstDummy("anything"), Times.Once);
    }

    [Fact]
    public async Task AuthenticateAsync_WithWrongPassword_ReturnsNull()
    {
        // Arrange
        var id = Guid.NewGuid();
        _mockRepo.Setup(r => r.GetPasswordHashAsync("user")).ReturnsAsync((id, "stored"));
        _hasher.Setup(h => h.Verify("wrong", "stored")).Returns(PasswordCheck.Failed);

        // Act
        var result = await _service.AuthenticateAsync("user", "wrong");

        // Assert
        Assert.Null(result);
        _mockRepo.Verify(r => r.GetByGuidAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task AuthenticateAsync_WithCorrectPassword_ReturnsTheAccount()
    {
        // Arrange
        var expectedAccount = new Account(Guid.NewGuid(), "validuser", "valid@hedgehog.batacek.eu", true, null);
        _mockRepo.Setup(r => r.GetPasswordHashAsync("validuser")).ReturnsAsync((expectedAccount.Guid, "stored"));
        _mockRepo.Setup(r => r.GetByGuidAsync(expectedAccount.Guid)).ReturnsAsync(expectedAccount);
        _hasher.Setup(h => h.Verify("validpass", "stored")).Returns(PasswordCheck.Succeeded);

        // Act
        var result = await _service.AuthenticateAsync("validuser", "validpass");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedAccount.Guid, result.Guid);
        _mockRepo.Verify(r => r.UpdatePasswordHashAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AuthenticateAsync_WithOutdatedHash_ReplacesIt()
    {
        // Arrange
        var account = new Account(Guid.NewGuid(), "olduser", "old@hedgehog.batacek.eu", true, null);
        _mockRepo.Setup(r => r.GetPasswordHashAsync("olduser")).ReturnsAsync((account.Guid, "$2a$06$old"));
        _mockRepo.Setup(r => r.GetByGuidAsync(account.Guid)).ReturnsAsync(account);
        _hasher.Setup(h => h.Verify("oldpass", "$2a$06$old")).Returns(PasswordCheck.SucceededNeedsRehash);

        // Act
        var result = await _service.AuthenticateAsync("olduser", "oldpass");

        // Assert
        Assert.NotNull(result);
        _mockRepo.Verify(r => r.UpdatePasswordHashAsync(account.Guid, "hashed:oldpass"), Times.Once);
    }

    [Fact]
    public async Task AuthenticateAsync_WhenReplacingTheHashFails_StillSignsIn()
    {
        // Arrange
        var account = new Account(Guid.NewGuid(), "olduser", "old@hedgehog.batacek.eu", true, null);
        _mockRepo.Setup(r => r.GetPasswordHashAsync("olduser")).ReturnsAsync((account.Guid, "$2a$06$old"));
        _mockRepo.Setup(r => r.GetByGuidAsync(account.Guid)).ReturnsAsync(account);
        _mockRepo.Setup(r => r.UpdatePasswordHashAsync(It.IsAny<Guid>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database went away"));
        _hasher.Setup(h => h.Verify("oldpass", "$2a$06$old")).Returns(PasswordCheck.SucceededNeedsRehash);

        // Act
        var result = await _service.AuthenticateAsync("olduser", "oldpass");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(account.Guid, result.Guid);
    }

    [Fact]
    public async Task UpdateAccountAsync_WithNewPassword_StoresItsHash()
    {
        // Arrange
        var account = new Account(Guid.NewGuid(), "user", "mail", true, null);
        _mockRepo.Setup(r => r.UpdateAsync(account, It.IsAny<string>())).ReturnsAsync(true);

        // Act
        var result = await _service.UpdateAccountAsync(account, "brand-new-password");

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.UpdateAsync(account, "hashed:brand-new-password"), Times.Once);
    }

    [Fact]
    public async Task UpdateAccountAsync_WithTooShortPassword_IsRefused()
    {
        // Arrange
        var account = new Account(Guid.NewGuid(), "user", "mail", true, null);

        // Act & Assert
        await Assert.ThrowsAsync<ValidationException>(() => _service.UpdateAccountAsync(account, "short"));
        _mockRepo.Verify(r => r.UpdateAsync(It.IsAny<Account>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CreateAccountAsync_StoresTextTrimmed_AndNothingForNamesThatCannotBeSeen()
    {
        _mockRepo.Setup(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>())).ReturnsAsync(true);

        var account = await _service.CreateAccountAsync("user", " mail@hedgehog.batacek.eu ", "longenough1", " Ji\u0159\u00ed\n", "\u200b", "O'Brien");

        Assert.Equal("mail@hedgehog.batacek.eu", account.Email);
        Assert.Equal("Ji\u0159\u00ed", account.FirstName);
        Assert.Null(account.MiddleName);
        Assert.Equal("O'Brien", account.LastName);
    }

    [Theory]
    [InlineData("mail", null, null, null)]
    [InlineData("mail@hedgehog.batacek.eu\r\nBcc: x@hedgehog.batacek.eu", null, null, null)]
    [InlineData("mail@hedgehog.batacek.eu", "a\nb", null, null)]
    [InlineData("mail@hedgehog.batacek.eu", null, "a\0b", null)]
    [InlineData("mail@hedgehog.batacek.eu", null, null, "a\u202eb")]
    public async Task CreateAccountAsync_WithUnacceptableText_StoresNothing(string email, string? first, string? middle, string? last)
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.CreateAccountAsync("user", email, "longenough1", first, middle, last));
        _mockRepo.Verify(r => r.CreateAsync(It.IsAny<Account>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAccountAsync_ChecksOnlyTheTextThatChanges()
    {
        // Stored before the rules for e-mails and names.
        var id = Guid.NewGuid();
        var stored = new Account(id, "user", "no address", true, null, "line\nbreak", null, "Old");
        _mockRepo.Setup(r => r.GetByGuidAsync(id)).ReturnsAsync(stored);
        _mockRepo.Setup(r => r.UpdateAsync(It.IsAny<Account>(), It.IsAny<string?>())).ReturnsAsync(true);

        Assert.True(await _service.UpdateAccountAsync(new Account(id, "user", "no address", true, null, "line\nbreak", null, "New")));
        Assert.True(await _service.UpdateAccountAsync(stored, "brand-new-password"));

        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateAccountAsync(new Account(id, "user", "still no address", true, null, "line\nbreak", null, "Old")));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateAccountAsync(new Account(id, "user", "no address", true, null, "line\nbreak", null, "a\nb")));
        _mockRepo.Verify(r => r.UpdateAsync(It.IsAny<Account>(), It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetAccountByUsernameAsync_CallsRepository()
    {
        // Arrange
        var guid = Guid.NewGuid();
        var expectedAccount = new Account(guid, "user", "mail@hedgehog.batacek.eu", true, null);
        _mockRepo.Setup(r => r.GetByUsernameAsync("user")).ReturnsAsync(expectedAccount);

        // Act
        var result = await _service.GetAccountByUsernameAsync("user");

        // Assert
        Assert.Equal(guid, result.Guid);
        _mockRepo.Verify(r => r.GetByUsernameAsync("user"), Times.Once);
    }

    [Fact]
    public async Task GetAccountByIdAsync_CallsRepository()
    {
        // Arrange
        var guid = Guid.NewGuid();
        var expectedAccount = new Account(guid, "user", "mail", true, null);
        _mockRepo.Setup(r => r.GetByGuidAsync(guid)).ReturnsAsync(expectedAccount);

        // Act
        var result = await _service.GetAccountByIdAsync(guid);

        // Assert
        Assert.Equal(guid, result.Guid);
        _mockRepo.Verify(r => r.GetByGuidAsync(guid), Times.Once);
    }

    [Fact]
    public async Task UpdateAccountAsync_CallsRepositoryReturnsTrue()
    {
        // Arrange
        var account = new Account(Guid.NewGuid(), "user", "mail", true, null);
        _mockRepo.Setup(r => r.UpdateAsync(account, null)).ReturnsAsync(true);

        // Act
        var result = await _service.UpdateAccountAsync(account);

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.UpdateAsync(account, null), Times.Once);
    }

    [Fact]
    public async Task DeleteAccountAsync_AccountNotFound_ReturnsFalse()
    {
        // Arrange
        _mockRepo.Setup(r => r.GetByUsernameAsync("nonexistent")).ReturnsAsync((Account?)null);

        // Act
        var result = await _service.DeleteAccountAsync("nonexistent");

        // Assert
        Assert.False(result);
        _mockRepo.Verify(r => r.GetByUsernameAsync("nonexistent"), Times.Once);
        _mockRepo.Verify(r => r.DeleteAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task DeleteAccountAsync_ValidAccount_CallsDelete()
    {
        // Arrange
        var guid = Guid.NewGuid();
        var account = new Account(guid, "user", "mail", true, null);
        _mockRepo.Setup(r => r.GetByUsernameAsync("user")).ReturnsAsync(account);
        _mockRepo.Setup(r => r.DeleteAsync(guid)).ReturnsAsync(true);

        // Act
        var result = await _service.DeleteAccountAsync("user");

        // Assert
        Assert.True(result);
        _mockRepo.Verify(r => r.DeleteAsync(guid), Times.Once);
    }

    [Fact]
    public async Task ListAccountsAsync_CallsRepository()
    {
        // Arrange
        var accounts = new List<Account>
        {
            new Account(Guid.NewGuid(), "user1", "mail1", true, null),
            new Account(Guid.NewGuid(), "user2", "mail2", true, null)
        };
        _mockRepo.Setup(r => r.ListAsync(5, 0)).ReturnsAsync(accounts);

        // Act
        var result = await _service.ListAccountsAsync(5, 0);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal("user1", result.First().Username);
        _mockRepo.Verify(r => r.ListAsync(5, 0), Times.Once);
    }
}
