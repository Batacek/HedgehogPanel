using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>Checking a session cookie against the current state of its account.</summary>
public class SessionCookieEventsTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly AccountSessionState Admin = new(Id, "alice", "hh1$hash", IsAdmin: true);

    private readonly Mock<IAccountRepository> _accounts = new();
    private readonly Mock<IAuthenticationService> _authentication = new();
    private readonly Mock<IPanelSettings> _settings = new();
    private readonly SecurityEventThrottle _throttle = new();
    private readonly TestTimeProvider _time = new();

    public SessionCookieEventsTests()
    {
        _settings.SetupGet(s => s.SessionLifetimeHours).Returns(PanelSettings.DefaultSessionLifetimeHours);
        _settings.SetupGet(s => s.StaySignedInAllowed).Returns(true);
    }

    private async Task<CookieValidatePrincipalContext> ValidateAsync(IEnumerable<Claim> claims)
    {
        var services = new ServiceCollection().AddSingleton(_authentication.Object).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(),
            new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme));

        await new SessionCookieEvents(_accounts.Object, _settings.Object, _throttle, _time).ValidatePrincipal(context);
        return context;
    }

    private Claim[] SignedInAs(AccountSessionState state, bool staySignedIn = false, TimeSpan? ago = null) =>
    [
        new("guid", state.Id.ToString()),
        new(SessionStamp.ClaimType, SessionStamp.Of(state)),
        new(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(_time.GetUtcNow() - (ago ?? TimeSpan.FromMinutes(5)))),
        new(SessionPolicy.PersistentClaimType, staySignedIn ? "true" : "false")
    ];

    private void Current(AccountSessionState? state) => _accounts.Setup(a => a.GetSessionStateAsync(Id)).ReturnsAsync(state);

    private void AssertKept(CookieValidatePrincipalContext context)
    {
        Assert.NotNull(context.Principal);
        _authentication.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), It.IsAny<string?>(), It.IsAny<AuthenticationProperties?>()), Times.Never);
    }

    private void AssertEnded(CookieValidatePrincipalContext context)
    {
        Assert.Null(context.Principal);
        _authentication.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, It.IsAny<AuthenticationProperties?>()), Times.Once);
    }

    [Fact]
    public async Task AnUnchangedAccount_KeepsItsSession()
    {
        Current(Admin);

        AssertKept(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task ADeletedAccount_LosesItsSession()
    {
        Current(null);

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task AnAdminRemovedFromTheAdminGroup_LosesTheSession()
    {
        Current(Admin with { IsAdmin = false });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task AUserMadeAnAdmin_SignsInAgainToGetTheRole()
    {
        var user = Admin with { IsAdmin = false };
        Current(Admin);

        AssertEnded(await ValidateAsync(SignedInAs(user)));
    }

    [Fact]
    public async Task AChangedPassword_EndsTheSession()
    {
        Current(Admin with { PasswordHash = "hh1$another" });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task ARenamedAccount_EndsTheSession()
    {
        Current(Admin with { Username = "alice_renamed" });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task ALockedAccount_LosesItsSession_EvenWithAMatchingStamp()
    {
        var locked = Admin with { PasswordHash = DefaultAccounts.LockedForDefaultPassword };
        Current(locked);

        AssertEnded(await ValidateAsync(SignedInAs(locked)));
    }

    [Fact]
    public async Task ACookieWithoutAStamp_FromBeforeSessionsWereChecked_IsEnded()
    {
        Current(Admin);

        AssertEnded(await ValidateAsync([new Claim("guid", Id.ToString())]));
        _accounts.Verify(a => a.GetSessionStateAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yesterday")]
    [InlineData("-5")]
    [InlineData("99999999999999999999")]
    public async Task ACookieWithoutAValidStart_FromBeforeSessionsHadALifetime_IsEnded(string? started)
    {
        Current(Admin);
        var claims = new List<Claim> { new("guid", Id.ToString()), new(SessionStamp.ClaimType, SessionStamp.Of(Admin)) };
        if (started != null) claims.Add(new Claim(SessionPolicy.StartedClaimType, started));

        AssertEnded(await ValidateAsync(claims));
    }

    [Fact]
    public async Task ASessionWithinTheLifetime_IsKept()
    {
        Current(Admin);

        AssertKept(await ValidateAsync(SignedInAs(Admin, ago: TimeSpan.FromHours(PanelSettings.DefaultSessionLifetimeHours) - TimeSpan.FromMinutes(1))));
    }

    [Fact]
    public async Task ASessionOlderThanTheLifetime_IsEnded_AlsoAfterTheLifetimeWasShortened()
    {
        Current(Admin);
        _settings.SetupGet(s => s.SessionLifetimeHours).Returns(8);

        AssertEnded(await ValidateAsync(SignedInAs(Admin, staySignedIn: true, ago: TimeSpan.FromHours(9))));
        _accounts.Verify(a => a.GetSessionStateAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task StayingSignedIn_EndsWhenItIsNoLongerAllowedForEveryone()
    {
        Current(Admin);
        _settings.SetupGet(s => s.StaySignedInAllowed).Returns(false);

        AssertEnded(await ValidateAsync(SignedInAs(Admin, staySignedIn: true)));
    }

    [Fact]
    public async Task StayingSignedIn_EndsWhenTheAccountOrAGroupOfItIsDenied()
    {
        Current(Admin with { StaySignedInDenied = true });

        AssertEnded(await ValidateAsync(SignedInAs(Admin, staySignedIn: true)));
    }

    [Fact]
    public async Task ASessionThatEndsWithTheBrowser_IsKept_WhenStayingSignedInIsDenied()
    {
        Current(Admin with { StaySignedInDenied = true });
        _settings.SetupGet(s => s.StaySignedInAllowed).Returns(false);

        AssertKept(await ValidateAsync(SignedInAs(Admin, staySignedIn: false)));
    }

    [Fact]
    public async Task AnEndedCookieSentAgainAndAgain_IsRecordedOnce()
    {
        Current(null);

        for (var i = 0; i < 5; i++)
            await ValidateAsync(SignedInAs(Admin));

        // One recorded, four only counted.
        var summary = Assert.Single(_throttle.Roll());
        Assert.Equal(4L, System.Text.Json.JsonSerializer.SerializeToElement(summary.Metadata).GetProperty("count").GetInt64());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public async Task ACookieWithoutAValidAccountId_IsEnded(string? guid)
    {
        var claims = new List<Claim> { new(SessionStamp.ClaimType, SessionStamp.Of(Admin)) };
        if (guid != null) claims.Add(new Claim("guid", guid));

        AssertEnded(await ValidateAsync(claims));
    }

    [Fact]
    public async Task AStampOfAnotherAccount_DoesNotPass()
    {
        // The stamp of a different account put next to this account's id.
        var other = new AccountSessionState(Guid.NewGuid(), "mallory", "hh1$m", IsAdmin: true);
        Current(Admin);

        AssertEnded(await ValidateAsync([new Claim("guid", Id.ToString()), new Claim(SessionStamp.ClaimType, SessionStamp.Of(other)),
            new Claim(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(_time.GetUtcNow()))]));
    }

    [Fact]
    public async Task WhenTheDatabaseFails_TheRequestIsSignedOut_ButTheCookieStays()
    {
        _accounts.Setup(a => a.GetSessionStateAsync(Id)).ThrowsAsync(new DatabaseException("down", new Exception()));

        var context = await ValidateAsync(SignedInAs(Admin));

        Assert.Null(context.Principal);
        _authentication.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), It.IsAny<string?>(), It.IsAny<AuthenticationProperties?>()), Times.Never);
    }
}
