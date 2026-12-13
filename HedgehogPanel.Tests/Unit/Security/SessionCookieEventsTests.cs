using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Security;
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

    private async Task<CookieValidatePrincipalContext> ValidateAsync(IEnumerable<Claim> claims)
    {
        var services = new ServiceCollection().AddSingleton(_authentication.Object).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(),
            new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme));

        await new SessionCookieEvents(_accounts.Object).ValidatePrincipal(context);
        return context;
    }

    private static Claim[] SignedInAs(AccountSessionState state) =>
    [
        new("guid", state.Id.ToString()),
        new(SessionStamp.ClaimType, SessionStamp.Of(state))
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

        AssertEnded(await ValidateAsync([new Claim("guid", Id.ToString()), new Claim(SessionStamp.ClaimType, SessionStamp.Of(other))]));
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
