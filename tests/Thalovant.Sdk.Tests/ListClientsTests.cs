using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// <see cref="ThalovantControlPlane.ListClientsAsync"/> against the Python
/// reference's <c>list_clients</c> (<c>src/thalovant/control.py</c>): one
/// <c>GET /v1/clients</c> with the bearer token, <c>limit</c> always sent,
/// <c>hub_id</c>, <c>cursor</c> and <c>owner_id</c> only when not blank,
/// <c>include_spec=false</c> only when the spec is not wanted, and the answer
/// handed back whole.
/// </summary>
public sealed class ListClientsTests
{
    private readonly StubHttpMessageHandler _handler = new StubHttpMessageHandler();
    private readonly ThalovantControlPlane _api;

    public ListClientsTests()
    {
        _api = new ThalovantControlPlane(apiUrl: "https://api.example.com/v1", httpMessageHandler: _handler);
    }

    private StubHttpMessageHandler.RecordedRequest Only()
    {
        Assert.Single(_handler.Requests);
        return _handler.Requests[0];
    }

    [Fact]
    public async Task DefaultsSendOnlyTheLimitWithTheBearerToken()
    {
        _api.AccessToken = "token";
        await _api.ListClientsAsync();
        var request = Only();
        Assert.Equal("GET", request.Method);
        Assert.Equal("https://api.example.com/v1/clients?limit=100", request.Url.AbsoluteUri);
        Assert.Equal("Bearer token", request.Header("Authorization"));
        Assert.Null(request.Body);
    }

    [Fact]
    public async Task EveryFilterIsSentInTheReferenceOrder()
    {
        _api.AccessToken = "token";
        await _api.ListClientsAsync(hubId: "hub-1", limit: 25, cursor: "abc", ownerId: "owner-1", includeSpec: false);
        Assert.Equal(
            "https://api.example.com/v1/clients?limit=25&hub_id=hub-1&cursor=abc&owner_id=owner-1&include_spec=false",
            Only().Url.AbsoluteUri);
    }

    [Fact]
    public async Task ASpecThatIsWantedSendsNoIncludeSpec()
    {
        _api.AccessToken = "token";
        await _api.ListClientsAsync(hubId: "hub-1", includeSpec: true);
        Assert.Equal("https://api.example.com/v1/clients?limit=100&hub_id=hub-1", Only().Url.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankFilterIsNotSent(string? blank)
    {
        _api.AccessToken = "token";
        await _api.ListClientsAsync(hubId: blank, cursor: blank, ownerId: blank);
        Assert.Equal("https://api.example.com/v1/clients?limit=100", Only().Url.AbsoluteUri);
    }

    [Fact]
    public async Task AFilterIsEscapedNotTrimmed()
    {
        _api.AccessToken = "token";
        await _api.ListClientsAsync(hubId: " hub 1&x=y", cursor: "a/b+c=");
        Assert.Equal(
            "https://api.example.com/v1/clients?limit=100&hub_id=%20hub%201%26x%3Dy&cursor=a%2Fb%2Bc%3D",
            Only().Url.AbsoluteUri);
    }

    [Fact]
    public async Task TheAnswerComesBackWhole()
    {
        // No field of the list is named by the reference, so none is read here:
        // whatever object the API sends is what the caller gets.
        const string answer = """{"anything": [{"name": "Cuisine de Zoé Bérubé", "kept": true}], "more": null}""";
        _api.AccessToken = "token";
        _handler.Enqueue(body: answer);
        var listed = await _api.ListClientsAsync();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(answer), listed));
    }

    [Fact]
    public async Task AnEmptyAnswerIsAnEmptyObject()
    {
        _api.AccessToken = "token";
        _handler.Enqueue(body: "");
        Assert.Empty(await _api.ListClientsAsync());
    }

    [Fact]
    public async Task WithoutATokenNothingIsSent()
    {
        var error = await Assert.ThrowsAsync<ThalovantApiException>(() => _api.ListClientsAsync());
        Assert.Equal("Missing Thalovant API access token.", error.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ARefusalIsTheUsualApiError()
    {
        _api.AccessToken = "token";
        _handler.Enqueue(404, """{"detail": "Hub not found"}""");
        var missing = await Assert.ThrowsAsync<ThalovantApiException>(() => _api.ListClientsAsync(hubId: "missing"));
        Assert.Equal(404, missing.StatusCode);
        Assert.Equal("Hub not found", missing.Detail);

        _handler.Enqueue(401, """{"detail": "Not authenticated"}""");
        var signedOut = await Assert.ThrowsAsync<ThalovantAuthenticationException>(() => _api.ListClientsAsync());
        Assert.Equal(401, signedOut.StatusCode);

        _handler.Enqueue(429, """{"detail": "Too many requests"}""");
        await Assert.ThrowsAsync<ThalovantRateLimitedException>(() => _api.ListClientsAsync());
    }

    [Fact]
    public async Task AnAnswerThatIsNoObjectIsRefused()
    {
        _api.AccessToken = "token";
        _handler.Enqueue(body: "[]");
        var error = await Assert.ThrowsAsync<ThalovantApiException>(() => _api.ListClientsAsync());
        Assert.Equal("Thalovant API returned an unexpected response shape.", error.Message);
    }
}
