# Changelog

## 0.11.16 — Unreleased

**No redirect is followed on the hub link, and a handler the SDK cannot ask about redirects is given no token.** The release workflow bumps the version.

What may break for you:

- **An `HttpMessageHandler` type of your own passed to `ThalovantControlPlane`** (a test double, a mock, a transport for Unity) now has to say that it follows no redirect: a public `bool AllowAutoRedirect` property that reads false. With a setter, the SDK sets it to false. Without the property, every request that carries a token, a password or a body throws `ThalovantApiException` ("Credential-bearing requests need an HTTP handler that is known to follow no redirect, and <type> has no AllowAutoRedirect property that says it follows none. Nothing was sent."). Before, such a handler was used as it was, redirects included. `HttpClientHandler`, `SocketsHttpHandler` and `DelegatingHandler`s around them need no change. Requests without a credential are sent as before.
- **A handler that has already sent a request with automatic redirects on** is refused the same way, at the first request with a credential. The constructor used to throw `InvalidOperationException` for it. Set `AllowAutoRedirect = false` before its first request.
- **A `DelegatingHandler` given its `InnerHandler` after the client was made** has that handler's redirects switched off at the first request with a credential; it used to keep them.
- **A `DelegatingHandler` with no inner handler** is the end of the chain, so it is asked like a handler type of your own. One that answers requests by itself (a test double) needs the property above; without it the request throws `ThalovantApiException`. One that calls its missing inner handler used to fail in .NET with `InvalidOperationException` and now fails here first.
- **A hub address that answers the WebSocket request with a redirect no longer connects.** .NET followed it (301, 302, 303, 307, 308; not from `wss://` to `ws://`) and the SDK went on to shake hands with the address it named. `ConnectAsync` now throws `ThalovantConnectionException`: "The hub's address answered the WebSocket request with a redirect (HTTP 307), which is not followed. Use the hub's own address." It names neither the key nor the new address.
- **The `netstandard2.1` build on .NET Core 3.x, .NET 5 or .NET 6 no longer connects to a hub.** Their WebSocket follows a redirect and has no way to stop it, so `ConnectAsync` throws `ThalovantConnectionException` before anything is sent. These runtimes were never among the supported ones (.NET 8 or later, Unity 2021+). On .NET 7 that build finds the method it needs at run time. Unity is unchanged: its WebSocket follows no redirect.

Unchanged: an injected `HttpClient` is still refused for requests with a credential; a 3xx from the API is still a `ThalovantApiException` with its status.

Tests: `RedirectRefusalTests.cs`.

## 0.11.15

- Automated patch release of the unreleased changes on `main` since v0.11.14.

## 0.11.15 — Unreleased

**A `ws://` link to a hub on another machine is refused unless you allow it, and `ListClientsAsync` lists the connections.** The release workflow bumps the version.

What may break for you:

- **A hub address that starts with `ws://` no longer connects**, unless its host is `localhost`, in 127.0.0.0/8 or `::1`. The access key is part of the address, so on `ws://` anyone on the path could read it. `ConnectAsync` throws the new `ThalovantCleartextRefusedException`, a `ThalovantConnectionException`, before anything is sent: "Refusing ws:// to <host>: the access key would travel unencrypted. Use wss://, or set AllowCleartext = true if you trust this network."
- Use a `wss://` address. On a network you trust: `new ThalovantClient(identity) { AllowCleartext = true }`, `HubSession.ForIdentity(identity, allowCleartext: true)`, or `HiveMindWssTransport.AllowCleartext`.
- `HubSession.RunAsync` throws this refusal at once. It does not retry it, because the next dial would be refused the same way.
- No name is looked up: another name for this computer counts as another machine.
- `HiveWire.AuthorizedEndpoint(endpoint, authorization)` follows the same rule; a new overload takes `allowCleartext`.
- `wss://` is unchanged.
- **A `ws://` link to this computer no longer goes through a proxy.** With `HTTP_PROXY` or `ALL_PROXY` set and this computer not in `NO_PROXY`, .NET sent it through the proxy, which could read the access key. Every other link uses the proxy as before.

New:

- `ThalovantControlPlane.ListClientsAsync` is the Python SDK's `list_clients`: `GET /v1/clients` with `limit` (100 by default) and, when given, `hub_id`, `cursor`, `owner_id` and `include_spec=false`. It returns the API's JSON object as it is, like `GetClientAsync`. The Python SDK names no field of that answer, so there is no typed page.
- `DoctorAsync` gives this refusal as the detail of its failed `connect` check.

Tests: `CleartextRefusalTests.cs`, `ListClientsTests.cs`. They were written on a machine that may not compile: their first run is the pull request's CI.

## 0.11.14

- **In an app built for .NET 9 or later, a hub that is gone without a word is noticed within about half a minute.** When a hub lost its power or a router forgot the connection, the link went on looking up for many minutes, until a question went unanswered. It now asks the hub for a sign of life after 20 seconds with nothing heard, and ends when nothing comes back within 10. `HubSession.RunAsync` then dials again.
  - Nothing to change in your code, and no setting. The package has a `net9.0` build for it, which an app that targets `net9.0` or later picks up by itself.
  - **Not in an app that targets `net8.0`, even when it runs on the .NET 9 runtime, and not in Unity.** Nothing changes there: the WebSocket of .NET 8 and of Unity has no such ping.
  - A handler of yours that blocks for about 30 seconds while more messages wait can now lose a sound link. Hand long work to a task of your own. An upload that keeps a slow line busy for more than 10 seconds can lose it too: see `AUDIT.md`.
- Tests: `tests/Thalovant.Sdk.Tests/PingTests.cs`.

## 0.11.13

- **`HubSession.RunAsync` connects again as soon as the computer wakes up or changes network.** The link is gone then, but nothing says so: the session kept it until the operating system gave up on the connection, which can take many minutes. It now takes 2 to 3 seconds after a new network, and about one after a sleep. A question under way is not cut; the link is replaced after it. With no link, a wait between attempts ends at once and the waits start again at the first one.
  - Read first: `RunAsync` looks every 2 seconds at the addresses the computer goes out from. Nothing is sent. Another address, a renewed temporary IPv6 one or one a VPN brings included, replaces the link once. So does a clock put forward by more than 20 seconds. A VPN that leaves these addresses alone (a split tunnel can) is not noticed. A sleep of less than 20 seconds on the same network is not noticed.
  - A sleep while it connects is seen too. A connection that takes more than 20 seconds to come up is not taken for a sleep.
  - A session nobody runs is not watched.
- **A link that a question brought up while `RunAsync` waited for its next attempt is watched at once.** It was looked at only when that wait ended, up to two minutes later. Once the hub has accepted it, it also ends a run of refusals: before, one refusal after that link dropped could end `RunAsync` at once.
- `ReplyAsync` is not changed: it already went out beside a question under way. A test now holds it to that.
- Same rules as the Python SDK (its `docs/follow-the-computer-porting.md`). Tests: `tests/Thalovant.Sdk.Tests/MovesTests.cs`.

## 0.11.12

- **A question cancelled between taking its place in line and waiting there leaves the link up.** 0.11.11 covered the moment before that. A `HubSession` still closed a healthy connection in this one, though nothing had been written.

## 0.11.11

- **A question given up just before it joins the line leaves the link up.** 0.11.10 withdrew a question that was cancelled or out of time while it stood in line behind another message. In the short moment before that, on its first attempt or once a new link was up, a `HubSession` still closed its healthy connection, though nothing had been written. It now keeps it, and the question is never written (`QuestionBudget.LeaveLine`, `StandInLine`). Found by the automated review of #72. Test: `QuestionDeadlineTests.AQuestionGivenUpBeforeItStandsInLineIsNotWrittenAndLeavesTheLinkAlone`.

## 0.11.10

Review findings on earlier pull requests that were still true.

- **A question's `timeout` bounds the whole call on a `HubSession`.** Waiting for the call before it and the first reconnect did not count, so a question with a one-second timeout could take as long as the call ahead of it. It now throws `ThalovantTimeoutException` at its own time and is not sent. Closing a dead link before the question counts too; a slow close goes on in the background.
- **A question that is still in line behind another message is never written late.** Its time was not asked again when its turn came. Out of time, past its recovery window or cancelled, it now leaves the line, and the link stays up.
- **A question that expired before it was sent leaves the link up.** The session dropped its healthy client, and with it the conversation state. The same goes for a question whose time runs out just as the link comes back.
- **One recovery window of 6 seconds per question.** When a session had waited for its link and the new link died before the question was written, the client waited up to 6 seconds more. It now has only what the session left. When the client spends the whole window in vain, the session's next question fails at once instead of waiting again, unless a link came up since that window opened.
- **Closing a `HubSession` returns the part of a reply already here**, where the question threw `OperationCanceledException`. With nothing collected it still throws. Closing also ends a dial in progress (`WarmAsync`, `ConnectAsync`), instead of waiting for it.
- **A question over the 32 MiB message limit fails once.** It was taken for a lost link and tried again on new connections for 6 seconds. No message over the limit closes the connection any more: nothing of it was written.
- **API errors with unreadable text.** A string with a lone surrogate escape (`"\ud800"`) in an error body threw `InvalidOperationException` in place of the `ThalovantApiException`. It now counts as absent. After a failed browser sign-in, an answer with such text is left out of `Body`, because a token spelled with escapes could not be found in it.
- **An identity's port** is the first of `default_port`, `defaultPort`, `port` and `hub_http_port` that is not blank. An empty one hid the others, and `hub_http_port` came before `port`. **A port that is no number is now refused** with `ThalovantIdentityException`; it was replaced by 5679 without a word.
- **Redaction cuts `user:password@` and nothing else**, by the same rules as the Python SDK. The MQTT `endpoint` of an identity printed without secrets loses its `user:password@`, as `default_master` already did. `mailto:zoe@host.example` keeps its address, and `C:\Users\zoe@example.com` is no longer cut. `mqtt:///topic@name` keeps its path, and control characters before a URL no longer hide a login. A tab or line break beside the login stays. In `https://user:pw@host\path@x` everything up to the last `@` now goes, as in Python.

What you may notice: a queued question can now fail at its timeout where it used to wait, and `CloseAsync` returns sooner. A client factory that ignores the cancellation token it is given can still hold both.

Tests: `ReviewFollowupTests.cs`, `QuestionDeadlineTests.cs`.

## 0.11.9

- **A send that returns means the hub holds the session.** After a first contact (an XX handshake) the hub refuses a client's key by closing the connection, just after this client considers the handshake done. `EmitAsync`, `ReplyAsync`, `SendUtteranceAsync`, `SendActionAsync`, `SendCodeAsync`, `PropagateAsync`, `EscalateAsync`, `BroadcastAsync`, the same sends on `ThalovantConversation`, and `HubSession.EmitAsync` / `ReplyAsync` returned as soon as the frame was written, so a message to a hub that was refusing the link was reported as sent and was lost. They now write the frame once, at once, and return when the hub is known to hold the session: it opened the link with KK, it sent a frame, or it kept the link for the 750 ms in which a close is a refusal.
- **What they throw now:** `ThalovantClientKeyRejectedException` when the hub refused this client's key, `ThalovantHubRefusedException` for another refusal, `ThalovantConnectionException` when the link ended otherwise before the hub confirmed the session. The message is never written twice. Closing the client during the wait returns quietly; cancelling throws `OperationCanceledException`, with the message already written, and leaves the link of a `HubSession` up.
- **Visible change:** the first send on a link just opened with XX usually takes about 850 ms longer when the hub stays silent (more when the program is starved of threads; after about 11 seconds with no verdict it throws). A link opened with KK, one the hub has spoken on, and one past the window add no wait. `ConnectAsync`, `AskAsync` and `QueryAsync` keep their timing.
- **`HealthcheckAsync` and `DoctorAsync` wait for the same thing.** `HealthcheckAsync` throws the refusal, where it returned a snapshot with `Ok` true; a link that dropped otherwise is a snapshot that is not `Ok`. `DoctorAsync` fails its `connect` check with the refusal as the detail.
- **New:** `ThalovantHealth.Confirmed` and `HiveMindWssTransport.SessionConfirmed` say whether the hub is known to hold the session; `HandshakeComplete` and the `ready` phase only say this client finished the handshake. `ThalovantHealth.Ok` needs `Confirmed`. A snapshot built with the old constructor is judged as before.
- `IntentsAsync` and the other intent queries on a refused link throw the refusal instead of a timeout.
- Not changed: `HiveMindWssTransport.SendAsync` and `EmitBusAsync`, the layer below, still return when the frame is written. An `AskAsync` on a refused link still ends as a timeout.
- Same rule as thalovant-python-sdk #134. Tests: `tests/Thalovant.Sdk.Tests/SentMeansAcceptedTests.cs`, `SessionVerdictTests.cs`.

## 0.11.8

- `AskAsync` normally waits 12 seconds. Only a matching recovery notice before any answer grants up to 45 additional seconds once. An explicit `timeout` or cancellation still limits the call. The client never repeats the command.

## 0.11.7

- Automated patch release of the unreleased changes on `main` since v0.11.6.

## 0.11.7 — Unreleased

- **A question waits for a connection that dropped.** When the link was up and went down, `AskAsync` waits for it to come back (at most 6 seconds, never past the caller's own timeout) and then sends the question, instead of failing it at once. The same when the link dies before the first byte of the question is written. A question of which any part may have reached the hub is never sent again, so a command cannot run twice. A hub that was never reached, a refused key and a changed hub key still fail at once. Same rule as the Python SDK (thalovant-python-sdk #130) and the Thalovant Mini. Tests: `tests/Thalovant.Sdk.Tests/QuestionOverADroppedLinkTests.cs`.

## 0.11.6

- **Redaction of `https:user:pw@host`.** A special scheme (`http`, `https`, `ws`, `wss`, `ftp`, `file`) needs no slash for a URL reader, so the password stayed in redacted output and in the identity's printed form. It is now removed, in any letter case; other schemes still need a slash. Follows thalovant-python-sdk #128.

## 0.11.5

- **Redaction reads the authority by scheme.** A backslash ends the authority only for a special scheme (`http`, `https`, `ws`, `wss`, `ftp`, `file`, or none written), so `mqtt://user:pw\@host` is cut (the password stayed) and `https://user:pw@host\path@x` keeps its host. The copy without tabs and newlines only locates the credentials, and the cut is made in the original text, so a newline in the path and a tab in the scheme stay as written. Found by CodeRabbit on thalovant-rust-sdk #108.
- This also carries the lenient-spelling fix written for #62 (leading whitespace, one slash, backslashes after the scheme, `System.Uri` as a last resort), which #62's squash merge did not include.

## 0.11.4

Ports thalovant-python-sdk 0.14.2 and its follow-ups (#124, #126; `docs/0.14.2-porting.md` there). The parity record now acknowledges the Python reference `1c4d9d53a07d` (Python main `4c1bf61`); earlier digests stay listed. Of the six changes, three were needed (1, 4, 6), two were already here and are now pinned by tests (2, 5), and one does not apply (3).

- **`Detail` reads `message`** (1). `ThalovantApiException.Detail` is the body's `detail` string, else the `detail` string inside an object `detail`, else the body's `message`, else the `message` inside an object `detail`; each a string with a non-whitespace character. The intercom refusals (`urgent_scope_required`, `intercom_urgent_busy`, ...) carry their sentence in `message`, so `Detail` was null for them. A `detail` sentence still wins. `ErrorCode` and the exception subtype choice are unchanged (a 403 is still an authentication error only for a `detail` of `Insufficient scopes`).
- **`Fields`** (2) already read the list at the top first, and an empty one already won over the list inside `detail`. Now pinned by the re-vendored `Fixtures/api-error-vectors.json` (byte for byte: eight new cases, `fields` in every expectation) and by tests; `ApiErrorVectorTests` records `fields`.
- **Intercom routes** (3) do not apply: this SDK has no intercom route (`intercom` is not-applicable in `contracts/sdk-parity.json`), so there is no error body to scrub of `input` and `ctx`. `Parity0142Tests.ThisSdkHasNoIntercomRouteToScrub` fails the day a route is added, so the scrub has to come with it.
- **An unreachable API keeps no transport error** (4). `ThalovantApiUnreachableException` no longer carries the `HttpRequestException` as its `InnerException` (the control plane and the browser sign-in exchange): it can hold the request, and an announcement's text is in its body. The message still names the reason. New constructor `ThalovantApiUnreachableException(string message)`; the old `(string, Exception)` one stays for callers that build the exception themselves. **Visible change:** code that reads `error.InnerException` of this exception now gets null.
- **Native sign-in compares the port** (5): `CodeFrom` already matched scheme, host and path; it now also requires the same port (the scheme's default when none is written, so `:443` spelled out or left out is the same).
- **`ToJsonObject()` without secrets keeps the host as written** (6). `HubEndpoints.RedactedCredentials` cuts only `user:password@` from the authority, as Python's `_redact_credentials` does. A value `Uri` could not parse (`https://user:pw@host:99999`, `https://user:pw@:8443`, `https://user:pw@[::1/x`) was returned **with the password**; a scheme-less `//user:pw@host` was never cut. Both are cut now, in `selectedEndpoint`, `default_master`, the data-plane endpoints and every URL string of the raw `hub` and `client` records. **Visible change:** a redacted URL keeps its spelling, so a trailing slash is no longer removed (`wss://host/` stays `wss://host/`). The query string is not redacted, as in Python. `ToJsonObject(includeSecrets: true)` is unchanged.
- Evidence: `tests/Thalovant.Sdk.Tests/Parity0142Tests.cs`, `ApiErrorVectorTests.cs`.

## 0.11.3

The error model and the sign-in account on par with the Python reference. Found by the parity audit of 2026-12-14 (Python digest `e1c20e173380`). Every shared capability already passed the gate; these parts sit beside the shared vectors.

- **`ThalovantApiException.Fields`** (new): the names a refusal is about, read from the problem's `fields` list at its top or inside an object `detail`. Names only, never values. Empty when the body names none.
- **`ThalovantRateLimitedException`** (new), a `ThalovantApiException`: every HTTP 429. `RetryAfter` is the problem's `retry_after_seconds`, else `Retry-After`, else `RateLimit-Reset`, and null when the answer named no wait. A `catch (ThalovantApiException)`, or a test of `StatusCode == 429`, still catches it. Code that compares the exact type (`error.GetType() == typeof(ThalovantApiException)`, or xUnit's `Assert.ThrowsAsync<ThalovantApiException>`) no longer matches a 429.
- **`ThalovantControlPlane.GetProfileAsync`** (new): `GET /v1/users/profile`. Returns the account inside the API's `data` (`id`, `email`, `display_name`, `role`, `plan`, `scopes` ...), or the whole answer when there is no `data` object. It works with an API token.
- A 429 whose body cannot be read (a property name System.Text.Json cannot decode) on a browser sign-in request is a `ThalovantRateLimitedException` too, not the base type (`BrowserSignIn.Failure`).
- Evidence: `tests/Thalovant.Sdk.Tests/ApiErrorModelTests.cs`, `BrowserLoginTests.ARateLimitWhoseNamesCannotBeReadIsStillARateLimit`.

## 0.11.2

An ask the hub finishes without speaking now has its own error. A "stop", or a command that only acts, ends this way, and it was reported as an ordinary timeout. Ports thalovant-python-sdk#119 (Python 0.14.1).

- **`ThalovantNoReplyException`**, a `ThalovantTimeoutException` (so also an `IThalovantTimeout`): `AskAsync` throws it when the hub sent `ovos.utterance.handled`, and `QueryAsync` when it sent `hive.query.complete`, with no speech and no failure. Existing `catch (ThalovantTimeoutException)` blocks still catch it.
- A hub that never says it finished is never "no reply": with no speech and no failure event, the deadline is still a plain `ThalovantTimeoutException`. What speech or a failure without the end marker gives is unchanged.
- A silent turn's conversation state is recorded before `AskAsync` throws, so the next ask on the session does not send what the turn replaced or ended.
- **`HubSession` keeps its connection** on it, as it does on a refusal. It used to close the link, so every "stop" cost a reconnect.
- `ThalovantTimeoutException` is no longer `sealed`. Code that compares the exact type (`error.GetType() == typeof(ThalovantTimeoutException)`, or xUnit's `Assert.ThrowsAsync<ThalovantTimeoutException>`) does not match the new subtype.
- Evidence: `tests/Thalovant.Sdk.Tests/NoReplyVectorTests.cs` against the shared `no-reply-vectors.json`.

## 0.11.1

- Automated patch release of the unreleased changes on `main` since v0.11.0.

## 0.11.1

Serializing a secret-bearing type no longer writes its secrets. Found by installing 0.11.0 from NuGet: `JsonSerializer.Serialize(result)` of a `CreateClientIdentityAsync` result (and of its `Identity`, of a `ThalovantControlPlane`, a `DeviceAuthorization` and a `DeviceLoginResult`) walked the public properties and wrote the access key, password, bearer token, device code and the raw hub and client records. `ToString()` was already the type name and `ToJsonObject()` already redacted. No signature changes.

- The secret members carry `[JsonIgnore, IgnoreDataMember]` (System.Text.Json and Newtonsoft.Json both honour it): `ThalovantIdentity.AccessKey`, `Password`, `CryptoKey`, `DataPlaneEndpoints`, `Metadata`, `Mqtt`; `MqttBrokerCredentials.Endpoint`, `Username`, `Password`, `TopicPrefix`; `BootstrapIdentityResult.Identity`, `Hub`, `Client`, `Endpoint`; `ThalovantControlPlane.AccessToken`; `DeviceAuthorization.DeviceCode`, `Raw`; `DeviceLoginResult.AccessToken`, `Raw`; `NativeSignIn.State`, `Verifier`. The properties still return their values; `ToJsonObject(includeSecrets: true)` is the way to persist an identity.
- `ThalovantIdentity.ToJsonObject()` (the default, redacted form) strips `user:pass@` from `default_master`, as it already did for the data-plane endpoints; only `includeSecrets: true` keeps it. `DefaultMaster` is `[JsonIgnore, IgnoreDataMember]` too.
- The NuGet package now carries the `LICENSE` file (0.11.0 had only `LICENSE-langcodes` and `LICENSE-languages`) and no source file has a `Last Edit:` header.
- Security hardening: upgrading from 0.11.0 is advised; 0.11.0 stays published.
- Evidence: `tests/Thalovant.Sdk.Tests/SerializationRedactionTests.cs`.

## 0.11.0

Ports the Python reference's 0.13.0 `connector-connections` capability (home bridges and the rules the API enforces around links). It follows thalovant-api #521, which is not deployed yet; everything here is additive and safe against the API as it is today (unknown fields are ignored, and an answer without the new fields behaves as before).

- **`ThalovantConnectionTypes.Connector`** (`"connector"`): a home bridge, a link that serves the connector ids named in `Spec["connectors"]` (each once; `music_assistant` today; `home_assistant` is never one). The SDK does not validate the ids; the API does and says why.
- **Credentials.** The platform issues the access key and password; an `apiKey` or `password` in the spec is ignored by an API that does so. The identity is the one in the answer's `initial_identify`. An answer with none that is not a replay keeps the old fallback.
- **Replay.** An answer to a repeated `Idempotency-Key` carries the response header `Idempotent-Replayed: true` or a `replay` marker (`code: "idempotent_replay"`), and no credentials. `CreateClientIdentityAsync` then throws the new `ThalovantCredentialsNotReplayedException`, which carries the resource (`Client`, secrets removed) and `ClientId`, and never returns an identity the SDK made up.
- **`BootstrapIdentityResult.Serves`, `.ServesWarning` and `.Replayed`**: what the link will serve (`devices`, `count`, `warning`), the warning (null when there is none), and `Replayed` (always false on a result you hold).
- **Typed refusals**, read at the top of the problem or inside an object `detail`, by status and code: `ThalovantConnectionTypeUnavailableException` (422 `connection_type_unavailable`, `Reason`; a kind of `ThalovantUnsupportedConnectionTypeException`, which is no longer sealed, so existing handlers keep working), `ThalovantConnectorsInvalidException` (422, `Reason`, `Known`), `ThalovantOwnerOnlyBesideLinkException` (403, three codes, `LinkClientId`), `ThalovantHubScaleOutBreaksLinksException` (409, `Links`), `ThalovantIdempotencyKeySpentException` (409), `ThalovantPrivateHubOnlyException` (422 `skill_config_private_hub_only`, `Settings`). `connection_type_unknown` and `connection_type_ambiguous` stay unsupported-kind refusals, and a code the SDK does not list is an ordinary `ThalovantApiException`. The codes are exported as `ConnectionProblemCode`.

## 0.10.0

Ports the Python reference's 0.11.0 browser sign-in (thalovant/thalovant-python-sdk#113, final head `39e31d8`): the OAuth authorization code grant with PKCE (RFC 7636, S256 only) on a loopback redirect (RFC 8252 section 7.3). A device code can be read off one screen and approved by somebody else (device-code phishing). With a loopback redirect, the browser that approves delivers the code to its own computer's `127.0.0.1`, so a link or code sent to someone on another computer delivers nothing to the sender. That is all it promises: a forwarded callback port (`ssh -L`, a port-forwarding tool) or another user of the same computer can still complete a sign-in. Device login is unchanged and stays the fallback for a machine with no browser. Needs thalovant-api #501 (`GET /v1/auth/native/config`, now live); an API without it answers 404 and `InteractiveLoginAsync` uses a device login.

- **`ThalovantControlPlane.BrowserLoginAsync(BrowserLoginOptions?, CancellationToken)`** reads `GET /v1/auth/native/config` (no auth), binds `127.0.0.1` on a port the system picks (exclusively on Windows) before building the URL, prints `Opening your browser to sign in to Thalovant. If it does not open, visit:` and the URL, opens the browser on a background thread (`ShellExecute` on Windows, `open` on macOS, `xdg-open` elsewhere; never `cmd /c start`), and waits for `http://127.0.0.1:<port>/callback`. It returns a `DeviceLoginResult` and keeps the token exactly as a device login does (`AccessToken`, `TokenId`), so `RevokeApiTokenAsync` revokes it the same way; the answer's `ai_disclosure` stays in `Raw`. Options:
  - `Scopes`: none leaves `scope` out, and the API grants `hubs:read clients:write`.
  - `DeviceName`: null means `thalovant-dotnet-sdk on <hostname>`, an empty string sends none, and a name is cut to 120 code points.
  - `OpenBrowser`: false only shows the URL.
  - `Timeout`: 300 s.
  - `Prompt`: receives the URL in place of the print; it does not stop the browser opening.
  - `Opener`: replaces the platform's browser.
- **`ThalovantControlPlane.InteractiveLoginAsync(InteractiveLoginOptions?, CancellationToken)`** chooses the method:
  - `LoginMethod.Auto` signs in through the browser when the machine can show one and the configuration is usable, and with `LoginWithBrowserAsync` otherwise. The device name is sent as `client_name`, and an empty one sends none.
  - "Can show one" means: never with `CI`, `SSH_CONNECTION` or `SSH_TTY` set; always on Windows and macOS; elsewhere only with `DISPLAY` or `WAYLAND_DISPLAY`. An empty variable is not set. Android and iOS follow the rule for elsewhere, and a phone sets neither variable.
  - A 404, any other failure, an unusable answer or a cleartext API URL all mean a device login, and nothing has been opened by then.
  - `LoginMethod.Browser` and `LoginMethod.Device` force one. A forced browser sign-in throws a configuration failure rather than turning into a device login, and once the browser is opened its outcome stands.
  - A null `Timeout` is each method's own default (300 s, 15 minutes).
- **The configuration** must be safe to use, or it is an error with no status:
  - `authorization_endpoint` is https, or http on a loopback host. It carries no credentials, query, fragment, white space or control characters, and no port 0 or port above 65535. Its host, as written, is an IPv6 address in brackets, a dotted-quad IPv4 address (which a numeric last label must be), or ASCII DNS labels. Each label is 1-63 letters, digits or inner hyphens, the whole host is at most 253 characters, and an international name is written in its `xn--` form.
  - `token_endpoint` is a path on the API: one leading `/`, every `%` followed by two hex digits, and no `:`, `?`, `#`, `\` or white space.
- **No control-plane request leaves the API's origin.** `BuildRequest` refuses, with an error with no status, any request whose scheme, host or port is not the API's. This SDK appends paths to the API's address, so a path cannot name another host; the check keeps it so.
- **The listener:**
  - It serves only `GET /callback`; anything else is a 404, and a `HEAD` answer carries the headers without the body.
  - A missing, repeated or wrong `state` (compared in constant time as UTF-8 bytes) is a 400 and the wait goes on, so a stray tab cannot end a real sign-in. A head with no request line, or over 16 KiB, is also a 400.
  - The first right-state callback is accepted and the port stops listening.
  - Its tab waits as long as the sign-in takes, then gets `Signed in to Thalovant. You can close this tab.` or `Sign-in was not completed.`. Closing the listener answers it at once.
  - Every answer carries `Content-Type: text/html; charset=utf-8`, `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `Content-Security-Policy: default-src 'none'` and `X-Content-Type-Options: nosniff`, with a page that loads nothing.
  - After each answer the listener shuts its write side and drains what the browser still sends, for at most 2 s and 1 MiB, so a reset cannot discard the answer.
  - It holds at most 32 connections. To make room it closes an answered one first, then the oldest silent one with nothing waiting; never one whose bytes arrived. Connections that never send anything are closed, not waited for. Nothing is logged.
- **Outcomes reuse the device-login types, with no status:**
  - Denied in the browser is `ThalovantDeviceAccessDeniedException`.
  - No callback within the timeout (measured with `Stopwatch`, never cut short) is `ThalovantDeviceCodeExpiredException`.
  - Another `error`, or no single code, is a `ThalovantApiException`. Its `ErrorCode` is the page's `error` only when that is one of RFC 6749's seven codes.
  - A refused exchange (`400 invalid_grant`) carries the api-errors fields, and a 2xx that is not a JSON object with an `access_token` has no status.
  - An http API that is not loopback is refused before anything is asked or opened, and cancelling closes the port.
- **The exchange is sent once.** Its body refuses a second write, so a pipeline that resends it fails instead of presenting the code twice: a code presented twice revokes the token the first exchange minted.
- **Secrets never reach an exception.** The code (also as a URL or form spells it), the verifier, the state, and any token value a failed answer carries are redacted before the error's message is made, so a message cut to 200 characters keeps no part of one. A failed answer that is not JSON is withheld, and an answer System.Text.Json cannot read (a lone surrogate escape) is an error rather than a crash. Redaction is one pass, longest secret first, never inside an existing `[redacted]`, and covers bodies that are JSON of any shape, escaped spellings included. The error is always a new one with no inner exception, and an answer that cannot be read leaves no token on the client.
- **The pieces, public on their own:**
  - `BrowserSignIn.AuthorizationUrl` (parameters in the contract's order, RFC 3986 percent-encoding with upper-case hex and `%20`), `LoopbackRedirectUri` (1024-65535 only), `NewVerifier` (86 characters), `NewState` (192 bits), `ChallengeFor`, `CanOpenBrowser(environment, platform)` and `DefaultDeviceName()`.
  - The constants `SdkClientId`, `DefaultTimeout`, `MaxDeviceNameLength` and `LoopbackCallbackPath`.
  - `NativeSignInConfig.FromPayload`, which refuses a configuration it cannot safely use with `FormatException`.
- **Vectors:** all 119 cases of the reference's `browser-login-vectors.json` (vendored byte for byte) run on net8.0 and net9.0, and every recorded case digest matches the reference's.
  - The pure sections run against the functions that decide them, and the 27 callbacks also run through a real listener.
  - The 18 sign-ins and 13 chooser cases run for real, against a loopback API that checks every request and a raw HTTP client playing the browser.
  - `contracts/sdk-parity.json` binds `browser-login` and accepts the current reference digest and the final candidate.
- The README's install line no longer pins `--version 0.7.1`, two minor versions behind: the README ships inside the NuGet package, so the quick start installed an old release. It now installs the latest. Documentation only. A CodeRabbit follow-up of #12.

## 0.9.6

- Automated patch release of the unreleased changes on `main` since v0.9.5.

## Unreleased

- A quota number spelled as a double is read as a whole count only while it is below 2^63. The check compared it with `long.MaxValue`, which a double rounds up to exactly 2^63, so that one value reached a cast whose result C# leaves unspecified. The count rule's own ceiling (2^53 - 1) already turned the result into 0, so no denial read a wrong number; the helper is now right on its own. A CodeRabbit follow-up of #36.

## 0.9.5

Ports the Python reference's 0.9.7 (see thalovant/thalovant-python-sdk#105). Both changes were measured on all 13 public hubs on 2026-10-11.

- **`IntentsAsync()` lists in the hub's language when the asked one has nothing.** A hub loads its `lang` and `secondary_langs` (en-US and fr-FR on most public hubs) and lists nothing under any other tag, so a phone set to Spanish, Japanese or German got zero rows in its own language, zero again in the usual form, and showed an empty list, while the hub answered that person in its own language. When both leave a language without an enabled `template` row and `Nearest` is on, the inventory now asks `ovos.intent.list` once without a language (with `include_definitions` only when describing, and no `lang` in the context either), groups the rows by language, and picks one with the new `ThalovantContext.NearestHubLanguage(asked, listed, hubLang)`: the same language in another region first (`en-CA` takes `en-GB`), then the hub's own language as stamped on that reply's `context.session.lang`, then the language with the most template rows, the first listed on a tie. The chosen tag goes in `ListedIn`, which now also appears in `ToJsonObject()` as `listed_in`. It is asked at most once per inventory and never for a language that has a template row. A timeout, a policy denial or `ok: false` leaves the result as it was, and cancellation still propagates. Two asked languages that land on the same hub language share one key, so phrases are never split between `en-us` and `en-US`.
- **Fallback skills come from `ovos.skills.list`.** `ovos.skills.fallback.list` was added in ovos-core #951 and reverted in #988 the same day, so no hub answered it: fallbacks were always unknown and every inventory spent 1.5 s waiting. `ListFallbacksAsync()` and the inventory now ask `ovos.skills.list` and keep the skills whose `capabilities` include `fallback` and whose `session_id` is absent, empty or `default`, sorted by skill id and de-duplicated; malformed rows are skipped. The 1.5 s cap stays, and unknown (`null`, `FallbacksKnown = false`) still differs from a known empty list. `ovos.skills.fallback.list` is no longer sent; `ThalovantEvents.FallbackList`/`FallbackListResponse` stay exported, and `ThalovantEvents.SkillsList`/`SkillsListResponse` are new.
- **`HubFallback.Priority` is now `long?` and always null from a hub.** No runtime serves an order, so none is invented; the list is in skill id order and does not say which skill is tried first. The constructor's `priority` argument is optional and defaults to null. Source-compatible for most callers; code that assigned `Priority` to a `long` needs `?? 0` or a null check.
- A connection needs `ovos.skills.list` on its allow-list. thalovant-api grants it to every connection; until then the hub answers `hive.policy.denied` and fallbacks stay unknown, as before.

## 0.9.4

- Automated patch release of the unreleased changes on `main` since v0.9.3.

## Unreleased

- **`IntentsAsync()` asks the language's usual form when the first listing has no sentences, not only when it is empty.** `Nearest` retried `en-CA` as `en-us` only on an empty listing, and a listing of keyword intents alone is not empty but has nothing a person can say: the Pop Culture hub lists five Source Scout keyword intents under `en-CA` (that skill registers keyword vocabulary in 63 regional tags) and 141 intents with sentences under `en-US`, so a phone in Toronto was shown five names. Now the usual form is asked whenever the first listing has no enabled `template` row, and its listing is taken when it has one, or when the first was empty. A listing with a template row is still asked once, keyword names are never traded for other names, and a retry that times out (`ThalovantTimeoutException`) or is refused (`ThalovantRuntimeException`, `ThalovantPolicyDeniedException` included) keeps the names the first listing gave; it fails as before only after an empty first listing. Cancellation always propagates. Ports the Python reference's change (thalovant-python-sdk #103).

## 0.9.3

- Automated patch release of the unreleased changes on `main` since v0.9.2.

## 0.9.2 — 2026-09-30

Brings the SDK to the Python reference's 0.9.2. Additive only: a skill that never sets the new meta key is judged exactly as before.

- **A skill may positively claim a fallback-tier answer.** OVOS puts a skill that vocabulary-gates its own narrow answers and the fleet's own generic catch-all in the same priority band (`match_low`, 90-101), so `ThalovantReply.Claimed` could not tell them apart and read every fallback-tier reply as "nothing matched" -- seen live when `thalovant-skill-home` genuinely turned a light off from the fallback tier and a satellite listening without a wake word stayed silent. A skill's own `speak` event may now carry `data.meta["thalovant_claimed"] = true` (thalovant-skillkit's `speak_to`/`emit_speech` already thread a `meta` dict, with `skill_id`, onto that message), and `Claimed` checks it first, before the existing pipeline-tier heuristic. Only a literal boolean `true` counts -- `false`, a string, a number or the key missing are all inert -- only the skill's own speak event is read (`ThalovantEvents.Speak`/`ThalovantEvents.OvosUtteranceSpeak`, never another correlated event this reply collected, `ovos.utterance.handled` included), and the assertion is checked after the same handled/ok/no-failure gate as before, so it can never turn a failed or unhandled reply into a claimed one. The new `ThalovantReply.ThalovantClaimedMetaKey` constant names the key; no existing member's signature changed. The speak-only scoping was tightened in review, before release, after CodeRabbit caught the wider (any-event) version scanning too much on two of the eight ports.
- Runs the reference's eight new `reply-claim-vectors.json` cases: an asserted claim on a fallback reply, the fleet's real generic catch-all left unasserted, a `false`/non-bool assertion staying inert, an assertion on a later event still counting, an assertion that cannot rescue a failed reply, an assertion on a non-fallback reply as a no-op, and an assertion on a correlated non-speak event being ignored.

## 0.9.1 — 2026-09-28

Brings the SDK to the Python reference's 0.9.1 (`d33dc2be8b00`). Every addition is new API or a subclass of an existing exception; no signature changed.

- **Sign in as a registered app.** A new `BeginDeviceLoginAsync(scopes, clientName, clientId)` overload, and `DeviceLoginOptions.ClientId` for `LoginWithBrowserAsync`, send `client_id`; without one nothing is sent. `ThalovantHome.HomeAssistantClientId` is `thalovant-home-assistant`. The approval page then shows the platform's name for the app as verified, and approving it again replaces the token it already holds. An id the API does not know is a 400 `unknown_client`. The existing overload is unchanged, since an optional parameter added to it would have broken every compiled caller.
- **Read a pending code as its approver sees it.** `DescribeDeviceLoginAsync(userCode)` (`GET /v1/auth/device/codes/{user_code}`, signed in) returns a `DeviceLoginRequest`: `Scopes`, `ClientName`, `ClientId`, `DeviceName`, `ExpiresAt`, and `ClientVerified`, which is true only when a registered app asked. An unknown, expired or answered code is a 404.
- **A hub that has spoken has accepted the key.** A close with 1000, 1005 or 1008 inside the 750 ms after the handshake is a refusal only while the hub has sent nothing that decrypts under the new session's keys. Any decrypted frame counts: JSON, WIRE-1 binary, a chunk of a larger message, or the hub's encrypted HELLO. After one, the close is a drop, as it is after the window.
- **`ThalovantClientKeyRejectedException`.** A refusal as an XX handshake ends, with nothing from the hub in between, means the hub pinned another key for this client. It is a `ThalovantHubRefusedException`, so existing catches still take it, and it names the folder this client's key is in (`KeyFolder`) and the likely other one (`OtherKeyFolder`). Its message says to re-pair or to share the key folder. `HubSession.RunAsync` gives up on it at once rather than retrying refusals for ten minutes, since no handshake can change which key the hub pinned. After KK the same close is still a plain refusal.
- **The key lives beside the identity file.** `ThalovantIdentity.FromFile` records the file on the new `SourcePath`. On .NET 8, a client given no Noise store keeps that identity's key in a `noise` folder beside the file, so every program reading the same file presents the same key. The first time the folder is used, it copies the key and hub pins from the old shared default (`LocalApplicationData/Thalovant/noise`), but only when that key has met this identity's hub. They are copied, never moved: another program may still read the old folder. The key is copied only with this hub's pin, never without it, and another hub's pin that cannot be read is left behind without stopping the copy. The pins go first and the key last, and a write that fails fails that connection and leaves no key, so the next one copies again instead of meeting the hub with a key of its own. An identity from anywhere else uses the shared default as before, and so does one whose `noise` folder is missing and cannot be created there; a `noise` folder that already exists is kept. netstandard2.1 is unchanged.
- **Compressed WIRE-1 parts inflate to 32 MiB**, up from 1 MiB, which refused legitimate large frames, and is what the reference allows. A payload that would inflate further, or whose zlib stream is truncated or fails its checksum, refuses the frame. .NET's inflaters return what they have when the input runs out, and read a stream with its checksum cut off as whole, so the header and the Adler-32 trailer are now checked. The same holds for compressed metadata: a block that will not inflate now refuses the frame, as it does in the reference. Before, it read as absent, and a clip arrived with no language and no name.
- **`ThalovantContext.StripSsml` uses the same tag rule as the home link's speech.** It feeds `DisplayText` and the reply text. It dropped everything between any `<` and the next `>`, which mangled "5 < 6 and 7 > 3", and it did not handle comments, processing instructions or a `>` inside a quoted attribute. White space is left as it was.
- Runs the reference's new cases: `client_id` and `describe` in `device-login-vectors.json`, and the echoed-input cases in `api-error-vectors.json`. From `home-link-vectors.json` it runs the White_Space trim edges and the `queued` cases, where a reply waits behind a frame held on a real link. From `link-keeping-vectors.json` it runs the `after_authenticated_frame` closes, the `client_key_changed`, `client_key_changed_pinned_here` and `closed_after_first_frame` handshakes, and the `client_key_rejected` supervisor. The handshake cases now connect as a kept link does: the handshake, then the settle window. The loopback hub pins a client's first key as hivemind-core does. Declares `link-carriers` not applicable, since this SDK offers only the WebSocket carrier.

## 0.9.0 — 2026-09-28

Everything a Home Assistant link needs, in the four capabilities the Python reference added for it: sign in on a device, create a connection of a named kind, wait for the hub to admit it, and answer the hub's requests on the data plane -- keeping that link up included. Each is run against the reference's shared vectors: the control-plane cases through a loopback API over the SDK's own HttpClient, the home link through the real WSS transport, and the handshakes against a loopback hub that does the WebSocket upgrade and the Noise handshake for real. The results match the reference's case for case.

- **Device sign-in one step at a time.** `BeginDeviceLoginAsync` returns the code to show and the interval; `PollDeviceLoginAsync` asks once and either returns the token -- kept on `AccessToken`, with its id on the new `TokenId` -- or throws `ThalovantDeviceLoginPendingException` with the `Interval` to wait. A `slow_down` adds five seconds for good, across however many calls the caller's loop makes. An empty scope list is left out of the request, exactly as none is: the API asks for at least one and answers `[]` with a 422 (`LoginWithBrowserAsync` too). `RevokeApiTokenAsync` revokes the token this client signed in with and forgets it; revoking the token in use is idempotent, since one already revoked cannot authenticate its own revoke and the API's 401 counts as revoked, and revoking again sends nothing until the next sign-in. Revoking another token by id still throws what the API said, and a revoke forgets the token only if it is still the one revoked: a sign-in that finished meanwhile installed another. A device-token answer that is not a JSON object has no status, the same as a 2xx with no token. `ThalovantHome.HomeAssistantScopes` is what a Home Assistant link asks for, and all a Free plan can approve.
- `ThalovantDeviceAccessDeniedException` and `ThalovantDeviceCodeExpiredException` are now `ThalovantApiException`, carrying the API's HTTP 400. A handler that catches `ThalovantApiException` ahead of them now takes them first. Every sign-in -- device, password, native -- sets `TokenId` from its own token, so a default revoke never reaches for an id left over from an earlier one.
- **Connections of a named kind.** `CreateClientIdentityOptions.ConnectionType` (one of `ThalovantConnectionTypes`) is sent as `spec.connection_type`, and the API must echo it: a connection made without it is deleted before `ThalovantUnsupportedConnectionTypeException` is thrown. So is a 422 whose `detail` or `code`, or a validation error's `loc` or `msg` (under `errors`, or under a `detail` that is a list), names `connection_type` -- never an entry's `input`, which echoes the spec the SDK sent, `connection_type` and all. `BootstrapIdentityResult` gains `ClientId`, `ConnectionType` and the `Operation` that admits it. `GetClientAsync` and `DeleteClientAsync` are new; the delete reads the etag when none is given, retries once on 412, and counts 404 as deleted.
- **Refusals a caller can branch on.** Every failed control-plane call now throws the kind of refusal it is: `ThalovantAuthenticationException` for 401, 423 and 403 `Insufficient scopes`; `ThalovantPlanException` for 402 and 403 `plan_limit`; `ThalovantAlreadyLinkedException`, with the `ClientId` holding the link, for 409 `home_assistant_already_linked`; and `ThalovantApiUnreachableException` when the API could not be reached at all (it was a plain `ThalovantApiException` with no status before). `ThalovantApiException` is no longer sealed so these can derive from it, each keeps `StatusCode`, `ErrorCode`, `Detail` and `Problem`, and a catch for `ThalovantApiException` still catches every one. The new `RetryAfter` is the wait a 429 names: its body's `retry_after_seconds` (inside `detail`, where the API puts it, or at the top), else `Retry-After`, else `RateLimit-Reset`, which is all the API's own rate limiter sends with its plain-text 429.
- **Admission.** `WaitForAdmissionAsync` follows the operation a create returned: `ready` is admitted; `failed` and `timed_out` throw `ThalovantAdmissionFailedException` with the operation's `ErrorCode`; a 404, or no operation at all, returns at once. A 5xx is ridden out, and so is a 429 -- the wait shares the token's rate limit with the caller's other calls -- for its `RetryAfter` when that is longer than the poll interval, or as an immediate timeout when it is longer than the time left. A 401 or 403 is thrown as the API's own authentication error and an unreachable API as `ThalovantApiUnreachableException`, since neither says anything about the connection; any other refusal of the wait keeps what the API said on `ThalovantAdmissionFailedException.ApiError`. Every read is bounded by the deadline, every wait lasts at least what it should by the monotonic clock (Windows' timer woke a millisecond early on a one-second wait), and a link to another origin -- scheme, host and port -- is never fetched. Running out of time throws `ThalovantAdmissionTimeoutException`, whose message ends "it may still admit it later": a `ThalovantConnectionException` that is also an `IThalovantTimeout`, the new marker `ThalovantTimeoutException` implements too. `ThalovantConnectionException` is no longer sealed.
- **The home link.** `ThalovantClient.AnswerHomeRequests` and `HubSession.AnswerHomeRequests` answer every `thalovant.home.request` with at most one `thalovant.home.response`, sent as a reply, and never after the hub's ten seconds counted from the request's arrival. The handler (`HomeRequestHandler`, returning a `HomeAnswer`) runs on its own: one that throws is answered `failed_to_handle`; one still busy after `ThalovantHome.DefaultHandlerTimeout` (nine seconds), or after what is left of the ten, is answered `timeout` at that moment and cancelled, even when it ignores the token or blocks; one outside the contract is answered `unknown` -- each with empty speech, so the hub speaks its own sentence in the device's language. A reply that could only go out after the bound is withdrawn rather than sent late. `ThalovantHome.AnswerAsync(request, handler, reply, …)` applies the same bound around a transport of the caller's own. Speech goes out as plain text by the portable rules, in linear time whatever the text holds: tags (`<` or `</` and an ASCII letter, up to the next `>` outside a quoted value), comments and processing instructions removed, so "5 < 6 and 7 > 3" and an unclosed tag survive; numeric references, the five XML entities and `&nbsp;` decoded, nothing else; Unicode White_Space collapsed, and only White_Space trimmed. `ThalovantClient.ReplyAsync` and `ThalovantContext.ReplyContext` are the reply itself (OVOS-MSG-1 §5.2): a deep copy of the request's context with `source` and `destination` swapped, and no destination at all for a request that named a destination and no source.
- **A link that stays up.** `HubSession.ConnectAsync` makes one attempt and `RunAsync` keeps the link until the session closes, as `link-keeping-vectors.json` says: a drop dials again at once, a failure waits 10 s doubling to 120 s, refusals wait the same until they have lasted `HubSessionPolicy.RefusalGraceSeconds` (600) and then throw `ThalovantHubRefusedException`, and a changed hub key throws `ThalovantHubKeyChangedException` at once. A close with 1000, 1005 or 1008 during the handshake -- any step of it -- or within 750 ms after it is a refusal, as are a Noise answer that does not authenticate (a wrong password) and a 401 or 403 on the WebSocket upgrade, now on netstandard2.1 too. A pinned KK handshake that fails is followed at once by one XX attempt in the same connect: only XX tells a changed password from a changed hub key, and the pin is still checked. `OnStateChange`, `Connected`, `SettleWindow`, `ReplyAsync` and `HubSession.ForIdentity` are new; the SDK logs nothing.
- The conformance recorder digests a vendored vector file's fractional numbers as written, sorts keys by code point, writes the results file as the reference writes it (byte for byte the same file), and spells strings exactly as the reference's `json.dumps(ensure_ascii=False)` does: System.Text.Json also escaped U+2028, U+007F and the C1 controls, so `home-link-vectors.json` digested differently although every case matched. The first cut of `connection-admission-vectors.json` held fractional seconds, and the recorder's refusal, thrown at process exit, had stopped the record being written at all. The records written before any of this were complete: main's own recorder, run over main's suite, writes exactly the committed `api-errors`, `binary` and `conversation` records, and they equal the reference's on every case.
- Declares the parity contract's `device-login`, `connection-kinds`, `connection-admission` and `home-link` (with `link-keeping-vectors.json`) capabilities against reference `2460eb90bd56`, and brings `DeviceLogin.cs`, `Operations.cs` and `Provisioning.cs` under the `control` evidence they were always part of.

## 0.8.6 — 2026-09-26

- `ThalovantApiException` carries what the API said, not only the line built from it. `Problem` is the whole error body parsed, as a `JsonObject`, when it is a JSON object; `ErrorCode` is its machine-readable code; the new `Detail` is its sentence whole, exactly as sent. The message was the only place the sentence reached a caller, and it is cut at 200 characters: a `platform_image_required` refusal names every image each refused key may be instead, which is longer than that, so the list a caller needed was the part cut off -- and `refused_images`, `allowed_images` and `allowed_repositories` reached nobody who did not parse `Body` by hand. The same held for every structured refusal, `plan_limit`'s `resource`, `limit` and `used` included. The message itself is unchanged, and still never repeats a value the body echoed back from the request. Each read of `Problem` returns a new copy, so one caller cannot change what the next one reads.
- `ErrorCode` follows the rule every SDK now shares: a `code` that is not a string, is empty or is only whitespace is no code, and the code inside a `detail` that is itself an object is read instead. It used to return an empty top-level `code` as the code. `Detail` is read the same way. The constructor is unchanged, and an error code passed to it still wins.
- Response bodies are read as UTF-8 whatever the Content-Type says. The API labels its errors `application/problem+json` with no charset, and a charset added on the way would have re-decoded an accented sentence as something else. An error body that repeats a name keeps its last value, as the other SDKs' decoders do, instead of throwing `ArgumentException` out of the call.
- Declares the parity contract's new `api-errors` capability, run against the Python reference's `api-error-vectors.json`: thirteen responses served through the control plane's own request path and read back through `GetHubAsync`, with the results recorded in `contracts/conformance-results.json`.

## 0.8.5

- Automated patch release of the unreleased changes on `main` since v0.8.4.

## 0.8.4

- Automated patch release of the unreleased changes on `main` since v0.8.3.

## 0.8.3

- Automated patch release of the unreleased changes on `main` since v0.8.2.

## 0.8.2 — 2026-09-18

- A refusal ends an `AskAsync` at once instead of letting it run to the deadline. The hub sends `hive.policy.denied` the instant it refuses, with no request id, and the collector's correlation gate dropped it: the ask waited out its whole budget while a caller told somebody their hub "did not answer in time" about a question it had refused and explained. A denial with no request id is taken when it names the type this ask sent and this ask is the only utterance the client has out; a second ask, a query, or a fire-and-forget utterance still inside the shared 10-second grace window makes it ambiguous, so neither takes it.
- `AskAsync` throws `ThalovantPolicyDeniedException` with `Quota` -- `Period`, `Limit`, `Used`, `ResetAfter` -- for a spent `intent_quota_exceeded`, and a message that fits the refusal rather than offering allow-list advice for a spent day or for `backend_unavailable`.
- An unmatched intent throws the new `ThalovantUnansweredException`. Both remain `ThalovantRuntimeException`, so a caller catching that still catches these.
- `ThalovantUnansweredException.Said` carries what the person said. Both event names put the input in the event's text; the old read of `reason`/`error` left it empty.
- A fire-and-forget utterance whose publish never happened is dropped again, rather than suppressing a real refusal for the rest of the grace window.
- A refusal on a quota the hub sent no numbers for says a quota has run out, rather than claiming "all questions used".
- Quota counts read every numeric shape a `JsonValue` holds -- `TryGetValue<T>` coerces nothing, so `int`, `uint`, `ulong`, `byte`, `short`, `decimal`, `double`, `float` and numeric strings each answer only their own -- and are whole, non-negative and inside a signed 64-bit integer. Reading only `long` made a quota assembled in memory come back as zeros, which a new test caught.
- Declares the parity contract's new `refusal` capability, run against the Python reference's `refusal-vectors.json`.

## 0.8.1

- Automated patch release of the unreleased changes on `main` since v0.8.0.

## 0.8.0

- Carry the conversation between the turns of a named session. A hub keeps nothing for a named session -- OVOS-SESSION-2 §2.2 makes the orchestrator stateless for those -- so whatever a turn activated is discarded the moment it ends, and every follow-up fell past the converse pipeline to the fallback. `ThalovantContext.CarryConversation` and `ConversationSessionFields` carry conversation state only, by allow-list: never `lang`, which would pin a bilingual conversation to whichever language it opened in. The state is remembered under the session id the request used *and* the one the hub answered with, because `ThalovantReply.SessionId` hands the caller the latter.
- Speak the rest of the HiveMind protocol. `OnHive(kind, handler)` listens to the five hive kinds -- `broadcast`, `propagate`, `escalate`, `intercom`, `rendezvous` -- and `PropagateAsync`, `EscalateAsync` and `BroadcastAsync` send. A refusal is a disconnection rather than an error: a hub's HELLO says nothing about what a client may do, so nothing can check first.
- Receive binary frames. This is how a hub answers `speak:synth`: it renders the utterance and sends the audio back, so a client with no synthesiser of its own can still speak, and it is how a file arrives. The Noise framing marks each frame JSON or not, and a frame marked binary was refused outright -- "Binary HiveMind payloads were not negotiated" -- so every one of them was unreachable. `HiveWire.DecodeBinaryFrame` reads WIRE-1 properly, including the four payload-type bits and the clip after them, and `OnBinary(handler)` delivers it.
- Read the metadata of a frame the hub chose to compress. The encoder picks per frame whichever of the two is shorter, so compressed metadata is not an edge case; the clip itself is never inflated whatever the flag says.

## 0.7.2

- Automated patch release of the unreleased changes on `main` since v0.7.1.

## 0.7.1 — 2026-09-13

- Expose advisory reply claim status and first-seen pipeline/skill identifiers, with shared conformance for fallback, mixed stages, legacy hubs and malformed stamps. Existing reply construction remains compatible.

## 0.7.0 — 2026-09-13

- Add managed hub sessions with persistent subscriptions, bounded background retry backoff, terminal close, and no automatic replay of admitted requests. Preferred-origin selection delegates address binding and failed-attempt cleanup to the transport builder.
- Add presentable skill/intent inventories, regional example selection, tri-state catalogue locale support, and private best-effort inventory caches. Explicit language order survives JSON serialization across SDKs; invalid cache records become misses.
- Match Python question detection, including unnamed-locale patterns and Unicode question marks, with shared executable conformance vectors.
- Require reviewed Python reference and consumer evidence in PR and publishing parity checks, with scheduled fresh-dependency conformance checks.

## 0.6.1 — 2026-09-12

- Compare and trim sentence punctuation as full Unicode scalars, preserving supplementary letters that share a surrogate with a punctuation mark.

- Refresh bundled listing rules to thalovant-languages 0.2.1, matching Python 0.6.8 across 270 languages. Preserve regional inheritance and the corrected French/Spanish trailing-word behavior.
- Regenerate public-reference cases for every shipped locale, including Spanish questions and French complete phrases.

## 0.6.0 — 2026-09-12

- Add locale-aware sentence listings, canonical slot examples, fuller phrase ranking and OVOS-compatible regional language selection.
- Snapshot custom language data, preserve selected locale and count unique rendered examples toward limits.
- Bound question regex evaluation and leave failed rules unpunctuated. No new runtime package dependency.

## 0.5.0 — 2026-09-12

- Match Python 0.6.3 request hints, location construction, ordered embedded audio replies, strict bounded hex decoding, and speakable intent examples with original phrase priority.
- Default runtime configuration updates to revision-guarded deep merges. Retry only HTTP 412 (three attempts maximum); fail before writing against older servers. Explicit replacement remains available. Merging now requires both hubs:read and hubs:write scopes, plus a paid plan.
- Add regression coverage for conflict preservation, retry limits, unsupported revisions, audio bounds, caller context preservation, and example ranking.

## 0.4.0 — 2026-09-12

- Reject malformed operation fields with SDK errors and prevent a rounded timer from admitting an extra status request.

- Add hub-addressed skill listing, history, install, update and removal.
- Add optional bounded polling and explicit operation resumption without repeating accepted writes.
- Document shared-runtime scope, authorization and cancellation behavior.

## 0.3.3

- Preserve a description timeout when earlier replies contain only empty or refused definitions; fully answered empty inventories still succeed.

- Redact recognized credential fields recursively in default bootstrap and identity metadata displays, including case, underscore, and hyphen variants; preserve explicit secret serialization and reference fields.

- Preserve successful engine-manifest fallback replies when another engine is policy-denied or silent; propagate caller cancellation and fail when every engine is unavailable.
- Reject duplicate active Ask request IDs and Query IDs on the same client before subscribing or dispatching; preserve separate namespaces and remove reservations on collector cleanup.
- Correct marketplace desired-state examples and fallback permission documentation; restore the missing 0.1.8 and 0.1.9 historical release notes.

## 0.3.2

- Keep admitted encrypted frame sequences owned through caller cancellation, under an independent 20-second physical send budget. Physical timeout or a real write error retires only the captured socket generation.
- Report the actual invalid reply-window parameter and run the full target-framework test suites sequentially to avoid competing cold Noise handshakes.

- Collect terminal query replies while admitted writes retain transport ownership; surface write failures throughout Ask reply phases while preserving terminal/deadline precedence.
- Apply one Ask timeout across connection admission, authentication, sending and
  reply collection. Clip fixed empty-reply and settling windows to that deadline.
- Freeze Ask collection on policy denial or query timeout, retaining only speech
  received before the hard failure, and interrupt optional waits immediately.
- Return the first correlated runtime session ID from Ask and Query while preserving strict request
  correlation and the original request ID.
- Add regressions for blocked connection/send, clipped reply phases, cancellation
  cleanup and explicit event-stream buffer overflow.
- Retire a cancelled or expired event-stream subscription even while its consumer
  pauses between reads; preserve caller cancellation in all Ask gate waits.

## 0.3.1

- Validate both device authorization URLs before displaying a prompt, invoking
  a browser callback, or polling. Accept only HTTP(S) URLs with a host and no
  userinfo, raw whitespace, or control characters; launch with a single URL argument.

- Reject automatic control-plane redirects so 307/308 responses cannot replay
  login credentials to another endpoint.
- Require HTTPS for authorization and request bodies except explicit loopback
  development hosts, and reject URL userinfo without disclosing its contents.
- Enforce redirect policy for injected HTTP transports and add real loopback
  redirect regressions plus validation before I/O.

## 0.3.0

- Add scoped conversations, direct HiveMind query/cascade replies, bounded event
  streams and waits, action/code input helpers, and local connection/health diagnostics.
- Fall back to engine intent names when the detailed listing is silent as well
  as denied. Discover fallback handlers with a bounded optional probe and expose
  known/unknown discovery plus conservative language answerability.
- Keep query collection open after soft intent misses, recover on later speech,
  and retain partial speech when a policy denial or query timeout terminates it.
- Ignore foreign correlated denials and describe replies; retain content-based
  describe matching only when a reply carries no request id.
- Bound queued connect admission by the caller's deadline without cancelling
  another caller's socket. Recheck transport readiness before reusing the client.
- Run the full unit suite on .NET 8 and .NET 9 (Ubuntu and Windows), compile the
  Unity-compatible netstandard2.1 target, and add independent pinned Node
  XX-to-KK loopback interop with encrypted messages and scoped queries.

## 0.2.1

- Publish Noise static keys and hub pins only after a private same-directory temporary file is completely written and flushed. Interrupted writes cannot leave a truncated trusted key; existing keys and pins are never replaced automatically.
- Preserve cross-process locking and validate write/flush failures, process termination during publication, and competing pin creation.
- Correct the packaged README to describe the current 0.2.x WSS-only transport scope.

## 0.2.0

- Bind callbacks, queued sends, handshake completion, and failure cleanup to their owning socket under the same lifecycle lock. Delayed activity cannot reset a replacement connection.

- Implement HiveMind v3 Noise WSS (XXpsk2 and pinned KKpsk0, AESGCM/SHA256), Argon2id PSK derivation, persistent client static keys and server pins, and bounded authenticated binary JSON framing.
- Reject legacy downgrade, unauthenticated application messages, changed pins, replay and malformed chunk sequences; clear ephemeral state on reconnect and failure.
- Add `IHiveMindNoiseStore`/`HiveMindFileNoiseStore` for app-private persistence. Unity/netstandard2.1 requires explicit secure storage; .NET 8 provides private filesystem defaults.
- Preserve net8.0/netstandard2.1 and zero additional runtime packages using the documented Bouncy Castle source subset. HTTP/MQTT runtime implementations remain unsupported.
- Validate independent Node/noble transcript vectors, upstream Argon2/AEAD values and in-memory WebSocket peers, including encrypted ask/reply, reconnect and negative readiness cases.

## 0.1.13

- `ListIntentsAsync` throws `ThalovantRuntimeException` when the hub answers
  `ovos.intent.list` with `ok: false`, instead of reading the missing `intents`
  key as an empty list. A refused listing is not an empty hub, and reporting it
  as no intents showed a person a device that can do nothing; the exception
  carries the hub's `error` text. `DescribeIntentAsync` keeps returning an empty
  list for `ok: false`, which there is a real answer: the hub does not know that
  registration, so the intent simply has no sentences. Reported by the Kotlin
  port's review, fixed in the Python reference as 0.4.40.
- `ThalovantPolicyDeniedException.Allowed` keeps the hub's `allowed` list as the
  platform contract words it: non-empty string entries, trimmed. A number or a
  null there is not a message type, and stringifying one put `"3"` or `"true"`
  in front of an operator reading which types to allow; a blank entry names
  nothing at all. Reported by the Kotlin port's review; the reference settled on
  the same rule in 0.4.41.

## 0.1.12

- Add the intent inventory: `ThalovantClient.IntentsAsync(languages)` reads the
  hub runtime's intent manifest (OVOS-INTENT-4 §10) over the client's own
  session and returns a `HubIntentInventory` — every intent each skill
  registered, per language, with the sentences a person says to reach it as the
  skill's locale files wrote them, `{slot}` placeholders included. No
  control-plane credential is involved. `ListIntentsAsync(lang)` and
  `DescribeIntentAsync(skillId, intentName, lang)` expose the two underlying
  queries (`ovos.intent.list` / `ovos.intent.describe`) as `IntentRegistration`
  rows and `IntentDefinition`s; `IntentInventoryOptions`, `IntentListOptions`,
  and `IntentDescribeOptions` carry the timeout and switches. The models
  (`HubIntentInventory`, `HubSkillIntents`, `HubIntent`) offer `PhrasesFor`,
  `Examples`, and `ToJsonObject()`.
- Queries are correlated by `context.request_id` like every other request, and
  a reply delivered more than once is taken once. Describes are sent together
  and matched by request id, or by the definition's own
  `skill_id`/`intent_name`/`lang` for a hub that does not echo the id; a
  describe that never comes leaves that intent without sentences rather than
  failing the inventory. Language tags compare case-insensitively with `_`/`-`
  folded (`ThalovantContext.SameLanguage`).
- Add `ThalovantPolicyDeniedException` (a `ThalovantRuntimeException`, which is
  no longer `sealed`), thrown at once from the hub's `hive.policy.denied` with
  `DeniedType`, `Code`, `Reason` and the `Allowed` list, instead of waiting for
  a timeout. `IntentInventoryOptions.Fallback` (on by default) falls back to the
  engines' own manifests (`intent.service.adapt.manifest.get` /
  `intent.service.padatious.manifest.get`) when `ovos.intent.list` is refused;
  the result then carries names only, `Source` `engine-manifests`, and `Denied`
  naming the refused query.
- A runtime that attaches each row's `definition` to `ovos.intent.list` when
  asked with `include_definitions` is used as such; one that does not is
  described row by row.
- A describe window that receives no reply contributes nothing instead of
  discarding the other windows' definitions; the call fails only when no window
  produced one, so a hub silent from the start still fails at the first window.
  Windows are contiguous slices, so without this an unresponsive skill with more
  than one window's worth of intents turned the whole inventory into a timeout
  while the same skill with fewer intents only lost its sentences. Reported by
  the Rust port's review.
- Send describes in batches of at most 32, each batch its own subscription
  window, instead of putting every request in flight at once. A hub with 69
  intents in two languages is 138 requests and, with every reply delivered
  twice, 276 inbound events; an SDK whose reply queue is bounded drops replies
  past its capacity and returns an inventory missing sentences. Reported by the
  Rust port's review. The per-batch deadline also means a hub that answers
  nothing fails after one batch rather than holding every request open.
- The four points the ports settled with the reference (Python SDK 0.4.37):
  `HasPhrases` is true only when at least one intent carries at least one
  sentence; the languages given to `IntentsAsync` are trimmed and folded before
  asking, so `en-us`, `en-US` and `en_us` are one language asked once and
  `Languages` keeps the first spelling; an intent registered under both engines
  keeps the template row's sentences whichever order the rows arrive in, and
  the first row seen names its `Engine`; on the names-only fallback the first
  engine to name an intent decides its `Engine` (`adapt` is asked first).
- `ThalovantEvents` gains the constants `IntentList`, `IntentListResponse`,
  `IntentDescribe`, `IntentDescribeResponse`, `AdaptManifestGet`,
  `AdaptManifest`, `PadatiousManifestGet`, and `PadatiousManifest`.
- Internal: the data-plane client now talks to its transport through an
  `IHiveMindBus` seam so the test suite can drive `IntentsAsync` (and
  `AskAsync`) against a fake hub, network-free. No public constructor changed.

## 0.1.11

- Automated patch release of the unreleased changes on `main` since v0.1.10.

## 0.1.10

- Automated patch release of the unreleased changes on `main` since v0.1.9.

## 0.1.9

- Treat intent misses as soft failures and allow a correlated fallback speech
  reply during the empty-reply wait before surfacing an unrecovered miss.

## 0.1.8

- Recognize `ovos.intent.unmatched` alongside `complete_intent_failure` in Ask
  replies. Version 0.1.9 subsequently added the fallback grace period.

## 0.1.7

- Automated patch release of the unreleased changes on `main` since v0.1.6.

## 0.1.6

- Automated patch release of the unreleased changes on `main` since v0.1.5.

## Unreleased

- **Security (F1):** `BootstrapIdentityResult.ToJsonObject()` now redacts the
  secrets of the passed-through `hub`/`client` resources in its default
  (non-secrets) form, the same way the identity is already redacted. Previously
  the default form returned the raw `client` from `POST /v1/clients`, leaking
  the `initial_identify` credentials (`access_key`, `password`, `crypto_key`,
  `mqtt.password`, and the broker `username`/`broker_username`, which can equal
  the access key), the `initial_identify_token`, the echoed `spec` (`apiKey`,
  `password`, `cryptoKey`), any secret-named keys in arbitrary `metadata`, and
  `user:pass@` credentials embedded in endpoint URLs. Identity `metadata` is
  scrubbed the same way. The `includeSecrets: true` path is unchanged and still
  returns the raw credentials.
- **Security (F9):** `ThalovantApiException` messages for failed control-plane
  requests (including `auth/token`, `auth/device/token`, and `POST /v1/clients`)
  now carry only the HTTP status plus, when present, a known human-readable field
  of a JSON error envelope (`detail` string, `detail.message`/`code`, the `msg`
  strings of a FastAPI validation-error array, or `message`/`error`/`title`/
  `code`) — never arbitrary or reflected response-body text. A 4xx that echoes
  the request (for example a 422 whose `input` reflects the `apiKey`/`password`/
  `cryptoKey` the SDK generated) can no longer launder those secrets into the
  message. The full body stays on `ThalovantApiException.Body` and still feeds
  `ErrorCode`.
- **BREAKING:** removed the admin analytics surface. `AnalyticsOverviewOptions`
  no longer exposes `Admin` or `OwnerId`, and `AnalyticsOverviewAsync` no longer
  calls `GET /v1/admin/analytics/overview` — it always uses the workspace
  `GET /v1/analytics/overview`. Code that set `Admin`/`OwnerId` will no longer
  compile.
- The secret-bearing types (`ThalovantIdentity`, `MqttBrokerCredentials`,
  `BootstrapIdentityResult`) are documented and tested as plain `sealed` classes
  with no `ToString()` override, pinning that behavior so a future refactor to
  `record` (whose synthesized `ToString()` would leak secrets) fails the tests.
- Docs: clarified that `BootstrapIdentityResult.ToJsonObject()` (default) is the
  redacted, safe-to-log form while only `includeSecrets: true` returns
  credentials, and made the netstandard2.1 identity-file permission-check skip
  explicit in source (no portable file-mode API before net7.0).

## 0.1.5

- Hub provisioning on `ThalovantControlPlane`: `CreateHubAsync`,
  `UpdateHubAsync`, `DeleteHubAsync`, `ReleaseHubAsync`, `SetHubRatingAsync`,
  `ClearHubRatingAsync`, and `GetHubRuntimeCapabilitiesAsync`, with the
  `CreateHubOptions`, `UpdateHubOptions`, and `ReleaseOptions` bodies.
- Runtime groups: `ListRuntimeGroupsAsync`, `GetRuntimeGroupAsync`,
  `CreateRuntimeGroupAsync`, `UpdateRuntimeGroupAsync`,
  `GetRuntimeGroupConfigAsync`, `UpdateRuntimeGroupConfigAsync`,
  `ReleaseRuntimeGroupAsync`, `DeleteRuntimeGroupAsync`,
  `InstallRuntimeGroupSkillAsync`, and `UninstallRuntimeGroupSkillAsync`, with
  `CreateRuntimeGroupOptions`, `UpdateRuntimeGroupOptions`, and
  `InstallRuntimeGroupSkillOptions`.
- Skill discovery: `ListMarketplaceSkillsAsync` (with
  `MarketplaceSkillListOptions`), `ListRuntimeGroupMarketplaceAsync`, and
  `ListRuntimeGroupInventoryAsync`.
- `UpdateHubAsync` and `DeleteHubAsync` take `etag` as a **required**
  parameter, not an option: the API compares it as `If-Match` against the hub's
  current etag and answers HTTP 412 `ETag mismatch` when it is stale *or
  absent*. No runtime-group route reads `If-Match`, so none of them take an
  etag.
- `CreateHubAsync` sends a generated `Idempotency-Key` unless
  `CreateHubOptions.IdempotencyKey` supplies one, so a retried create after a
  timeout returns the first hub instead of making a second. It is the only
  route in this surface that reads the header; runtime-group creates and skill
  installs do not, and the SDK does not send one there.
- The provisioning writes are paid-gated (`hubs:write` plus a paid plan) and
  answer HTTP 402 `API access requires a paid plan.` on the free tier; a
  missing scope answers HTTP 403 `Insufficient scopes` first. The hub rating
  routes need `hubs:write` but are **not** paid-gated, and the discovery reads
  need only `hubs:read` (marketplace catalog) or `hubs:inspect` (group-scoped
  reads and hub runtime capabilities) and are likewise not paid-gated.
- `GetHubRuntimeCapabilitiesAsync` is the only read here that answers HTTP 409
  when no client is connected. `ListRuntimeGroupInventoryAsync` returns an
  empty `data` list with a pending `source` instead, and
  `ListRuntimeGroupMarketplaceAsync` still returns the catalog.
- `MarketplaceSkillListOptions.OwnerId` and `IncludeInactive` are admin-only
  and are *silently* ignored for other callers rather than rejected, so a 200
  is not proof they applied.

## 0.1.4

- Derive the user agent from the assembly version so the csproj `<Version>` is
  the single place in the repository that names it; `ThalovantDefaults.UserAgent`
  became `static readonly` rather than a compile-time `const`.

## 0.1.3

- Correct the 429 guidance: `ThalovantApiException` exposes the status code, raw body, and decoded error code but not response headers, so read `retry_after_seconds` from the body instead of the `Retry-After` header.

## 0.1.2

- Fix the CI token example in the README to read `THALOVANT_API_TOKEN`, the
  environment variable name used by the other Thalovant SDKs and the MCP
  server. The previous `THALOVANT_TOKEN` matched nothing else in the family.
  The SDK reads no environment variable itself, so this is a documentation
  fix only.
- Document the two per-plan API token 429s: `token_rate_limited` for the
  per-minute rate and `token_quota_exceeded` for the daily or monthly call
  quota (the body names the `quota`, `limit`, and `used`). Both carry a
  `Retry-After` header and `retry_after_seconds`. The SDK does not retry
  automatically.

## 0.1.1

- `ThalovantControlPlane.LoginWithBrowserAsync`: browser device-flow sign-in
  for accounts without a password (for example Google sign-in). Requests a
  device authorization (`POST /v1/auth/device/authorize`), prompts with the
  plain `verification_uri` and `user_code` (or calls a custom
  `DeviceLoginOptions.Prompt`), best-effort opens the browser at
  `verification_uri_complete`, and polls `POST /v1/auth/device/token`
  honoring the server `interval` and `slow_down` back-off (+5s) until
  approval, denial, expiry, or the `Timeout` (default 15 minutes). On
  approval the durable scoped API token is stored on `AccessToken` exactly
  like `LoginAsync`, and a typed `DeviceLoginResult` (`AccessToken`,
  `TokenType`, `Scopes`, `ExpiresAt`, `TokenId`, `Raw`) is returned.
- New exception types `ThalovantDeviceAccessDeniedException` and
  `ThalovantDeviceCodeExpiredException`; polling past the timeout throws
  `ThalovantTimeoutException`, and cancellation surfaces as
  `OperationCanceledException`.
- Documented pre-provisioned token auth for CI:
  `new ThalovantControlPlane(accessToken: ...)` or setting the `AccessToken`
  property directly (already supported since 0.1.0).

## 0.1.0

Initial release of the Thalovant .NET SDK for enterprise .NET (`net8.0`) and
Unity (`netstandard2.1`). Single NuGet package (`Thalovant.Sdk`) with zero
external runtime dependencies (the netstandard2.1 target references only the
System.Text.Json package).

- `ThalovantControlPlane`: `LoginAsync` with optional `scope`/`otpCode`/`recoveryCode`
  (MFA fields are sent as `otp_code`/`recovery_code` only when provided;
  MFA-enabled accounts receive HTTP 401 `mfa_required` without one), hubs and
  public hubs (public discovery is unauthenticated), typed `GetOperationAsync`,
  memory list/summary/create/get/update/delete with all documented filters,
  `AnalyticsOverviewAsync` with the 13 filters and the admin endpoint switch
  (`owner_id` admin-only), and `CreateClientIdentityAsync` with an
  `Idempotency-Key` header, `Active` option, and `initial_identify` parsing.
- `ThalovantIdentity` and `MqttBrokerCredentials` matching the API client
  identify schema, with JSON and secure-file loading (POSIX 600 enforcement
  on the net8.0 target; skipped on Windows) and secret-redacting
  serialization.
- Hub protocol settings (`spec.protocols.{wss,http,mqtt}.enabled`, WSS enabled
  by default) and `data_plane_endpoints` selection with the `wss`, `https`,
  `mqtt` preference order.
- `ThalovantClient` data plane v0.1 over WSS (`ClientWebSocket`):
  authorization query credential, preshared-key handshake with plaintext
  `hello` reply, AES-128-GCM encrypted HiveMessage frames (pure managed
  cipher supporting the 16-byte HiveMind nonce, byte-compatible with the
  Node, Go, and Swift SDKs), `AskAsync` with request-id correlated reply
  aggregation, event handler registration, and `CloseAsync`. HTTPS and MQTT
  data-plane transports throw `ThalovantUnsupportedProtocolException`.
- `ThalovantApiException` with HTTP status code, raw body, and decoded error
  code, plus connection/timeout/runtime/identity/protocol exception types.
