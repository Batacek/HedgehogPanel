using System;
using System.IO;
using System.Net;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>
/// The request limit against a web root of its own: which requests count as static files, and
/// that the two allowances are kept apart.
/// </summary>
public sealed class RequestRateLimitsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hh-ratelimit-" + Guid.NewGuid().ToString("N"));
    private readonly PhysicalFileProvider _webRoot;

    public RequestRateLimitsTests()
    {
        var root = Path.Combine(_dir, "wwwroot");
        Directory.CreateDirectory(Path.Combine(root, "js"));
        File.WriteAllText(Path.Combine(root, "js", "app.js"), "// app");
        File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_dir, "outside.txt"), "not served");
        _webRoot = new PhysicalFileProvider(root);
    }

    public void Dispose()
    {
        _webRoot.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static HttpContext Request(string path, string method = "GET", string address = "10.0.0.1")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        return context;
    }

    private bool IsStatic(string path, string method = "GET") =>
        RequestRateLimits.IsStaticFile(Request(path, method).Request, _webRoot);

    // ---------- what counts as a static file ----------

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void AFileInTheWebRoot_IsStatic(string method)
    {
        Assert.True(IsStatic("/html/js/app.js", method));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public void WritingToAStaticPath_IsNotStatic(string method)
    {
        Assert.False(IsStatic("/html/js/app.js", method));
    }

    [Theory]
    [InlineData("/html/js/missing.js")]
    [InlineData("/html/js")]
    [InlineData("/html/")]
    [InlineData("/html")]
    public void APathThatNamesNoFile_IsNotStatic(string path)
    {
        Assert.False(IsStatic(path));
    }

    [Theory]
    [InlineData("/html/../outside.txt")]
    [InlineData("/html/js/../../outside.txt")]
    public void APathLeavingTheWebRoot_IsNotStatic(string path)
    {
        Assert.False(IsStatic(path));
    }

    [Fact]
    public void AHiddenFile_IsNotStatic()
    {
        Assert.False(IsStatic("/html/.env"));
    }

    [Theory]
    [InlineData("/js/app.js")]
    [InlineData("/htmlx/js/app.js")]
    [InlineData("/api/html/js/app.js")]
    public void AFileOutsideTheStaticPath_IsNotStatic(string path)
    {
        Assert.False(IsStatic(path));
    }

    // ---------- the two allowances ----------

    private System.Threading.RateLimiting.PartitionedRateLimiter<HttpContext> Limiter(
        int general = 2, int statics = 5, bool enabled = true) =>
        RequestRateLimits.Create(new RateLimitConfig
        {
            Enabled = enabled,
            RequestsPerMinute = general,
            StaticFilesPerMinute = statics
        }, _webRoot);

    private static bool Acquire(System.Threading.RateLimiting.PartitionedRateLimiter<HttpContext> limiter, HttpContext context)
    {
        using var lease = limiter.AttemptAcquire(context);
        return lease.IsAcquired;
    }

    [Fact]
    public void StaticFiles_HaveTheirOwnAllowance_AndDoNotUseUpTheGeneralOne()
    {
        using var limiter = Limiter(general: 2, statics: 5);

        for (var i = 0; i < 5; i++) Assert.True(Acquire(limiter, Request("/html/js/app.js")));
        Assert.False(Acquire(limiter, Request("/html/js/app.js")));

        Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.False(Acquire(limiter, Request("/api/me")));
    }

    [Fact]
    public void GeneralRequests_DoNotUseUpTheStaticAllowance()
    {
        using var limiter = Limiter(general: 2, statics: 5);

        Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.False(Acquire(limiter, Request("/api/me")));

        Assert.True(Acquire(limiter, Request("/html/js/app.js")));
    }

    [Fact]
    public void ProbingForFiles_CountsAgainstTheGeneralLimit()
    {
        using var limiter = Limiter(general: 2, statics: 100);

        Assert.True(Acquire(limiter, Request("/html/js/missing-1.js")));
        Assert.True(Acquire(limiter, Request("/html/js/missing-2.js")));
        Assert.False(Acquire(limiter, Request("/html/js/missing-3.js")));
        Assert.False(Acquire(limiter, Request("/html/../outside.txt")));
    }

    [Fact]
    public void EachAddress_HasItsOwnAllowance()
    {
        using var limiter = Limiter(general: 1, statics: 1);

        Assert.True(Acquire(limiter, Request("/api/me", address: "10.0.0.1")));
        Assert.False(Acquire(limiter, Request("/api/me", address: "10.0.0.1")));
        Assert.True(Acquire(limiter, Request("/api/me", address: "10.0.0.2")));
    }

    [Fact]
    public void SwitchedOff_TheLimitIsHighButNotGone()
    {
        using var limiter = Limiter(general: 1, statics: 1, enabled: false);

        for (var i = 0; i < 100; i++) Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.Equal(10_000, RequestRateLimits.DisabledPerMinute);
    }

    [Fact]
    public void ALimitBelowOne_StillLetsOneRequestThrough()
    {
        using var limiter = Limiter(general: 0, statics: 0);

        Assert.True(Acquire(limiter, Request("/api/me")));
        Assert.False(Acquire(limiter, Request("/api/me")));
    }
}
