using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// One deadline and one recovery window for a question, through every layer it
/// crosses: the cases of thalovant-python-sdk's tests/test_question_deadlines.py.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class QuestionDeadlineTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(400);

    /// <summary>The lock another message holds while it is being written.</summary>
    private static SemaphoreSlim SendLock(ThalovantClient client) => (SemaphoreSlim)typeof(HiveMindWssTransport)
        .GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client.Transport)!;

    private static async Task<ThalovantClient> Connected(LoopbackHub hub)
    {
        var client = hub.Client(new HubPeer.Store());
        await client.ConnectAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("done", (await client.AskAsync("one", timeout: Long)).Text);
        return client;
    }

    /// <summary>The link was only busy: it is the same one, it works, and the question in line never went out.</summary>
    private static async Task OnlyTheNextOneIsSent(LoopbackHub hub, Func<Task<ThalovantReply>> ask)
    {
        await Task.Delay(400);
        Assert.Equal(1, hub.Questions);
        Assert.Equal("done", (await ask()).Text);
        Assert.Equal(2, hub.Questions);
        Assert.Equal(1, hub.Attempts);
    }

    [Fact]
    public async Task AQuestionBehindAnotherMessageIsNotWrittenAfterItsTimeout()
    {
        using var hub = new LoopbackHub();
        var client = await Connected(hub);
        await SendLock(client).WaitAsync();
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ThalovantTimeoutException>(() => client.AskAsync("too late", timeout: Short));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"took {clock.Elapsed}");
        SendLock(client).Release();
        await OnlyTheNextOneIsSent(hub, () => client.AskAsync("two", timeout: Long));
        await client.CloseAsync();
    }

    [Fact]
    public async Task AQuestionGivenUpWhileItStandsInLineIsWithdrawn()
    {
        using var hub = new LoopbackHub();
        ThalovantClient held = null!;
        await using var session = new HubSession(async _ => held = await Connected(hub), warm: false);
        await session.WarmAsync();
        await SendLock(held).WaitAsync();
        using var given = new CancellationTokenSource();
        var asking = session.AskAsync("never mind", Long, cancellationToken: given.Token);
        await Task.Delay(200);
        given.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        SendLock(held).Release();
        Assert.True(session.Held, "the healthy client was dropped");
        await OnlyTheNextOneIsSent(hub, () => session.AskAsync("two", Long));
    }

    [Fact]
    public async Task AQuestionThatTimesOutInLineDoesNotDropTheSessionsLink()
    {
        using var hub = new LoopbackHub();
        ThalovantClient held = null!;
        await using var session = new HubSession(async _ => held = await Connected(hub), warm: false);
        await session.WarmAsync();
        await SendLock(held).WaitAsync();
        await Assert.ThrowsAsync<ThalovantTimeoutException>(() => session.AskAsync("too late", Short));
        SendLock(held).Release();
        Assert.True(session.Held, "the healthy client was dropped");
        await OnlyTheNextOneIsSent(hub, () => session.AskAsync("two", Long));
    }

    [Fact]
    public void AQuestionGivenUpBeforeItStandsInLineIsNotWrittenAndLeavesTheLinkAlone()
    {
        var question = new QuestionBudget(Long);
        question.LeaveLine();
        Assert.True(question.HeldBack);
        Assert.Throws<OperationCanceledException>(() => question.StandInLine());

        // The same between two attempts, once a new link is up.
        var again = new QuestionBudget(Long);
        again.StandInLine();
        QuestionBudget.StepOut();
        again.LinkIsBack();
        again.LeaveLine();
        Assert.True(again.HeldBack);

        // A bus of the caller's own never says it waits: the message may be out.
        var own = new QuestionBudget(Long);
        own.StandInLine();
        own.LeaveLine();
        Assert.False(own.HeldBack);

        // This SDK's own asks its place before it writes: given up in between, nothing goes out.
        var gated = new QuestionBudget(Long);
        gated.StandInLine(gated: true);
        var place = SendGate.Current.Value!;
        gated.LeaveLine();
        Assert.True(gated.HeldBack);
        Assert.Throws<OperationCanceledException>(place.Admit);
        QuestionBudget.StepOut();
    }

    [Fact]
    public async Task NothingIsWrittenAfterTheWindowASessionHandedOver()
    {
        using var hub = new LoopbackHub();
        var client = await Connected(hub);
        var question = new QuestionBudget(TimeSpan.FromSeconds(20));
        question.OpenWait();
        // The window ends while the question stands in line, long before its timeout.
        await Task.Delay(QuestionWait.Window - Short);
        await SendLock(client).WaitAsync();
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => client.AskWithinAsync("too late", question.Left, "en-us",
            null, null, null, null, null, CancellationToken.None, false, budget: question));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"took {clock.Elapsed}");
        Assert.True(question.HeldBack);
        SendLock(client).Release();
        await OnlyTheNextOneIsSent(hub, () => client.AskAsync("two", timeout: Long));
        await client.CloseAsync();
    }

    [Fact]
    public async Task ADeadLinkThatIsSlowToCloseIsNotTheQuestionsTime()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dead = new RuntimeTests.Fake { DisconnectAction = () => release.Task };
        dead.EmitAction = token => { _ = dead.DisconnectAsync(); dead.ConnectAction = _ => throw new ThalovantConnectionException("The hub is away."); throw new ThalovantNotSentException("The link closed before the first byte."); };
        var second = new RuntimeTests.Fake();
        second.EmitAction = _ => { second.Deliver("speak", "two", "q2"); return Task.CompletedTask; };
        var builds = 0;
        await using var session = new HubSession(async token =>
        {
            var client = RuntimeTests.Client(++builds == 1 ? dead : second);
            await client.ConnectAsync(cancellationToken: token);
            return client;
        }, warm: false);
        var clock = Stopwatch.StartNew();
        try
        {
            await Assert.ThrowsAnyAsync<ThalovantException>(() =>
                session.AskAsync("first", TimeSpan.FromMilliseconds(500)).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
            Assert.Single(dead.Emitted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("two", (await session.AskAsync("second", Long, requestId: "q2")).Text);
        Assert.Equal(2, builds);
    }

    [Fact]
    public async Task AnOlderWaitDoesNotTakeBackNewerProof()
    {
        var proof = new LinkProof();
        proof.CameUp();
        await Task.Delay(5);
        var older = new QuestionWait(TimeSpan.FromSeconds(30));
        await Task.Delay(5);
        proof.CameUp();
        proof.Spent(older);
        Assert.True(proof.Holds, "the link that came back was put in doubt");
        await Task.Delay(5);
        proof.Spent(new QuestionWait(TimeSpan.FromSeconds(30)));
        Assert.False(proof.Holds);
    }

    [Fact]
    public void PrintingACreateResultShowsNoUrlUserinfo()
    {
        var endpoint = new SelectedHubEndpoint(HubProtocol.Wss, "wss://zoe:LEAK@host.example/x");
        var hub = new System.Text.Json.Nodes.JsonObject { ["url"] = "\0https://zoe:LEAK@host.example" };
        var result = new BootstrapIdentityResult(HubPeer.Identity(), hub, new System.Text.Json.Nodes.JsonObject { ["url"] = "https:/zoe:LEAK@host.example" }, endpoint);
        foreach (var shown in new[] { endpoint.ToString()!, result.ToString()!, $"{result.ToJsonObject()}" })
        {
            Assert.DoesNotContain("LEAK", shown);
            Assert.DoesNotContain("zoe", shown);
        }
    }
}
