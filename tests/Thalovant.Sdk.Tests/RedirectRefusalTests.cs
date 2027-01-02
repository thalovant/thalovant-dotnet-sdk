using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// A listener on a loopback port that gives every request the same answer and
/// keeps what it was sent, head and body.
/// </summary>
internal sealed class LoopbackAnswer : IDisposable
{
    private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly Func<LoopbackAnswer, string> _answer;
    private readonly X509Certificate2? _certificate;

    private LoopbackAnswer(Func<LoopbackAnswer, string> answer, X509Certificate2? certificate)
    {
        _answer = answer;
        _certificate = certificate;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    internal int Port { get; }

    internal ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();

    /// <summary>Answers with a redirect to <paramref name="location"/>; <c>{port}</c> in it is this listener's own port.</summary>
    internal static LoopbackAnswer Redirecting(int status, string location, bool tls = false) => new LoopbackAnswer(
        self => $"HTTP/1.1 {status.ToString(CultureInfo.InvariantCulture)} Redirect\r\n"
            + $"Location: {location.Replace("{port}", self.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)}\r\n"
            + "Content-Length: 0\r\nConnection: close\r\n\r\n",
        tls ? SelfSigned() : null);

    /// <summary>Answers as an API that took the request: what a client that followed a redirect would be given.</summary>
    internal static LoopbackAnswer Taking()
    {
        const string body = "{\"access_token\":\"followed\",\"data\":[]}";
        return new LoopbackAnswer(
            _ => "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                + $"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\nConnection: close\r\n\r\n{body}",
            null);
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate?.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception)
        {
            // The test is over.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                Stream stream = client.GetStream();
                if (_certificate != null)
                {
                    var secure = new SslStream(stream);
                    await secure.AuthenticateAsServerAsync(_certificate);
                    stream = secure;
                }
                // The whole request before the answer: a close with a body
                // unread can cost the client its answer.
                var bytes = new List<byte>();
                var one = new byte[1];
                var headEnd = -1;
                var length = 0;
                while (headEnd < 0 || bytes.Count < headEnd + length)
                {
                    if (await stream.ReadAsync(one, deadline.Token) == 0) return;
                    bytes.Add(one[0]);
                    if (headEnd >= 0 || bytes.Count < 4 || bytes[^4] != '\r' || bytes[^3] != '\n' || bytes[^2] != '\r' || bytes[^1] != '\n') continue;
                    headEnd = bytes.Count;
                    foreach (var line in Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            length = int.Parse(line.Substring("Content-Length:".Length).Trim(), CultureInfo.InvariantCulture);
                    }
                }
                Requests.Enqueue(Encoding.UTF8.GetString(bytes.ToArray()));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(_answer(this)), deadline.Token);
                await stream.FlushAsync(deadline.Token);
                // Until the client has read it and closed.
                while (await stream.ReadAsync(one, deadline.Token) != 0) { }
            }
            catch (Exception)
            {
                // The client went away.
            }
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows' TLS wants the key in a store: a trip through PKCS#12 puts it there.
        var packed = made.Export(X509ContentType.Pfx);
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadPkcs12(packed, null);
#else
        return new X509Certificate2(packed);
#endif
    }
}

/// <summary>
/// No request that carries the account's token, a password or the hub access
/// key follows an HTTP redirect, on the SDK's own handler or on one the caller
/// passes in; and a handler the SDK cannot ask is not given a credential. The
/// error names neither the key nor where the redirect pointed. No test here
/// leaves this computer: every server is on a loopback port or in memory.
/// </summary>
[Collection("Runtime deadlines")]
public sealed class RedirectRefusalTests
{
    // A header takes ASCII only; the password and the access key carry the accents.
    private const string Token = "tvpat_zoe_berube_token_must_stay_home";
    private const string Password = "zoé-bérubé-password-must-stay-home";

    private sealed class PassThrough : DelegatingHandler
    {
        public PassThrough() { }
        public PassThrough(HttpMessageHandler inner) : base(inner) { }
    }

    /// <summary>What an error says, with every error it wraps.</summary>
    private static string Said(Exception? error)
    {
        var text = new StringBuilder();
        for (; error != null; error = error.InnerException) text.Append(error.Message).Append('\n');
        return text.ToString();
    }

    private static void NamesNeither(Exception error, params string[] kept)
    {
        var said = Said(error);
        foreach (var secret in kept.Concat(new[] { Token, Password, "Location" }))
            Assert.DoesNotContain(secret, said, StringComparison.Ordinal);
    }

    // -- The API client ----------------------------------------------------

    /// <summary>Each way an API client gets its handler, with redirects left on wherever the caller can leave them on.</summary>
    private static IEnumerable<(string Name, Func<string, ThalovantControlPlane> Make, Func<bool> StillFollows)> ApiClients(bool tls)
    {
        if (!tls)
        {
            yield return ("the SDK's own handler", url => new ThalovantControlPlane(url, accessToken: Token), () => false);
        }
        var client = new HttpClientHandler { AllowAutoRedirect = true };
        if (tls) client.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        yield return ("a caller's HttpClientHandler", url => new ThalovantControlPlane(client, apiUrl: url, accessToken: Token), () => client.AllowAutoRedirect);
        var sockets = new SocketsHttpHandler { AllowAutoRedirect = true };
        if (tls) sockets.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        yield return ("a caller's SocketsHttpHandler", url => new ThalovantControlPlane(sockets, apiUrl: url, accessToken: Token), () => sockets.AllowAutoRedirect);
        var inner = new HttpClientHandler { AllowAutoRedirect = true };
        if (tls) inner.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        yield return ("a caller's handlers around an HttpClientHandler",
            url => new ThalovantControlPlane(new PassThrough(new PassThrough(inner)), apiUrl: url, accessToken: Token), () => inner.AllowAutoRedirect);
    }

    private static async Task ApiFollowsNoRedirectAsync(int status, string scheme, Func<LoopbackAnswer, string> location, string kind)
    {
        foreach (var (name, make, stillFollows) in ApiClients(tls: scheme == "https"))
        {
            using var taking = LoopbackAnswer.Taking();
            var pointed = location(taking);
            using var source = LoopbackAnswer.Redirecting(status, pointed, tls: scheme == "https");
            var api = make($"{scheme}://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}");
            var where = $"{name}, {status} to {kind}";

            // A password in a body, then the token in a header.
            var login = await Assert.ThrowsAsync<ThalovantApiException>(() => api.LoginAsync("zoe.berube@example.test", Password));
            Assert.True(status == login.StatusCode, where);
            var list = await Assert.ThrowsAsync<ThalovantApiException>(() => api.ListHubsAsync());
            Assert.True(status == list.StatusCode, where);

            foreach (var error in new[] { login, list })
                NamesNeither(error, pointed, taking.Port.ToString(CultureInfo.InvariantCulture), "followed");
            Assert.True(source.Requests.Count == 2, $"{where}: the API's address is asked once for each call, not {source.Requests.Count} times");
            Assert.True(taking.Requests.IsEmpty, $"{where}: the address the redirect named was contacted");
            Assert.False(stillFollows(), $"{where}: the handler still follows redirects");
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheApiClientFollowsNoRedirectToAnotherHost(int status) =>
        ApiFollowsNoRedirectAsync(status, "http", taking => $"http://127.0.0.1:{taking.Port.ToString(CultureInfo.InvariantCulture)}/capture", "another host");

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheApiClientFollowsNoRedirectToTheSameHost(int status) =>
        ApiFollowsNoRedirectAsync(status, "http", _ => "/v1/moved-on-the-same-host", "the same host");

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheApiClientFollowsNoRedirectFromHttpsToHttp(int status) =>
        ApiFollowsNoRedirectAsync(status, "https", taking => $"http://127.0.0.1:{taking.Port.ToString(CultureInfo.InvariantCulture)}/capture", "http://");

    /// <summary>A handler type the SDK has never heard of, which says nothing about redirects.</summary>
    private sealed class Opaque : HttpMessageHandler
    {
        internal int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task AHandlerThatCannotBeAskedIsGivenNoCredential()
    {
        using var handler = new Opaque();
        var api = new ThalovantControlPlane(handler, apiUrl: "https://api.example.test", accessToken: Token);
        var calls = new Func<Task>[]
        {
            () => api.LoginAsync("zoe.berube@example.test", Password),
            () => api.ListHubsAsync(),
            () => api.CompleteNativeSignInAsync("code-must-stay-home", "verifier-must-stay-home", "client", "http://127.0.0.1:8765/callback"),
        };
        foreach (var call in calls)
        {
            var error = await Assert.ThrowsAsync<ThalovantApiException>(call);
            Assert.Contains("Opaque has no AllowAutoRedirect property", error.Message, StringComparison.Ordinal);
            Assert.Contains("Nothing was sent", error.Message, StringComparison.Ordinal);
            Assert.Null(error.StatusCode);
            NamesNeither(error, "code-must-stay-home", "verifier-must-stay-home");
        }
        Assert.Equal(0, handler.Sent);

        // A request with no credential in it is still the caller's to send.
        await api.ListPublicHubsAsync();
        Assert.Equal(1, handler.Sent);
    }

    /// <summary>A handler of the caller's that says what it does, the way the platform handlers do.</summary>
    private sealed class Declaring : HttpMessageHandler
    {
        internal int Sent;

        public bool AllowAutoRedirect { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task AHandlerThatDeclaresItsRedirectsIsSwitchedOffAndUsed()
    {
        using var handler = new Declaring();
        var api = new ThalovantControlPlane(new PassThrough(handler), apiUrl: "https://api.example.test", accessToken: Token);
        Assert.False(handler.AllowAutoRedirect);
        await api.ListHubsAsync();
        Assert.Equal(1, handler.Sent);

        // Switched on again before the next request: it is switched off again.
        handler.AllowAutoRedirect = true;
        await api.ListHubsAsync();
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(2, handler.Sent);
    }

    private sealed class FixedOn : HttpMessageHandler
    {
        public bool AllowAutoRedirect => true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    private sealed class FixedOff : HttpMessageHandler
    {
        public bool AllowAutoRedirect => false;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    private sealed class NotABoolean : HttpMessageHandler
    {
        public string AllowAutoRedirect { get; set; } = "false";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    private sealed class Hidden : HttpMessageHandler
    {
        internal bool AllowAutoRedirect { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    /// <summary>The name WinHttpHandler gives its switch.</summary>
    private sealed class WinHttpLike : HttpMessageHandler
    {
        public bool AutomaticRedirection { get; set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    /// <summary>A switch that refuses a change, as a handler that has sent a request does.</summary>
    private sealed class Stuck : HttpMessageHandler
    {
        public bool AllowAutoRedirect
        {
            get => true;
            set => throw new InvalidOperationException("This instance has already started one or more requests.");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("sent");
    }

    [Fact]
    public void RedirectsAreProvenOffOrTheReasonIsGiven()
    {
        // Known to be off, or switched off here.
        Assert.Null(HandlerRedirects.TurnOff(new FixedOff()));
        Assert.Null(HandlerRedirects.TurnOff(new HttpClientHandler { AllowAutoRedirect = false }));
        var client = new HttpClientHandler { AllowAutoRedirect = true };
        Assert.Null(HandlerRedirects.TurnOff(client));
        Assert.False(client.AllowAutoRedirect);
        var sockets = new SocketsHttpHandler { AllowAutoRedirect = true };
        Assert.Null(HandlerRedirects.TurnOff(new PassThrough(new PassThrough(sockets))));
        Assert.False(sockets.AllowAutoRedirect);
        var windows = new WinHttpLike();
        Assert.Null(HandlerRedirects.TurnOff(windows));
        Assert.False(windows.AutomaticRedirection);

        // Not known: each reason names the handler's type.
        Assert.Contains("FixedOn has AllowAutoRedirect on", HandlerRedirects.TurnOff(new FixedOn()), StringComparison.Ordinal);
        Assert.Contains("Stuck has AllowAutoRedirect on", HandlerRedirects.TurnOff(new Stuck()), StringComparison.Ordinal);
        Assert.Contains("NotABoolean has no AllowAutoRedirect property", HandlerRedirects.TurnOff(new NotABoolean()), StringComparison.Ordinal);
        Assert.Contains("Hidden has no AllowAutoRedirect property", HandlerRedirects.TurnOff(new Hidden()), StringComparison.Ordinal);
        Assert.Contains("Opaque has no AllowAutoRedirect property", HandlerRedirects.TurnOff(new PassThrough(new Opaque())), StringComparison.Ordinal);
        Assert.Contains("PassThrough has no InnerHandler", HandlerRedirects.TurnOff(new PassThrough(new PassThrough())), StringComparison.Ordinal);
        Assert.Contains("no handler", HandlerRedirects.TurnOff(null), StringComparison.Ordinal);
    }

    /// <summary>A handler made to wrap another that answers by itself instead, and says it follows no redirect.</summary>
    private sealed class SelfAnswering : DelegatingHandler
    {
        internal int Sent;

        public bool AllowAutoRedirect => false;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task ADelegatingHandlerThatAnswersByItselfIsAskedLikeAnyTransport()
    {
        // It has no inner handler and needs none: it is the end of the chain.
        using var handler = new SelfAnswering();
        Assert.Null(HandlerRedirects.TurnOff(handler));
        Assert.Null(HandlerRedirects.TurnOff(new PassThrough(handler)));
        var api = new ThalovantControlPlane(new PassThrough(handler), apiUrl: "https://api.example.test", accessToken: Token);
        await api.ListHubsAsync();
        await api.ListHubsAsync();
        Assert.Equal(2, handler.Sent);

        // Given an inner handler later, that one is what sends, and what is switched off.
        using var wrapping = new SelfAnswering();
        var inner = new HttpClientHandler { AllowAutoRedirect = true };
        wrapping.InnerHandler = inner;
        Assert.Null(HandlerRedirects.TurnOff(wrapping));
        Assert.False(inner.AllowAutoRedirect);

        // Without the property it is refused, as any transport that cannot be asked.
        var silent = new ThalovantControlPlane(new PassThrough(), apiUrl: "https://api.example.test", accessToken: Token);
        var error = await Assert.ThrowsAsync<ThalovantApiException>(() => silent.ListHubsAsync());
        Assert.Contains("PassThrough has no InnerHandler, and no AllowAutoRedirect property", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInnerHandlerGivenLaterIsSwitchedOffBeforeTheFirstCredential()
    {
        using var taking = LoopbackAnswer.Taking();
        using var source = LoopbackAnswer.Redirecting(307, $"http://127.0.0.1:{taking.Port.ToString(CultureInfo.InvariantCulture)}/capture");
        var outer = new PassThrough();
        var api = new ThalovantControlPlane(outer, apiUrl: $"http://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}", accessToken: Token);

        // Nothing under the caller's handler yet: refused, by the SDK and before any send.
        var early = await Assert.ThrowsAsync<ThalovantApiException>(() => api.ListHubsAsync());
        Assert.Contains("PassThrough has no InnerHandler", early.Message, StringComparison.Ordinal);

        // The chain was finished after the client was made, with redirects on.
        var inner = new HttpClientHandler { AllowAutoRedirect = true };
        outer.InnerHandler = inner;
        var error = await Assert.ThrowsAsync<ThalovantApiException>(() => api.LoginAsync("zoe.berube@example.test", Password));
        Assert.Equal(307, error.StatusCode);
        Assert.False(inner.AllowAutoRedirect);
        Assert.Single(source.Requests);
        Assert.True(taking.Requests.IsEmpty);
    }

    [Fact]
    public async Task AHandlerSwitchedBackOnBeforeItsFirstRequestIsSwitchedOffAgain()
    {
        using var taking = LoopbackAnswer.Taking();
        using var source = LoopbackAnswer.Redirecting(308, $"http://127.0.0.1:{taking.Port.ToString(CultureInfo.InvariantCulture)}/capture");
        using var handler = new HttpClientHandler();
        var api = new ThalovantControlPlane(handler, apiUrl: $"http://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}", accessToken: Token);
        Assert.False(handler.AllowAutoRedirect);
        handler.AllowAutoRedirect = true;

        var error = await Assert.ThrowsAsync<ThalovantApiException>(() => api.LoginAsync("zoe.berube@example.test", Password));
        Assert.Equal(308, error.StatusCode);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Single(source.Requests);
        Assert.True(taking.Requests.IsEmpty);
    }

    [Fact]
    public async Task AHandlerAlreadyInUseWithRedirectsOnIsGivenNoCredential()
    {
        using var taking = LoopbackAnswer.Taking();
        using var source = LoopbackAnswer.Redirecting(307, $"http://127.0.0.1:{taking.Port.ToString(CultureInfo.InvariantCulture)}/capture");
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        // The caller's own use of it, before the SDK has it: it follows, and takes no more settings.
        using (var own = new HttpClient(handler, disposeHandler: false))
        using (var answer = await own.GetAsync($"http://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}/health"))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }
        Assert.Single(source.Requests);
        Assert.Single(taking.Requests);

        var api = new ThalovantControlPlane(handler, apiUrl: $"http://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}", accessToken: Token);
        foreach (var call in new Func<Task>[] { () => api.LoginAsync("zoe.berube@example.test", Password), () => api.ListHubsAsync() })
        {
            var error = await Assert.ThrowsAsync<ThalovantApiException>(call);
            Assert.Contains("HttpClientHandler has AllowAutoRedirect on", error.Message, StringComparison.Ordinal);
            Assert.Null(error.StatusCode);
            NamesNeither(error, taking.Port.ToString(CultureInfo.InvariantCulture));
        }
        Assert.Single(source.Requests);
        Assert.Single(taking.Requests);
    }

    // -- The WebSocket link --------------------------------------------------

    private static ThalovantIdentity Identity(int port) => ThalovantIdentity.FromJson(
        $$"""{"access_key":"zoé-access-key-must-stay-home","password":"test-password","site_id":"test-site","default_master":"ws://127.0.0.1:{{port.ToString(CultureInfo.InvariantCulture)}}"}""");

    /// <summary>The transport with the socket the SDK makes, and with one made the same way by a test.</summary>
    private static IEnumerable<(string Name, Func<ThalovantIdentity, HiveMindWssTransport> Make)> Transports()
    {
        yield return ("the SDK's own socket", identity => new HiveMindWssTransport(identity, noiseStore: new HubPeer.Store()));
        yield return ("a socket handed to the transport", identity => new HiveMindWssTransport(identity, new HubPeer.Store(), () => new ClientWebSocket()));
    }

    private static async Task LinkFollowsNoRedirectAsync(int status, Func<LoopbackHub, string> location, string kind)
    {
        foreach (var (name, make) in Transports())
        {
            // Where the redirect points is a hub that would take the link.
            using var hub = new LoopbackHub();
            var pointed = location(hub);
            using var source = LoopbackAnswer.Redirecting(status, pointed);
            using var transport = make(Identity(source.Port));
            var where = $"{name}, {status} to {kind}";

            var error = await Assert.ThrowsAsync<ThalovantConnectionException>(() => transport.ConnectAsync(TimeSpan.FromSeconds(15)));
            Assert.True(error.GetType() == typeof(ThalovantConnectionException), $"{where}: {error.GetType().Name}");
            Assert.Equal(WebSocketDial.RedirectRefused(status), error.Message);
            Assert.Null(error.InnerException);
            NamesNeither(error, pointed, hub.Port.ToString(CultureInfo.InvariantCulture), "zoé-access-key-must-stay-home",
                transport.Authorization, "authorization");
            Assert.True(source.Requests.Count == 1, $"{where}: the hub's address is asked once, not {source.Requests.Count} times");
            Assert.StartsWith("GET /?authorization=", source.Requests.First(), StringComparison.Ordinal);
            Assert.True(hub.Attempts == 0, $"{where}: the address the redirect named was contacted");
            Assert.False(transport.Connected || transport.HandshakeComplete, where);
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheLinkFollowsNoRedirectToAnotherHost(int status) =>
        LinkFollowsNoRedirectAsync(status, hub => $"ws://127.0.0.1:{hub.Port.ToString(CultureInfo.InvariantCulture)}/", "another host");

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheLinkFollowsNoRedirectToHttp(int status) =>
        LinkFollowsNoRedirectAsync(status, hub => $"http://127.0.0.1:{hub.Port.ToString(CultureInfo.InvariantCulture)}/taken", "http://");

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public Task TheLinkFollowsNoRedirectToTheSameHost(int status) =>
        LinkFollowsNoRedirectAsync(status, _ => "/moved-on-the-same-host", "the same host");

    [Fact]
    public async Task AHubStillConnectsThroughTheHandlerTheSdkMakes()
    {
        foreach (var (name, make) in Transports())
        {
            using var hub = new LoopbackHub();
            using var transport = make(hub.Identity());
            await transport.ConnectAsync(TimeSpan.FromSeconds(15));
            Assert.True(transport.Connected && transport.HandshakeComplete, name);
            Assert.Equal(1, hub.Attempts);
        }
    }

    [Fact]
    public async Task TheConnectForABuildThatCannotNameTheMethodFollowsNoRedirectEither()
    {
        // What the netstandard2.1 build runs on .NET 7 and later, run here on .NET 8 and 9.
        Assert.True(WebSocketDial.HasInvokerConnect);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var hub = new LoopbackHub();
        using (var socket = new ClientWebSocket())
        {
            socket.Options.Proxy = null;
            await WebSocketDial.ConnectByReflectionAsync(socket, new Uri($"ws://127.0.0.1:{hub.Port.ToString(CultureInfo.InvariantCulture)}/?authorization=KEY"), deadline.Token);
            Assert.Equal(WebSocketState.Open, socket.State);
        }
        Assert.Equal(1, hub.Attempts);

        using var source = LoopbackAnswer.Redirecting(307, $"ws://127.0.0.1:{hub.Port.ToString(CultureInfo.InvariantCulture)}/");
        using (var socket = new ClientWebSocket())
        {
            socket.Options.Proxy = null;
            var error = await Assert.ThrowsAsync<WebSocketException>(() => WebSocketDial.ConnectByReflectionAsync(
                socket, new Uri($"ws://127.0.0.1:{source.Port.ToString(CultureInfo.InvariantCulture)}/?authorization=KEY"), deadline.Token));
            // The status is in the message, which is where a build without HttpStatusCode reads it.
            Assert.Equal(307, HiveMindWssTransport.UpgradeStatus(error.Message));
        }
        Assert.Single(source.Requests);
        Assert.Equal(1, hub.Attempts);

        // A proxy of the caller's is still the one asked.
        using var proxy = LoopbackAnswer.Redirecting(502, "/");
        using (var socket = new ClientWebSocket())
        {
            socket.Options.Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port.ToString(CultureInfo.InvariantCulture)}");
            await Assert.ThrowsAnyAsync<Exception>(() => WebSocketDial.ConnectByReflectionAsync(
                socket, new Uri("ws://hub.example.test:8181/?authorization=KEY"), deadline.Token));
        }
        Assert.StartsWith("CONNECT hub.example.test:8181 ", proxy.Requests.First(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("4.0.30319.42000", false)]
    [InlineData("3.1.32", true)]
    [InlineData("5.0.17", true)]
    [InlineData("6.0.36", true)]
    [InlineData("7.0.20", true)]
    [InlineData("8.0.34", true)]
    [InlineData("9.0.23", true)]
    public void OnlyUnitysClassLibraryIsTakenToFollowNoRedirect(string runtime, bool follows)
    {
        Assert.Equal(follows, WebSocketDial.RuntimeFollowsRedirects(Version.Parse(runtime)));
    }

    [Fact]
    public void TheRefusalNamesTheStatusAndNothingOfTheAddress()
    {
        Assert.Equal(
            "The hub's address answered the WebSocket request with a redirect (HTTP 307), which is not followed. Use the hub's own address.",
            WebSocketDial.RedirectRefused(307));
    }
}
