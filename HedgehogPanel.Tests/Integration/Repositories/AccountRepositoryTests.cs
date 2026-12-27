using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

[Collection("IntegrationTests")]
public class AccountRepositoryTests
{
    private readonly PostgreSqlFixture _fixture;
    private readonly IAccountRepository _repository;

    public AccountRepositoryTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
        var connectionFactory = new TestConnectionFactory(_fixture.ConnectionString);
        _repository = new AccountRepository(connectionFactory);
    }

    [Fact]
    public async Task CreateAsync_WithValidAccount_InsertsAccount()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("testuser1", "test1@hedgehog.batacek.eu");
        var password = "securePassword123";

        // Act
        var result = await _repository.CreateAsync(account, password);

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByUsernameAsync("testuser1");
        Assert.NotNull(retrieved);
        Assert.Equal(account.Guid, retrieved.Guid);
        Assert.Equal("testuser1", retrieved.Username);
        Assert.Equal("test1@hedgehog.batacek.eu", retrieved.Email);
    }

    [Fact]
    public async Task CreateAsync_WithDuplicateUsername_ReturnsFalse()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account1 = TestDataBuilder.CreateTestAccount("duplicate", "email1@hedgehog.batacek.eu");
        var account2 = TestDataBuilder.CreateTestAccount("duplicate", "email2@hedgehog.batacek.eu");
        await _repository.CreateAsync(account1, "pass1");

        // Act & Assert
        await Assert.ThrowsAnyAsync<Exception>(() => _repository.CreateAsync(account2, "pass2"));
    }

    [Fact]
    public async Task GetPasswordHashAsync_ReturnsTheHashAsStored()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("hashuser", "hash@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "hh1$stored-as-given");

        // Act
        var result = await _repository.GetPasswordHashAsync("hashuser");

        // Assert: the database stores the hash it is given and hashes nothing itself.
        Assert.NotNull(result);
        Assert.Equal(account.Guid, result.Value.Id);
        Assert.Equal("hh1$stored-as-given", result.Value.PasswordHash);
    }

    [Fact]
    public async Task GetPasswordHashAsync_WithNonExistentUser_ReturnsNull()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.GetPasswordHashAsync("nonexistent");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task UpdatePasswordHashAsync_ReplacesOnlyTheHash()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("rehashuser", "rehash@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "$2a$06$old");

        // Act
        var updated = await _repository.UpdatePasswordHashAsync(account.Guid, "$2a$06$old", "hh1$new");

        // Assert
        Assert.True(updated);
        Assert.Equal("hh1$new", (await _repository.GetPasswordHashAsync("rehashuser"))!.Value.PasswordHash);
        var retrieved = await _repository.GetByUsernameAsync("rehashuser");
        Assert.NotNull(retrieved);
        Assert.Equal("rehash@hedgehog.batacek.eu", retrieved.Email);
    }

    [Fact]
    public async Task UpdatePasswordHashAsync_WithNonExistentAccount_ReturnsFalse()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act & Assert
        Assert.False(await _repository.UpdatePasswordHashAsync(Guid.NewGuid(), "$2a$06$old", "hh1$new"));
    }

    [Fact]
    public async Task UpdatePasswordHashAsync_WhenTheHashIsAnotherByNow_ChangesNothing()
    {
        // Arrange: the password was changed after the hash was read.
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("changeduser", "changed@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "hh1$of-the-new-password");

        // Act & Assert
        Assert.False(await _repository.UpdatePasswordHashAsync(account.Guid, "$2a$06$old", "hh1$of-the-old-password"));
        Assert.Equal("hh1$of-the-new-password", (await _repository.GetPasswordHashAsync("changeduser"))!.Value.PasswordHash);
    }

    [Fact]
    public async Task CountPasswordHashesStartingWithAsync_CountsOnlyThatPrefix()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        await _repository.CreateAsync(TestDataBuilder.CreateTestAccount("count1", "count1@hedgehog.batacek.eu"), "hh1p$a");
        await _repository.CreateAsync(TestDataBuilder.CreateTestAccount("count2", "count2@hedgehog.batacek.eu"), "hh1p$b");
        await _repository.CreateAsync(TestDataBuilder.CreateTestAccount("count3", "count3@hedgehog.batacek.eu"), "hh1$c");
        await _repository.CreateAsync(TestDataBuilder.CreateTestAccount("count4", "count4@hedgehog.batacek.eu"), "hh1_p$d");

        // Act & Assert: '_' in a prefix is a plain character, not a LIKE wildcard.
        Assert.Equal(2, await _repository.CountPasswordHashesStartingWithAsync("hh1p$"));
        Assert.Equal(1, await _repository.CountPasswordHashesStartingWithAsync("hh1_"));
        Assert.Equal(0, await _repository.CountPasswordHashesStartingWithAsync("none$"));
    }

    [Fact]
    public async Task GetByUsernameAsync_WhenExists_ReturnsAccount()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("getuser", "get@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        // Act
        var result = await _repository.GetByUsernameAsync("getuser");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(account.Guid, result.Guid);
        Assert.Equal("getuser", result.Username);
    }

    [Fact]
    public async Task GetByUsernameAsync_WhenNotExists_ReturnsNull()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.GetByUsernameAsync("nonexistent");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetByGuidAsync_WhenExists_ReturnsAccount()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("guiduser", "guid@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        // Act
        var result = await _repository.GetByGuidAsync(account.Guid);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(account.Guid, result.Guid);
        Assert.Equal("guiduser", result.Username);
    }

    [Fact]
    public async Task GetByGuidAsync_WhenNotExists_ReturnsNull()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.GetByGuidAsync(Guid.NewGuid());

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task UpdateAsync_WithoutPasswordChange_UpdatesAccountDetails()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("updateuser", "update@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");
        
        var retrieved = await _repository.GetByUsernameAsync("updateuser");
        Assert.NotNull(retrieved);

        // Act
        var updatedAccount = new HedgehogPanel.Domain.Entities.Account(
            retrieved.Guid, 
            "updatedusername", 
            "updated@hedgehog.batacek.eu", 
            true, 
            null, 
            "NewFirst", 
            "NewMiddle", 
            "NewLast",
            retrieved.Groups,
            retrieved.RowVersion
        );
        var result = await _repository.UpdateAsync(updatedAccount, null);

        // Assert
        Assert.True(result);
        var updated = await _repository.GetByGuidAsync(retrieved.Guid);
        Assert.NotNull(updated);
        Assert.Equal("updatedusername", updated.Username);
        Assert.Equal("updated@hedgehog.batacek.eu", updated.Email);
        Assert.Equal("NewFirst", updated.FirstName);
        Assert.Equal("NewMiddle", updated.MiddleName);
        Assert.Equal("NewLast", updated.LastName);
    }

    [Fact]
    public async Task UpdateAsync_WithPasswordChange_UpdatesPasswordHash()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("passuser", "pass@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "hh1$old-hash");

        var retrieved = await _repository.GetByUsernameAsync("passuser");
        Assert.NotNull(retrieved);

        // Act
        await _repository.UpdateAsync(retrieved, "hh1$new-hash");

        // Assert
        var stored = await _repository.GetPasswordHashAsync("passuser");
        Assert.NotNull(stored);
        Assert.Equal("hh1$new-hash", stored.Value.PasswordHash);
    }

    [Fact]
    public async Task DeleteAsync_WhenExists_RemovesAccount()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("deleteuser", "delete@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        // Act
        var result = await _repository.DeleteAsync(account.Guid);

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByGuidAsync(account.Guid);
        Assert.Null(retrieved);
    }

    [Fact]
    public async Task DeleteAsync_WhenNotExists_ReturnsFalse()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.DeleteAsync(Guid.NewGuid());

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ListAsync_ReturnsAccountsWithPagination()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        for (int i = 0; i < 5; i++)
        {
            var account = TestDataBuilder.CreateTestAccount($"listuser{i}", $"list{i}@hedgehog.batacek.eu");
            await _repository.CreateAsync(account, "password");
        }

        // Act
        var page1 = await _repository.ListAsync(2, 0);
        var page2 = await _repository.ListAsync(2, 2);

        // Assert
        Assert.Equal(2, page1.Count);
        Assert.Equal(2, page2.Count);
    }

    [Fact]
    public async Task ListAsync_WithNoAccounts_ReturnsEmptyList()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.ListAsync(10, 0);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetByUsernameAsync_ForUserInAdminGroup_PopulatesGroupMembership()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("groupuser", "groupuser@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            var groupId = Guid.NewGuid();
            await using (var groupCmd = new NpgsqlCommand(
                "INSERT INTO groups (uuid, name, description) VALUES (@id, 'admin', 'Administrators')", conn))
            {
                groupCmd.Parameters.AddWithValue("id", groupId);
                await groupCmd.ExecuteNonQueryAsync();
            }
            await using (var membershipCmd = new NpgsqlCommand(
                "INSERT INTO user_groups (user_uuid, group_uuid, priority) VALUES (@u, @g, 100)", conn))
            {
                membershipCmd.Parameters.AddWithValue("u", account.Guid);
                membershipCmd.Parameters.AddWithValue("g", groupId);
                await membershipCmd.ExecuteNonQueryAsync();
            }
        }

        // Act - LoadUserGroupsAsync joins user_groups + groups when fetching the account.
        var loaded = await _repository.GetByUsernameAsync("groupuser");

        // Assert
        Assert.NotNull(loaded);
        Assert.Contains(loaded.Groups, g => g.Name == "admin");
        Assert.True(loaded.IsInGroup("admin"));
    }

    [Fact]
    public async Task UpdateAsync_WithStaleRowVersion_ReturnsFalse()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("concurrency", "concurrency@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        var loaded = await _repository.GetByUsernameAsync("concurrency");
        Assert.NotNull(loaded);
        Assert.True(loaded.RowVersion > 0);

        // First update succeeds and bumps the row version (xmin) in the database.
        var first = await _repository.UpdateAsync(loaded, null);
        Assert.True(first);

        // `loaded` still carries the now-stale row version, so the optimistic
        // concurrency check (xmin = @v) matches no rows on the second update.
        var second = await _repository.UpdateAsync(loaded, null);
        Assert.False(second);
    }

    [Fact]
    public async Task UpdateAsync_WithCurrentRowVersion_ReturnsTrue()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var account = TestDataBuilder.CreateTestAccount("concurrency_ok", "concurrency_ok@hedgehog.batacek.eu");
        await _repository.CreateAsync(account, "password");

        var loaded = await _repository.GetByUsernameAsync("concurrency_ok");
        Assert.NotNull(loaded);

        // Act - updating with the freshly-loaded row version succeeds.
        var result = await _repository.UpdateAsync(loaded, null);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task CreateAsync_StoresTheAccountWithItsGroups_OrNothing()
    {
        await _fixture.CleanDatabaseAsync();
        var staff = new Group(Guid.NewGuid(), "staff", priority: 7);
        await ExecuteAsync("INSERT INTO groups (uuid, name) VALUES (@id, 'staff')", ("id", staff.Guid));
        var member = new Account(Guid.NewGuid(), "in_staff", "in_staff@hedgehog.batacek.eu", groups: [staff]);
        var lost = new Account(Guid.NewGuid(), "in_none", "in_none@hedgehog.batacek.eu", groups: [staff, new Group(Guid.NewGuid(), "deleted")]);

        Assert.True(await _repository.CreateAsync(member, "hash"));
        await Assert.ThrowsAsync<EntityNotFoundException>(() => _repository.CreateAsync(lost, "hash"));

        var group = Assert.Single((await _repository.GetByUsernameAsync("in_staff"))!.Groups);
        Assert.Equal((staff.Guid, (byte)7), (group.Guid, group.Priority));
        Assert.Null(await _repository.GetByUsernameAsync("in_none"));
    }

    [Fact]
    public async Task GetSessionStateAsync_ReadsWhatASessionDependsOn()
    {
        await _fixture.CleanDatabaseAsync();
        var plain = TestDataBuilder.CreateTestAccount("session_plain", "session_plain@hedgehog.batacek.eu");
        var admin = TestDataBuilder.CreateTestAccount("session_admin", "session_admin@hedgehog.batacek.eu");
        var otherCase = TestDataBuilder.CreateTestAccount("session_case", "session_case@hedgehog.batacek.eu");
        await _repository.CreateAsync(plain, "hash-plain");
        await _repository.CreateAsync(admin, "hash-admin");
        await _repository.CreateAsync(otherCase, "hash-case");
        await ExecuteAsync("""
            INSERT INTO groups (uuid, name) VALUES ('10000000-0000-0000-0000-000000000001', 'admin'),
                                                   ('10000000-0000-0000-0000-000000000002', 'Admin'),
                                                   ('10000000-0000-0000-0000-000000000003', 'admins');
            INSERT INTO user_groups (user_uuid, group_uuid, priority) VALUES
                (@admin, '10000000-0000-0000-0000-000000000001', 100),
                (@case, '10000000-0000-0000-0000-000000000002', 100),
                (@plain, '10000000-0000-0000-0000-000000000003', 100);
            """, ("admin", admin.Guid), ("case", otherCase.Guid), ("plain", plain.Guid));

        var plainState = await _repository.GetSessionStateAsync(plain.Guid);
        var adminState = await _repository.GetSessionStateAsync(admin.Guid);
        var caseState = await _repository.GetSessionStateAsync(otherCase.Guid);

        Assert.Equal(new AccountSessionState(plain.Guid, "session_plain", "hash-plain", false), plainState); // "admins" is another group
        Assert.Equal(new AccountSessionState(admin.Guid, "session_admin", "hash-admin", true), adminState);
        Assert.True(caseState!.IsAdmin); // as at sign-in, the group name is matched without regard to case
        Assert.Null(await _repository.GetSessionStateAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetSessionStateAsync_SaysWhetherTheAccountOrOneOfItsGroupsMayNotStaySignedIn()
    {
        await _fixture.CleanDatabaseAsync();
        var free = TestDataBuilder.CreateTestAccount("stay_free", "stay_free@hedgehog.batacek.eu");
        var denied = TestDataBuilder.CreateTestAccount("stay_denied", "stay_denied@hedgehog.batacek.eu");
        var inGroup = TestDataBuilder.CreateTestAccount("stay_in_group", "stay_in_group@hedgehog.batacek.eu");
        foreach (var account in new[] { free, denied, inGroup })
            await _repository.CreateAsync(account, "hash");
        await ExecuteAsync("""
            UPDATE users SET stay_signed_in_denied = true WHERE uuid = @denied;
            INSERT INTO groups (uuid, name, stay_signed_in_denied) VALUES ('20000000-0000-0000-0000-000000000001', 'contractors', true),
                                                                          ('20000000-0000-0000-0000-000000000002', 'staff', false);
            INSERT INTO user_groups (user_uuid, group_uuid, priority) VALUES
                (@inGroup, '20000000-0000-0000-0000-000000000001', 10),
                (@free, '20000000-0000-0000-0000-000000000002', 10);
            """, ("denied", denied.Guid), ("inGroup", inGroup.Guid), ("free", free.Guid));

        Assert.False((await _repository.GetSessionStateAsync(free.Guid))!.StaySignedInDenied);
        Assert.True((await _repository.GetSessionStateAsync(denied.Guid))!.StaySignedInDenied);
        Assert.True((await _repository.GetSessionStateAsync(inGroup.Guid))!.StaySignedInDenied);
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private class TestConnectionFactory : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public TestConnectionFactory(string connectionString)
        {
            _connectionString = connectionString;
        }

        public IDbConnection CreateConnection()
        {
            var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            return connection;
        }

        public async ValueTask<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
    }
}
