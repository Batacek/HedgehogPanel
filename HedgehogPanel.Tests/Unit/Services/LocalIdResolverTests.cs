using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Addressing;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class LocalIdResolverTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Alice = Guid.NewGuid();

    private readonly Mock<ILocalIdRegistry> _registry = new();
    private readonly Mock<ILocalIdRepository> _repository = new();
    private readonly LocalIdResolver _resolver;

    public LocalIdResolverTests()
    {
        _registry.Setup(r => r.GetUserAsync(Me)).ReturnsAsync(new UserLocalId(Me, 7, "me"));
        _registry.Setup(r => r.FindUserAsync(AddressPart.Of(7))).ReturnsAsync(new UserLocalId(Me, 7, "me"));
        _registry.Setup(r => r.FindUserAsync(AddressPart.Of(1))).ReturnsAsync(new UserLocalId(Alice, 1, "alice"));
        _registry.Setup(r => r.FindUserAsync(AddressPart.Of("alice"))).ReturnsAsync(new UserLocalId(Alice, 1, "alice"));
        _resolver = new LocalIdResolver(_registry.Object, _repository.Object);
    }

    private Guid Server(Guid user, byte number, string label, bool alias = false, bool visible = true)
    {
        var guid = Guid.NewGuid();
        var entry = new ServerLocalId(user, guid, number, label, alias);
        _registry.Setup(r => r.FindServerAsync(user, AddressPart.Of(number))).ReturnsAsync(entry);
        _registry.Setup(r => r.FindServerAsync(user, AddressPart.Of(label))).ReturnsAsync(entry);
        if (visible)
            _repository.Setup(r => r.GetVisibleServerAsync(Me, It.IsAny<bool>(), guid)).ReturnsAsync(new VisibleTarget(guid, label.ToUpperInvariant(), null));
        return guid;
    }

    private Guid Service(Guid user, Guid server, byte number, string label, bool alias = false, bool visible = true)
    {
        var guid = Guid.NewGuid();
        var entry = new ServiceLocalId(user, server, guid, number, label, alias);
        _registry.Setup(r => r.FindServiceAsync(user, server, AddressPart.Of(number))).ReturnsAsync(entry);
        _registry.Setup(r => r.FindServiceAsync(user, server, AddressPart.Of(label))).ReturnsAsync(entry);
        if (visible)
            _repository.Setup(r => r.GetVisibleServiceAsync(Me, It.IsAny<bool>(), guid)).ReturnsAsync(new VisibleTarget(guid, label, server));
        return guid;
    }

    [Fact]
    public async Task MyServer_ByNumberAndByLabel()
    {
        var db1 = Server(Me, 22, "db1");

        foreach (var input in new[] { "22", "db1", "22.0", "0.db1" })
        {
            var result = await _resolver.ResolveAsync(input, Me, false);

            var match = Assert.Single(result.Matches);
            Assert.Equal(db1, match.Guid);
            Assert.Equal(LocalIdTargetKind.Server, match.Kind);
            Assert.Equal("7.22.0", match.Address);
            Assert.Equal("0.db1.me", match.DnsAddress);
        }
    }

    [Fact]
    public async Task MyService_ThroughMyServer()
    {
        var db1 = Server(Me, 22, "db1");
        var web = Service(Me, db1, 3, "web");

        var result = await _resolver.ResolveAsync("22.3", Me, false);

        var match = Assert.Single(result.Matches);
        Assert.Equal(web, match.Guid);
        Assert.Equal(db1, match.ServerGuid);
        Assert.Equal("7.22.3", match.Address);
        Assert.Equal("web.db1.me", match.DnsAddress);
    }

    [Fact]
    public async Task TwoParts_FindBothReadings()
    {
        var mine = Server(Me, 1, "one");
        var myService = Service(Me, mine, 22, "svc");
        var alices = Server(Alice, 22, "shared");

        var result = await _resolver.ResolveAsync("1.22", Me, false);

        Assert.Equal(new[] { myService, alices }, result.Matches.Select(m => m.Guid));
    }

    [Fact]
    public async Task AnotherUsersServer_IsFoundWhenIMaySeeIt()
    {
        var shared = Server(Alice, 5, "db");

        var byNumber = await _resolver.ResolveAsync("1.5.0", Me, false);
        var byLabel = await _resolver.ResolveAsync("0.db.alice", Me, false);

        Assert.Equal(shared, Assert.Single(byNumber.Matches).Guid);
        Assert.Equal(shared, Assert.Single(byLabel.Matches).Guid);
        Assert.Equal("1.5.0", byNumber.Matches[0].Address);
    }

    [Fact]
    public async Task AnotherUsersServer_ThatICannotSee_LooksLikeNothing()
    {
        Server(Alice, 5, "db", visible: false);

        var hidden = await _resolver.ResolveAsync("1.5.0", Me, false);
        var missing = await _resolver.ResolveAsync("1.6.0", Me, false);

        Assert.True(hidden.IsValid);
        Assert.Empty(hidden.Matches);
        Assert.Equal(missing.Error, hidden.Error);
        Assert.Equal(missing.Matches.Count, hidden.Matches.Count);
    }

    [Fact]
    public async Task AnotherUsersAlias_IsNotUsed()
    {
        // Alice's own name for a server I can see: it is hers, and would tell me she uses it.
        Server(Alice, 9, "mine-too", alias: true);

        var result = await _resolver.ResolveAsync("1.9.0", Me, false);

        Assert.Empty(result.Matches);
        _repository.Verify(r => r.GetVisibleServerAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task MyOwnAlias_IsUsed()
    {
        var aliased = Server(Me, 40, "theirs", alias: true);

        var result = await _resolver.ResolveAsync("40", Me, false);

        Assert.Equal(aliased, Assert.Single(result.Matches).Guid);
    }

    [Fact]
    public async Task AnotherUsersServiceAlias_IsNotUsed()
    {
        var shared = Server(Alice, 5, "db");
        Service(Alice, shared, 2, "web", alias: true);

        var result = await _resolver.ResolveAsync("1.5.2", Me, false);

        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task AServiceICannotSee_LooksLikeNothing()
    {
        var shared = Server(Alice, 5, "db");
        Service(Alice, shared, 2, "web", visible: false);

        var result = await _resolver.ResolveAsync("web.db.alice", Me, false);

        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task TheAdministratorFlag_IsPassedToTheVisibilityCheck()
    {
        var guid = Guid.NewGuid();
        _registry.Setup(r => r.FindServerAsync(Me, AddressPart.Of(30))).ReturnsAsync(new ServerLocalId(Me, guid, 30, "unowned", true));

        await _resolver.ResolveAsync("30", Me, true);

        _repository.Verify(r => r.GetVisibleServerAsync(Me, true, guid), Times.Once);
    }

    [Fact]
    public async Task AUserWithoutAnEntry_FindsNothingOfTheirOwn()
    {
        var stranger = Guid.NewGuid();

        var result = await _resolver.ResolveAsync("22", stranger, false);

        Assert.True(result.IsValid);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task ANumberMissingInTheList_GivesNoNumericAddress()
    {
        var guid = Guid.NewGuid();
        _registry.Setup(r => r.FindServerAsync(Me, AddressPart.Of("full"))).ReturnsAsync(new ServerLocalId(Me, guid, null, "full", false));
        _repository.Setup(r => r.GetVisibleServerAsync(Me, false, guid)).ReturnsAsync(new VisibleTarget(guid, "Full", null));

        var match = Assert.Single((await _resolver.ResolveAsync("full", Me, false)).Matches);

        Assert.Null(match.Address);
        Assert.Equal("0.full.me", match.DnsAddress);
    }

    [Fact]
    public async Task AnInvalidAddress_IsAnErrorAndLooksNothingUp()
    {
        var result = await _resolver.ResolveAsync("1.2.3.4", Me, false);

        Assert.False(result.IsValid);
        Assert.Empty(result.Matches);
        _registry.VerifyNoOtherCalls();
    }
}
