using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// A send that returns means the hub holds the session.
/// </summary>
/// <remarks>
/// In XXpsk2 the client's static key travels in the last handshake message. The
/// client writes it and is ready to send; a hub that accepts says nothing, a hub
/// that refuses closes. A fire-and-forget send that returns as soon as its frame
/// is written reports success on a link the hub is closing. The hub here refuses
/// the way a real network shows it: it reads the client's next frames without
/// answering, and then closes. The cases are the Python SDK's
/// (<c>tests/test_sent_means_the_hub_has_it.py</c>).
/// </remarks>
[Collection("Runtime deadlines")]
public sealed class SentMeansAcceptedTests
{
    /// <summary>Well under the refusal window: a send that took this long did not wait for it.</summary>
    private static readonly TimeSpan NoWait = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan Connect = TimeSpan.FromSeconds(15);

    private const string Utterance = ThalovantEvents.RecognizerLoopUtterance;

    private static ThalovantEvent Request() => new ThalovantEvent("skill.asks", new JsonObject(),
        new JsonObject { ["source"] = "skill", ["destination"] = "kitchen" });

    /// <summary>Every public send that waits for no answer, and the message the hub reads for it.</summary>
    private static readonly Dictionary<string, (string Reads, Func<ThalovantClient, Task> Send)> Sends =
        new Dictionary<string, (string, Func<ThalovantClient, Task>)>
        {
            ["EmitAsync"] = ("test.event", client => client.EmitAsync("test.event", new JsonObject { ["n"] = 1 })),
            ["ReplyAsync"] = ("test.answer", client => client.ReplyAsync(Request(), "test.answer")),
            ["SendUtteranceAsync"] = (Utterance, client => client.SendUtteranceAsync("allume la lumière, Zoé Bérubé")),
            ["SendActionAsync"] = (Utterance, client => client.SendActionAsync("lights_on", "Lights")),
            ["SendCodeAsync"] = (Utterance, client => client.SendCodeAsync("4921")),
            ["PropagateAsync"] = ("propagate", client => client.PropagateAsync("test.event")),
            ["EscalateAsync"] = ("escalate", client => client.EscalateAsync("test.event")),
            ["BroadcastAsync"] = ("broadcast", client => client.BroadcastAsync("test.event")),
            ["Conversation.EmitAsync"] = ("test.event", client => client.Conversation().EmitAsync("test.event")),
            ["Conversation.SendUtteranceAsync"] = (Utterance, client => client.Conversation().SendUtteranceAsync("bonjour")),
            ["Conversation.SendActionAsync"] = (Utterance, client => client.Conversation().SendActionAsync("lights_on")),
            ["Conversation.SendCodeAsync"] = (Utterance, client => client.Conversation().SendCodeAsync("4921")),
        };

    public static IEnumerable<object[]> RefusedSends() =>
        from name in Sends.Keys from code in new[] { 1008, 1005 } select new object[] { name, code };

    /// <summary>A hub that reads <paramref name="frames"/> encrypted messages, HELLO included, then closes with <paramref name="code"/>.</summary>
    private static LoopbackHub Closing(int frames, int code, int delayMs = 0) => new LoopbackHub
    {
        CloseAfterReading = frames,
        CloseAfterHandshakeWith = code == 1005 ? null : (WebSocketCloseStatus)code,
        CloseDelay = TimeSpan.FromMilliseconds(delayMs),
    };

    private static async Task<ThalovantClient> ConnectedAsync(LoopbackHub hub, IHiveMindNoiseStore? store = null)
    {
        var client = hub.Client(store ?? new HubPeer.Store());
        await client.ConnectAsync(Connect);
        return client;
    }

    /// <summary>Waits until the hub has read <paramref name="count"/> messages after the HELLOs.</summary>
    private static async Task<IReadOnlyList<string>> HubReadAsync(LoopbackHub hub, int count)
    {
        var clock = Stopwatch.StartNew();
        while (hub.Received.Count < count && clock.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(5);
        return hub.Received;
    }

    [Theory]
    [MemberData(nameof(RefusedSends))]
    public async Task ASendOnALinkTheHubRefusesThrowsTheRefusal(string name, int code)
    {
        var (reads, send) = Sends[name];
        using var hub = Closing(frames: 2, code);
        using var client = await ConnectedAsync(hub);
        await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => send(client));
        // The hub read the message, once, on one link: nothing was dialled or written again.
        Assert.Equal(new[] { reads }, hub.Received);
        Assert.Equal(1, hub.Attempts);
    }

    [Theory]
    [InlineData(1008, false)]
    [InlineData(1005, false)]
    [InlineData(1008, true)]
    [InlineData(1005, true)]
    public async Task ASessionsSendOnALinkTheHubRefusesThrowsTheRefusal(int code, bool reply)
    {
        using var hub = Closing(frames: 2, code);
        await using var session = new HubSession(_ => ConnectedAsync(hub), warm: false);
        await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() =>
            reply ? session.ReplyAsync(Request(), "test.answer") : session.EmitAsync("test.event"));
        Assert.Equal(new[] { reply ? "test.answer" : "test.event" }, hub.Received);
        Assert.False(session.Held);
    }

    [Fact]
    public async Task TheRefusalNamesTheKeyFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "thalovant-sent-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var hub = Closing(frames: 2, 1008);
            using var client = await ConnectedAsync(hub, new HiveMindFileNoiseStore(folder));
            var error = await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => client.EmitAsync("test.event"));
            Assert.Equal(folder, error.KeyFolder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(1008)]
    [InlineData(1005)]
    public async Task ALinkAlreadyRefusedIsDialledAgainAndItsRefusalIsThrownAgain(int code)
    {
        using var hub = Closing(frames: 1, code);
        // This hub pins the key it then refuses; one that pinned another could not do KK.
        hub.OfferKK = false;
        using var client = await ConnectedAsync(hub);
        await Task.Delay(200); // the close has been read: the link is down
        await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => client.EmitAsync("test.event"));
        Assert.Equal(2, hub.Attempts);
    }

    [Fact]
    public async Task ACloseThatIsNotARefusalIsAConnectionError()
    {
        using var hub = Closing(frames: 2, 1011);
        using var client = await ConnectedAsync(hub);
        // The exact type: a hub in trouble is not a hub refusing the key.
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.EmitAsync("test.event"));
        Assert.Equal(new[] { "test.event" }, hub.Received);
    }

    [Fact]
    public async Task TheFirstSendOnASilentLinkReturnsAfterTheWindowAndTheNextDoesNotWait()
    {
        using var hub = new LoopbackHub();
        using var client = await ConnectedAsync(hub);
        var clock = Stopwatch.StartNew();
        var sending = client.EmitAsync("test.event");
        // The frame goes out at once; the wait comes after it, not before.
        Assert.Equal(new[] { "test.event" }, await HubReadAsync(hub, 1));
        Assert.False(sending.IsCompleted, "the send returned while the hub could still refuse the link");
        await sending;
        // Counted from the end of the handshake, a moment before the clock started.
        Assert.True(clock.ElapsedMilliseconds >= HiveMindWssTransport.RefusalSettleMs - 150, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(new[] { "XXpsk2" }, hub.Patterns);

        clock.Restart();
        await client.SendUtteranceAsync("encore");
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(new[] { "test.event", Utterance }, await HubReadAsync(hub, 2));
    }

    [Fact]
    public async Task ALinkOpenedWithKKDoesNotWait()
    {
        using var hub = new LoopbackHub();
        var store = new HubPeer.Store();
        using (await ConnectedAsync(hub, store)) { } // first contact: XX, and both sides pin
        using var client = await ConnectedAsync(hub, store);
        Assert.Equal(new[] { "XXpsk2", "KKpsk0" }, hub.Patterns);
        var clock = Stopwatch.StartNew();
        await client.EmitAsync("test.event");
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(new[] { "test.event" }, await HubReadAsync(hub, 1));
    }

    [Fact]
    public async Task ALinkTheHubHasSpokenOnDoesNotWait()
    {
        using var hub = new LoopbackHub { SpeaksAfterHello = true };
        using var client = hub.Client(new HubPeer.Store());
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listening = client.On("hub.ready", _ => heard.TrySetResult());
        await client.ConnectAsync(Connect);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clock = Stopwatch.StartNew();
        await client.EmitAsync("test.event");
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ALinkOlderThanTheWindowDoesNotWaitAndALaterCloseIsADrop()
    {
        using var hub = Closing(frames: 2, 1008);
        using var client = await ConnectedAsync(hub);
        await Task.Delay(HiveMindWssTransport.RefusalSettleMs + 400);
        var clock = Stopwatch.StartNew();
        await client.EmitAsync("test.event"); // the hub closes on it, later than a refusal comes
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
        await client.Transport!.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(client.Transport!.ClosedRefused);
    }

    [Fact]
    public async Task ClosingTheClientEndsTheWaitQuietly()
    {
        using var hub = new LoopbackHub();
        using var client = await ConnectedAsync(hub);
        var sending = client.EmitAsync("test.event");
        await HubReadAsync(hub, 1);
        var clock = Stopwatch.StartNew();
        await client.CloseAsync();
        await sending;
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ClosingTheSessionEndsTheWaitQuietly()
    {
        using var hub = new LoopbackHub();
        await using var session = new HubSession(_ => ConnectedAsync(hub), warm: false);
        var sending = session.EmitAsync("test.event");
        await HubReadAsync(hub, 1);
        var clock = Stopwatch.StartNew();
        await session.CloseAsync();
        await sending;
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ATeardownThatIsNotTheCallersIsAConnectionError()
    {
        using var hub = new LoopbackHub();
        using var client = await ConnectedAsync(hub);
        var sending = client.EmitAsync("test.event");
        await HubReadAsync(hub, 1);
        await client.Transport!.DisconnectAsync();
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => sending);
    }

    [Fact]
    public async Task CancellingEndsTheWait()
    {
        using var hub = new LoopbackHub();
        using var client = await ConnectedAsync(hub);
        using var cancelling = new CancellationTokenSource();
        var sending = client.EmitAsync("test.event", cancellationToken: cancelling.Token);
        await HubReadAsync(hub, 1);
        var clock = Stopwatch.StartNew();
        cancelling.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.True(clock.Elapsed < NoWait, $"took {clock.ElapsedMilliseconds} ms");
        // The link is not the cancelled send's to end.
        await client.EmitAsync("test.again");
        Assert.Equal(new[] { "test.event", "test.again" }, await HubReadAsync(hub, 2));
        Assert.Equal(1, hub.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingOneSendOfASessionKeepsItsLink(bool reply)
    {
        using var hub = new LoopbackHub();
        await using var session = new HubSession(_ => ConnectedAsync(hub), warm: false);
        var states = new List<bool>();
        using var watching = session.OnStateChange(states.Add);
        using var cancelling = new CancellationTokenSource();
        var sending = reply
            ? session.ReplyAsync(Request(), "test.event", cancellationToken: cancelling.Token)
            : session.EmitAsync("test.event", cancellationToken: cancelling.Token);
        await HubReadAsync(hub, 1);
        cancelling.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        // The link is every caller's, and it is still good.
        Assert.True(session.Connected);
        await session.EmitAsync("test.again");
        Assert.Equal(new[] { "test.event", "test.again" }, await HubReadAsync(hub, 2));
        Assert.Equal(1, hub.Attempts);
        Assert.Equal(new[] { true }, states);
    }

    [Theory]
    [InlineData(1008, 200)]
    [InlineData(1005, 200)]
    [InlineData(1008, 0)]
    [InlineData(1005, 0)]
    public async Task AHealthcheckOfARefusedLinkThrowsTheRefusal(int code, int delayMs)
    {
        using var hub = Closing(frames: 1, code, delayMs);
        using var client = hub.Client(new HubPeer.Store());
        await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => client.HealthcheckAsync(Connect));
    }

    [Theory]
    [InlineData(1008, 200)]
    [InlineData(1005, 200)]
    [InlineData(1008, 0)]
    [InlineData(1005, 0)]
    public async Task TheDoctorFailsItsConnectCheckWithTheRefusal(int code, int delayMs)
    {
        using var hub = Closing(frames: 1, code, delayMs);
        using var client = hub.Client(new HubPeer.Store());
        var report = await client.DoctorAsync(Connect);
        Assert.False(report.Ok);
        var connect = Assert.Single(report.Checks, check => check.Name == "connect");
        Assert.False(connect.Ok);
        Assert.Contains("refused this client's Noise key", connect.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHealthcheckOfALinkThatDropsIsNotOkAndDoesNotThrow()
    {
        using var hub = Closing(frames: 1, 1011, delayMs: 200);
        using var client = hub.Client(new HubPeer.Store());
        var health = await client.HealthcheckAsync(Connect);
        Assert.False(health.Ok);
        Assert.False(health.Connected);
    }

    [Fact]
    public async Task TheDoctorSaysWhatItDidOnALinkTheHubKeeps()
    {
        using var hub = new LoopbackHub();
        using var client = hub.Client(new HubPeer.Store());
        var report = await client.DoctorAsync(Connect);
        Assert.True(report.Ok);
        Assert.Equal("Authenticated WSS transport state.", report.Checks[^1].Detail);
        var health = await client.HealthcheckAsync();
        Assert.True(health.Ok);
        Assert.Null(health.Connection.LastError);
        Assert.Equal(1, hub.Attempts);
    }

    [Fact]
    public async Task AnIntentQueryOnARefusedLinkThrowsTheRefusalNotATimeout()
    {
        using var hub = Closing(frames: 2, 1008);
        using var client = await ConnectedAsync(hub);
        await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() =>
            client.IntentsAsync(new[] { "fr-ca" }, new IntentInventoryOptions { Timeout = TimeSpan.FromSeconds(2) }));
    }
}

/// <summary>Runs alone: these tests starve the thread pool every other test runs on.</summary>
[CollectionDefinition("Starved thread pool", DisableParallelization = true)]
public sealed class StarvedThreadPool
{
}

[Collection("Starved thread pool")]
public sealed class SentMeansAcceptedWhenStarvedTests
{
    /// <summary>
    /// The hub closes in time, and the program then holds every pool thread until
    /// well after the window: the window's timer and the unread close become due
    /// together, and "still open" must not win.
    /// </summary>
    [Theory]
    [InlineData(new byte[] { 0x88, 0x02, 0x03, 0xF0 })] // 1008
    [InlineData(new byte[] { 0x88, 0x00 })] // no status
    public async Task ACloseTheReaderCouldNotReadInTimeIsStillTheRefusal(byte[] close)
    {
        // Not disposed: pool threads still wait on it when the test has failed.
        var release = new ManualResetEvent(false);
        using var hub = new LoopbackHub
        {
            CloseAfterReading = 2,
            CloseBy = stream =>
            {
                ThreadPool.GetMinThreads(out var workers, out _);
                for (var index = 0; index < workers + 64; index++) ThreadPool.UnsafeQueueUserWorkItem(_ => release.WaitOne(), null);
                // Not on the pool: the close is on the wire before the pool frees up.
                new Thread(() =>
                {
                    Thread.Sleep(50);
                    stream.Write(close);
                    Thread.Sleep(HiveMindWssTransport.RefusalSettleMs + 250);
                    release.Set();
                }) { IsBackground = true }.Start();
            },
        };
        using var client = hub.Client(new HubPeer.Store());
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        try
        {
            await Assert.ThrowsAsync<ThalovantClientKeyRejectedException>(() => client.EmitAsync("test.event"));
            Assert.Equal(new[] { "test.event" }, hub.Received);
        }
        finally
        {
            release.WaitOne(TimeSpan.FromSeconds(10)); // no other test starts on a starved pool
        }
    }
}
