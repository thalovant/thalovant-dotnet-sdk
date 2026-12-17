using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// A question asked while the link to the hub is gone for a moment, over a real
/// WebSocket and a loopback hub that goes away and comes back.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class QuestionOverADroppedLinkTests
{
    private static Task<ThalovantReply> Ask(ThalovantClient client, string text, double seconds = 25) =>
        client.AskAsync(text, timeout: TimeSpan.FromSeconds(seconds));

    private static async Task<(LoopbackHub Hub, ThalovantClient Client)> Connected()
    {
        var hub = new LoopbackHub();
        var client = hub.Client(new HubPeer.Store());
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        return (hub, client);
    }

    private static async Task NoticedDown(ThalovantClient client)
    {
        for (var i = 0; i < 300 && client.LinkUp; i++) await Task.Delay(10);
        Assert.False(client.LinkUp, "the client never noticed the hub going away");
    }

    [Fact]
    public async Task AQuestionWaitsForALinkThatComesBack()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        hub.GoAway();
        await NoticedDown(client);
        var asking = Ask(client, "turn on the lamp");
        await Task.Delay(1500);
        hub.ComeBack();
        Assert.Equal("done", (await asking).Text);
        Assert.Equal(1, hub.Questions);
        await client.CloseAsync();
    }

    [Fact]
    public async Task AQuestionIsSentWhenTheLinkDiesBeforeItsFirstByte()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        var sendLock = (SemaphoreSlim)typeof(HiveMindWssTransport)
            .GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client.Transport)!;
        await sendLock.WaitAsync();
        // The question gets as far as waiting for its turn to write, then the
        // link under it dies.
        var asking = Ask(client, "turn on the lamp");
        await Task.Delay(500);
        hub.GoAway();
        await NoticedDown(client);
        hub.ComeBack();
        sendLock.Release();
        Assert.Equal("done", (await asking).Text);
        Assert.Equal(1, hub.Questions);
        await client.CloseAsync();
    }

    [Fact]
    public async Task AQuestionThatArrivedIsNotSentAgain()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        hub.AnswersQuestions = false;
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "set a timer", 3));
        await Task.Delay(500);
        Assert.Equal(1, hub.Questions);
        await client.CloseAsync();
    }

    [Fact]
    public async Task AQuestionGivesUpWhenTheLinkStaysAway()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        hub.GoAway();
        await NoticedDown(client);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "turn on the lamp"));
        Assert.InRange(clock.Elapsed.TotalSeconds, 3, 9);
        // Nothing is queued for later.
        hub.ComeBack();
        await Task.Delay(500);
        Assert.Equal(0, hub.Questions);
        // A whole window ran out: the next question does not wait again.
        hub.GoAway();
        clock.Restart();
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "again"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task AQuestionToAHubNeverReachedFailsAtOnce()
    {
        using var hub = new LoopbackHub();
        var client = hub.Client(new HubPeer.Store());
        hub.GoAway();
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "hello"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task AQuestionsWaitEndsWithTheCallersTimeout()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        hub.GoAway();
        await NoticedDown(client);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "hello", 1.2));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task CloseEndsAQuestionsWait()
    {
        var (hub, client) = await Connected();
        using var owned = hub;
        hub.GoAway();
        await NoticedDown(client);
        var closer = Task.Run(async () =>
        {
            await Task.Delay(1000);
            await client.CloseAsync();
        });
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<ThalovantException>(() => Ask(client, "hello"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"took {clock.Elapsed}");
        await closer;
    }

    [Fact]
    public async Task ASessionsQuestionWaitsForALinkThatComesBack()
    {
        using var hub = new LoopbackHub();
        var store = new HubPeer.Store();
        await using var session = new HubSession(async cancellationToken =>
        {
            var client = hub.Client(store);
            try
            {
                await client.ConnectAsync(TimeSpan.FromSeconds(15), cancellationToken);
                return client;
            }
            catch
            {
                await client.CloseAsync();
                throw;
            }
        }, warm: false);
        Assert.Equal("done", (await session.AskAsync("first", TimeSpan.FromSeconds(25))).Text);
        hub.GoAway();
        await Task.Delay(500);
        var asking = session.AskAsync("second", TimeSpan.FromSeconds(25));
        await Task.Delay(1500);
        hub.ComeBack();
        Assert.Equal("done", (await asking).Text);
        Assert.Equal(2, hub.Questions);
    }
}
