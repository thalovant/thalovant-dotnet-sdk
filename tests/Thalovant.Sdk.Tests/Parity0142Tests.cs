using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// The six changes of thalovant-python-sdk 0.14.2 (<c>docs/0.14.2-porting.md</c>
/// there, reference digest 1c4d9d53a07d), each with the test that says where
/// this SDK stands. The shared <c>api-error-vectors.json</c> cases run in
/// <see cref="ApiErrorVectorTests"/>.
/// </summary>
public sealed class Parity0142Tests {
    private static ThalovantApiException Error(int status, string body) => ThalovantControlPlane.ApiError(status, body);

    // 1. api-errors: the sentence falls back to `message`.

    [Fact]
    public void TheSentenceIsTheMessageWhenThereIsNoDetail() {
        var intercom = Error(403, """{"code": "urgent_scope_required", "message": "Urgent announcements need the intercom:urgent scope."}""");
        Assert.Equal("urgent_scope_required", intercom.ErrorCode);
        Assert.Equal("Urgent announcements need the intercom:urgent scope.", intercom.Detail);

        // Inside FastAPI's envelope too.
        Assert.Equal("Zoé Bérubé is busy.", Error(409, """{"detail": {"code": "intercom_urgent_busy", "message": "Zoé Bérubé is busy."}}""").Detail);
        // A detail sentence still wins, wherever the message is.
        Assert.Equal("the detail", Error(409, """{"detail": "the detail", "message": "the message"}""").Detail);
        Assert.Equal("the nested detail", Error(409, """{"message": "the message", "detail": {"detail": "the nested detail"}}""").Detail);
        Assert.Equal("the message", Error(409, """{"message": "the message", "detail": {"message": "the nested message"}}""").Detail);
        // A blank message is no sentence.
        Assert.Null(Error(409, """{"message": "  \n", "code": "x"}""").Detail);
        // A message that is not a string is none.
        Assert.Null(Error(409, """{"message": 5}""").Detail);
    }

    // 2. api-errors: `fields`, and an empty top-level list wins.

    [Fact]
    public void AnEmptyFieldsListAtTheTopWinsOverTheOneInsideDetail() {
        Assert.Empty(Error(422, """{"fields": [], "detail": {"fields": ["secret_a"]}}""").Fields);
        Assert.Equal(new[] { "top" }, Error(422, """{"fields": ["top"], "detail": {"fields": ["inner"]}}""").Fields);
        Assert.Equal(new[] { "inner" }, Error(422, """{"detail": {"fields": ["inner", 7, null, "again"]}}""").Fields.Take(1));
        Assert.Equal(new[] { "inner", "again" }, Error(422, """{"detail": {"fields": ["inner", 7, null, "again"]}}""").Fields);
        // Not a list: names nothing at the top, so the list inside detail is read.
        Assert.Equal(new[] { "inner" }, Error(422, """{"fields": "top", "detail": {"fields": ["inner"]}}""").Fields);
        Assert.Empty(Error(422, """{"fields": {"a": "b"}}""").Fields);
    }

    [Fact]
    public void TheVendoredVectorsExpectFieldsInEveryCase() {
        var cases = JsonNode.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "api-error-vectors.json")))!["cases"]!.AsArray();
        Assert.All(cases, item => Assert.NotNull(item!["expect"]!["fields"]));
    }

    // 3. intercom: an error keeps no `input` or `ctx`. This SDK has no intercom
    // route (contracts/sdk-parity.json records `intercom` as not-applicable), so
    // there is no error body of that kind to scrub; this pins the absence, so
    // adding a route is a decision that has to bring the scrub with it.

    [Fact]
    public void ThisSdkHasNoIntercomRouteToScrub() {
        var names = typeof(ThalovantControlPlane).Assembly.GetTypes()
            .Where(type => type.IsPublic)
            .SelectMany(type => type.GetMethods().Select(method => type.Name + "." + method.Name));
        Assert.DoesNotContain(names, name => name.Contains("Intercom", StringComparison.OrdinalIgnoreCase));
    }

    // 4. An unreachable API keeps no transport cause.

    private sealed class Failing : HttpMessageHandler {
        /// <summary>It opens no connection, so it follows no redirect; the SDK asks a handler it does not know.</summary>
        public bool AllowAutoRedirect { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused", new InvalidOperationException("the request, and Zoé Bérubé's announcement"));
    }

    [Fact]
    public async Task AnApiThatNeverAnsweredKeepsNoTransportError() {
        using var handler = new Failing();
        var api = new ThalovantControlPlane(handler, apiUrl: "https://api.example.test", accessToken: "synthetic-token");
        var error = await Assert.ThrowsAsync<ThalovantApiUnreachableException>(() => api.GetHubAsync("hub-1"));
        Assert.Null(error.InnerException);
        Assert.Contains("connection refused", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("announcement", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.StatusCode);
        Assert.Null(error.Detail);
    }

    // 5. Native sign-in compares the port.

    [Fact]
    public void ACallbackMustReachTheRedirectUrisPort() {
        var begun = NativeSignIn.Begin("app", "https://app.example.test:8443/auth");
        string Callback(string authority) => $"https://{authority}/auth?code=abc&state={begun.State}";
        Assert.Equal("abc", begun.CodeFrom(Callback("app.example.test:8443")));
        Assert.Null(begun.CodeFrom(Callback("app.example.test:9443")));
        Assert.Null(begun.CodeFrom(Callback("app.example.test")));
        Assert.Null(begun.CodeFrom(Callback("app.example.test:443")));

        // The scheme's default port, written or left out, is the same port.
        var plain = NativeSignIn.Begin("app", "https://app.example.test/auth");
        string Plain(string authority) => $"https://{authority}/auth?code=abc&state={plain.State}";
        Assert.Equal("abc", plain.CodeFrom(Plain("app.example.test")));
        Assert.Equal("abc", plain.CodeFrom(Plain("app.example.test:443")));
        Assert.Null(plain.CodeFrom(Plain("app.example.test:8443")));

        var loopback = NativeSignIn.Begin("app", "http://127.0.0.1:41234/cb");
        Assert.Equal("abc", loopback.CodeFrom($"http://127.0.0.1:41234/cb?code=abc&state={loopback.State}"));
        Assert.Null(loopback.CodeFrom($"http://127.0.0.1:41235/cb?code=abc&state={loopback.State}"));
    }

    // 6. as_dict / ToJsonObject() without secrets: user:password@ out of every URL string, host as written.

    [Theory]
    [InlineData("https://zoe:pw@host.example:99999/x", "https://host.example:99999/x")]
    [InlineData("https:zoe:pw@host.example", "https:host.example")]
    [InlineData("WSS:zoe:pw@host.example:8443/x?q=1", "WSS:host.example:8443/x?q=1")]
    [InlineData("mqtt:zoe@example.com", "mqtt:zoe@example.com")]
    [InlineData("https:host.example/a@b", "https:host.example/a@b")]
    [InlineData("https://zoe:pw@:8443", "https://:8443")]
    [InlineData("https://zoe:pw@[::1/x", "https://[::1/x")]
    [InlineData("https://zoe:pw@[::1]:8443/x?q=a@b#f", "https://[::1]:8443/x?q=a@b#f")]
    [InlineData("//zoe:pw@host.example/x", "//host.example/x")]
    [InlineData("wss://Zoé:Bérubé@HOST.example", "wss://HOST.example")]
    [InlineData("wss://a@b:c@host.example/", "wss://host.example/")]
    [InlineData("wss://host.example", "wss://host.example")]
    [InlineData("wss://host.example/path?next=//x:y@z", "wss://host.example/path?next=//x:y@z")]
    [InlineData("not a url, zoe@host", "not a url, zoe@host")]
    [InlineData("", "")]
    public void OnlyTheUserinfoIsCutAndTheHostIsKeptAsWritten(string given, string expected) {
        Assert.Equal(expected, HubEndpoints.RedactedCredentials(given));
    }

    // Spellings a URL parser accepts though they do not start with scheme://
    // (CodeRabbit on #62): leading whitespace, one slash, backslashes, an upper-case scheme.
    [Theory]
    [InlineData(" https://zoe:sentinel-pw@host.example/x")]
    [InlineData("\thttps://zoe:sentinel-pw@host.example/x")]
    [InlineData("https:/zoe:sentinel-pw@host.example/x")]
    [InlineData("https:\\\\zoe:sentinel-pw@host.example/x")]
    [InlineData("HTTPS://zoe:sentinel-pw@host.example/x")]
    public void ParserAcceptedSpellingsLoseTheirCredentialsToo(string given) {
        var shown = HubEndpoints.RedactedCredentials(given);
        Assert.DoesNotContain("sentinel-pw", shown);
        Assert.DoesNotContain("zoe", shown);
        Assert.Contains("host.example", shown);
    }

    // The copy without tabs and newlines only locates the credentials. After "//" a backslash does
    // not end the authority, whatever the scheme.
    [Theory]
    [InlineData("ht\ttps://zoe:pw@host.example/a\nb", "ht\ttps://host.example/a\nb")]
    [InlineData("https://zoe:\tpw@host.example/a\nb", "https://host.example/a\nb")]
    [InlineData("https://zoe:pw@host.example\\path@x", "https://x")]
    [InlineData("mqtt://zoe:pw\\@host.example/x", "mqtt://host.example/x")]
    [InlineData("mqtts://zoe:pw\\@host.example", "mqtts://host.example")]
    public void TheCutIsMadeInTheOriginalText(string given, string expected) {
        Assert.Equal(expected, HubEndpoints.RedactedCredentials(given));
    }

    [Fact]
    public void TheRedactedFormCutsUserinfoFromEveryUrlStringIncludingOnesThatDoNotParse() {
        var identity = new ThalovantIdentity((JsonObject)JsonNode.Parse("""
        { "access_key": "k", "password": "p", "crypto_key": "c", "site_id": "bridge",
          "default_master": "wss://zoe:LEAK-MASTER@home.example.com:99999", "default_port": 443 }
        """)!);
        var hub = (JsonObject)JsonNode.Parse("""
        { "id": "hub-1", "callback": "//zoe:LEAK-HUB@host.example/x", "urls": ["https://zoe:LEAK-LIST@:8443", "https://zoe:LEAK-V6@[::1/x"] }
        """)!;
        var client = (JsonObject)JsonNode.Parse("""{ "id": "client-1", "callback": "https://zoe:LEAK-CLIENT@cb.example.com:99999" }""")!;
        var result = new BootstrapIdentityResult(identity, hub, client, new SelectedHubEndpoint(HubProtocol.Wss, "wss://zoe:LEAK-SELECTED@host.example:99999"));

        var text = result.ToJsonObject().ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.DoesNotContain("LEAK-", text, StringComparison.Ordinal);
        var shown = result.ToJsonObject();
        Assert.Equal("wss://host.example:99999", (string?)shown["selectedEndpoint"]);
        Assert.Equal("//host.example/x", (string?)shown["hub"]!["callback"]);
        Assert.Equal("https://:8443", (string?)shown["hub"]!["urls"]![0]);
        Assert.Equal("https://[::1/x", (string?)shown["hub"]!["urls"]![1]);
        Assert.Equal("https://cb.example.com:99999", (string?)shown["client"]!["callback"]);
        Assert.Equal("wss://home.example.com:99999", (string?)shown["identity"]!["default_master"]);
        // With secrets it is untouched.
        var raw = result.ToJsonObject(includeSecrets: true);
        Assert.Equal("wss://zoe:LEAK-SELECTED@host.example:99999", (string?)raw["selectedEndpoint"]);
    }
}
