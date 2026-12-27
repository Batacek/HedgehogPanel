using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.Endpoints;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>The addresses each account signed in from.</summary>
[Collection("IntegrationTests")]
public class KnownAddressRepositoryTests
{
    private const string Home = "203.0.113.5";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlFixture _db;
    private readonly KnownAddressRepository _addresses;
    private readonly AccountRepository _accounts;

    public KnownAddressRepositoryTests(PostgreSqlFixture db)
    {
        _db = db;
        var connections = new EndpointTestConnectionFactory(db.ConnectionString);
        _addresses = new KnownAddressRepository(connections);
        _accounts = new AccountRepository(connections);
    }

    private async Task<AccountSessionState> UserAsync(string name) =>
        (await _accounts.GetSessionStateAsync((await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, name, "hh1$" + name)).Guid))!;

    private Task<bool> RememberAsync(AccountSessionState user, string client, DateTimeOffset at) => _addresses.RememberAsync(user, client, at, at.AddDays(-30));

    private async Task<bool> KnowsAsync(string username, string client, DateTimeOffset? after = null) =>
        (await _addresses.FindAsync(username, client, after ?? T0.AddDays(-30))).KnownAddress;

    private Task<string?> StoredAsync() =>
        Sessions.ScalarAsync(_db.ConnectionString, "SELECT string_agg(client, ' ' ORDER BY last_signed_in_at, client) FROM user_known_addresses");

    [Fact]
    public async Task AnAddress_IsNewOnce_AndKnownForItsAccountOnly()
    {
        await _db.CleanDatabaseAsync();
        var (alice, bob) = (await UserAsync("alice"), await UserAsync("bob"));

        Assert.True(await RememberAsync(alice, Home, T0));
        Assert.False(await RememberAsync(alice, Home, T0.AddDays(1)));

        var found = await _addresses.FindAsync("alice", Home, T0);
        Assert.Equal(new SignInHistory(alice.Id, "hh1$alice", true), found);
        Assert.False(await KnowsAsync("alice", "203.0.113.6"));
        Assert.Equal(new SignInHistory(bob.Id, "hh1$bob", false), await _addresses.FindAsync("bob", Home, T0));
        Assert.Equal(new SignInHistory(null, null, false), await _addresses.FindAsync("nobody", Home, T0));
        // Usernames are told apart by case when signing in, too.
        Assert.Null((await _addresses.FindAsync("Alice", Home, T0)).AccountId);
    }

    [Fact]
    public async Task AnAddress_StaysKnownFromTheLastSignIn_AndIsNewAgainAfterThat()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await RememberAsync(alice, Home, T0);
        await RememberAsync(alice, Home, T0.AddDays(20));

        Assert.True(await KnowsAsync("alice", Home, T0.AddDays(20).AddSeconds(-1)));
        Assert.False(await KnowsAsync("alice", Home, T0.AddDays(20)));
        Assert.True(await RememberAsync(alice, Home, T0.AddDays(50)));
        // An earlier sign-in that finishes late does not make it look older.
        Assert.False(await RememberAsync(alice, Home, T0.AddDays(49)));
        Assert.True(await KnowsAsync("alice", Home, T0.AddDays(50).AddSeconds(-1)));
    }

    [Fact]
    public async Task OnlyTheMostRecentAddresses_AreKept()
    {
        await _db.CleanDatabaseAsync();
        var (alice, bob) = (await UserAsync("alice"), await UserAsync("bob"));
        await RememberAsync(bob, Home, T0);
        await RememberAsync(alice, Home, T0);
        for (var i = 1; i <= 30; i++)
        {
            Assert.True(await RememberAsync(alice, $"198.51.100.{i}", T0.AddMinutes(i)));
            await RememberAsync(alice, Home, T0.AddMinutes(i));
        }

        Assert.Equal(IKnownAddressRepository.MaxPerAccount.ToString(),
            await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM user_known_addresses WHERE user_uuid = @user", ("user", alice.Id)));
        Assert.True(await KnowsAsync("alice", Home));
        Assert.True(await KnowsAsync("alice", "198.51.100.30"));
        Assert.False(await KnowsAsync("alice", "198.51.100.1"));
        Assert.True(await KnowsAsync("bob", Home));
    }

    [Fact]
    public async Task ManySignInsAtTheSameTime_KeepNoMoreThanThat_AndOneOfThemIsNew()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");

        await Task.WhenAll(Enumerable.Range(1, 30).Select(i => RememberAsync(alice, $"198.51.100.{i}", T0.AddMinutes(i))));
        var same = await Task.WhenAll(Enumerable.Range(1, 8).Select(_ => RememberAsync(alice, Home, T0.AddHours(1))));

        Assert.Single(same, isNew => isNew);
        Assert.Equal(IKnownAddressRepository.MaxPerAccount, (await StoredAsync())!.Split(' ').Length);
    }

    [Fact]
    public async Task AnotherPassword_ForgetsEveryAddress_OfThatAccountOnly()
    {
        await _db.CleanDatabaseAsync();
        var (alice, bob) = (await UserAsync("alice"), await UserAsync("bob"));
        await RememberAsync(alice, Home, T0);
        await RememberAsync(alice, "198.51.100.1", T0);
        await RememberAsync(bob, "198.51.100.2", T0);

        // Nothing happens when the password is not changed after all.
        Assert.Null(await _accounts.SetPasswordAsync(alice.Id, "hh1$new", "password changed", expectedHash: "hh1$another"));
        Assert.True(await KnowsAsync("alice", Home));
        Assert.NotNull(await _accounts.SetPasswordAsync(alice.Id, "hh1$new", "password changed"));

        Assert.Equal("198.51.100.2", await StoredAsync());
        var account = (await _accounts.GetByGuidAsync(bob.Id))!;
        Assert.True(await _accounts.UpdateAsync(account));
        Assert.Equal("198.51.100.2", await StoredAsync());
        Assert.True(await _accounts.UpdateAsync((await _accounts.GetByGuidAsync(bob.Id))!, "hh1$new"));
        Assert.Equal("", await StoredAsync());
    }

    [Fact]
    public async Task ASignInOvertakenByAnotherPassword_IsNotRemembered()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await _accounts.SetPasswordAsync(alice.Id, "hh1$new", "password changed");

        Assert.False(await RememberAsync(alice, Home, T0));
        Assert.Equal("", await StoredAsync());

        await _accounts.DeleteAsync(alice.Id);
        Assert.False(await RememberAsync(alice, Home, T0));
    }

    [Fact]
    public async Task AnUpgradedHashOfTheSamePassword_KeepsTheAddresses()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await RememberAsync(alice, Home, T0);

        await _accounts.UpdatePasswordHashAsync(alice.Id, alice.PasswordHash, "hh1$upgraded");

        Assert.True(await KnowsAsync("alice", Home));
    }

    [Fact]
    public async Task ExpiredAddresses_AreDeleted_AndSoAreThoseOfADeletedAccount()
    {
        await _db.CleanDatabaseAsync();
        var (alice, bob) = (await UserAsync("alice"), await UserAsync("bob"));
        await RememberAsync(alice, "198.51.100.1", T0);
        await RememberAsync(alice, "198.51.100.2", T0.AddSeconds(1));
        await RememberAsync(bob, "198.51.100.3", T0.AddDays(1));

        Assert.Equal(1, await _addresses.DeleteLastUsedUpToAsync(T0));
        Assert.Equal("198.51.100.2 198.51.100.3", await StoredAsync());

        await _accounts.DeleteAsync(alice.Id);
        Assert.Equal("198.51.100.3", await StoredAsync());
    }
}
