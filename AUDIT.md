# Audit

Known issues, technical debt and review decisions, each tied to the code and the test that shows it.

## 2027-01-02 - Fixed: a redirect could be followed on the hub link and on a handler the SDK could not ask

Run on Linux only, on a pod of the test cluster (.NET SDK 9.0.321, runtimes 8.0.34 and 9.0.23): the three targets build without a warning; `dotnet test` passes, 1302 tests on `net8.0` and 1309 on `net9.0`, none failed or skipped. Not run: Unity, a browser, Windows, macOS, a real hub, GitHub Actions (switched off when this was written).

Found, on `main` at `a4a1ac1`:

- **The hub link followed a redirect.** `HiveMindWssTransport.ConnectAttemptAsync` called `ClientWebSocket.ConnectAsync(url, ...)` (`Transport.cs:537`), and the address holds the access key. `ClientWebSocket` has no redirect option: on .NET it sends its request through a `SocketsHttpHandler` it makes itself, with `AllowAutoRedirect` left at its default, true (`WebSocketHandle.Managed.cs`; read at the tags of .NET Core 3.1, .NET 5, 6, 7, 8.0.0 and 9.0.0). That handler follows 300, 301, 302, 303, 307 and 308 to the address in `Location`, up to 50 times, except from `wss://` to `ws://` (`RedirectHandler.cs`). The SDK then shook hands with whatever answered.
- **A handler the SDK did not know was used as it was.** `DisableAutomaticRedirects` (`ControlPlane.cs:240-253`) knew `HttpClientHandler`, `SocketsHttpHandler` and the inside of a `DelegatingHandler`. For any other type, and for a `DelegatingHandler` with nothing under it yet, it did nothing, and the token or the password went through. This is the case the 0.11.12 review recorded as declined (below, "Declined: redirect control inside a caller's own handler").
- It ran once, in the constructor. A handler switched back on afterwards, or an inner handler given later, kept its redirects.

Fixed:

- `WebSocketDial.ConnectAsync` (`Redirects.cs:171`) connects every hub link. Per build and runtime:

| Build | Runtime | What happens |
| :--- | :--- | :--- |
| `net8.0`, `net9.0` | .NET 8 and later | `ConnectAsync(Uri, HttpMessageInvoker, CancellationToken)` with a `SocketsHttpHandler` of the SDK's, `AllowAutoRedirect = false` (`ConnectDirectAsync`, line 191) |
| `net8.0`, `net9.0` | a browser (WebAssembly) | the browser's own socket, which fails on a redirect by itself; not run |
| `netstandard2.1` | .NET 7 and later | the same method, found by reflection, with an `HttpClientHandler`, `AllowAutoRedirect = false` (`ConnectByReflectionAsync`, line 215) |
| `netstandard2.1` | Unity 2021+ (Mono) | the plain connect. Unity's class library builds `WebSocketHandle.Managed.cs` without the HTTP handler (`#if !MONO`): it opens its own socket and throws on any answer that is not `HTTP/1.1 101`. Read in `Unity-Technologies/mono`, branch `unity-2021.3-mbe`; not run |
| `netstandard2.1` | .NET Core 3.x, .NET 5, .NET 6 | refused before anything is sent: a redirect is followed there and no method takes a handler. These were never supported runtimes |

- A 3xx is `ThalovantConnectionException` with `WebSocketDial.RedirectRefused` (`Transport.cs:553-558`): the status, not the `Location`, not the runtime's exception. `HubSession.RunAsync` retries it like any failed connect.
- `HandlerRedirects.TurnOff` (`Redirects.cs:36`) replaces `DisableAutomaticRedirects`. It runs in the constructor and again in `BuildRequest` before each request that carries a credential (`ControlPlane.cs:2094`), and the request is refused when it cannot show that redirects are off: a type with no public `bool AllowAutoRedirect` (or `AutomaticRedirection`, WinHttpHandler's name), such a property that reads true and cannot be set. A `DelegatingHandler` with no inner handler is asked itself.
- **Review finding (CodeRabbit, pull request 83): a `DelegatingHandler` that answers by itself was refused whatever it declared.** The first version stopped at a `DelegatingHandler` with no inner handler ("has no InnerHandler") before it looked at the property, so a test double built on `DelegatingHandler` could not be made to work. Such a handler is the end of the chain: it is now asked like any other transport, and refused only without the property. An inner handler given later is still followed at the next request. `ADelegatingHandlerThatAnswersByItselfIsAskedLikeAnyTransport`.
- Tests: `RedirectRefusalTests.cs`. The listeners are on loopback ports; the https one has a certificate made in the test.

Still open:

- **A handler can say false and follow anyway.** `AllowAutoRedirect => false` on a type of the caller's is taken at its word. So is what a `DelegatingHandler` of the caller's does by hand with a 3xx it sees.
- **What this breaks.** A test double or a transport of the caller's without the property now throws on requests with a credential: `CHANGELOG.md`, 0.11.16. Seven fakes in this repository's own tests needed the property.
- **Unity is read, not run.** On Unity a redirect fails the connect with the class library's own message, not with `RedirectRefused`. `RuntimeFollowsRedirects` tells Unity from .NET by `Environment.Version` (4.x): a Mono that reported another major version would be refused, which fails closed.
- **The `netstandard2.1` build has no test project.** Its reflection path is run by the `net8.0` and `net9.0` tests (`TheConnectForABuildThatCannotNameTheMethodFollowsNoRedirectEither`). The built `netstandard2.1` assembly was run once by hand, in a console app on .NET 6.0.36, 7.0.20 and 8.0.34 against two loopback listeners, for 301, 302, 303, 307 and 308. The runtime's own `ConnectAsync(Uri, CancellationToken)` went on to the address the redirect named on all three. The SDK sent nothing on .NET 6 (the refusal above), and on .NET 7 and 8 asked the first address once and the named one never, with the "redirect (HTTP <code>), which is not followed" error. That app is not in the repository.
- **A proxy.** The SDK's handler takes the socket's proxy (`TakeProxy`): none for a `ws://` link to this computer, the system's otherwise. A redirect sent by a proxy to its `CONNECT` is not followed either; only the caller's proxy being asked is tested.
- The device-login poll, the browser sign-in and every other API request already went through `BuildRequest`.

## 2027-01-01 - Fixed: the build and the tests ran in the job that publishes

Not run: a publish workflow cannot be tried without publishing. The next release is the test.

Found on `main` at `a64c274`: the job `publish` of `.github/workflows/publish.yml` (line 77) is bound to the environment `nuget` and has `id-token: write` (line 87), and any step of such a job can ask for the identity. In it ran `dotnet restore` (line 139), `dotnet build` (142), `dotnet test` (145) and `dotnet pack` (160). A test package or a build target of any package could have pushed a package or signed an attestation.

Fixed: the job `build` does all of that with `contents: read` and no environment, and hands the two packages on. The job `publish` has no checkout and runs `dotnet` once, for `dotnet nuget push`. Before it signs, it checks that it got the two expected files and no other, and that the one `.nuspec` inside each, read as XML, says `Thalovant.Sdk` at the version of the tag.

Still open:

- **The package is built in the job that runs the test packages.** They are locked, and that job cannot publish or sign, but it writes the file that `publish` then signs and pushes. See `SUGGESTIONS.md`.
- **`publish` cannot tell what is inside the package** beyond its name and version. It trusts `build`, as it trusts `sbom` for the SBOM.
- **`auto-release.yml` runs the tests in the job that then creates the release.** The token of its `release` job can write contents and start workflows (`auto-release.yml:10-12`) and is given to the last two steps, after the build and the tests ran in the same job. It cannot publish, which needs the approval. Not changed here.

## 2027-01-01 - Fixed: the access key went out unencrypted on `ws://`, `ListClientsAsync` was missing, restores were not locked

Nothing in this entry was compiled or run: it was written on a machine that may not build. The tests named below have never run.

Found, on `main` at `34abbd8`:

- **The access key on a cleartext link.** `HiveWire.AuthorizedEndpoint` (`Wire.cs:135-156`) took `ws://` for any host and put the access key in the query (line 153). `HiveMindWssTransport.ConnectAttemptAsync` dialled it (`Transport.cs:478`, `513`). Anyone on the path could read the key.
- **No `list_clients`.** The Python SDK has it (`src/thalovant/control.py:2931`). Here `ControlPlane.cs` had `GetClientAsync` (line 1722) and `DeleteClientAsync` (line 1737) only.
- **No lock file.** There is no `packages.lock.json`, and no project sets `RestorePackagesWithLockFile`.

Fixed:

- `HiveWire.AuthorizedEndpoint` (`Wire.cs:167`) refuses `ws://` off loopback (`IsLoopbackHost`, line 203) before the key is added and before a socket exists. The error names the host only. `CleartextRefusalTests.cs`.
- The refusal has its own type because it must not be retried. As a plain `ThalovantConnectionException`, `HubSession.RunAsync` would have dialled it for ever (`Session.cs`, `Retryable`) and a question would have waited for it (`Question.cs`, `WorthWaitingFor`).
- `ThalovantControlPlane.ListClientsAsync` (`ControlPlane.cs:1748`). `ListClientsTests.cs`.
- **A proxy could read the key of an allowed `ws://` link to this computer.** `ClientWebSocket` takes the default proxy, and .NET's `HttpEnvironmentProxy` skips only what `NO_PROXY` names, not loopback (read in the source of .NET 8.0.0 and 9.0.0). `HiveMindWssTransport.ConnectAttemptAsync` now sets no proxy for such a link (`HiveWire.IsCleartextLoopback`); `CleartextRefusalTests.ACleartextLinkToThisComputerAsksNoProxy`.
- Each project has a `packages.lock.json`, and `ci.yml`, `auto-release.yml`, `publish.yml` and `tools/interop/run.sh` restore from it with `--locked-mode`, then build with `--no-restore`. They check that the file exists first, because locked mode accepts a missing one in silence.
- The SBOM tool was installed in the job that can publish, and restored the project by itself, unlocked. It now runs in the `sbom` job, which can only read, with `--disable-package-restore`.

Still open:

- **No hash is checked for the SBOM tool**, `CycloneDX` 6.2.0. Its version is fixed and its job can only read, so the worst it can do is write a wrong SBOM, which the `publish` job would then sign.
- **`AllowCleartext` sends the key in the clear**, to the proxy too when there is one. That is what it is for. Nothing warns at run time.
- `HubSession.WarmAsync` and `ProbeAsync` hide this refusal, as they hide every failed dial. Nothing is sent, and the next foreground call throws it.

## 2026-12-26 - Fixed in 0.11.14 on .NET 9 and later: a hub that is gone without a word kept its link; open: .NET 8 and Unity

`HiveMindWssTransport` now asks for a sign of life after 20 seconds of silence and ends the link when nothing comes back within 10 (`Transport.cs` `PingAfter`, `PingWait`; `PingTests.cs`). It is the runtime's own ping (`ClientWebSocketOptions.KeepAliveTimeout`), which is why the package has a `net9.0` build.

.NET reports that end in several ways, and each was mishandled or would have been: a read ends as a cancellation, which `ReceiveLoopAsync` took for a disconnect; a socket given up while a handler runs just stops being open, which ended the loop without a word; and a write under way ends as a cancellation nobody asked for, or finds the socket disposed between two frames (`RunOwnedSendAsync`).

Known limits:

- **.NET 8 and Unity** have no such ping (see `SUGGESTIONS.md`). The build decides, not the runtime: an app that targets `net8.0` gets the `net8.0` build on the .NET 9 runtime too.
- **A handler that blocks.** Handlers run on the thread that reads. One that blocks for about 30 seconds while messages of the hub wait can lose a sound link, because the hub's answer waits behind them. Seen in a trial with shortened times on the .NET 9.0 runtime.
- **A long upload on a slow line.** The hub's answer cannot come before the hub has read what was written ahead of the ping. If that takes more than 10 seconds and the hub says nothing meanwhile, a sound link is dropped. The Python SDK has the same limit. Read, not measured.
- Tried on loopback hubs with shortened times, not on a hub that lost its power.

## 2026-12-26 - Fixed in 0.11.13: a link did not follow a sleep or a new network; open: what it cannot tell

`HubSession.RunAsync` held a dead link until the operating system gave up on the connection. It now replaces it (`Moves.cs`, `Session.cs` `RunWatchingAsync` and `DropIfHeldAsync`; `MovesTests.cs`).

Fixed with it: a link that a question brought up did not reset that run's refusal clock, so one refusal after it dropped could end `RunAsync`. It does now, once the hub has accepted the link (`ThalovantClient.LinkAccepted`). A question's own dial does not wait for the settle window, so a link that merely came up proves nothing: a hub that refuses every dial would then never be given up on.

Known limits:

- A VPN that changes neither of the two addresses looked at (`Moves.OwnAddresses`; a split tunnel can) is not noticed, even when the way to the hub changed.
- A temporary IPv6 address that is renewed, a VPN that changes one of the two addresses, or a clock put forward by more than 20 seconds replaces a link that may still have worked. It costs one reconnection, never a question.
- A sleep of less than 20 seconds on the same network is not noticed.
- A link that dies without a move of this computer is found out by the ping since 0.11.14, on .NET 9 and later only (see above).
- A question already sent when the computer moves holds up the new link until it ends, at most its own timeout.
- A `ReplyAsync` still under way when the link is replaced throws `ThalovantConnectionException`: only calls that hold the session are waited for.
- A link that a question makes on the new network, while `RunAsync` waits between two attempts, is compared with the address from before that wait, so it is replaced once for nothing (`Moves.MovedAsync` after `RunWatchingAsync` returns to the held link). It costs one more connection.
- Such a `ReplyAsync` can also dial again on the client the session has just dropped, when the drop falls between its look at the link (`HubSession.ReplyAsync`) and its send (`ThalovantClient.EmitAsync` connects first). The window is a few instructions long. The Kotlin and Swift SDKs closed it on 2026-12-26 by sending such a reply only on a link that is up.

## 2026-12-25 - Fixed in 0.11.10: a session's question outlasted its timeout, and other review findings; open: factories that ignore cancellation

`HubSession.CallAsync` (`Session.cs`) waited for its turn with no bound of the question's own, opened a recovery window its client knew nothing of, and dropped a healthy client when a question expired unsent. `QuestionBudget` (`Question.cs`) now carries one timeout and one window through both layers. `ReviewFollowupTests.cs` fails on the code before it. `SendGate` asks the time again under the send lock, before a nonce is used (`HiveMindWssTransport.SendCapturedAsync`); `QuestionDeadlineTests.cs`.

Still open:

- A client factory passed to `HubSession` must honour its `CancellationToken`. One that does not can hold a question past its timeout, and `CloseAsync` with it. `HubSession.ForIdentity` honours it.
- A question with a timeout under about 260 ms gets no second attempt after a dropped link (`QuestionWait.UntilAsync`). Kept: it is the same in every SDK, and a pause that short has no room for a redial.

## 2026-12-24 - Fixed: a send returned on a link the hub was refusing

In XXpsk2 the client's static key travels in the last handshake message, so the hub's refusal is a close that comes after this client is done. `ThalovantClient.EmitAsync` and `SendHiveAsync` (`Client.cs`) completed when the frame was written, and `HealthcheckAsync` / `DoctorAsync` (`Runtime.cs`) reported the link as good. Fixed by `PublishAsync` and `SessionVerdict`; `SentMeansAcceptedTests.cs` fails on the code before it.

Still open:

- `AskAsync` on a refused link throws a plain `ThalovantTimeoutException` at its deadline: its collector (`Client.cs`, `AskWithinAsync`) does not look at the link once the question is written, unless the hub announced a queue. It is an error, not a false success, but it names the wrong cause and costs the whole timeout.
- A refusal later than 750 ms after the handshake is a drop, by the shared link-keeping contract.
- A close with a refusal code that comes in the 60 ms or so after the 750 ms, while the link is still being looked at (`AcceptAfterWindowAsync`), reads as a refusal: this side cannot tell a close sent late from one read late. Same choice as the Node SDK.
- `HiveMindWssTransport.SendAsync` and `EmitBusAsync` are public and return when the frame is written; documented, with `SessionConfirmed` to read.
- If the hub resets the connection while the client writes its encrypted HELLO, `ConnectAsync` throws a connection error and not the refusal: the reader is still inside the handshake (`Transport.cs`, `HandleHandshakeAsync`).


## 2026-12-17 - Fixed: a question was lost to a short disconnect; open: one written to a dying link

A question asked while the link was down, or whose link died before its first byte, failed at once (`AskAsync`; `tests/Thalovant.Sdk.Tests/QuestionOverADroppedLinkTests.cs`). Fixed by a bounded wait. Still open by design: a question written to a connection that is already dead but not yet known to be, or cut mid-answer, fails and is not resent, because nothing says whether the hub ran it.

## 2026-12-15: known trade-off, slashless special-scheme text loses what precedes `@`

Redaction runs on every string a hub or client map holds, so plain text that starts like a slashless special-scheme URL, such as `https:meet me @ 5pm` or `file:notes@2026.txt`, is shortened (`https: 5pm`, `file:2026.txt`). A URL reader treats those values as userinfo plus host, so they are cut on purpose: leaking a password costs more than a mangled note. Raised by CodeRabbit on the Go and Rust pull requests; not changed.

## 2026-12-15: fixed, userinfo kept in `https:user:pw@host`

Found by CodeRabbit in the previous pull request. The URL prefix required a slash or backslash after the scheme, so for a special scheme (`http`, `https`, `ws`, `wss`, `ftp`, `file`) `https:user:pw@host` kept its password in the redacted output and the identity's printed form. `UrlPrefix` in `Protocols.cs` now accepts no slash after a special scheme (case-insensitive) and still requires one for any other scheme, so `mqtt:zoé@example.com` is untouched. Tests: `Parity0142Tests.cs`. Same fix as the Python reference thalovant-python-sdk #128.

## 2026-12-14: fixed in 0.11.5, a password left in `mqtt://user:pw\@host`, and a rewritten path

`UrlAuthority` (`src/Thalovant.Sdk/Protocols.cs`) stopped every authority at a backslash, so for a non-special scheme the userinfo `user:pw\` was not seen and the password stayed; for a special scheme `https://user:pw@host\path@x` kept the stale rule. `TryUserinfoSpan` is scheme-aware and a tab/newline retry cuts from the original text (`Parity0142Tests`).

## 2026-12-14: fixed in 0.11.4 (Python 0.14.2), a URL that does not parse kept its password

`HubEndpoints.RedactedCredentials` (`src/Thalovant.Sdk/Protocols.cs`) used `Uri.TryCreate` and returned the value as it was when that failed, so `https://user:pw@host:99999`, `https://user:pw@:8443` and `https://user:pw@[::1/x` kept `user:pw@` in `ToJsonObject()` (`selectedEndpoint`, `default_master`, the data-plane endpoints and every URL string of the raw `hub` and `client` records), and a scheme-less `//user:pw@host` was never cut. It now cuts only `user:password@` of the authority, as written. Tests: `Parity0142Tests.OnlyTheUserinfoIsCutAndTheHostIsKeptAsWritten`, `TheRedactedFormCutsUserinfoFromEveryUrlStringIncludingOnesThatDoNotParse`. The query string is not redacted, as in Python.

## 2026-12-14: fixed in 0.11.4, three smaller gaps against Python 0.14.2

- `ThalovantApiException.Detail` ignored `message`, where the intercom refusals put their sentence (`Errors.cs`, `SentenceIn`). `Parity0142Tests.TheSentenceIsTheMessageWhenThereIsNoDetail` and the eight new shared vector cases.
- `ThalovantApiUnreachableException` chained the `HttpRequestException`, which can hold the request (`ControlPlane.cs` `SendAsync`, `BrowserLogin.cs` `SendExchangeOnceAsync`). It has no `InnerException` now (`Parity0142Tests.AnApiThatNeverAnsweredKeepsNoTransportError`).
- `NativeSignIn.CodeFrom` matched scheme, host and path but not the port (`NativeSignIn.cs` `SameTarget`): a callback to another port of the same host was accepted. `Parity0142Tests.ACallbackMustReachTheRedirectUrisPort`.

Already right and now pinned: a `fields` list at the top wins even when empty (`ApiErrorModelTests`, the vector case "a fields list at the top wins over the one inside detail"). Not applicable: intercom error bodies, since this SDK has no intercom route (`Parity0142Tests.ThisSdkHasNoIntercomRouteToScrub`).

## 2026-12-14: fixed in 0.11.3 (CodeRabbit, PR 61), an unreadable 429 was the base type

`BrowserSignIn.Failure` (`src/Thalovant.Sdk/BrowserLogin.cs`) caught the `InvalidOperationException` of a body whose property names System.Text.Json cannot decode and built a plain `ThalovantApiException`, so a 429 like that skipped `ThalovantRateLimitedException`. It now picks the subtype for a 429 and keeps the header wait. Test: `BrowserLoginTests.ARateLimitWhoseNamesCannotBeReadIsStillARateLimit`.

## 2026-12-14: fixed in 0.11.3, the error model lacked `fields` and a 429 kind

The parity audit (Python `origin/main` `2d5a1bc`, digest `e1c20e173380`; report `SmartGic/audit/SDK_PARITY_2026-12-14.md`) passed the gate for every capability. Beside the shared vectors, `ThalovantApiException` (`src/Thalovant.Sdk/Errors.cs`) had no `Fields`, which Python, Rust, Node and Go all read. A 429 also arrived as a plain `ThalovantApiException`, where the others have a rate-limited kind. `ThalovantControlPlane` had no `GetProfileAsync` (Python `get_profile`). All three are added, with tests in `tests/Thalovant.Sdk.Tests/ApiErrorModelTests.cs`.

## 2026-12-14: open, `Problem` and `Body` keep a 422's echoed `input` and `ctx`

On routes outside the API's no-echo list (`thalovant-api` `app/middleware/errors.py` `NO_ECHO_PREFIXES`), a 422 echoes the request in `errors[].input` and `ctx`. `Message` and `ToString()` never carry it (`ApiErrorVectorTests`, `ApiErrorModelTests.ARateLimitNeverPrintsWhatTheBodyEchoed`). `Problem` and `Body` hold it, though, so a logger that destructures exception properties writes a person's words. The shared `api-error-vectors.json` require `problem` whole, so the change starts in the Python reference (`SUGGESTIONS.md`). Python 0.14.2 strips `input` and `ctx` on its intercom routes only; this SDK has none, so the same open point stands for every other route.

## 2026-12-14: test run note

At a load average near 60 from other work, `dotnet test -f net9.0` failed one of 978 tests: `HomeLinkSessionTests.AHubThatClosesRightAfterTheHandshakeRefusedTheCredentials` (`HomeLinkSessionTests.cs:73`, the connect in `Transport.cs:375`). Rerun with the other 63 home-link and API-error tests, it passed. It is a timing test, untouched by this change.

## 2026-11-29: open, a query's failures are not typed as an ask's are

`ThalovantClient.QueryAsync` in `src/Thalovant.Sdk/Runtime.cs` throws a bare `ThalovantRuntimeException` ("Hub reported ...") for a refusal or an unmatched intent with no speech, where `AskAsync` (through `Refusal.ErrorFor`) and the Python reference's query throw the typed `ThalovantPolicyDeniedException` or `ThalovantUnansweredException`. A query whose deadline passes after an intent failure, with no `hive.query.complete`, is also a plain timeout here and the intent failure's error in Python. Neither is a no-reply case; found while porting `ThalovantNoReplyException` (0.11.2) and left unchanged.

## 2026-11-15: fixed in 0.11.1, public-property serializers wrote secrets

`JsonSerializer.Serialize(result)` wrote `Identity.AccessKey` and `Password`, the raw `Hub` and `Client` records, `ThalovantControlPlane.AccessToken`, `DeviceAuthorization.DeviceCode` and `DeviceLoginResult.AccessToken` (`BootstrapIdentityResult` in `ControlPlane.cs`, `ThalovantIdentity` in `Identity.cs`). Fixed by `[JsonIgnore, IgnoreDataMember]`; `SerializationRedactionTests` pins it. Open: `result.Client.ToString()` and `result.Hub.ToString()` are raw `JsonObject`s that print what the API sent; log `result.ToJsonObject()` instead.

## Fixed

- **2^63 reached an out-of-range cast in quota parsing** (fixed 2026-11-03). `ThalovantPolicyDeniedException.WholeInRange` in [`src/Thalovant.Sdk/Errors.cs`](src/Thalovant.Sdk/Errors.cs) compared a double with `long.MaxValue`, which rounds to 2^63. Masked by `WholeCount`'s 2^53 - 1 ceiling, so no denial reported a wrong count. Test: `RefusalVectorTests.AWholeDoubleIsReadOnlyWhileItFitsInALong` in [`tests/Thalovant.Sdk.Tests/RefusalVectorTests.cs`](tests/Thalovant.Sdk.Tests/RefusalVectorTests.cs).

## Decisions

- **The conformance digest is the reference's recipe, not RFC 8785.** [`tests/Thalovant.Sdk.Tests/ConformanceRecord.cs`](tests/Thalovant.Sdk.Tests/ConformanceRecord.cs) reproduces `json.dumps(sort_keys=True, separators=(",", ":"), ensure_ascii=False)` with whole floats written as integers: code point key order (`CodePointOrder`), exact whole numbers (`WholeNumber`), and only the reference's string escapes (`QuoteString`). JCS differs on key order above U+FFFF and on number spelling, and the parity gate compares digests with the reference's own.
- **A device verification URL may be plain HTTP on any host** (CodeRabbit on #26, 2026-11-07). `ThalovantControlPlane.DeviceVerificationUri` in [`src/Thalovant.Sdk/ControlPlane.cs`](src/Thalovant.Sdk/ControlPlane.cs) accepts HTTP or HTTPS with a host and no credentials, as the Python reference's `_safe_browser_url` and the Go port's `validateBrowserURL` do. The URL comes from the API the caller chose, and a loopback-only rule would refuse a self-hosted control plane on a LAN. **Risk accepted:** when that API hands out a remote plain-HTTP page, an on-path attacker can replace the page and ask for the person's credentials even though the API itself is trustworthy. The hosted API answers HTTPS, so this arises only for a control plane deliberately served over plain HTTP. A stricter rule starts in the reference. Tests: `ControlPlaneSecurityTests.DeviceBrowserLauncherAcceptsOnlyWebUrlsWithoutUserinfo` and `DeviceVerificationUrlMayBePlainHttpAsInTheReference`.
- **The admission wait rides out a 5xx at the poll interval** (CodeRabbit on #41, 2026-11-07). `WaitForAdmissionAsync` in [`src/Thalovant.Sdk/ControlPlane.cs`](src/Thalovant.Sdk/ControlPlane.cs) follows the reference's `wait_for_operation` and the shared [`connection-admission-vectors.json`](tests/Thalovant.Sdk.Tests/Fixtures/connection-admission-vectors.json), which count the GETs sent; the timeout bounds it. A backoff would be a cross-SDK contract change.
- **An existing noise folder beside the identity is kept even when it cannot be written** (CodeRabbit on #42, 2026-11-07). `HiveMindFileNoiseStore.Prepare` in [`src/Thalovant.Sdk/NoiseStore.cs`](src/Thalovant.Sdk/NoiseStore.cs) falls back to the shared default only when the folder does not exist and cannot be made, as the reference's `default_state_dir` does; `contracts/sdk-parity.json` records it. Test: `KeyFolderTests`.
- **`Fixtures/noise-node.json` keeps its ChaChaPoly exchanges** (CodeRabbit on #12, 2026-11-07). The file is the Node peer's whole transcript, byte-identical to the Kotlin SDK's copy; [`NoiseTests`](tests/Thalovant.Sdk.Tests/NoiseTests.cs) selects the suite this SDK speaks.

## Browser sign-in (2026-11-08, 0.10.0)

Evidence, at the commit that ports the final reference (python-sdk #113 at `39e31d8`, digest `6dfb3bb31ac7`):

- `DOTNET_ROLL_FORWARD=Major dotnet test --configuration Release --no-build`: 929 passed, 0 failed, on each of net8.0 (on the 9.0 runtime) and net9.0, after the CodeRabbit re-review (921 at `b36a198`).
- All 119 `browser-login-vectors.json` case digests in `contracts/conformance-results.json` equal the reference's. The 98 cases from the first round record exactly what they did.
- Earlier counts: 846 at `f95ece1` (the CodeRabbit review) and 837 at `5cd79dd` (the first push).

### Decisions

- **Code points are counted by hand, not with `Rune`.** `BrowserSignIn.CutToCodePoints` in [`src/Thalovant.Sdk/BrowserLogin.cs`](src/Thalovant.Sdk/BrowserLogin.cs) walks surrogate pairs, because `System.Text.Rune` is not in netstandard2.1. Test: `authorization_urls/a device name longer than 120 code points ...` in [`BrowserLoginVectorTests`](tests/Thalovant.Sdk.Tests/BrowserLoginVectorTests.cs).
- **Percent-encoding is written out, not `Uri.EscapeDataString`.** `BrowserSignIn.PercentEncode` encodes the UTF-8 bytes with upper-case hex, so the URL is the same on every runtime the netstandard2.1 build can land on. Test: the nine `authorization_urls` vectors.
- **The configuration is read from the string as given.**
  - `NativeSignInConfig.UsableAuthorizationEndpoint` splits the address as Python's `urlsplit` does, never through `Uri.Host`, which can hand an international name back in Unicode.
  - `RealHost` accepts a dotted-quad IPv4 address by hand. `IPAddress.TryParse` takes `127.1` and `0x7f.0.0.1`, which the reference's `ipaddress` refuses.
  - A bracketed host must be IPv6, so IPvFuture is refused too.
  - Tests: the 30 `config` vectors, and `BrowserLoginTests.AnAuthorizationEndpointNoBrowserCanOpenIsUnusable`, `...TheReferenceAcceptsIsUsable`, `AHostnameIsAtMost253CharactersOf63CharacterLabels` and the token-endpoint theories. Every case was checked against the reference's own functions at `39e31d8`.
  - This settles the CodeRabbit thread on `https://%/authorize`: it is now refused, as the reference refuses it.
- **The origin check is a backstop here.**
  - `ThalovantControlPlane.RequireApiOrigin` (ControlPlane.cs) is called by `BuildRequest`, which every control-plane request goes through. It refuses a URL whose scheme, host or port is not the API's, with an error with no status.
  - `BuildRequest` appends the path to `ApiUrl`, which ends in `/`, so a path cannot name another authority the way Python's `urljoin` lets `/https://elsewhere/x` do. The check keeps it so.
  - Tests: `NoRequestLeavesTheApiOrigin`, `ARequestOffTheApiOriginIsRefusedWithNoStatus`, `AnOrdinaryApiPathStillReachesTheApi`, and `sign_ins/a token endpoint that would leave the API is refused before anything is opened`.
- **The exchange is written once.**
  - `SendExchangeOnceAsync` replaces the request body with a `SingleUseContent` that refuses a second write. A pipeline that resends it then fails, with an error with no status, instead of presenting the code twice.
  - The resenders it covers are `SocketsHttpHandler` retrying a request whose reused connection failed, and a retry policy in a caller's handler that writes the body again.
  - A caller's handler that buffers the body itself and then resends the buffer is that caller's own transport.
  - Test: `TheExchangeIsWrittenOnceEvenIfThePipelineResendsIt`; a mutation that disables the guard fails it.
- **The listener stops listening before it tells the waiter.** `LoopbackListener.ServeAsync` in [`src/Thalovant.Sdk/BrowserLoopback.cs`](src/Thalovant.Sdk/BrowserLoopback.cs) calls `StopListening` before completing the accepted task. Without this, a thread-pool continuation could connect before the port closed. Test: `BrowserLoginTests.ASecondAnswerAfterTheFirstIsTurnedAway`.
- **The accepted tab waits as long as the sign-in takes.** It has no deadline of its own: the exchange's HTTP timeout bounds it, and `CloseAsync` always answers it at once. This replaces the first round's 60-second bound and settles the CodeRabbit "pending page" thread. Tests: `TheAcceptedTabWaitsAsLongAsTheSignInTakes`, `ClosingTheListenerAnswersATabThatIsStillWaiting`.
- **Every answer is drained.** `AnswerAsync` (and the accepted tab's path) shuts the write side, then reads and drops what the browser still sends for at most `DrainTimeout` (2 s) and `DrainLimit` (1 MiB). No read goes past the budget (`NextDrainRead`). The accepted tab is drained before closing is told it has its page, so `CloseAsync` waits for it at most `CloseGrace`, as the reference's `close()` waits for the accepted task. On Linux the half-close already delivers the page before any reset, so the test asserts the wait itself (`AnAcceptedTabStillSendingWhenTheListenerClosesGetsItsPage`; a mutation that drains after signalling fails it). Closing with bytes unread resets the connection, and macOS then discards the answer. Tests: `AnEarlyAnswerIsNotLostToAReset` (a 600 KB head and a 600 KB unread body), `DrainingAConnectionIsBounded`, `TheDrainBoundsAreTheBriefs`.
- **A `HEAD` answer carries the headers and no body.** `ResponseBytes(..., headOnly: true)`; its `Content-Length` is the page's. Test: `AHeadRequestGetsTheHeadersAndNoBody`.
- **Only RFC 6749's error codes are kept from a callback.** `LoopbackListener.OAuthErrors` holds the seven codes, and anything else becomes null, so a value the page chose (the state, a code) is never repeated. Tests: the `callbacks` vectors on errors, `sign_ins/an error that repeats the state never reaches the error`, `AnErrorTheTabSendsNeverCarriesTheStateOut`.
- **Only a null device name gets the default.** An empty one keeps the hostname off the consent page and sends no `client_name` to a device login. Tests: `sign_ins/an empty device name keeps the hostname off the consent page`, `chooser/an empty device name is not sent to a device login either`.
- **Redaction happens before the message, in one pass, and on a new error.**
  - `ExchangeBrowserCodeAsync` redacts a failed answer before `ApiError` builds the message, which is cut to 200 characters. A cut would otherwise keep a prefix of a secret.
  - `Redactor` replaces every secret at once, longest first, and never inside an existing `[redacted]`. It covers JSON bodies of any shape, escaped spellings included, and any token value a failed answer carries.
  - `WithoutSecrets` always returns a new error with no inner exception, because a transport's own exception can keep the request. It keeps the kind, so `ThalovantApiUnreachableException` stays unreachable.
  - Tests: `AMessageCutToLengthKeepsNoPartOfASecret`, `ScrubbingIsOnePassLongestFirstAndLeavesItsMarkerAlone`, `ATransportFailureDuringTheExchangeCarriesNothingOfTheRequest`, `AnEchoThatIsNotAnObjectIsCleanedToo`, `ATokenAFailedExchangeCarriesNeverReachesTheError`, `ARedactedErrorIsAlwaysANewOneWithNothingRidingAlong`, `EverySecretIsWrittenTheSameWayPercentEncoded`.
- **Connections are bounded, and the callback is never what makes room.** `LoopbackListener.AcceptLoopAsync` holds at most 32 connections, and read buffers grow only as a head arrives.
  - When full, it closes first the oldest connection that has been answered (a rejection, draining).
  - Next, the oldest that has sent nothing and has no bytes waiting (`TcpClient.Available`).
  - A connection whose first bytes have arrived is never closed to make room; with none left to close, the newcomer is closed.
  - This is not in the reference and changes nothing any vector observes. The `Available` check narrows, but cannot close, the gap between bytes arriving and the handler reading them.
  - Tests: `AFloodOfSilentConnectionsCannotCrowdOutTheCallback`, `AnsweredRejectionsStillDrainingMakeRoomForTheCallback` (a mutation that keeps answered connections unevictable fails it), `ACallbackIsNotEvictedWhileSilentConnectionsKeepArriving`.
- **The result is read before the token is kept.** An answer that cannot be read (a lone surrogate in a scope) is an error with no status and leaves no token. Device login's `AcceptDeviceToken` keeps its own order, as the brief asks. Test: `AnAnswerThatCannotBeReadKeepsNoToken`.
- **A Darwin without `/usr/bin/open` is named `ios`.**
  - `BrowserSignIn.PlatformName` checks Android, iOS, tvOS, watchOS and Mac Catalyst first, and Unity's Mono can report OSX on iOS. Android and iOS then follow the rule for elsewhere (a display variable), as the brief maps them.
  - **Risk accepted:** a stripped macOS without `/usr/bin/open` gets a device login; a forced `LoginMethod.Browser` still works.
  - Tests: `ThisMachineIsNamedAsTheBrowserRuleNamesIt`, `APhoneFollowsTheRuleForEverywhereElse`.
- **A body System.Text.Json cannot read is an error, not a crash.**
  - A lone surrogate escape in a property name or a string makes System.Text.Json throw `InvalidOperationException`. The reference's `json` reads it.
  - The configuration, the token answer and a failed exchange are therefore read through `ReadObject` and `Failure`. An unreadable 2xx is an error with no status, and an unreadable failure keeps its status without its body.
  - `NativeSignInConfig.FromPayload` keeps its `FormatException` contract, so `Auto` still turns to a device login.
  - The rest of the SDK's error parsing (`ThalovantApiException.ParseProblem`, `api-errors`) is unchanged.
  - Tests: `ATokenAnswerWhoseNamesCannotBeReadIsAnErrorWithNoStatus`, `AFailedExchangeWhoseValuesCannotBeReadKeepsItsStatus`, `AConfigurationThatCannotBeReadIsUnusableAndAutoTurnsToADeviceLogin`.
- **A failed exchange's body that is not JSON is withheld.** It cannot be searched for a token it does not name, so `Body` is `WithheldBody`. The api-errors fields come from JSON only, and the reference's error keeps nothing of such a body. Test: `AFailedExchangeBodyThatIsNotJsonIsWithheld`.
- **The code is redacted as a URL or a form would spell it too** (`PercentEncode`, `WebUtility.UrlEncode`). Test: `TheCodeIsRedactedAsAUrlWouldSpellItToo`.
- **Declined, as the cross-SDK contract: a final label like `0x1`.** CodeRabbit asked to refuse `https://example.0x1/a`, as WHATWG host parsing would. The reference's `_real_host` at `39e31d8` accepts it (only an all-decimal last label must be IPv4; even `https://0x7f/a` passes), and no vector pins it. Refusing it here would refuse a configuration every other SDK accepts. Reported to the lead.
- **Declined, as out of reach: a caller's handler that buffers the exchange body and resends the buffer.** `SingleUseContent` refuses a second write of the body. But `HttpContent` buffers on `ReadAs*Async` without calling back, and a later send copies the buffer. A pipeline that does that has its own retry policy for POST, the case the brief leaves with the caller ("A caller's own requests session would resend it only if it mounted a retry policy that allows POST"). The SDK's own stack never buffers or resends the exchange. Reported to the lead.
- **Was declined, changed on 2027-01-02: redirect control inside a caller's own handler.** The exchange goes through `BuildRequest`, as every credential-bearing request does.
  - Automatic redirects are switched off on every handler the SDK can reach, a 3xx is an error, and an injected `HttpClient` is refused.
  - The reasoning then: a terminal `HttpMessageHandler` of the caller's own is the caller's transport, and `HttpClient` has no per-request redirect switch. Both are still true, so the SDK cannot switch such a handler's redirects off. It now refuses to give it a credential unless the handler says it follows none (entry of 2027-01-02 at the top). What a handler does against its own word stays the caller's.

### Open

- **net8.0 not run on a .NET 8 runtime locally.** The workstation has only the 9.0 runtime, so the net8.0 test build ran with `DOTNET_ROLL_FORWARD=Major`; CI runs net8.0 and net9.0 on ubuntu-latest and windows-latest.
- **Windows makes the vector suite slower.** Each `closed` check connects to the stopped port, and Windows retries a refused loopback connect for about two seconds.
- **`ai_disclosure` is only in `DeviceLoginResult.Raw`.** The porting brief keeps it out of the typed result in this round.
- **docs.thalovant.com.** The .NET SDK page does not yet describe browser sign-in; the README's "Not in the docs yet" section does.

## Open

- Browser sign-in has open items of its own: see [Browser sign-in (2026-11-08, 0.10.0) → Open](#open) above (net8.0 runtime, Windows timing, `ai_disclosure`, docs.thalovant.com). Nothing else is recorded.

## Chat apps not covered (2026-11-03)

- **What:** this SDK has no methods for the chat apps routes (`/v1/bridges`), which the Python, Node, Go and Rust SDKs and the MCP server cover. `contracts/sdk-parity.json` records `chat-apps` as not applicable.
- **Status:** a scope decision, not a defect: the API's impact records for chat apps list no obligation here. Revisit if an app built on this SDK needs to manage chat apps.

**Managed hub recovery.** The recovery path accepts only a matching request ID with the explicit interim flag. It never sends a second command.
