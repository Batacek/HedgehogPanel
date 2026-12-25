using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Daemon;

/// <summary>
/// Which addresses the panel really connects to, with real sockets and a resolver the test
/// controls. A listener on 127.0.0.2 stands for an address the settings deny: a connection to it
/// would show there.
/// </summary>
public sealed class DaemonAddressWireTests : IAsyncLifetime
{
    private const string Name = "daemon.test";
    private const string Token = "token-of-this-node";
    private const string Denied = "127.0.0.2";

    private readonly List<string> _lookups = [];
    private FakeDaemonServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeDaemonServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private NodeDaemonService Service(Func<int, IPAddress[]> answers, string allowed = "", string denied = Denied,
        int retryCount = 3, IReadOnlyList<X509Certificate2>? authorities = null) =>
        Service((_, _) => Task.FromResult(answers(_lookups.Count)), allowed, denied, retryCount, authorities);

    /// <summary>A service whose name lookups are counted and answered by the test.</summary>
    private NodeDaemonService Service(Func<string, CancellationToken, Task<IPAddress[]>> resolve, string allowed = "",
        string denied = Denied, int retryCount = 3, IReadOnlyList<X509Certificate2>? authorities = null, int timeoutSeconds = 7)
    {
        var config = new HedgehogConfig
        {
            Daemon = new DaemonConfig
            {
                UseTls = authorities != null,
                RequestTimeoutSeconds = timeoutSeconds,
                RetryCount = retryCount,
                RetryDelayMilliseconds = 10,
                AllowedNetworks = allowed,
                DeniedNetworks = denied
            }
        };
        var identity = new Mock<IPanelIdentityProvider>();
        identity.Setup(i => i.PanelUuid).Returns(Guid.NewGuid());
        var trusted = new Mock<IDaemonCertificateAuthorities>();
        trusted.Setup(a => a.CertificatesAsync()).ReturnsAsync(authorities ?? []);

        var factory = new DaemonGrpcClientFactory(new DaemonAddressPolicy(config.Daemon), (host, ct) =>
        {
            lock (_lookups) _lookups.Add(host);
            return resolve(host, ct);
        });
        return new NodeDaemonService(factory, identity.Object, config, trusted.Object);
    }

    private static Func<int, IPAddress[]> Always(params string[] addresses) => _ => addresses.Select(IPAddress.Parse).ToArray();

    private Node NodeAt(string address, int? port = null) =>
        new(Guid.NewGuid(), "node", address, port ?? _server.Port, status: NodeStatus.Online,
            daemonUuid: _server.Daemon.DaemonUuid, daemonVersion: "0.1.0", protocolVersion: "2.0.0", daemonToken: Token);

    private static async Task<DaemonException> Refusal(Func<Task> call)
    {
        var ex = await Assert.ThrowsAsync<DaemonException>(call);
        Assert.Equal(DaemonFailure.InvalidAddress, ex.Failure);
        return ex;
    }

    /// <summary>Listens on another address with the daemon's port, to notice connections that must not happen.</summary>
    private TcpListener Listen(string address)
    {
        var listener = new TcpListener(IPAddress.Parse(address), _server.Port);
        listener.Start();
        return listener;
    }

    // ---------- refused addresses ----------

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("0251.0376.0251.0376")]
    [InlineData("0xa9.0xfe.0xa9.0xfe")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public async Task ANodeStoredWithARefusedAddress_IsNotConnectedTo(string address)
    {
        var ex = await Refusal(() => Service(Always()).HandshakeAsync(NodeAt(address)));

        Assert.Contains("is not allowed", ex.Message);
        Assert.Contains("whatever the settings say", ex.Message);
        Assert.Empty(_lookups);
    }

    [Fact]
    public async Task EveryCall_IsRefused_OnTheFirstTry()
    {
        var service = Service(Always("169.254.169.254"));
        var calls = new Func<Task>[]
        {
            () => service.ProbeAsync(NodeAt(Name)),
            () => service.RegisterAsync(NodeAt(Name), "ABCD-EFGH"),
            () => service.HandshakeAsync(NodeAt(Name)),
            () => service.GetHealthAsync(NodeAt(Name))
        };

        foreach (var call in calls)
        {
            _lookups.Clear();
            var ex = await Refusal(call);

            Assert.Contains(Name, ex.Message);
            Assert.Contains("link-local", ex.Message);
            // Four attempts are configured; another one would have looked the name up again.
            Assert.Equal([Name], _lookups);
        }
    }

    [Fact]
    public async Task ARefusal_SaysWhichSettingDecides()
    {
        var denied = await Refusal(() => Service(Always(Denied)).HandshakeAsync(NodeAt(Name)));
        var notAllowed = await Refusal(() => Service(Always("127.0.0.1"), allowed: "10.0.0.0/8").HandshakeAsync(NodeAt(Name)));
        var literal = await Refusal(() => Service(Always(), allowed: "10.0.0.0/8").HandshakeAsync(NodeAt("127.0.0.1")));
        var several = await Refusal(() => Service(Always(Denied, "fe80::1", Denied)).HandshakeAsync(NodeAt(Name)));

        Assert.Contains("Daemon.DeniedNetworks", denied.Message);
        Assert.Contains("Daemon.AllowedNetworks", notAllowed.Message);
        Assert.Contains("127.0.0.1", literal.Message);
        Assert.Contains("Daemon.AllowedNetworks", literal.Message);
        Assert.Contains("Daemon.DeniedNetworks; link-local", several.Message);
        Assert.Empty(_server.Daemon.Calls);
    }

    [Fact]
    public async Task ANameWithSomeRefusedAddresses_IsConnectedToOnlyAtTheOthers()
    {
        using var denied = Listen(Denied);

        await Service(Always("169.254.169.254", Denied, "127.0.0.1", "::ffff:127.0.0.2")).HandshakeAsync(NodeAt(Name));

        Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));
        Assert.False(denied.Pending());
    }

    [Fact]
    public async Task ANameWhoseAnswerChanges_IsJudgedByTheAnswerThatIsUsed()
    {
        using var denied = Listen(Denied);
        // Right for the first lookup, somewhere else from the second one on.
        var service = Service(lookup => [IPAddress.Parse(lookup == 1 ? "127.0.0.1" : Denied)]);

        await service.HandshakeAsync(NodeAt(Name));

        // One lookup for the connection: the address that was judged is the one that was dialled.
        Assert.Equal([Name], _lookups);
        Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));

        await Refusal(() => service.HandshakeAsync(NodeAt(Name)));

        Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));
        Assert.False(denied.Pending());
    }

    // ---------- what connecting did before, it still does ----------

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0177.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task AnAllowedAddress_IsConnectedTo_HoweverItIsWritten(string address)
    {
        await Service(Always()).HandshakeAsync(NodeAt(address));

        Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));
        Assert.Empty(_lookups);
    }

    [Theory]
    [InlineData("127.0.0.3")] // nothing listens there
    [InlineData("::1")] // nothing listens there either, and the machine may have no IPv6
    public async Task AnAddressThatDoesNotAnswer_IsFollowedByTheNextOne(string first)
    {
        await Service(Always(first, "127.0.0.1"), retryCount: 0).HandshakeAsync(NodeAt(Name));

        Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));
    }

    [Fact]
    public async Task WhenNothingAnswers_TheDaemonIsUnreachable_AndTriedAgain()
    {
        var ex = await Assert.ThrowsAsync<DaemonException>(() =>
            Service(Always("127.0.0.3", "127.0.0.4"), retryCount: 2).HandshakeAsync(NodeAt(Name)));

        Assert.Equal(DaemonFailure.Unreachable, ex.Failure);
        Assert.Equal(3, _lookups.Count);
    }

    [Fact]
    public async Task ANameThatDoesNotResolve_IsUnreachable()
    {
        var unknown = await Assert.ThrowsAsync<DaemonException>(() =>
            Service((_, _) => throw new SocketException((int)SocketError.HostNotFound), retryCount: 0).HandshakeAsync(NodeAt(Name)));
        var empty = await Assert.ThrowsAsync<DaemonException>(() => Service(Always(), retryCount: 0).HandshakeAsync(NodeAt(Name)));

        Assert.Equal(DaemonFailure.Unreachable, unknown.Failure);
        Assert.Equal(DaemonFailure.Unreachable, empty.Failure);
    }

    [Fact]
    public async Task ALookupThatHangs_EndsAtTheDeadline_OrWhenTheCallIsCancelled()
    {
        static async Task<IPAddress[]> Hang(string host, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }

        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<DaemonException>(() =>
            Service(Hang, retryCount: 0, timeoutSeconds: 1).HandshakeAsync(NodeAt(Name)));
        Assert.Equal(DaemonFailure.Timeout, ex.Failure);

        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(Hang).HandshakeAsync(NodeAt(Name), source.Token));
        Assert.InRange(watch.Elapsed.TotalSeconds, 1, 6);
    }

    [Fact]
    public async Task ACertificateIsStillCheckedAgainstTheNodesName_NotTheAddressItResolvesTo()
    {
        using var authority = TestCertificates.Authority();
        using var forTheName = TestCertificates.IssuedBy(authority, Name);
        using var forTheAddress = TestCertificates.IssuedBy(authority, "127.0.0.1");
        await using var right = await FakeDaemonServer.StartAsync(forTheName);
        await using var wrong = await FakeDaemonServer.StartAsync(forTheAddress);
        var service = Service(Always("127.0.0.1"), authorities: [authority]);

        Node Pinned(FakeDaemonServer server) => new(Guid.NewGuid(), "node", Name, server.Port, status: NodeStatus.Online,
            daemonUuid: server.Daemon.DaemonUuid, daemonToken: Token, daemonKeyPin: "a-key-replaced-since");

        var handshake = await service.HandshakeAsync(Pinned(right));
        var refused = await Assert.ThrowsAsync<DaemonException>(() => service.HandshakeAsync(Pinned(wrong)));

        Assert.Equal(DaemonKeyTrust.Authority, handshake.KeyTrust);
        Assert.Equal(DaemonFailure.KeyMismatch, refused.Failure);
        Assert.Empty(wrong.Daemon.Calls);
    }

    // ---------- ways around the check ----------

    [Fact]
    public async Task AProxyFromTheEnvironment_IsNotUsed()
    {
        // HTTP_PROXY and its relatives end up in HttpClient.DefaultProxy, read once per process. The
        // proxy set here is for this test's name only, since other tests run at the same time.
        const string proxied = "proxied.daemon.test";
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new ProxyFor(proxied, new Uri($"http://{proxy.LocalEndpoint}"));
        try
        {
            // The proxy is in effect: a client with default settings goes to it.
            var ordinary = new HttpClient();
            var request = ordinary.GetAsync($"http://{proxied}:{_server.Port}/");
            using (await proxy.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                ordinary.Dispose();
                await Assert.ThrowsAnyAsync<Exception>(() => request);
            }

            await Service(Always("127.0.0.1")).HandshakeAsync(NodeAt(proxied));
            await Refusal(() => Service(Always("169.254.169.254")).HandshakeAsync(NodeAt(proxied)));

            Assert.Equal(1, _server.Daemon.CallsTo("Handshake"));
            Assert.False(proxy.Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        await using var redirecting = builder.Build();
        var target = _server.Port;
        redirecting.Run(context =>
        {
            context.Response.Redirect($"http://127.0.0.1:{target}{context.Request.Path}", permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        });
        await redirecting.StartAsync();
        var port = new Uri(redirecting.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

        await Assert.ThrowsAsync<DaemonException>(() => Service(Always(), retryCount: 0).HandshakeAsync(NodeAt("127.0.0.1", port)));

        Assert.Empty(_server.Daemon.Calls);
    }

    private sealed class ProxyFor(string host, Uri proxy) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => proxy;
        public bool IsBypassed(Uri destination) => destination.Host != host;
    }
}
