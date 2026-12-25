using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// The rules behind <see cref="SentMeansAcceptedTests"/>, on a bus the test
/// drives: which verdict a send is told, and what ends its wait.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class SessionVerdictTests
{
    /// <summary>Well under every limit a wait here has.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromMilliseconds(500);

    /// <summary>A bus that is up as soon as it is asked, with a verdict the test settles.</summary>
    private sealed class Driven : IHiveMindBus, IHiveMindRuntimeStatus, IHiveMindQueryBus, ISessionBus
    {
        internal SessionVerdict Verdict = Refusing("first");
        internal readonly List<string> Written = new List<string>();

        /// <summary>Runs in place of the write.</summary>
        internal Func<Task>? OnWrite;

        /// <summary>Runs while the link is taken down.</summary>
        internal Func<Task> OnDisconnect = () => Task.CompletedTask;

        public bool Connected { get; private set; }
        public bool HandshakeComplete => Connected;
        public SessionVerdict? Session => Verdict;
        public (bool Connected, bool HandshakeComplete, bool Confirmed) LinkState =>
            (Connected, Connected, Connected && Verdict.Outcome == SessionOutcome.Accepted);

        public Task ConnectAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Connected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            Connected = false;
            return OnDisconnect();
        }

        public (SessionVerdict? Session, Task Written) Send(HiveMessage message, CancellationToken cancellationToken)
        {
            Written.Add(message.MsgType);
            return (Verdict, OnWrite?.Invoke() ?? Task.CompletedTask);
        }

        public Task EmitBusAsync(string type, JsonObject data, JsonObject context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask; // a question: it never comes back

        public Task SendQueryFrameAsync(HiveMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
        public Guid AddBusHandler(Action<JsonObject> handler) => Guid.NewGuid();
        public void RemoveBusHandler(Guid id) { }
        public Guid AddQueryHandler(Action<HiveMessage> handler) => Guid.NewGuid();
        public void RemoveQueryHandler(Guid id) { }
    }

    private static SessionVerdict Refusing(string folder) =>
        new SessionVerdict(() => new ThalovantClientKeyRejectedException("refused", folder, null));

    private static (Driven Bus, ThalovantClient Client) Build()
    {
        var bus = new Driven();
        return (bus, new ThalovantClient(HubPeer.Identity(), bus));
    }

    private static async Task<string?> RefusalFolderAsync(Task send) =>
        (await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => send)).KeyFolder;

    [Fact]
    public async Task AWriteThatFailsWaitsForTheCloseThatExplainsIt()
    {
        var (bus, client) = Build();
        bus.OnWrite = () =>
        {
            _ = Task.Delay(50).ContinueWith(_ => bus.Verdict.End(refused: true), TaskScheduler.Default);
            return Task.FromException(new WebSocketException("reset"));
        };
        Assert.Equal("first", await RefusalFolderAsync(client.EmitAsync("test.event")));
        Assert.Single(bus.Written);
    }

    [Fact]
    public async Task AWriteThatFailsOnALinkThatDroppedIsAConnectionError()
    {
        var (bus, client) = Build();
        var cause = new WebSocketException("reset");
        bus.OnWrite = () => { bus.Verdict.End(refused: false); return Task.FromException(cause); };
        var error = await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));
        Assert.Same(cause, error.InnerException);

        // A redial that replaced the connection is not the caller cancelling.
        bus.Verdict = Refusing("second");
        bus.OnWrite = () => { bus.Verdict.Abandon(); return Task.FromException(new ThalovantNotSentCanceledException("Noise connection was replaced.")); };
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));

        // One that already is a connection error keeps its own words.
        var own = new ThalovantNotSentException("HiveMind WSS is not connected.");
        bus.OnWrite = () => Task.FromException(own);
        Assert.Same(own, await Assert.ThrowsAsync<ThalovantNotSentException>(() => client.EmitAsync("test.event")));
    }

    [Fact]
    public async Task ARefusalAfterKKStillExplainsAWriteThatFailed()
    {
        var (bus, client) = Build();
        bus.Verdict.Accept();
        bus.Verdict.End(refused: true);
        bus.OnWrite = () => Task.FromException(new ThalovantNotSentException("Noise handshake is incomplete."));
        Assert.Equal("first", await RefusalFolderAsync(client.EmitAsync("test.event")));
    }

    [Fact]
    public async Task ARefusalReadBeforeTheCallerClosesIsStillThrown()
    {
        var (bus, client) = Build();
        bus.OnWrite = async () => { bus.Verdict.End(refused: true); await client.CloseAsync(); };
        Assert.Equal("first", await RefusalFolderAsync(client.EmitAsync("test.event")));
    }

    [Fact]
    public async Task ADropReadBeforeTheCallerClosesIsStillThrown()
    {
        var (bus, client) = Build();
        bus.OnWrite = async () => { bus.Verdict.End(refused: false); await client.CloseAsync(); };
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));
    }

    [Fact]
    public async Task TheCallersCloseEndsTheWaitBeforeASlowTeardownIsDone()
    {
        var (bus, client) = Build();
        var teardown = new TaskCompletionSource();
        bus.OnDisconnect = () => teardown.Task;
        var sending = client.EmitAsync("test.event");
        var closing = client.CloseAsync();
        await sending.WaitAsync(Prompt);
        Assert.False(closing.IsCompleted);
        teardown.SetResult();
        await closing;
    }

    [Fact]
    public async Task ACloseDuringTheWriteEndsTheSendAtOnce()
    {
        var (bus, client) = Build();
        bus.OnWrite = () => client.CloseAsync(); // nobody waits yet, and the bus says nothing
        await client.EmitAsync("test.event").WaitAsync(Prompt);
    }

    [Fact]
    public async Task ARefusalAlreadyReadWinsOverCancellation()
    {
        var (bus, client) = Build();
        using var cancelling = new CancellationTokenSource();
        bus.OnWrite = () => { bus.Verdict.End(refused: true); cancelling.Cancel(); return Task.CompletedTask; };
        Assert.Equal("first", await RefusalFolderAsync(client.EmitAsync("test.event", cancellationToken: cancelling.Token)));
    }

    [Fact]
    public async Task CancellingDuringTheWriteEndsTheSendAtOnce()
    {
        var (bus, client) = Build();
        using var cancelling = new CancellationTokenSource();
        bus.OnWrite = () => { cancelling.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.EmitAsync("test.event", cancellationToken: cancelling.Token).WaitAsync(Prompt));
    }

    [Fact]
    public async Task EachSendGetsTheVerdictOfItsOwnSession()
    {
        var (bus, client) = Build();
        var first = bus.Verdict;
        var sending = client.EmitAsync("test.event");
        bus.Verdict = Refusing("second");
        var later = client.EmitAsync("test.event");
        bus.Verdict.End(refused: true);
        Assert.Equal("second", await RefusalFolderAsync(later));
        Assert.False(sending.IsCompleted, "a later session's refusal is not this send's");
        first.End(refused: true);
        Assert.Equal("first", await RefusalFolderAsync(sending));
    }

    [Fact]
    public async Task RunningOutOfTimeIsNotAcceptance()
    {
        var (bus, client) = Build();
        client.VerdictWaitLimit = TimeSpan.FromMilliseconds(100);
        var error = await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));
        Assert.Contains("did not confirm the session in time", error.Message, StringComparison.Ordinal);
        Assert.Single(bus.Written);

        var health = await client.HealthcheckAsync();
        Assert.True(health.Connected && health.HandshakeComplete);
        Assert.False(health.Confirmed);
        Assert.False(health.Ok);
        Assert.Equal("The hub has not confirmed this session.", health.Connection.LastError);
    }

    [Fact]
    public async Task ASessionDroppingItsClientIsNotTheCallerHangingUp()
    {
        var bus = new Driven();
        bus.OnDisconnect = () => { bus.Verdict.Abandon(); return Task.CompletedTask; };
        // Connected, so the reply goes out beside the question and not ahead of it in the queue.
        await using var session = new HubSession(async token =>
        {
            var client = new ThalovantClient(HubPeer.Identity(), bus);
            await client.ConnectAsync(cancellationToken: token);
            return client;
        }, warm: false);
        await session.ConnectAsync();
        var request = new ThalovantEvent("skill.asks", new JsonObject(), new JsonObject());
        var replying = session.ReplyAsync(request, "test.answer");
        // Another call on the same session fails, and the session drops the client over it.
        await Assert.ThrowsAsync<ThalovantTimeoutException>(() => session.AskAsync("bonjour", TimeSpan.FromMilliseconds(100)));
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => replying.WaitAsync(Prompt));
    }

    [Fact]
    public async Task AVerdictSettlesOnceAndEveryCallerGetsItsOwnError()
    {
        var accepted = Refusing("first");
        accepted.Accept();
        accepted.End(refused: false);
        Assert.Equal(SessionOutcome.Accepted, await accepted.Settled);
        Assert.Null(accepted.Refusal());

        var refused = Refusing("first");
        refused.End(refused: true);
        refused.Accept();
        refused.Abandon();
        Assert.Equal(SessionOutcome.Refused, refused.Outcome);
        Assert.NotSame(refused.Refusal(), refused.Refusal());
    }

    // -- The transport's side ------------------------------------------------

    /// <summary>A socket that knows of the hub's close before its reader is told: what a slow handover looks like.</summary>
    private sealed class SlowHandover : WebSocket
    {
        private readonly HubPeer _peer;
        private readonly TimeSpan _delay;

        internal SlowHandover(HubPeer peer, TimeSpan delay)
        {
            _peer = peer;
            _delay = delay;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var result = await _peer.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) await Task.Delay(_delay, CancellationToken.None);
            return result;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            _peer.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        public override void Abort() => _peer.Abort();
        public override void Dispose() => _peer.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => _peer.CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => _peer.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        public override WebSocketCloseStatus? CloseStatus => _peer.CloseStatus;
        public override string? CloseStatusDescription => _peer.CloseStatusDescription;
        public override WebSocketState State => _peer.State;
        public override string? SubProtocol => _peer.SubProtocol;
    }

    private static async Task<(HiveMindWssTransport Transport, ThalovantClient Client)> DialAsync(Func<WebSocket> socket)
    {
        var transport = new HiveMindWssTransport(HubPeer.Identity(), new HubPeer.Store(), socket);
        var client = new ThalovantClient(HubPeer.Identity(), transport);
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        return (transport, client);
    }

    [Fact]
    public async Task ACloseHandedOverAfterTheWindowIsNotTakenForAnOpenLink()
    {
        var peer = new HubPeer();
        var (transport, client) = await DialAsync(() => new SlowHandover(peer, TimeSpan.FromMilliseconds(HiveMindWssTransport.RefusalSettleMs + 300)));
        using (client)
        {
            var sending = client.EmitAsync("test.event");
            await peer.NextAsync(TimeSpan.FromSeconds(5));
            peer.Close(WebSocketCloseStatus.PolicyViolation);
            await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => sending);
            Assert.True(transport.ClosedRefused);
            Assert.True(transport.ClosedKeyRejected);
        }
    }

    [Fact]
    public async Task TheCallerDisconnectingDoesNotHideACloseTheSocketAlreadyHolds()
    {
        var peer = new HubPeer();
        var (transport, client) = await DialAsync(() => new SlowHandover(peer, TimeSpan.FromMilliseconds(200)));
        using (client)
        {
            var sending = client.EmitAsync("test.event");
            await peer.NextAsync(TimeSpan.FromSeconds(5));
            peer.Close(null);
            while (peer.State != WebSocketState.CloseReceived) await Task.Delay(5);
            await transport.DisconnectAsync();
            await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => sending);
        }
    }

    [Fact]
    public async Task AWriteTheSocketFailsLeavesTheReaderTimeForTheClose()
    {
        var peer = new HubPeer();
        var (transport, client) = await DialAsync(() => peer);
        using (client)
        {
            peer.HoldNextFrame = () =>
            {
                _ = Task.Delay(100).ContinueWith(_ => peer.Close(WebSocketCloseStatus.PolicyViolation), TaskScheduler.Default);
                throw new WebSocketException("reset");
            };
            await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => client.EmitAsync("test.event"));
            Assert.True(transport.ClosedKeyRejected);
        }
    }

    [Fact]
    public async Task AWriteTheSocketFailsWithNoCloseIsAConnectionErrorSoonAfter()
    {
        var peer = new HubPeer();
        var (transport, client) = await DialAsync(() => peer);
        using (client)
        {
            peer.HoldNextFrame = () => throw new WebSocketException("reset");
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"took {clock.ElapsedMilliseconds} ms");
            Assert.False(transport.Connected);
            Assert.False(transport.ClosedRefused);
        }
    }

    [Fact]
    public async Task ALinkRightAfterAnXXHandshakeIsNotConfirmedUntilTheHubSpeaks()
    {
        var peer = new HubPeer();
        var (transport, client) = await DialAsync(() => peer);
        using (client)
        {
            Assert.True(transport.Connected && transport.HandshakeComplete);
            Assert.False(transport.SessionConfirmed);
            var sending = client.EmitAsync("test.event");
            peer.SendBus("hub.ready", new JsonObject(), new JsonObject());
            await sending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(transport.SessionConfirmed);
            Assert.True((await client.HealthcheckAsync()).Confirmed);
        }
        Assert.False(transport.SessionConfirmed);
    }

    [Fact]
    public void AHealthSnapshotBuiltTheOldWayIsJudgedTheOldWay()
    {
        var info = new ThalovantConnectionInfo("ready");
        Assert.True(new ThalovantHealth(true, true, true, info).Ok);
        Assert.False(new ThalovantHealth(true, true, true, info, confirmed: false).Ok);
    }
}
