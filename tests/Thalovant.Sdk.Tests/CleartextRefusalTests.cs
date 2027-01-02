using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// The access key travels in the hub address's query, so a plain <c>ws://</c>
/// link is dialled only to this computer (<c>localhost</c>, 127.0.0.0/8,
/// <c>::1</c>) unless the caller sets <c>AllowCleartext</c>. The refusal comes
/// before any socket is made, names the host and nothing else of the address,
/// and is not retried. <c>wss://</c> is as it was. An allowed link to this
/// computer takes no proxy, which would read the key. No test here leaves this
/// computer: every hub is in memory or on a loopback port, and so is the proxy.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class CleartextRefusalTests
{
    private const string Refusal =
        "Refusing ws:// to hub.example.test: the access key would travel unencrypted. "
        + "Use wss://, or set AllowCleartext = true if you trust this network.";

    /// <summary>The identity <see cref="HubPeer"/> admits, with another hub address.</summary>
    private static ThalovantIdentity Identity(string master) => ThalovantIdentity.FromJson(
        $$"""{"access_key":"test-access","password":"test-password","site_id":"test-site","default_master":"{{master}}"}""");

    [Theory]
    [InlineData("ws://hub.example.test")]
    [InlineData("ws://hub.example.test:8181/ws")]
    [InlineData("WS://hub.example.test")]
    [InlineData("ws://192.168.1.20:8181")]
    [InlineData("ws://10.0.0.5/ws")]
    [InlineData("ws://128.0.0.1")]
    [InlineData("ws://126.255.255.255")]
    [InlineData("ws://0.0.0.0:8181")]
    [InlineData("ws://[2001:db8::1]:8181")]
    [InlineData("ws://[::2]")]
    [InlineData("ws://localhost.example.test")]
    [InlineData("ws://127.0.0.1.example.test")]
    public void PlainWsToAnotherMachineIsRefused(string endpoint)
    {
        Assert.Throws<ThalovantCleartextRefusedException>(() => HiveWire.AuthorizedEndpoint(endpoint, "KEY"));
        Assert.Throws<ThalovantCleartextRefusedException>(() => HiveWire.AuthorizedEndpoint(endpoint, "KEY", allowCleartext: false));
    }

    [Theory]
    [InlineData("ws://localhost")]
    [InlineData("ws://localhost:8181/ws")]
    [InlineData("ws://LOCALHOST:8181")]
    [InlineData("ws://127.0.0.1:5678")]
    [InlineData("ws://127.8.9.10")]
    [InlineData("ws://127.255.255.254:1")]
    [InlineData("ws://[::1]:8181")]
    [InlineData("ws://[0:0:0:0:0:0:0:1]")]
    public void PlainWsToThisComputerIsDialledWithoutAsking(string endpoint)
    {
        var url = HiveWire.AuthorizedEndpoint(endpoint, "KEY");
        Assert.Equal("ws", url.Scheme);
        Assert.Contains("authorization=KEY", url.Query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LocalHost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.200.0.9", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("", false)]
    [InlineData("localhost.", false)]
    [InlineData("app.localhost", false)]
    [InlineData("localhost.example.test", false)]
    [InlineData("128.0.0.1", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("::2", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("hub.example.test", false)]
    public void LoopbackIsLocalhostTheIPv4LoopbackBlockAndTheIPv6LoopbackAddress(string host, bool loopback)
    {
        Assert.Equal(loopback, HiveWire.IsLoopbackHost(host));
    }

    [Fact]
    public void TheRefusalNamesTheHostAndNothingElseOfTheAddress()
    {
        var refusal = Assert.Throws<ThalovantCleartextRefusedException>(() => HiveWire.AuthorizedEndpoint(
            "ws://zoe:hunter2@hub.example.test:8181/private/path?authorization=OLDKEY&room=kitchen", "NEWKEY"));
        Assert.Equal(Refusal, refusal.Message);
        Assert.Equal("hub.example.test", refusal.Host);
        // The message is the whole of what the error says: it carries no other data.
        foreach (var kept in new[] { "NEWKEY", "OLDKEY", "hunter2", "zoe", "kitchen", "private", "8181" })
        {
            Assert.DoesNotContain(kept, refusal.Message + refusal.Host, StringComparison.Ordinal);
        }
        Assert.Empty(refusal.Data);
        Assert.Null(refusal.InnerException);
        // Still a connection error: handlers written before this rule catch it.
        Assert.IsAssignableFrom<ThalovantConnectionException>(refusal);
    }

    [Fact]
    public void AllowCleartextLetsPlainWsThroughAndWssNeverNeedsIt()
    {
        var allowed = HiveWire.AuthorizedEndpoint("ws://hub.example.test:8181/ws", "KEY", allowCleartext: true);
        Assert.Equal("ws", allowed.Scheme);
        Assert.Equal("hub.example.test", allowed.Host);
        Assert.Contains("authorization=KEY", allowed.Query, StringComparison.Ordinal);

        foreach (var allowCleartext in new[] { false, true })
        {
            var secure = HiveWire.AuthorizedEndpoint("wss://hub.example.test/ws", "KEY", allowCleartext);
            Assert.Equal("wss", secure.Scheme);
            Assert.Contains("authorization=KEY", secure.Query, StringComparison.Ordinal);
            // The opt-in is about ws:// alone: any other scheme is refused as before.
            var other = Assert.Throws<ThalovantConnectionException>(
                () => HiveWire.AuthorizedEndpoint("https://hub.example.test", "KEY", allowCleartext));
            Assert.Equal("WSS endpoint must start with ws:// or wss://.", other.Message);
        }
    }

    [Fact]
    public void ATransportRefusesItsOwnPlainWsAddressUnlessAllowed()
    {
        using var transport = new HiveMindWssTransport(Identity("ws://hub.example.test"), new HubPeer.Store(), () => new HubPeer());
        Assert.False(transport.AllowCleartext);
        var refusal = Assert.Throws<ThalovantCleartextRefusedException>(() => transport.EndpointUri());
        Assert.Equal(Refusal, refusal.Message);
        Assert.Equal("hub.example.test", refusal.Host);

        transport.AllowCleartext = true;
        Assert.Equal("hub.example.test", transport.EndpointUri().Host);

        using var local = new HiveMindWssTransport(Identity("ws://127.0.0.1:5678"), new HubPeer.Store(), () => new HubPeer());
        Assert.Equal("127.0.0.1", local.EndpointUri().Host);
        using var secure = new HiveMindWssTransport(Identity("wss://hub.example.test"), new HubPeer.Store(), () => new HubPeer());
        Assert.Equal("wss", secure.EndpointUri().Scheme);
    }

    [Fact]
    public async Task ARefusedDialMakesNoSocket()
    {
        var sockets = 0;
        var identity = Identity("ws://hub.example.test");
        var transport = new HiveMindWssTransport(identity, new HubPeer.Store(), () => { Interlocked.Increment(ref sockets); return new HubPeer(); });
        using var client = new ThalovantClient(identity, transport, replySettle: TimeSpan.Zero);
        Assert.False(client.AllowCleartext);

        var refusal = await Assert.ThrowsAsync<ThalovantCleartextRefusedException>(() => client.ConnectAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(Refusal, refusal.Message);
        Assert.Equal(0, Volatile.Read(ref sockets));
        Assert.False(transport.Connected);
    }

    [Fact]
    public async Task TheDoctorNamesTheRefusal()
    {
        using var client = new ThalovantClient(Identity("ws://hub.example.test"), noiseStore: new HubPeer.Store());
        var report = await client.DoctorAsync(TimeSpan.FromSeconds(10));
        Assert.False(report.Ok);
        Assert.Equal(Refusal, Assert.Single(report.Checks, check => check.Name == "connect").Detail);
    }

    [Fact]
    public async Task AnAllowedDialGoesThroughTheWholeHandshake()
    {
        var identity = Identity("ws://hub.example.test");
        var peer = new HubPeer();
        var transport = new HiveMindWssTransport(identity, new HubPeer.Store(), () => peer);
        using var client = new ThalovantClient(identity, transport, replySettle: TimeSpan.Zero) { AllowCleartext = true };
        // The client's setting is the transport's.
        Assert.True(client.AllowCleartext);
        Assert.True(transport.AllowCleartext);

        await client.ConnectAsync(TimeSpan.FromSeconds(10));
        Assert.True(transport.Connected && transport.HandshakeComplete);
        await client.CloseAsync();
    }

    [Fact]
    public void TheClientSettingIsOffUntilSet()
    {
        using var client = new ThalovantClient(Identity("ws://hub.example.test"), noiseStore: new HubPeer.Store());
        Assert.False(client.AllowCleartext);
        Assert.False(client.Transport!.AllowCleartext);
        client.AllowCleartext = true;
        Assert.True(client.AllowCleartext);
        Assert.True(client.Transport!.AllowCleartext);
        client.AllowCleartext = false;
        Assert.False(client.Transport!.AllowCleartext);
    }

    [Fact]
    public async Task ASessionThrowsTheRefusalAtOnceAndDoesNotRetryIt()
    {
        await using var session = HubSession.ForIdentity(Identity("ws://hub.example.test"), noiseStore: new HubPeer.Store());
        await Assert.ThrowsAsync<ThalovantCleartextRefusedException>(() => session.ConnectAsync());
        Assert.False(session.Held);
        // A connection error is retried on the ladder for ever; this one is the
        // address, so RunAsync ends on the first attempt.
        var refusal = await Assert.ThrowsAsync<ThalovantCleartextRefusedException>(
            () => session.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(Refusal, refusal.Message);
    }

    [Fact]
    public async Task ASessionWithACallerFactoryDoesNotRetryTheRefusalEither()
    {
        var attempts = 0;
        var identity = Identity("ws://hub.example.test");
        await using var session = new HubSession(async cancellationToken =>
        {
            Interlocked.Increment(ref attempts);
            var transport = new HiveMindWssTransport(identity, new HubPeer.Store(), () => new HubPeer());
            var client = new ThalovantClient(identity, transport, replySettle: TimeSpan.Zero);
            try
            {
                await client.ConnectAsync(TimeSpan.FromSeconds(10), cancellationToken);
                return client;
            }
            catch
            {
                await client.CloseAsync();
                throw;
            }
        }, new HubSessionPolicy(retrySeconds: 0.05, retryCeilingSeconds: 0.2, probeSeconds: 0.05, probeDownSeconds: 0.05), warm: false);

        await Assert.ThrowsAsync<ThalovantCleartextRefusedException>(() => session.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Fact]
    public void ASessionHandsItsChoiceToEveryClientItMakes()
    {
        var identity = Identity("ws://hub.example.test");
        using var refusing = HubSession.ClientForIdentity(identity, false, new HubPeer.Store(), null);
        Assert.False(refusing.AllowCleartext);
        using var allowing = HubSession.ClientForIdentity(identity, true, new HubPeer.Store(), null);
        Assert.True(allowing.AllowCleartext);
    }

    [Fact]
    public void AQuestionDoesNotWaitForARefusedAddressToComeBack()
    {
        Assert.False(QuestionWait.WorthWaitingFor(new ThalovantCleartextRefusedException("hub.example.test")));
        Assert.True(QuestionWait.WorthWaitingFor(new ThalovantConnectionException("dropped")));
    }

    [Theory]
    [InlineData("ws://localhost:8181/ws", true)]
    [InlineData("WS://LOCALHOST", true)]
    [InlineData("ws://127.8.9.10:1", true)]
    [InlineData("ws://[::1]:8181", true)]
    [InlineData("wss://localhost:8181", false)]
    [InlineData("wss://127.0.0.1", false)]
    [InlineData("ws://hub.example.test", false)]
    [InlineData("ws://localhost.example.test", false)]
    [InlineData("ws://[::ffff:127.0.0.1]", false)]
    public void OnlyPlainWsToThisComputerGoesWithoutAProxy(string url, bool direct)
    {
        Assert.Equal(direct, HiveWire.IsCleartextLoopback(new Uri(url)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACleartextLinkToThisComputerAsksNoProxy(bool allowCleartext)
    {
        using var hub = new LoopbackHub();
        using var proxy = new RefusingProxy();
        using var transport = new HiveMindWssTransport(hub.Identity(), new HubPeer.Store(), () => Through(proxy)) { AllowCleartext = allowCleartext };
        await transport.ConnectAsync(TimeSpan.FromSeconds(15));
        Assert.True(transport.Connected && transport.HandshakeComplete);
        Assert.Equal(0, proxy.Asked);
        Assert.Empty(proxy.Requests);
    }

    [Fact]
    public async Task TheDefaultProxyIsTakenOffACleartextLinkToThisComputer()
    {
        using var hub = new LoopbackHub();
        ClientWebSocket? socket = null;
        using var transport = new HiveMindWssTransport(hub.Identity(), new HubPeer.Store(), () => socket = new ClientWebSocket());
        // A new socket stands for "the default proxy" with a proxy of its own, and none with null.
        using (var untouched = new ClientWebSocket()) Assert.NotNull(untouched.Options.Proxy);
        await transport.ConnectAsync(TimeSpan.FromSeconds(15));
        Assert.Null(socket!.Options.Proxy);
    }

    [Theory]
    [InlineData("wss://hub.example.test", false, "CONNECT hub.example.test:443 ")]
    [InlineData("wss://127.0.0.1:5678", false, "CONNECT 127.0.0.1:5678 ")]
    [InlineData("ws://hub.example.test:8181", true, "CONNECT hub.example.test:8181 ")]
    public async Task EveryOtherLinkKeepsItsProxy(string master, bool allowCleartext, string request)
    {
        using var proxy = new RefusingProxy();
        using var transport = new HiveMindWssTransport(Identity(master), new HubPeer.Store(), () => Through(proxy)) { AllowCleartext = allowCleartext };
        await Assert.ThrowsAnyAsync<ThalovantConnectionException>(() => transport.ConnectAsync(TimeSpan.FromSeconds(15)));
        Assert.True(proxy.Asked > 0);
        Assert.StartsWith(request, proxy.Requests.First(), StringComparison.Ordinal);
    }

    private static ClientWebSocket Through(IWebProxy proxy)
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = proxy;
        return socket;
    }

    /// <summary>A proxy on a loopback port that bypasses nothing, notes the first line of each request and refuses it.</summary>
    private sealed class RefusingProxy : IWebProxy, IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Uri _address;
        private int _asked;

        internal RefusingProxy()
        {
            _listener.Start();
            _address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _ = Task.Run(AcceptAsync);
        }

        internal int Asked => Volatile.Read(ref _asked);

        internal ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination)
        {
            Interlocked.Increment(ref _asked);
            return _address;
        }

        public bool IsBypassed(Uri host)
        {
            Interlocked.Increment(ref _asked);
            return false;
        }

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    Requests.Enqueue(await reader.ReadLineAsync() ?? "");
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                }
            }
            catch (Exception)
            {
                // The test is over.
            }
        }
    }
}
