<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/thalovant/.github/main/profile/assets/thalovant-logo-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="https://raw.githubusercontent.com/thalovant/.github/main/profile/assets/thalovant-logo-light.png">
    <img src="https://raw.githubusercontent.com/thalovant/.github/main/profile/assets/thalovant-logo-light.png" alt="Thalovant" width="320">
  </picture>
</p>

# Thalovant .NET SDK

[![CI](https://github.com/thalovant/thalovant-dotnet-sdk/actions/workflows/ci.yml/badge.svg)](https://github.com/thalovant/thalovant-dotnet-sdk/actions/workflows/ci.yml)
[![Licence](https://img.shields.io/github/license/thalovant/thalovant-dotnet-sdk)](LICENSE)
[![Docs](https://img.shields.io/badge/docs-docs.thalovant.com-5c6bc0)](https://docs.thalovant.com/developers/sdks/dotnet/)

.NET SDK for connecting enterprise .NET and Unity apps to Thalovant hubs.

The control API is used to discover hubs and provision a client identity. After
that, the SDK talks directly to the hub data plane over WSS. (HTTPS and MQTTS
data-plane transports are available in the Node and Go SDKs and are not part of
this .NET SDK yet.)

The full guide lives at <https://docs.thalovant.com/developers/sdks/dotnet/>.

## Requirements

- .NET 8 or later (`net8.0`, `net9.0`), or `netstandard2.1` for Unity 2021+. The
  `net8.0` and `net9.0` builds have zero external dependencies; the `netstandard2.1` target only depends on
  `System.Text.Json`.
- A Thalovant account with API access for authenticated control-plane actions.
- A hub id or slug, and a client identity for that hub.

## Install

```bash
dotnet add package Thalovant.Sdk
```

## Quick start

```csharp
using Thalovant;

var api = new ThalovantControlPlane();
await api.LoginAsync("you@example.com", "password");

var result = await api.CreateClientIdentityAsync(
    "hub-id",
    new CreateClientIdentityOptions("dotnet-demo-client"));

using var client = new ThalovantClient(result.Identity);
await client.ConnectAsync();
var reply = await client.AskAsync("Tell me a short clean joke.");
Console.WriteLine(reply.Text);
await client.CloseAsync();
```

Keep `result.Identity` secret: it holds the client credentials the hub trusts,
and the raw hub and client resources carry bootstrap credentials too.
`result.ToJsonObject()` redacts all of them and is safe to log; only
`result.ToJsonObject(includeSecrets: true)` returns the credentials in the
clear, so never log or print that form.

## Documentation

| Topic | Where |
| :--- | :--- |
| Sign in, identities, noise key storage, supported protocol | [.NET SDK guide](https://docs.thalovant.com/developers/sdks/dotnet/) |
| Events, runtime helpers, deadlines, listing what a hub can be asked | [.NET SDK guide](https://docs.thalovant.com/developers/sdks/dotnet/) |
| Provisioning hubs, managing skills, safe configuration updates | [.NET SDK guide](https://docs.thalovant.com/developers/sdks/dotnet/) |
| Control-plane HTTP security, managed sessions, reply claims | [.NET SDK guide](https://docs.thalovant.com/developers/sdks/dotnet/) |
| Product documentation | <https://docs.thalovant.com> |

## Not in the docs yet

### An ask the hub finishes without speaking

A "stop", or a command that only acts, is handled with nothing said.
`AskAsync` and `QueryAsync` throw `ThalovantNoReplyException` for it. It is a
`ThalovantTimeoutException`, so catch it first. When the hub never says it
finished, and there is no speech and no failure event, the deadline throws a
plain `ThalovantTimeoutException`. `HubSession` keeps its connection on a
`ThalovantNoReplyException`, and what the silent turn says about the
conversation is carried into the next ask.

```csharp
try
{
    var reply = await client.AskAsync("stop");
    Console.WriteLine(reply.Text);
}
catch (ThalovantNoReplyException)
{
    // The hub handled it and had nothing to say.
}
catch (ThalovantTimeoutException)
{
    // The hub did not answer in time.
}
```

### What a send that returns means

`EmitAsync`, `ReplyAsync`, `SendUtteranceAsync`, `SendActionAsync`, `SendCodeAsync`
and the hive sends wait for no answer. When one returns, the message was written and
the hub holds the session. It does not say what the hub did with the message: use
`AskAsync` when you need an answer. If you close the client or the session while a send
waits, it returns at once, without the hub's word.

A hub that refuses this client's key does so by closing the connection just after the
first handshake. The send then throws `ThalovantClientKeyRejectedException` (another
refusal is a `ThalovantHubRefusedException`). Do not count on the message: the hub closed
the link it came on. The hub may still have received it, so sending it again is not
known to be safe, and the SDK never does:

```csharp
try
{
    await client.EmitAsync("my.event");
}
catch (ThalovantClientKeyRejectedException refused)
{
    Console.WriteLine($"The hub trusts another key than the one in {refused.KeyFolder}.");
}
```

The first send on a first contact usually takes about 850 ms longer, because a hub that
accepts the key says nothing. It is longer when the program is starved of threads; after
about 11 seconds with no verdict the send throws a `ThalovantConnectionException`.
`HealthcheckAsync` waits and throws the same way. `HiveMindWssTransport.SendAsync` and
`EmitBusAsync`, the layer below, do not wait; read `SessionConfirmed` there.

### Keep a link up through a sleep or a new network

`HubSession.RunAsync` keeps a link up until the session is closed. When the computer
has slept for more than 20 seconds or changed network, it replaces the link at once,
where it used to wait for the operating system to give up on it. A question under
way is not cut: the link is replaced after it.

It looks every 2 seconds at the addresses the computer goes out from, and sends nothing
to do so. Any other address counts: a VPN that changes one of them replaces the link once,
and one that leaves them alone (a split tunnel can) is not noticed. Without `RunAsync`
nothing watches.

In an app that targets `net9.0` or later, a hub that is gone without a word (a power cut, a
router that forgot the connection) is noticed too, within about half a minute. In one that
targets `net8.0`, whatever runtime it runs on, and in Unity it takes a question that goes
unanswered.

```csharp
await using var session = HubSession.ForIdentity(identity);
using var watching = session.OnStateChange(up => Console.WriteLine(up ? "connected" : "disconnected"));
var running = session.RunAsync(); // ends with CloseAsync
```

### No `ws://` to another machine

The access key is part of the hub address the SDK dials, so on a plain `ws://` link
anyone on the path can read it. `ConnectAsync` therefore refuses `ws://` with a
`ThalovantCleartextRefusedException`, before anything is sent, unless the host is
`localhost`, in 127.0.0.0/8 or `::1`. No name is looked up, so another name for this
computer is refused too. Use a `wss://` address. Only on a network you trust:

```csharp
using var client = new ThalovantClient(identity) { AllowCleartext = true };

// Or for every client a session makes:
await using var session = HubSession.ForIdentity(identity, allowCleartext: true);
```

`HubSession.RunAsync` throws this refusal at once instead of retrying it.

### No redirect is followed

The hub address holds the access key, and API requests carry your token or a password.
A redirect would take them to whatever address the answer names, so none is followed:

- **The hub link.** A 3xx answer to the WebSocket request fails `ConnectAsync` with a
  `ThalovantConnectionException` ("... answered the WebSocket request with a redirect
  (HTTP 307), which is not followed. Use the hub's own address."). On .NET 8 and later
  the SDK gives the socket a handler with redirects off; Unity's socket follows none.
  The `netstandard2.1` build refuses to connect on .NET Core 3.x, .NET 5 and .NET 6,
  whose socket follows a redirect and cannot be told not to: run on .NET 8 or later.
- **The API.** A 3xx is a `ThalovantApiException` with that status. On a handler you
  pass in, the SDK switches automatic redirects off, through any `DelegatingHandler`
  (one with no inner handler counts as a handler type of your own).
  A handler type of your own, a test double included, must say that it follows none
  with a public `bool AllowAutoRedirect` property that reads false (one with a setter is
  set to false for you). Without it, a request that carries a token, a password or a
  body throws before anything is sent:

```csharp
sealed class MyTransport : HttpMessageHandler
{
    public bool AllowAutoRedirect => false; // only if it really follows none

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => /* ... */;
}
```

### List the connections of an account

```csharp
var clients = await api.ListClientsAsync(hubId: "hub-id", includeSpec: false);
```

This is `GET /v1/clients`. It returns the API's JSON object as it is, as `GetClientAsync`
does: there is no typed page. `limit` is 100 unless you say otherwise; `cursor` and
`ownerId` are sent only when given. Do not log a list that holds each client's `spec`.

### Sign in through the browser

On a machine with a browser, sign a person in through it. The SDK listens on
`127.0.0.1` on a port the system picks, opens the consent page, and the browser
that approves hands the code back to this computer's `127.0.0.1` (PKCE on a
loopback redirect, RFC 8252). So a link or code sent to someone on another
computer delivers nothing to the sender, which a device code cannot promise.
That is all it promises: a forwarded callback port (`ssh -L`, a port-forwarding
tool) or another user of the same computer can still complete a sign-in.

```csharp
var api = new ThalovantControlPlane();

// The browser where there is one, a device login otherwise.
var signedIn = await api.InteractiveLoginAsync();

// Or force one: LoginMethod.Browser, or LoginMethod.Device.
await api.InteractiveLoginAsync(new InteractiveLoginOptions { Method = LoginMethod.Device });

// Or the browser sign-in on its own, with every option.
await api.BrowserLoginAsync(new BrowserLoginOptions
{
    Scopes = new[] { "hubs:read", "clients:write" }, // none: the API's default
    DeviceName = "Build agent",      // null: thalovant-dotnet-sdk on <hostname>; "": none
    OpenBrowser = true,              // false only prints the URL
    Timeout = TimeSpan.FromMinutes(5),
    Prompt = url => Console.WriteLine(url), // replaces the printed prompt
}); // a CancellationToken may follow the options

await api.RevokeApiTokenAsync(); // signs out, as after a device login
```

| What | How |
| :--- | :--- |
| Chooser (`LoginMethod.Auto`) | the browser when this machine can show one and `GET /v1/auth/native/config` answers; never when `CI`, `SSH_CONNECTION` or `SSH_TTY` has a non-empty value (`CI=false` counts, an empty one does not); Windows and macOS yes; anywhere else (Linux, the BSDs, Android, iOS) only with `DISPLAY` or `WAYLAND_DISPLAY`, which a phone does not set. Otherwise `LoginWithBrowserAsync` (a device login), the device name as its `client_name` |
| Fallback | in `LoginMethod.Auto` only: a 404 (an API without browser sign-in), any other failure, an unusable answer or a cleartext API URL means a device login, before anything is opened. `BrowserLoginAsync` and `LoginMethod.Browser` throw them instead. Once the browser is opened, its outcome stands |
| The URL | printed as well (`Opening your browser to sign in to Thalovant. If it does not open, visit:` and the URL), unless `Prompt` is given: it receives the URL in place of the print, so showing it is then up to the callback. The browser opens on a background thread (`ShellExecute`, `open` or `xdg-open`), and `Opener` replaces it |
| Result | the `DeviceLoginResult` a device login returns; the token is kept on `AccessToken` and `TokenId`, and `ai_disclosure` stays in `Raw`. The exchange is sent once. No URL the SDK sends to leaves the API's origin, and redirects are errors, not followed; a handler of your own that cannot show it follows none is refused (see "No redirect is followed") |
| Configuration | unusable (a device login in `Auto`, an error otherwise) when the dashboard address is not https (or loopback http), has no real host as written (an IPv6 literal in brackets, a dotted-quad IPv4 address or ASCII DNS labels, `xn--` for an international name), or names port 0; or when the token endpoint is not a plain path on the API (a `:` or a broken `%` escape included) |
| The tab | waits as long as the sign-in takes, then says `Signed in to Thalovant. You can close this tab.` or `Sign-in was not completed.` |
| Denied, timed out | `ThalovantDeviceAccessDeniedException`, `ThalovantDeviceCodeExpiredException` (300 s by default), with no status |
| Refused exchange | `ThalovantApiException` with `StatusCode` 400 and `Detail` `invalid_grant`; start a new sign-in, never reuse a code |
| Secrets | the code, the verifier, the state and the token never appear in an exception; cancelling closes the port |

A tab that answers with another sign-in's `state` gets a 400 and the wait goes
on. The pieces are public for a caller that runs its own flow:
`BrowserSignIn.AuthorizationUrl`, `LoopbackRedirectUri`, `NewVerifier`,
`NewState`, `ChallengeFor`, `CanOpenBrowser` and `DefaultDeviceName`, and
`NativeSignInConfig.FromPayload`. An app on a phone signs in through its own
flow (`NativeSignIn.Begin` and `CompleteNativeSignInAsync`); forcing
`LoginMethod.Browser` there is not supported.

### Durable memory

```csharp
var memory = await api.CreateMemoryItemAsync(new MemoryCreatePayload("Prefer America/Toronto for scheduling.")
{
    Scope = MemoryScope.Workspace,
    Kind = MemoryKind.Preference,
    Tags = new[] { "timezone" },
});
var items = await api.ListMemoryItemsAsync(new MemoryListOptions { Scope = MemoryScope.Workspace, Query = "timezone" });
var summary = await api.GetMemorySummaryAsync();
await api.DeleteMemoryItemAsync(memory.Id);
```

### Custom listing rules and data refresh

`ListingRules.Default` uses embedded thalovant-languages 0.2.1 data.
`new ListingRules(data)` snapshots a complete JSON tree; pass it as `listing`.
`new ListingRules(null)` selects bare rendering. Invalid patterns fail
construction; `Asks` throws `RegexMatchTimeoutException` when a rule exceeds
100ms. Regenerate the data with `python scripts/sync-listing-data.py --data-dir
src/Thalovant.Sdk/ListingData --test-dir tests/Thalovant.Sdk.Tests/Fixtures`.

### Marketplace catalog and workspace analytics

`api.ListMarketplaceSkillsAsync(...)` needs `hubs:read` and is not paid-gated;
`api.AnalyticsOverviewAsync(new AnalyticsOverviewOptions { Range = "7d" })`
reads the dashboard overview.

### Who is signed in, and reading an API error

`await api.GetProfileAsync()` returns the signed-in account (`GET /v1/users/profile`:
`id`, `email`, `display_name`, `role`, `plan`, `scopes`). It works with an API token.

A refused request throws a `ThalovantApiException`. Branch on `ErrorCode`, show `Detail`,
and read `Fields` for the names of the settings it refused. Every HTTP 429 is a
`ThalovantRateLimitedException`: wait `RetryAfter` before trying again.

```csharp
try
{
    var me = await api.GetProfileAsync();
}
catch (ThalovantRateLimitedException limited)
{
    await Task.Delay(limited.RetryAfter ?? TimeSpan.FromSeconds(5));
}
```

`Message` and `ToString()` never carry what a 422 echoed back from the request, but
`Problem` and `Body` hold the whole answer. Do not log those whole.

## Development

```bash
dotnet build
dotnet test
```

The test suite is fully offline.

## Security

Report vulnerabilities as described in the
[security policy](https://github.com/thalovant/.github/blob/main/SECURITY.md).

## Licence

MIT. See [LICENSE](LICENSE). Bundled language data notices are in
`LICENSE-languages`, `LICENSE-langcodes` and `THIRD-PARTY-NOTICES.md`.

## Waiting during managed hub recovery

`AskAsync` normally waits 12 seconds. Only a matching recovery notice before any answer grants up to 45 additional seconds once. An explicit `timeout` or cancellation still limits the call. On a `HubSession` that includes waiting for the call before it and connecting: a question whose `timeout` passes first is not sent. The client never repeats the command.
