using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Who may call which endpoint. Endpoints open to anyone, and those any signed-in user may call,
/// are listed here by hand; everything else has to ask for more than being signed in. A new
/// endpoint that forgets to is caught here instead of being found by whoever calls it.
/// </summary>
[Collection("IntegrationTests")]
public class EndpointAccessTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private static readonly string[] OpenToAnyone =
    [
        "GET /",
        "GET /api/login/options",
        "GET /api/setup/status",
        "GET /dev/status/{code:int}", // mapped in Development only, which the test host runs in
        "GET /error",
        "GET /fonts/{filename}",
        "GET /html/login.html",
        "GET /html/setup.html",
        "POST /api/login",
        "POST /api/login/two-factor", // the second step, which needs the cookie of the first
        "POST /api/setup/complete",
        "POST /api/setup/start"
    ];

    private static readonly string[] OpenToAnySignedInUser =
    [
        "DELETE /api/local-ids/servers/{id}",
        "DELETE /api/local-ids/services/{id}",
        "GET /api/account/two-factor", // one's own: whether it is on and how many recovery codes are left
        "GET /api/local-ids/resolve",
        "GET /api/me",
        "GET /api/nodes",
        "GET /api/servers",
        "POST /api/account/password", // one's own, and only with the current one
        "POST /api/account/two-factor/disable", // one's own, and only with the current password and a code
        "POST /api/account/two-factor/enable", // one's own, and only with what setup gave this session
        "POST /api/account/two-factor/recovery-codes", // one's own, and only with the current password and a code
        "POST /api/account/two-factor/setup", // one's own, and only with the current password
        "POST /api/logout",
        "PUT /api/local-ids/servers/{id}",
        "PUT /api/local-ids/services/{id}"
    ];

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static readonly ClaimsPrincipal SignedInWithoutRoles =
        new(new ClaimsIdentity([new Claim("guid", Guid.NewGuid().ToString())], "Test"));

    private static readonly ClaimsPrincipal Administrator =
        new(new ClaimsIdentity([new Claim("guid", Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "Admin")], "Test"));

    private readonly IServiceProvider _services;

    public EndpointAccessTests(HedgehogWebApplicationFactory factory)
    {
        _services = factory.Services;
    }

    [Fact]
    public async Task OnlyTheListedEndpoints_AreOpenToAnyone()
    {
        AssertSame(OpenToAnyone, nameof(OpenToAnyone), await CallableByAsync(Anonymous), "without signing in");
    }

    [Fact]
    public async Task OnlyTheListedEndpoints_AreOpenToAnySignedInUser()
    {
        var callable = (await CallableByAsync(SignedInWithoutRoles)).Except(await CallableByAsync(Anonymous));

        AssertSame(OpenToAnySignedInUser, nameof(OpenToAnySignedInUser), callable, "by any signed-in user");
    }

    [Fact]
    public async Task AnAdministrator_MayCallEveryEndpoint()
    {
        // Every endpoint is seen and judged: one closed even to administrators would mean the
        // lists above are compared with something other than what the application does.
        Assert.Equal(Endpoints().Select(Describe).Order(StringComparer.Ordinal), await CallableByAsync(Administrator));
    }

    private static void AssertSame(string[] listed, string listName, IEnumerable<string> callable, string how)
    {
        var actual = callable.ToList();
        var added = actual.Except(listed).ToList();
        var gone = listed.Except(actual).ToList();

        Assert.True(added.Count == 0,
            $"These endpoints can be called {how}, but are not listed in {listName}: {string.Join(", ", added)}. " +
            "If only administrators should call them, add .RequireAuthorization(policy => policy.RequireRole(\"Admin\")). " +
            "If they are meant to be open, check that they give a caller nothing that is not theirs, then add them to the list.");
        Assert.True(gone.Count == 0,
            $"These endpoints are listed in {listName}, but no longer exist or cannot be called {how}: {string.Join(", ", gone)}. " +
            "If that is intended, remove them from the list.");
    }

    /// <summary>The endpoints <paramref name="user"/> may call, decided the way the authorization middleware does.</summary>
    private async Task<List<string>> CallableByAsync(ClaimsPrincipal user)
    {
        var callable = new List<string>();
        foreach (var endpoint in Endpoints())
        {
            if (await MayCallAsync(user, endpoint)) callable.Add(Describe(endpoint));
        }

        return callable.Order(StringComparer.Ordinal).ToList();
    }

    private async Task<bool> MayCallAsync(ClaimsPrincipal user, Endpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null) return true;

        // Combines what the endpoint and its groups ask for, or takes the fallback policy when they ask for nothing.
        var policy = await AuthorizationPolicy.CombineAsync(
            _services.GetRequiredService<IAuthorizationPolicyProvider>(),
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
            endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
        if (policy == null) return true;

        var result = await _services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, null, policy);
        return result.Succeeded;
    }

    private IReadOnlyList<Endpoint> Endpoints() => _services.GetRequiredService<EndpointDataSource>().Endpoints;

    private static string Describe(Endpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var route = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? endpoint.DisplayName;
        return $"{(methods is { Count: > 0 } ? string.Join("|", methods) : "ANY")} {route}";
    }
}
