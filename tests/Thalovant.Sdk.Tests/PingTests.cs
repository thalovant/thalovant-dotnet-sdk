#if NET9_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// A hub that is gone without a word is found out by a ping, and one that is
/// there keeps its link. Real sockets and a real handshake; the times are
/// shortened. .NET 9 and later: before that the runtime has no such ping.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class PingTests : IAsyncLifetime
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);

    /// <summary>The hub's first key derivation keeps it from reading, for over a second on a small machine.</summary>
    public async Task InitializeAsync()
    {
        using var hub = new LoopbackHub();
        Assert.Null(await hub.AttemptAsync(new HubPeer.Store()));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static HiveMindWssTransport Transport(int port, IHiveMindNoiseStore? store = null) => new HiveMindWssTransport(
        ThalovantIdentity.FromJson(
            $$"""{"access_key":"test-access","password":"test-password","site_id":"test-site","default_master":"ws://127.0.0.1:{{port}}"}"""),
        store ?? new HubPeer.Store(), () => new ClientWebSocket()) { PingAfter = Short, PingWait = Short };

    private static async Task Eventually(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "the condition never became true");
            await Task.Delay(5);
        }
    }

    [Fact]
    public void TheHubIsAskedAfterTwentySecondsAndHasTenToAnswer()
    {
        using var hub = new LoopbackHub();
        using var transport = new HiveMindWssTransport(hub.Identity());
        Assert.Equal(TimeSpan.FromSeconds(20), transport.PingAfter);
        Assert.Equal(TimeSpan.FromSeconds(10), transport.PingWait);
    }

    [Fact]
    public async Task AHubThatAnswersKeepsItsLinkAndOneThatStopsEndsItAndRunDialsAgain()
    {
        using var hub = new LoopbackHub();
        using var way = new SilencingProxy(hub.Port);
        var store = new HubPeer.Store();
        await using var session = new HubSession(
            async token =>
            {
                var client = new ThalovantClient(hub.Identity(), Transport(way.Port, store), replySettle: TimeSpan.Zero);
                await client.ConnectAsync(TimeSpan.FromSeconds(15), token);
                return client;
            },
            new HubSessionPolicy(retrySeconds: 0.05, retryCeilingSeconds: 1, probeSeconds: 60, probeDownSeconds: 30),
            warm: false) { SettleWindow = TimeSpan.Zero };
        int ups = 0, downs = 0;
        using var watching = session.OnStateChange(up => _ = up ? Interlocked.Increment(ref ups) : Interlocked.Increment(ref downs));
        var running = session.RunAsync();
        await Eventually(() => session.Connected);
        await Task.Delay(Short * 5);
        Assert.Equal((1, 0), (Volatile.Read(ref ups), Volatile.Read(ref downs)));

        way.Silence();
        await Eventually(() => Volatile.Read(ref ups) == 2);
        Assert.Equal(1, Volatile.Read(ref downs));
        Assert.Equal("done", (await session.AskAsync("turn on the lamp", TimeSpan.FromSeconds(10))).Text);
        await session.CloseAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ALinkThatFallsSilentDuringAQuestionIsKnownToBeDown()
    {
        using var hub = new LoopbackHub();
        using var way = new SilencingProxy(hub.Port);
        using var transport = Transport(way.Port);
        using var client = new ThalovantClient(hub.Identity(), transport, replySettle: TimeSpan.Zero);
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("done", (await client.AskAsync("turn on the lamp", TimeSpan.FromSeconds(10))).Text);
        way.Silence();
        // As at any other drop, a question the hub may have read is left to its own timeout.
        var asking = client.AskAsync("turn it off", TimeSpan.FromSeconds(8));
        await Eventually(() => !transport.Connected);
        Assert.False(asking.IsCompleted);
        await Assert.ThrowsAnyAsync<ThalovantException>(() => asking);
        Assert.Equal("The hub stopped answering.", transport.LastError);
    }

    /// <summary>.NET ends that write as a cancellation, and nobody cancelled anything.</summary>
    [Fact]
    public async Task AMessageUnderWayWhenTheHubFallsSilentFailsAsALostConnection()
    {
        using var hub = new LoopbackHub();
        using var way = new SilencingProxy(hub.Port);
        using var transport = Transport(way.Port);
        using var client = new ThalovantClient(hub.Identity(), transport, replySettle: TimeSpan.Zero);
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("done", (await client.AskAsync("turn on the lamp", TimeSpan.FromSeconds(10))).Text);
        way.Stall();
        var large = new JsonObject { ["text"] = new string('a', 24 * 1024 * 1024) };
        // A write on a lost link fails with either of these, as after any other drop.
        var error = await Record.ExceptionAsync(() => client.EmitAsync("test.large", large));
        Assert.True(error is ThalovantConnectionException or WebSocketException, $"failed with {error}");
        Assert.False(transport.Connected);
    }

    /// <summary>The socket can be given up between two frames too: it is disposed when the next one comes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteOnASocketThatWasGivenUpFailsAsALostConnection(bool disposed)
    {
        var peer = new HubPeer();
        using var client = HubPeer.ClientFor(peer);
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        peer.HoldNextFrame = () => throw (disposed
            ? new ObjectDisposedException("ClientWebSocket")
            : new OperationCanceledException("Aborted"));
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.said", new JsonObject()));
    }

    /// <summary>The reader is not in the socket then, so nothing it reads can tell that the socket was given up.</summary>
    [Fact]
    public async Task ALinkThatEndsWhileAHandlerRunsIsNotTakenForALiveOne()
    {
        using var hub = new LoopbackHub();
        using var way = new SilencingProxy(hub.Port);
        using var transport = Transport(way.Port);
        using var client = new ThalovantClient(hub.Identity(), transport, replySettle: TimeSpan.Zero);
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        using var handled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        transport.AddBusHandler(message =>
        {
            if ((string?)message["type"] != "ovos.utterance.handled") return;
            handled.Set();
            release.Wait(TimeSpan.FromSeconds(20));
        });
        var asking = client.AskAsync("turn on the lamp", TimeSpan.FromSeconds(20));
        await Task.Run(() => Assert.True(handled.Wait(TimeSpan.FromSeconds(15))));
        way.Silence();
        await Task.Delay(Short * 4);
        release.Set();
        await Eventually(() => !transport.Connected);
        Assert.Equal("The hub stopped answering.", transport.LastError);
        try { await asking; } catch (ThalovantException) { /* The answer may or may not have come before. */ }
    }
}
#endif
