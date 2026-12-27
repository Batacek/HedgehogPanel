using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>Checking a session cookie against its stored session and the current state of its account.</summary>
public class SessionCookieEventsTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly Guid SessionId = Guid.NewGuid();
    private static readonly AccountSessionState Admin = new(Id, "alice", "hh1$hash", IsAdmin: true);

    private readonly Mock<IAccountRepository> _accounts = new();
    private readonly Mock<IUserSessionRepository> _sessions = new();
    private readonly Mock<IAuthenticationService> _authentication = new();
    private readonly Mock<IPanelSettings> _settings = new();
    private readonly SecurityEventThrottle _throttle = new();
    private readonly TestTimeProvider _time = new();
    private SessionCookieEvents? _events;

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

        await Events().ValidatePrincipal(context);
        return context;
    }

    /// <summary>The same instance throughout a test, as in the application.</summary>
    private SessionCookieEvents Events() => _events ??= new(_accounts.Object, _sessions.Object, _settings.Object, _throttle, _time);

    private Claim[] SignedInAs(AccountSessionState state, bool staySignedIn = false, TimeSpan? ago = null) =>
    [
        new("guid", state.Id.ToString()),
        new(SessionStamp.ClaimType, SessionStamp.Of(state)),
        new(SessionPolicy.IdClaimType, SessionId.ToString()),
        new(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(_time.GetUtcNow() - (ago ?? TimeSpan.FromMinutes(5)))),
        new(SessionPolicy.PersistentClaimType, staySignedIn ? "true" : "false")
    ];

    /// <summary>What the database holds: the account, and its session unless a test says otherwise.</summary>
    private void Current(AccountSessionState? state) =>
        Stored(state is { Session: null } ? state with { Session = new StoredSession(_time.GetUtcNow()) } : state);

    private void Stored(AccountSessionState? state) => _accounts.Setup(a => a.GetSessionStateAsync(Id, SessionId)).ReturnsAsync(state);

    private void AssertRevoked(string reason) =>
        _sessions.Verify(s => s.RevokeAsync(SessionId, Id, reason, _time.GetUtcNow()), Times.Once);

    private void AssertNothingRevoked() =>
        _sessions.Verify(s => s.RevokeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>()), Times.Never);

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
        AssertNothingRevoked(); // its sessions went with it
    }

    [Fact]
    public async Task AnAdminRemovedFromTheAdminGroup_LosesTheSession()
    {
        Current(Admin with { IsAdmin = false });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
        AssertRevoked("account changed");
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
        AssertRevoked("account locked");
    }

    [Fact]
    public async Task ACookieWithoutAStamp_FromBeforeSessionsWereChecked_IsEnded()
    {
        Current(Admin);

        AssertEnded(await ValidateAsync([new Claim("guid", Id.ToString())]));
        _accounts.Verify(a => a.GetSessionStateAsync(It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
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
        var claims = new List<Claim>
        {
            new("guid", Id.ToString()), new(SessionStamp.ClaimType, SessionStamp.Of(Admin)), new(SessionPolicy.IdClaimType, SessionId.ToString())
        };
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
        AssertRevoked("session too old");
        _accounts.Verify(a => a.GetSessionStateAsync(It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task StayingSignedIn_EndsWhenItIsNoLongerAllowedForEveryone()
    {
        Current(Admin);
        _settings.SetupGet(s => s.StaySignedInAllowed).Returns(false);

        AssertEnded(await ValidateAsync(SignedInAs(Admin, staySignedIn: true)));
        AssertRevoked("stay signed in not allowed");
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
            new Claim(SessionPolicy.IdClaimType, SessionId.ToString()),
            new Claim(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(_time.GetUtcNow()))]));
    }

    [Fact]
    public async Task WhenTheDatabaseFails_TheRequestIsSignedOut_ButTheCookieStays()
    {
        _accounts.Setup(a => a.GetSessionStateAsync(Id, SessionId)).ThrowsAsync(new DatabaseException("down", new Exception()));

        var context = await ValidateAsync(SignedInAs(Admin));

        Assert.Null(context.Principal);
        AssertNothingRevoked();
        _authentication.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), It.IsAny<string?>(), It.IsAny<AuthenticationProperties?>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public async Task ACookieWithoutAValidSessionId_FromBeforeSessionsWereStored_IsEnded(string? sessionId)
    {
        Current(Admin);
        var claims = SignedInAs(Admin).Where(c => c.Type != SessionPolicy.IdClaimType).ToList();
        if (sessionId != null) claims.Add(new Claim(SessionPolicy.IdClaimType, sessionId));

        AssertEnded(await ValidateAsync(claims));
        _accounts.Verify(a => a.GetSessionStateAsync(It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task ASessionThatIsNotStoredForTheAccount_IsOver()
    {
        Stored(Admin with { Session = null });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
        AssertNothingRevoked();
    }

    [Theory]
    [InlineData("logout")]
    [InlineData(null)]
    public async Task ARevokedSession_IsOver_AndKeepsItsReason(string? reason)
    {
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow(), Revoked: true, reason) });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
        AssertNothingRevoked();
    }

    [Fact]
    public async Task WhenEndingTheStoredSessionFails_TheRequestIsStillRefused()
    {
        Current(Admin with { PasswordHash = "hh1$another" });
        _sessions.Setup(s => s.RevokeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>()))
            .ThrowsAsync(new DatabaseException("down", new Exception()));

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public async Task ASessionInUse_IsRecordedAboutOnceAMinute(int secondsSinceLastSeen, bool recorded)
    {
        var now = _time.GetUtcNow();
        Stored(Admin with { Session = new StoredSession(now.AddSeconds(-secondsSinceLastSeen)) });

        AssertKept(await ValidateAsync(SignedInAs(Admin)));

        _sessions.Verify(s => s.TouchAsync(SessionId, now, now.AddMinutes(-1)), recorded ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task ARequest_NeitherWaitsForNorFailsWith_TheLastSeenTime()
    {
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow().AddHours(-1)) });

        _sessions.Setup(s => s.TouchAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>()))
            .Returns(new TaskCompletionSource().Task);
        AssertKept(await ValidateAsync(SignedInAs(Admin)).WaitAsync(TimeSpan.FromSeconds(10)));

        _sessions.Setup(s => s.TouchAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>()))
            .Throws(new DatabaseException("down", new Exception()));
        AssertKept(await ValidateAsync(SignedInAs(Admin)));
    }

    [Fact]
    public async Task ASessionNotUsedForDays_IsKept_WhenNoIdleTimeoutIsSet()
    {
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow().AddDays(-6)) });

        AssertKept(await ValidateAsync(SignedInAs(Admin, ago: TimeSpan.FromDays(6))));
    }

    // Recorded is the last use to a minute, so the session has to go unused for a minute more
    // before it is certain that nobody used it for 15 minutes.
    [Theory]
    [InlineData(15 * 60 + 59, false)]
    [InlineData(15 * 60 + 60, true)]
    public async Task ASessionNotUsedForTheIdleTimeout_IsEnded_AndNotBefore(int secondsSinceLastSeen, bool ended)
    {
        _settings.SetupGet(s => s.IdleTimeoutMinutes).Returns(15);
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow().AddSeconds(-secondsSinceLastSeen)) });

        var context = await ValidateAsync(SignedInAs(Admin, ago: TimeSpan.FromHours(1)));

        if (ended)
        {
            AssertEnded(context);
            AssertRevoked("inactive");
        }
        else
        {
            AssertKept(context);
            AssertNothingRevoked();
        }
        _sessions.Verify(s => s.TouchAsync(SessionId, It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>()), ended ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task ASessionThatStaysSignedIn_HasNoIdleTimeout()
    {
        _settings.SetupGet(s => s.IdleTimeoutMinutes).Returns(15);
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow().AddDays(-2)) });

        AssertKept(await ValidateAsync(SignedInAs(Admin, staySignedIn: true, ago: TimeSpan.FromDays(3))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionInUse_IsNotEndedForInactivity_WhenItsUseCannotBeRecorded(bool theWriteFails)
    {
        _settings.SetupGet(s => s.IdleTimeoutMinutes).Returns(15);
        _sessions.Setup(s => s.TouchAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>()))
            .Returns(theWriteFails ? Task.FromException(new DatabaseException("down", new Exception())) : new TaskCompletionSource().Task);
        // The database goes on saying this, however often the session is used.
        Stored(Admin with { Session = new StoredSession(_time.GetUtcNow()) });
        var claims = SignedInAs(Admin);

        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(14));
            AssertKept(await ValidateAsync(claims));
        }

        _time.Advance(TimeSpan.FromMinutes(15));
        AssertEnded(await ValidateAsync(claims));
        AssertRevoked("inactive");
    }

    [Theory]
    // Whether it is required, whether the account is in the admin group and has it on: only one of these loses the role.
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    public async Task AnAdministratorWithoutTwoFactorAuthentication_HasNoRights_WhileItIsRequired(bool required, bool admin, bool on, bool hasRole)
    {
        var state = Admin with { IsAdmin = admin, TwoFactorId = on ? Guid.NewGuid() : null };
        Current(state);
        _settings.SetupGet(s => s.TwoFactorRequiredForAdmins).Returns(required);

        // The cookie says that the account is in the admin group, whatever else is true.
        var context = await ValidateAsync([.. SignedInAs(state), new Claim(ClaimTypes.Role, "Admin"), new Claim("username", "alice")]);

        AssertKept(context);
        Assert.Equal(hasRole, context.Principal!.IsInRole("Admin"));
        Assert.Equal(!hasRole, context.Principal.HasClaim(AdministratorRights.WithheldClaimType, "true"));
        // Everything else stays, and so does the cookie, or the rights would not come back.
        Assert.True(context.Principal.Identity!.IsAuthenticated);
        Assert.Equal("alice", context.Principal.FindFirst("username")?.Value);
        Assert.Equal(SessionId.ToString(), context.Principal.FindFirst(SessionPolicy.IdClaimType)?.Value);
        Assert.False(context.ShouldRenew);
    }

    [Fact]
    public async Task SomebodyWhoIsNoAdministrator_IsNotToldThatRightsAreWithheld()
    {
        var user = Admin with { IsAdmin = false };
        Current(user);
        _settings.SetupGet(s => s.TwoFactorRequiredForAdmins).Returns(true);

        var context = await ValidateAsync(SignedInAs(user));

        AssertKept(context);
        Assert.False(context.Principal!.HasClaim(c => c.Type == AdministratorRights.WithheldClaimType));
    }

    [Fact]
    public async Task ASessionFromBeforeTwoFactorAuthenticationWasTurnedOnOrOff_IsEnded()
    {
        Current(Admin with { TwoFactorId = Guid.NewGuid() });

        AssertEnded(await ValidateAsync(SignedInAs(Admin)));
        AssertRevoked("account changed");
    }

    [Theory]
    [InlineData("/api/me", StatusCodes.Status401Unauthorized)]
    [InlineData("/API/me", StatusCodes.Status401Unauthorized)]
    [InlineData("/html/index.html", StatusCodes.Status302Found)]
    [InlineData("/apiary", StatusCodes.Status302Found)]
    public async Task SomeoneNotSignedIn_IsSentToTheLoginPage_ButAScriptGets401(string path, int expected)
    {
        var context = Refused(path);

        await Events().RedirectToLogin(context);

        AssertAnswer(context, expected);
    }

    [Theory]
    [InlineData("/api/admin/users", StatusCodes.Status403Forbidden)]
    [InlineData("/html/index.html", StatusCodes.Status302Found)]
    public async Task SomeoneWithoutTheRight_IsRedirected_ButAScriptGets403(string path, int expected)
    {
        var context = Refused(path);

        await Events().RedirectToAccessDenied(context);

        AssertAnswer(context, expected);
    }

    private static RedirectContext<CookieAuthenticationOptions> Refused(string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        return new RedirectContext<CookieAuthenticationOptions>(http, scheme, new CookieAuthenticationOptions(), new AuthenticationProperties(), "/elsewhere");
    }

    private static void AssertAnswer(RedirectContext<CookieAuthenticationOptions> context, int expected)
    {
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(expected == StatusCodes.Status302Found ? "/elsewhere" : string.Empty, context.Response.Headers.Location.ToString());
    }
}
