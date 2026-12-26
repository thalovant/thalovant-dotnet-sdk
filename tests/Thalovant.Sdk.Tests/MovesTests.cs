using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// <see cref="HubSession.RunAsync"/> follows a sleep and a new network instead of
/// holding a dead link: against an in-memory hub, on a computer that moves when
/// the test says so.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class MovesTests
{
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(5);

    /// <summary>No probe and no second step of the ladder within a test: only a move explains a new link.</summary>
    private static readonly HubSessionPolicy Slow = new HubSessionPolicy(
        retrySeconds: 30, retryCeilingSeconds: 120, probeSeconds: 60, probeDownSeconds: 60);

    private sealed class Computer
    {
        private long _slept;
        private int _looks;

        internal volatile string? Address;

        internal int Looks => Volatile.Read(ref _looks);

        internal void Sleep(TimeSpan time) => Interlocked.Add(ref _slept, time.Ticks);

        /// <summary>Its clock on the wall moves only while it sleeps.</summary>
        internal Moves Moves(TimeSpan? every = null) => new Moves(
            () => { Interlocked.Increment(ref _looks); return (Address, null); },
            () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(Interlocked.Read(ref _slept)),
            every ?? Look);
    }

    private static (HubSession Session, ConcurrentQueue<HubPeer> Peers, Func<int> Tries) Session(
        HubSessionPolicy? policy = null, Func<bool>? fails = null, Func<int, Task<HubPeer>>? dial = null, Func<double>? clock = null)
    {
        var peers = new ConcurrentQueue<HubPeer>();
        var store = new HubPeer.Store();
        var tries = 0;
        var session = new HubSession(async cancellationToken =>
        {
            var attempt = Interlocked.Increment(ref tries);
            if (fails?.Invoke() == true) throw new ThalovantConnectionException("no way out");
            var peer = dial is null ? new HubPeer() : await dial(attempt);
            var client = HubPeer.ClientFor(peer, store);
            await client.ConnectAsync(TimeSpan.FromSeconds(10), cancellationToken);
            peers.Enqueue(peer);
            return client;
        }, policy ?? Slow, clock, warm: false)
        {
            SettleWindow = TimeSpan.Zero,
        };
        return (session, peers, () => Volatile.Read(ref tries));
    }

    private static async Task Eventually(Func<bool> condition, double seconds = 5)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed.TotalSeconds < seconds, "the condition never became true");
            await Task.Delay(5);
        }
    }

    /// <summary>The hub's answer to the question it was just sent.</summary>
    private static void Answer(HubPeer peer, JsonObject question)
    {
        var context = question["context"]!.AsObject();
        peer.SendBus("speak", new JsonObject { ["utterance"] = "done" }, context.DeepClone().AsObject());
        peer.SendBus("ovos.utterance.handled", new JsonObject(), context.DeepClone().AsObject());
    }

    [Fact]
    public async Task ALinkTheComputerMovedAwayFromIsReplacedOnce()
    {
        var computer = new Computer();
        var (session, peers, _) = Session();
        var states = new ConcurrentQueue<bool>();
        using var watching = session.OnStateChange(states.Enqueue);
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => session.Connected);
        await Task.Delay(Look * 5);
        Assert.Single(peers);

        computer.Address = "198.51.100.7";
        await Eventually(() => peers.Count == 2 && session.Connected);
        Assert.NotEqual(WebSocketState.Open, peers.First().State);
        await Task.Delay(Look * 10);
        Assert.Equal(2, peers.Count);
        Assert.Equal(new[] { true, false, true }, states.ToArray());

        // Closing ends the loop at once, and nobody looks any more.
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
        var looks = computer.Looks;
        await Task.Delay(Look * 5);
        Assert.Equal(looks, computer.Looks);
    }

    /// <summary>After a sleep every timer is due at once: the first one must not hide the others.</summary>
    [Fact]
    public async Task ASleepTheProbeWakesFromFirstIsStillSeen()
    {
        var computer = new Computer();
        var (session, peers, _) = Session(new HubSessionPolicy(30, 120, probeSeconds: 0.2));
        // The look would end long after the probe.
        var running = session.RunWatchingAsync(computer.Moves(TimeSpan.FromSeconds(30)), default);
        await Eventually(() => session.Connected);
        await Task.Delay(50);
        computer.Sleep(TimeSpan.FromHours(1));
        await Eventually(() => peers.Count == 2 && session.Connected);
        await Task.Delay(500);
        Assert.Equal(2, peers.Count);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    /// <summary>Whether a look or the end of the dial is the first to come after it.</summary>
    [Theory]
    [InlineData(0.02, false)]
    [InlineData(30, false)]
    [InlineData(0.02, true)]
    [InlineData(30, true)]
    public async Task ASleepDuringTheDialIsSeen(double every, bool fails)
    {
        var computer = new Computer();
        var (session, peers, tries) = Session(dial: async attempt =>
        {
            if (attempt > 1) return new HubPeer();
            computer.Sleep(TimeSpan.FromHours(1));
            await Task.Delay(Look * 3);
            return fails ? throw new ThalovantConnectionException("no way out") : new HubPeer();
        });
        var running = session.RunWatchingAsync(computer.Moves(TimeSpan.FromSeconds(every)), default);
        await Eventually(() => tries() == 2 && session.Connected);
        await Task.Delay(Look * 10);
        Assert.Equal(2, tries());
        Assert.Equal(fails ? 1 : 2, peers.Count);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    [Fact]
    public async Task ASleepWhileANewLinkSettlesIsSeen()
    {
        var computer = new Computer();
        var (session, peers, _) = Session();
        session.SettleWindow = TimeSpan.FromMilliseconds(500);
        var running = session.RunWatchingAsync(computer.Moves(TimeSpan.FromSeconds(30)), default);
        await Eventually(() => peers.Count == 1);
        Assert.False(session.Connected);
        computer.Sleep(TimeSpan.FromHours(1));
        await Eventually(() => peers.Count == 2 && session.Connected);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    [Fact]
    public async Task ADialOfTwentyFiveSecondsIsNotASleep()
    {
        var computer = new Computer();
        var (session, peers, tries) = Session(dial: async _ =>
        {
            for (var second = 0; second < 25; second++)
            {
                computer.Sleep(TimeSpan.FromSeconds(1));
                var looks = computer.Looks;
                await Eventually(() => computer.Looks >= looks + 2);
            }
            return new HubPeer();
        });
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => session.Connected, 30);
        await Task.Delay(Look * 10);
        Assert.Equal(1, tries());
        Assert.Single(peers);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    [Fact]
    public async Task ALinkIsNotTakenFromUnderAQuestionButRepliesGoOut()
    {
        var computer = new Computer();
        var (session, peers, _) = Session();
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => session.Connected);
        var peer = peers.Single();
        var asking = session.AskAsync("turn on the lamp", TimeSpan.FromSeconds(30));
        var question = await peer.NextAsync(Prompt);

        computer.Address = "198.51.100.7";
        await Task.Delay(Look * 10);
        Assert.Single(peers);
        Assert.True(session.Connected);
        // What the hub asks meanwhile can be part of the answer.
        var request = new ThalovantEvent("skill.asks", new JsonObject(), new JsonObject { ["source"] = "skill" });
        await session.ReplyAsync(request, "ask.response").WaitAsync(Prompt);
        Assert.Equal("ask.response", (string?)(await peer.NextAsync(Prompt))["type"]);
        Assert.False(asking.IsCompleted);

        Answer(peer, question);
        Assert.Equal("done", (await asking.WaitAsync(Prompt)).Text);
        await Eventually(() => peers.Count == 2 && session.Connected);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitingForAQuestionToEndDoesNotHoldUpTheEndOfTheRun(bool close)
    {
        var computer = new Computer();
        var (session, peers, _) = Session();
        using var cancelling = new CancellationTokenSource();
        var running = session.RunWatchingAsync(computer.Moves(), cancelling.Token);
        await Eventually(() => session.Connected);
        var asking = session.AskAsync("turn on the lamp", TimeSpan.FromSeconds(30));
        await peers.Single().NextAsync(Prompt);
        computer.Address = "198.51.100.7";
        await Task.Delay(Look * 5);
        if (close)
        {
            await session.CloseAsync().WaitAsync(Prompt);
            await running.WaitAsync(Prompt);
        }
        else
        {
            cancelling.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Prompt));
            Assert.False(asking.IsCompleted);
            Assert.True(session.Connected);
            await session.CloseAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        Assert.Single(peers);
    }

    /// <summary>The client dials again in place when the link dies before a question is written.</summary>
    [Fact]
    public async Task ALinkTheQuestionAlreadyReplacedIsKept()
    {
        using var hub = new LoopbackHub();
        var store = new HubPeer.Store();
        var client = hub.Client(store);
        await using var session = new HubSession(async token => { await client.ConnectAsync(cancellationToken: token); return client; }, Slow, warm: false);
        var computer = new Computer();
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => session.Connected);
        var sendLock = (SemaphoreSlim)typeof(HiveMindWssTransport)
            .GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client.Transport)!;
        await sendLock.WaitAsync();
        var asking = session.AskAsync("turn on the lamp", TimeSpan.FromSeconds(20));
        await Task.Delay(200);
        computer.Address = "198.51.100.7";
        await Task.Delay(Look * 5);
        hub.GoAway();
        await Eventually(() => !client.LinkUp);
        hub.ComeBack();
        sendLock.Release();
        Assert.Equal("done", (await asking).Text);
        var attempts = hub.Attempts;
        await Task.Delay(Look * 10);
        Assert.Equal(attempts, hub.Attempts);
        Assert.True(session.Connected);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    /// <summary>
    /// After a real change of network the old link ends without a word: nothing,
    /// a close included, is ever answered on it.
    /// </summary>
    [Fact]
    public async Task AnOldLinkThatFellSilentDoesNotDelayTheNewOne()
    {
        using var hub = new LoopbackHub();
        using var way = new SilencingProxy(hub.Port);
        var identity = ThalovantIdentity.FromJson(
            $$"""{"access_key":"test-access","password":"test-password","site_id":"test-site","default_master":"ws://127.0.0.1:{{way.Port}}"}""");
        await using var session = HubSession.ForIdentity(identity, Slow, noiseStore: new HubPeer.Store());
        session.SettleWindow = TimeSpan.Zero;
        var computer = new Computer();
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => session.Connected);
        var ups = 0;
        using var watching = session.OnStateChange(up => { if (up) Interlocked.Increment(ref ups); });

        way.Silence();
        var waited = Stopwatch.StartNew();
        computer.Address = "198.51.100.7";
        await Eventually(() => Volatile.Read(ref ups) == 1);
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(2), $"took {waited.Elapsed}");
        Assert.Equal("done", (await session.AskAsync("turn on the lamp", TimeSpan.FromSeconds(10))).Text);
        await session.CloseAsync().WaitAsync(Prompt);
        await running.WaitAsync(Prompt);
    }

    [Fact]
    public async Task ANewNetworkIsTriedAtOnce()
    {
        var computer = new Computer();
        var (session, peers, tries) = Session(fails: () => computer.Address is null);
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => tries() == 1);
        await Task.Delay(Look * 5);
        Assert.Equal(1, tries()); // the ladder's first step is 30 s

        computer.Address = "198.51.100.7";
        await Eventually(() => session.Connected);
        Assert.Equal(2, tries());
        Assert.Single(peers);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    /// <summary>A question dials for itself while the loop waits out the ladder: that link is watched too.</summary>
    [Fact]
    public async Task ALinkAQuestionBroughtUpIsWatchedAtOnce()
    {
        var computer = new Computer();
        var down = true;
        var (session, peers, tries) = Session(fails: () => Volatile.Read(ref down));
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => tries() == 1);
        await Task.Delay(Look * 2);
        Volatile.Write(ref down, false);
        await session.EmitAsync("test.event");
        Assert.Single(peers);
        await Task.Delay(Look * 5);

        computer.Address = "198.51.100.7";
        await Eventually(() => peers.Count == 2 && session.Connected);
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    /// <summary>The hub held a question's link since the last refusal: the next one is the first of a new run.</summary>
    [Fact]
    public async Task ALinkAQuestionBroughtUpEndsTheRunOfRefusals()
    {
        double now = 0;
        var computer = new Computer();
        var (session, peers, tries) = Session(clock: () => Volatile.Read(ref now),
            dial: attempt => Task.FromResult(new HubPeer(attempt == 2 ? HubPeer.Opening.Admit : HubPeer.Opening.RefuseBeforeHello)));
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => tries() == 1);
        await Task.Delay(Look * 2);
        await session.EmitAsync("test.event"); // returns once the hub holds the session
        await Task.Delay(Look * 5);

        Volatile.Write(ref now, 3600); // the refusal grace is 600 s
        peers.Single().Drop();
        await Eventually(() => tries() == 3);
        await Task.Delay(Look * 5);
        Assert.False(running.IsCompleted, "one refusal ended the run");
        await session.CloseAsync();
        await running.WaitAsync(Prompt);
    }

    /// <summary>A question's dial does not wait to see whether the hub closes: that link proves nothing.</summary>
    [Fact]
    public async Task ALinkTheHubRefusedDoesNotEndTheRunOfRefusals()
    {
        double now = 0;
        var computer = new Computer();
        var (session, _, tries) = Session(clock: () => Volatile.Read(ref now),
            dial: attempt => Task.FromResult(attempt == 2 ? new HubPeer { CloseAfterHandshake = true } : new HubPeer(HubPeer.Opening.RefuseBeforeHello)));
        var ups = 0;
        using var watching = session.OnStateChange(up => { if (up) Interlocked.Increment(ref ups); });
        var running = session.RunWatchingAsync(computer.Moves(), default);
        await Eventually(() => tries() == 1);
        await Task.Delay(Look * 2);
        Volatile.Write(ref now, 3600);
        await Assert.ThrowsAnyAsync<ThalovantException>(() => session.EmitAsync("test.event"));
        Assert.Equal(1, Volatile.Read(ref ups));
        await Assert.ThrowsAsync<ThalovantHubRefusedException>(() => running.WaitAsync(Prompt));
        Assert.Equal(3, tries());
        await session.CloseAsync();
    }

    [Fact]
    public void AMoveStartsTheLadderAfreshAndLeavesTheRefusalClock()
    {
        var supervisor = new LinkSupervisor(new HubSessionPolicy());
        Assert.Equal(new[] { 10.0, 20, 40 }, new[] { 0.0, 10, 30 }.Select(now => supervisor.After(LinkOutcome.Refused, now).Wait.TotalSeconds));
        supervisor.Moved();
        Assert.Equal(10, supervisor.After(LinkOutcome.Refused, 70).Wait.TotalSeconds);
        Assert.Equal(LinkAction.GiveUp, supervisor.After(LinkOutcome.Refused, 600).Action);
    }

    [Fact]
    public async Task AnotherAddressIsAMoveAndIsToldOnce()
    {
        static async Task<bool> Moved(Moves moves)
        {
            using var limit = new CancellationTokenSource(Look * 5);
            return await moves.MovedAsync(limit.Token);
        }

        var computer = new Computer();
        var moves = computer.Moves();
        Assert.False(await Moved(moves));
        // Between two calls, too: RunAsync does not listen while it dials.
        computer.Address = "198.51.100.7";
        Assert.True(await Moved(moves));
        Assert.False(await Moved(moves));
        computer.Address = null;
        moves.Settle();
        Assert.False(await Moved(moves));
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public async Task ALookThatTookMoreThanTwentySecondsWasASleep(int seconds, bool slept)
    {
        var computer = new Computer();
        using var limit = new CancellationTokenSource();
        var moved = computer.Moves(TimeSpan.FromSeconds(30)).MovedAsync(limit.Token);
        computer.Sleep(TimeSpan.FromSeconds(seconds));
        limit.Cancel();
        Assert.Equal(slept, await moved.WaitAsync(Prompt));
    }

    [Fact]
    public void LookingUpTheWayOutNeverFails()
    {
        Moves.OwnAddresses();
        Assert.Equal("127.0.0.1", Moves.OwnAddress(AddressFamily.InterNetwork, "127.0.0.1"));
        Assert.Null(Moves.OwnAddress((AddressFamily)999, "192.0.2.1"));
        Assert.Null(Moves.OwnAddress(AddressFamily.InterNetwork, "2001:db8::1"));
    }
}
