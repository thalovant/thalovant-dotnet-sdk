using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// The parts of the error model the Python reference has beside the shared
/// vectors: <see cref="ThalovantApiException.Fields"/>, a 429 as
/// <see cref="ThalovantRateLimitedException"/> with its wait, and
/// <see cref="ThalovantControlPlane.GetProfileAsync"/>.
/// </summary>
public sealed class ApiErrorModelTests {
    /// <summary>Answers every request with one response and keeps the path it was asked.</summary>
    private sealed class Answering : HttpMessageHandler {
        /// <summary>It opens no connection, so it follows no redirect; the SDK asks a handler it does not know.</summary>
        public bool AllowAutoRedirect { get; set; }
        private readonly int _status;
        private readonly string _body;
        private readonly string? _retryAfter;

        internal string? Path { get; private set; }
        internal string? Authorization { get; private set; }

        internal Answering(int status, string body, string? retryAfter = null) {
            _status = status;
            _body = body;
            _retryAfter = retryAfter;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Path = request.RequestUri!.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(_body));
            content.Headers.TryAddWithoutValidation("Content-Type", _status < 300 ? "application/json" : "application/problem+json");
            var response = new HttpResponseMessage((HttpStatusCode)_status) { Content = content, RequestMessage = request };
            if (_retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", _retryAfter);
            return Task.FromResult(response);
        }
    }

    private static ThalovantControlPlane Plane(HttpMessageHandler handler) =>
        new ThalovantControlPlane(handler, apiUrl: "https://api.example.test", accessToken: "synthetic-token");

    private static async Task<ThalovantApiException> Refusal(int status, string body, string? retryAfter = null) {
        using var handler = new Answering(status, body, retryAfter);
        return await Assert.ThrowsAnyAsync<ThalovantApiException>(() => Plane(handler).GetHubAsync("hub-1"));
    }

    [Fact]
    public async Task FieldsNameWhatARefusalIsAboutAtTheTop() {
        var error = await Refusal(422, """{"code":"bridge_settings_invalid","detail":"Zoé's settings are not valid.","fields":["homeserver",3,"room_id",null]}""");
        Assert.Equal(new[] { "homeserver", "room_id" }, error.Fields);
        Assert.Equal("bridge_settings_invalid", error.ErrorCode);
    }

    [Fact]
    public async Task FieldsAreReadInsideAnObjectDetail() {
        var error = await Refusal(422, """{"detail":{"code":"bridge_secrets_invalid","detail":"Refused.","fields":["bot_token"]}}""");
        Assert.Equal(new[] { "bot_token" }, error.Fields);
    }

    [Fact]
    public async Task FieldsAreEmptyWhenTheBodyNamesNone() {
        Assert.Empty((await Refusal(404, """{"detail":"Not found"}""")).Fields);
        Assert.Empty((await Refusal(422, """{"fields":"homeserver"}""")).Fields);
        Assert.Empty((await Refusal(502, "not json")).Fields);
        Assert.Empty(new ThalovantApiException("local failure").Fields);
    }

    [Fact]
    public async Task ARateLimitIsItsOwnKindAndCarriesTheProblemsWait() {
        var error = await Refusal(429, """{"detail":{"code":"api_token_rate_limited","detail":"Too many calls.","retry_after_seconds":12}}""");
        var limited = Assert.IsType<ThalovantRateLimitedException>(error);
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(12), limited.RetryAfter);
        Assert.Equal("api_token_rate_limited", limited.ErrorCode);
    }

    [Fact]
    public async Task APlainTextRateLimitTakesItsWaitFromTheHeader() {
        var error = await Refusal(429, "Too Many Requests", retryAfter: "7");
        var limited = Assert.IsType<ThalovantRateLimitedException>(error);
        Assert.Equal(TimeSpan.FromSeconds(7), limited.RetryAfter);
        Assert.Null(limited.Problem);
    }

    [Fact]
    public async Task ARateLimitWithNoWaitSaysNone() {
        var error = await Refusal(429, """{"detail":"Slow down"}""");
        Assert.IsType<ThalovantRateLimitedException>(error);
        Assert.Null(error.RetryAfter);
    }

    [Fact]
    public void ARateLimitBuiltByHandStillDefaultsTo429() {
        var error = new ThalovantRateLimitedException("Too many requests.");
        Assert.Equal(429, error.StatusCode);
        Assert.IsAssignableFrom<ThalovantApiException>(error);
    }

    [Fact]
    public async Task ARateLimitNeverPrintsWhatTheBodyEchoed() {
        const string echoed = "Zoé Bérubé a dit : allume la lumière";
        var error = await Refusal(429, "{\"detail\":\"Too many calls.\",\"errors\":[{\"input\":\"" + echoed + "\",\"ctx\":{\"error\":\"" + echoed + "\"}}]}");
        Assert.DoesNotContain(echoed, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(echoed, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProfileReturnsTheSignedInAccount() {
        using var handler = new Answering(200, """{"data":{"id":"00000000-0000-4000-8000-000000000001","email":"zoe.berube@example.test","display_name":"Zoé Bérubé","role":"user","plan":"free"}}""");
        var profile = await Plane(handler).GetProfileAsync();
        Assert.Equal("/v1/users/profile", handler.Path);
        Assert.Equal("Bearer synthetic-token", handler.Authorization);
        Assert.Equal("Zoé Bérubé", (string?)profile["display_name"]);
        Assert.Equal("free", (string?)profile["plan"]);
        Assert.Null(profile.Parent);
    }

    [Fact]
    public async Task GetProfileWithoutADataObjectReturnsTheAnswer() {
        using var handler = new Answering(200, """{"id":"u-1","display_name":"Zoé Bérubé"}""");
        var profile = await Plane(handler).GetProfileAsync();
        Assert.Equal("u-1", (string?)profile["id"]);
    }

    [Fact]
    public async Task GetProfileRefusedIsAnAuthenticationError() {
        using var handler = new Answering(401, """{"status":401,"detail":"Could not validate credentials"}""");
        await Assert.ThrowsAsync<ThalovantAuthenticationException>(() => Plane(handler).GetProfileAsync());
    }
}
