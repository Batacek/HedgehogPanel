using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>How many wrong guesses at the current password a session and an account have.</summary>
public class PasswordChangeLimiterTests
{
    private static readonly Guid Account = Guid.NewGuid();

    private readonly TestTimeProvider _time = new();
    private readonly PasswordChangeLimiter _limiter;

    public PasswordChangeLimiterTests()
    {
        _limiter = new PasswordChangeLimiter(_time);
    }

    private PasswordChangeLimiter.Attempt? Try(Guid session, Guid? account = null) => _limiter.TryBegin(account ?? Account, session, out _);

    [Fact]
    public void ASession_HasFiveTries_AndAnotherSessionItsOwn()
    {
        var (stolen, owners) = (Guid.NewGuid(), Guid.NewGuid());
        for (var i = 0; i < PasswordChangeLimiter.MaxPerSession; i++) Assert.NotNull(Try(stolen));

        Assert.Null(_limiter.TryBegin(Account, stolen, out var retryAfter));
        Assert.Equal(PasswordChangeLimiter.Window, retryAfter);
        Assert.NotNull(Try(owners));
        Assert.NotNull(Try(stolen, account: Guid.NewGuid()));
    }

    [Fact]
    public void AllSessionsOfAnAccount_ShareALimit()
    {
        for (var i = 0; i < PasswordChangeLimiter.MaxPerAccount; i++) Assert.NotNull(Try(Guid.NewGuid()));

        Assert.Null(Try(Guid.NewGuid()));
    }

    [Fact]
    public void Tries_ComeBackOneByOne_AsTheyGetOld()
    {
        var session = Guid.NewGuid();
        for (var i = 0; i < PasswordChangeLimiter.MaxPerSession; i++)
        {
            Assert.NotNull(Try(session));
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Null(_limiter.TryBegin(Account, session, out var retryAfter));
        Assert.Equal(TimeSpan.FromMinutes(10), retryAfter);
        _time.Advance(retryAfter);
        Assert.NotNull(Try(session));
        Assert.Null(Try(session));
    }

    [Fact]
    public void ATryThatWasNoWrongGuess_DoesNotCount_AndOnlyThatOneIsTakenBack()
    {
        var session = Guid.NewGuid();
        for (var i = 0; i < 100; i++) _limiter.Forget(Try(session)!);
        var tries = Enumerable.Range(0, PasswordChangeLimiter.MaxPerSession).Select(_ => Try(session)!).ToList();

        _limiter.Forget(tries[0]);
        _limiter.Forget(tries[0]);

        Assert.NotNull(Try(session));
        Assert.Null(Try(session));
    }

    [Fact]
    public void ANewPassword_StartsAfresh()
    {
        var session = Guid.NewGuid();
        while (Try(session) != null) { }

        _limiter.Reset(Account);

        Assert.NotNull(Try(session));
    }

    [Fact]
    public async Task TriesSentAllAtOnce_DoNotGetPastTheLimit()
    {
        var session = Guid.NewGuid();

        var tries = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => Try(session))));

        Assert.Equal(PasswordChangeLimiter.MaxPerSession, tries.Count(t => t != null));
    }
}
