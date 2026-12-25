using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>Review findings on merged pull requests that were still true: a session's time limits, its close, and three parsers.</summary>
[Collection("Runtime deadlines")]
public sealed class ReviewFollowupTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(3);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Until(Func<bool> predicate)
    {
        for (var i = 0; i < 500 && !predicate(); i++) await Task.Delay(10);
        Assert.True(predicate());
    }

    /// <summary>A fake whose link is gone for good once a question is about to be written.</summary>
    private static RuntimeTests.Fake DiesBeforeTheFirstByte()
    {
        var fake = new RuntimeTests.Fake();
        fake.EmitAction = async _ =>
        {
            await fake.DisconnectAsync();
            fake.ConnectAction = _ => throw new ThalovantConnectionException("The hub is away.");
            throw new ThalovantNotSentException("The link closed before the first byte.");
        };
        return fake;
    }

    // -- One timeout for the whole question ----------------------------------

    [Fact]
    public async Task AQueuedQuestionGivesUpAtItsOwnTimeout()
    {
        var entered = Signal();
        var release = Signal();
        var fake = new RuntimeTests.Fake { EmitAction = async _ => { entered.TrySetResult(); await release.Task; } };
        await using var session = new HubSession(_ => Task.FromResult(RuntimeTests.Client(fake)), warm: false);
        var ahead = session.EmitAsync("ahead");
        await entered.Task.WaitAsync(Soon);
        try
        {
            await Assert.ThrowsAsync<ThalovantTimeoutException>(() =>
                session.AskAsync("turn on the lamp", TimeSpan.FromMilliseconds(300)).WaitAsync(Soon));
        }
        finally
        {
            release.SetResult();
            await ahead;
        }
        Assert.Single(fake.Emitted);
    }

    [Fact]
    public async Task AQuestionThatExpiredInTheQueueLeavesTheLinkUp()
    {
        var entered = Signal();
        var release = Signal();
        var builds = 0;
        var fake = new RuntimeTests.Fake { EmitAction = async _ => { entered.TrySetResult(); await release.Task; } };
        await using var session = new HubSession(_ => { builds++; return Task.FromResult(RuntimeTests.Client(fake)); }, warm: false);
        var ahead = session.EmitAsync("ahead");
        await entered.Task.WaitAsync(Soon);
        var asking = session.AskAsync("turn on the lamp", TimeSpan.FromMilliseconds(200));
        await Task.Delay(500);
        release.SetResult();
        await ahead;
        await Assert.ThrowsAsync<ThalovantTimeoutException>(() => asking);
        Assert.True(session.Held, "the healthy client was dropped");
        fake.EmitAction = null;
        await session.EmitAsync("next");
        Assert.Equal(1, builds);
        Assert.Equal(2, fake.Emitted.Count);
    }

    [Fact]
    public async Task TheFirstReconnectEndsWithTheQuestionsTimeout()
    {
        await using var session = new HubSession(async token =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            throw new ThalovantConnectionException("The hub is away.");
        }, warm: false);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ThalovantTimeoutException>(() => session.AskAsync("hello", TimeSpan.FromMilliseconds(500)));
        Assert.True(clock.Elapsed < Soon, $"took {clock.Elapsed}");
    }

    // -- One recovery window, shared by the session and its client -----------

    [Fact]
    public async Task TheClientGoesOnWithTheSessionsRecoveryWindow()
    {
        var clock = new Stopwatch();
        var first = new RuntimeTests.Fake();
        first.EmitAction = _ => { first.Deliver("speak", "one", "q1"); return Task.CompletedTask; };
        var second = DiesBeforeTheFirstByte();
        var builds = 0;
        await using var session = new HubSession(async token =>
        {
            if (++builds > 1 && clock.Elapsed < TimeSpan.FromSeconds(3)) throw new ThalovantConnectionException("The hub is away.");
            var client = RuntimeTests.Client(builds == 1 ? first : second);
            await client.ConnectAsync(cancellationToken: token);
            return client;
        }, warm: false);
        Assert.Equal("one", (await session.AskAsync("first", requestId: "q1")).Text);
        first.EmitAction = _ => throw new System.IO.IOException("gone");
        await Assert.ThrowsAsync<System.IO.IOException>(() => session.EmitAsync("drops the link"));

        clock.Start();
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => session.AskAsync("second", TimeSpan.FromSeconds(25)));
        // The session spent 3 s or more of the 6; the client has the rest, not 6 more.
        Assert.InRange(clock.Elapsed.TotalSeconds, 5, 8.5);
        Assert.Single(second.Emitted);
    }

    [Fact]
    public async Task AWindowTheClientSpentInVainIsNotSpentAgainByTheSession()
    {
        var fake = DiesBeforeTheFirstByte();
        var builds = 0;
        await using var session = new HubSession(async token =>
        {
            if (++builds > 1) throw new ThalovantConnectionException("The hub is away.");
            var client = RuntimeTests.Client(fake);
            await client.ConnectAsync(cancellationToken: token);
            return client;
        }, warm: false);
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => session.AskAsync("first", TimeSpan.FromSeconds(25)));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => session.AskAsync("second", TimeSpan.FromSeconds(25)));
        Assert.True(clock.Elapsed < Soon, $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task AQuestionWhoseWindowEndsAsTheLinkComesBackLeavesTheLinkUp()
    {
        var clock = new Stopwatch();
        var first = new RuntimeTests.Fake();
        first.EmitAction = _ => { first.Deliver("speak", "one", "q1"); return Task.CompletedTask; };
        // Up again inside the window, ready to write only after it.
        var second = new RuntimeTests.Fake { ConnectAction = token => Task.Delay(1500, token) };
        second.EmitAction = _ => { second.Deliver("speak", "three", "q3"); return Task.CompletedTask; };
        var links = 0;
        await using var session = new HubSession(_ =>
        {
            if (clock.IsRunning && clock.Elapsed < TimeSpan.FromSeconds(5)) throw new ThalovantConnectionException("The hub is away.");
            return Task.FromResult(RuntimeTests.Client(++links == 1 ? first : second));
        }, warm: false);
        Assert.Equal("one", (await session.AskAsync("first", requestId: "q1")).Text);
        first.EmitAction = _ => throw new System.IO.IOException("gone");
        await Assert.ThrowsAsync<System.IO.IOException>(() => session.EmitAsync("drops the link"));

        clock.Start();
        await Assert.ThrowsAsync<ThalovantConnectionException>(() => session.AskAsync("second", TimeSpan.FromSeconds(25)));
        Assert.Empty(second.Emitted);
        Assert.True(session.Connected, "the link that came back was dropped");
        Assert.Equal("three", (await session.AskAsync("third", requestId: "q3")).Text);
        Assert.Equal(2, links);
    }

    [Fact]
    public async Task AQuestionTooLargeForAnyLinkIsTriedOnceAndLeavesTheLinkUp()
    {
        using var hub = new LoopbackHub();
        var store = new HubPeer.Store();
        await using var session = new HubSession(async token =>
        {
            var client = hub.Client(store);
            await client.ConnectAsync(TimeSpan.FromSeconds(15), token);
            return client;
        }, warm: false);
        await Assert.ThrowsAnyAsync<ThalovantConnectionException>(() =>
            session.AskAsync(new string('a', 33 * 1024 * 1024), TimeSpan.FromSeconds(25)));
        Assert.Equal(0, hub.Questions);
        await session.EmitAsync("still.here");
        Assert.Equal(1, hub.Attempts);
    }

    // -- Closing the session -------------------------------------------------

    [Fact]
    public async Task ClosingReturnsTheReplyAlreadyCollected()
    {
        var fake = new RuntimeTests.Fake();
        await using var session = new HubSession(_ => Task.FromResult(RuntimeTests.Client(fake)), warm: false);
        var asking = session.AskAsync("hello", TimeSpan.FromSeconds(25), requestId: "q", replySettle: TimeSpan.FromSeconds(20));
        await Until(() => fake.Emitted.Count == 1);
        fake.Deliver("speak", "the part that came", "q");
        await Task.Delay(100);
        await session.CloseAsync().WaitAsync(Soon);
        Assert.Equal("the part that came", (await asking.WaitAsync(Soon)).Text);
        Assert.Single(fake.Emitted);
    }

    [Fact]
    public async Task ClosingEndsAQuestionWithNoReplyYet()
    {
        var fake = new RuntimeTests.Fake();
        await using var session = new HubSession(_ => Task.FromResult(RuntimeTests.Client(fake)), warm: false);
        var asking = session.AskAsync("hello", TimeSpan.FromSeconds(25));
        await Until(() => fake.Emitted.Count == 1);
        await session.CloseAsync().WaitAsync(Soon);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(Soon));
        Assert.Single(fake.Emitted);
    }

    [Fact]
    public async Task ClosingEndsADialThatHangs()
    {
        var dialling = Signal();
        var session = new HubSession(async token =>
        {
            dialling.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            throw new ThalovantConnectionException("The hub is away.");
        }, warm: false);
        var warming = session.WarmAsync();
        await dialling.Task.WaitAsync(Soon);
        await session.CloseAsync().WaitAsync(Soon);
        await warming.WaitAsync(Soon);
    }

    // -- Parsers -------------------------------------------------------------

    [Theory]
    [InlineData("""{"detail":[{"msg":"Field required"}],"message":"\ud800"}""")]
    [InlineData("""{"detail":"\ud800","code":"\udfff","fields":["\ud800","name"]}""")]
    public void AnErrorBodyWithUnreadableTextIsStillAnApiError(string body)
    {
        var error = new ThalovantApiException("refused", 422, body);
        Assert.Equal(422, error.StatusCode);
        Assert.Null(error.Detail);
        Assert.Null(error.ErrorCode);
        Assert.Equal(body.Contains("name", StringComparison.Ordinal) ? new[] { "name" } : Array.Empty<string>(), error.Fields);
    }

    [Fact]
    public void ASignInBodyThatCannotBeReadKeepsNoEscapedSecret()
    {
        const string body = "{\"fields\":[\"\\ud800\"],\"echo\":\"tok\\u0065nABC\"}";
        var clean = ThalovantControlPlane.CleanExchangeBody(body, new[] { "tokenABC" });
        Assert.Equal(ThalovantControlPlane.UnreadableBody, clean);
        var error = ThalovantControlPlane.WithoutSecrets(new ThalovantApiException("refused", 400, body), "tokenABC");
        Assert.Equal(400, error.StatusCode);
        Assert.Equal(ThalovantControlPlane.UnreadableBody, error.Body);
    }

    [Fact]
    public void AnIdentityWithoutSecretsShowsNoLoginInItsBrokerAddress()
    {
        var identity = ThalovantIdentity.FromJson("""
            {"access_key":"k","password":"p","site_id":"s","default_master":"wss://hub.example",
             "mqtt":{"endpoint":"mqtts://zoe:LEAK@broker.example:8883","username":"zoe","password":"LEAK"}}
            """);
        Assert.Equal("mqtts://broker.example:8883", (string?)identity.ToJsonObject()["mqtt"]!["endpoint"]);
        Assert.Equal("mqtts://zoe:LEAK@broker.example:8883", (string?)identity.ToJsonObject(includeSecrets: true)["mqtt"]!["endpoint"]);
    }

    [Theory]
    // A tab beside the userinfo is not part of it and stays.
    [InlineData("ht\ttps://zoe:pw@\thost.example/a\nb", "ht\ttps://\thost.example/a\nb")]
    [InlineData("ht\ttps://\tzoe:pw@host.example", "ht\ttps://\thost.example")]
    [InlineData("https://\tzoe:pw@host.example", "https://\thost.example")]
    // An address, not a login.
    [InlineData("mailto:zoe@host.example", "mailto:zoe@host.example")]
    [InlineData("mailto:zoe@host.example?subject=caf\u00e9", "mailto:zoe@host.example?subject=caf\u00e9")]
    // No "://": a path, not a URL.
    [InlineData(@"C:\Users\zoe@example.com", @"C:\Users\zoe@example.com")]
    [InlineData(@"mqtt:\\zoe:pw@host.example", @"mqtt:\\host.example")]
    [InlineData(@"mqtt://zoe:p\w@host.example", "mqtt://host.example")]
    public void RedactionCutsTheUserinfoAndNothingBesideIt(string given, string expected)
    {
        Assert.Equal(expected, HubEndpoints.RedactedCredentials(given));
    }

    /// <summary>The table in thalovant-python-sdk's docs/question-deadlines-porting.md.</summary>
    [Theory]
    [InlineData("\0https://user:pw@host", "\0https://host")]
    [InlineData("\0\fhttps:user:pw@host", "\0\fhttps:host")]
    [InlineData("\0//user:pw@host/x", "\0//host/x")]
    [InlineData("ht\ttps://user:pw@\nhost/a", "ht\ttps://\nhost/a")]
    [InlineData("ht\ttps:/user:p\nw@\r\nhost/a\nb", "ht\ttps:/\r\nhost/a\nb")]
    [InlineData("https://\tuser:pw@host", "https://\thost")]
    [InlineData("HTTPS://user:pw@Host/x?#", "HTTPS://Host/x?#")]
    [InlineData("https:user:pw@host", "https:host")]
    [InlineData("ws:/user:pw@host", "ws:/host")]
    [InlineData("https:///user:pw@host", "https:///host")]
    [InlineData("https:\\\\user:pw@host/a@b", "https:\\\\host/a@b")]
    [InlineData("https://user:pw@[::1/hive", "https://[::1/hive")]
    [InlineData("mqtts://user:pw@host:8883/a@b", "mqtts://host:8883/a@b")]
    [InlineData("mqtt:\\\\user:pw@host", "mqtt:\\\\host")]
    [InlineData("mqtt:/alice@example.com", "mqtt:/alice@example.com")]
    [InlineData("mqtt:///topic@name", "mqtt:///topic@name")]
    [InlineData("mqtt:alice@example.com", "mqtt:alice@example.com")]
    [InlineData("https://host/a@b", "https://host/a@b")]
    public void RedactionIsTheSameAsPythons(string given, string expected)
    {
        Assert.Equal(expected, HubEndpoints.RedactedCredentials(given));
        // The strings inside a hub or client map go through the same function.
        var map = new System.Text.Json.Nodes.JsonObject { ["spec"] = new System.Text.Json.Nodes.JsonObject { ["note"] = given } };
        JsonUtil.RedactSecretsInPlace(map);
        Assert.Equal(expected, (string?)map["spec"]!["note"]);
    }

    [Theory]
    [InlineData("""{"defaultPort":"","port":5681}""", 5681)]
    [InlineData("""{"default_port":"","defaultPort":5681}""", 5681)]
    [InlineData("""{"defaultPort":null,"port":5681}""", 5681)]
    [InlineData("""{"defaultPort":"  ","port":5681}""", 5681)]
    [InlineData("""{"defaultPort":"  "}""", 5679)]
    [InlineData("""{"hub_http_port":5682,"port":"5681"}""", 5681)]
    [InlineData("""{"defaultPort":0,"port":5681}""", 5679)]
    public void ABlankPortHidesNoOther(string fields, int expected) =>
        Assert.Equal(expected, WithPort(fields).DefaultPort);

    [Theory]
    [InlineData("""{"defaultPort":"nope","port":5681}""")]
    [InlineData("""{"port":{}}""")]
    public void APortThatIsNoNumberIsRefused(string fields) =>
        Assert.Throws<ThalovantIdentityException>(() => WithPort(fields));

    private static ThalovantIdentity WithPort(string fields)
    {
        var json = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(fields)!;
        json["access_key"] = "k";
        json["password"] = "p";
        json["site_id"] = "s";
        json["default_master"] = "wss://hub.example";
        return new ThalovantIdentity(json);
    }
}
