# FAQ: thalovant-dotnet-sdk

**`EmitAsync` returned. Did the hub act on the message?**
Not necessarily. For `EmitAsync`, `ReplyAsync`, `SendUtteranceAsync`, `SendActionAsync`, `SendCodeAsync`, `PropagateAsync`, `EscalateAsync` and `BroadcastAsync` (0.11.9 and later), returning means the message was written and the hub holds the session: it accepted this client's key and password (unless you closed the client while the send waited: it then returns at once). It does not mean a skill handled the message, or that the hub let this connection send it. A refusal that arrives more than 750 ms after the handshake is not seen either. Use `AskAsync` when you need an answer.

**Why does a send throw `ThalovantClientKeyRejectedException`?**
The hub pinned another Noise key for this connection, often because the identity file was copied without its key folder. Before 0.11.9 the same send returned and the message was lost. Connecting again cannot fix it: use the key folder the hub trusts (the error names the one in use), or pair again.

**Why is the first send on a new connection slower than the next ones?**
On a first contact (an XX handshake) a hub that accepts the key says nothing, and one that refuses it closes. The send waits for the first sign of either, usually no longer than about 850 ms after the handshake. A program starved of threads can wait longer; after about 11 seconds with no verdict the send throws a `ThalovantConnectionException`. The message itself goes out at once. Later connections use KK and do not wait.

**The connection says `ready`. Is it healthy?**
`ConnectionInfo().Phase` and `HandshakeComplete` only say this client finished its side. `HealthcheckAsync()` waits for the hub's side: it throws the refusal if there is one, and `ThalovantHealth.Confirmed` says whether the hub holds the session. Its `timeout` bounds the connect, not that short wait; a cancellation token ends both.

**Why does a request say "Credential-bearing requests need an HTTP handler that is known to follow no redirect"?**
You passed `ThalovantControlPlane` an `HttpMessageHandler` of a type the SDK cannot ask about redirects (0.11.16 and later). A 307 or 308 it followed would repeat the request, token or password included, at another address, so the request is not sent. Give the handler a public `bool AllowAutoRedirect` property that reads false (with a setter, the SDK sets it to false itself), and make sure the handler really follows none. `HttpClientHandler`, `SocketsHttpHandler` and any `DelegatingHandler` around them need nothing: the SDK switches their redirects off. A `DelegatingHandler` with no inner handler, which answers by itself, needs the property too. A handler that has already sent a request with redirects on cannot be changed: set `AllowAutoRedirect = false` before its first request. Requests with no credential (`ListPublicHubsAsync`) are not affected.

**Why does `ConnectAsync` say the hub's address "answered the WebSocket request with a redirect"?**
The address you dial sent the SDK elsewhere (HTTP 301, 302, 303, 307 or 308). The address holds the access key, so the SDK does not go there. Use the hub's own address. If the message is "This .NET runtime ... follows a redirect of the WebSocket request", the app uses the `netstandard2.1` build on .NET Core 3.x, .NET 5 or .NET 6, where a redirect cannot be stopped: run it on .NET 8 or later.

**Why does `ConnectAsync` say "Refusing ws:// to ..."?**
The access key is part of the hub address. Over `ws://` it is not encrypted, so anyone between you and the hub can read it. The SDK refuses such an address with `ThalovantCleartextRefusedException`, before anything is sent, unless the host is `localhost`, in 127.0.0.0/8 or `::1`. Give the identity a `wss://` address. If the hub has none and you trust the network, set `AllowCleartext = true` on the `ThalovantClient`, or call `HubSession.ForIdentity(identity, allowCleartext: true)`. Another name for your own computer is refused too: no name is looked up. Code: `HiveWire.AuthorizedEndpoint` and `IsLoopbackHost` (`Wire.cs`); tests: `CleartextRefusalTests.cs`.

**What happens to a question when the connection drops?**
If the link was up and drops, `AskAsync` waits up to 6 seconds (less if the caller's timeout is shorter) for it to come back and sends the question then. If the link goes after any part of the question was written, the call fails and the question is not sent again: it may already have run. Ask again only if running it twice is harmless.

**What happens when the computer sleeps or changes network?**
`HubSession.RunAsync` replaces the link (0.11.13 and later): 2 to 3 seconds after a new network, and about one second after a sleep of more than 20 seconds. It waits for a question under way to end first; that question is left to its own timeout and is never sent again. Without `RunAsync`, or with a `ThalovantClient` alone, nothing watches: the link ends when the operating system gives up on the connection, which can take many minutes. In an app that targets `net9.0` or later a ping finds it out within about half a minute (0.11.14). The network is told by the addresses the computer goes out from (one for IPv4, one for IPv6): a VPN that changes one of them replaces the link once, and one that leaves both alone (a split tunnel can) is not noticed. Implemented in `Moves.cs` (`Moves`) and `Session.cs` (`HubSession.RunWatchingAsync`); tested in `MovesTests.cs`.

**What if the hub disappears while my computer stays where it is?**
In an app that targets `net9.0` or later, the link asks the hub for a sign of life after 20 seconds of silence and ends when nothing comes back within 10 (0.11.14 and later). `HubSession.RunAsync` then dials again; without it, the next call finds the link closed. A question already sent is left to its own timeout, as after any drop. An app that targets `net8.0` gets the package's `net8.0` build, on the .NET 9 runtime too, and that build has no such ping; nor has Unity. There the next question that goes unanswered tells. Implemented in `Transport.cs` (`HiveMindWssTransport.PingAfter`, `ReceiveLoopAsync`); tested in `PingTests.cs`.

**How do I wait out a rate limit?**
Catch `ThalovantRateLimitedException` (0.11.3 and later; every HTTP 429) and wait `RetryAfter` before trying again. `RetryAfter` is null when the API named no wait. Use a short backoff then. It is still a `ThalovantApiException`.

**Which settings did the API refuse?**
`ThalovantApiException.Fields` (0.11.3 and later) lists the names the problem's `fields` names, at its top or inside an object `detail`. It holds names, never values. A `fields` list at the top wins even when it is empty (0.11.4); the list inside `detail` is read only when the top one is absent or not a list.

## Why is `Detail` set for an intercom refusal, and why does an unreachable API have no `InnerException`?

Since 0.11.4 `Detail` is the body's `detail` string, else the `detail` inside an object `detail`, else the body's `message`, else the `message` inside an object `detail`; a `detail` sentence always wins. The intercom refusals carry their sentence in `message`. A `ThalovantApiUnreachableException` has no `InnerException` any more: the `HttpRequestException` can hold the request, and an announcement's text is in its body. Its message still says why (`Thalovant API request failed: ...`).

**How do I show who a program is signed in as?**
`await api.GetProfileAsync()` returns the account from `GET /v1/users/profile` (`id`, `email`, `display_name`, `role`, `plan`, `scopes`). A 401 is a `ThalovantAuthenticationException`.

**Can logging an API error write what the person typed?**
`Message` and `ToString()` cannot: the shared vectors and `ApiErrorModelTests` pin that a 422's echoed `input` never reaches them. `Problem` and `Body` still hold the whole answer, the echoed `input` and `ctx` included. Do not log them whole, and do not destructure the exception's properties into a log (Serilog's `{@Error}` with an exception destructurer, for example). Read `ErrorCode`, `Detail` and `Fields`.

**Can I manage chat apps (Telegram, Discord, Matrix, Mattermost, Twitch bridges) with this SDK?**
No. Chat apps are managed from the console, the Python, Node, Go and Rust SDKs, or the MCP server. `contracts/sdk-parity.json` records the `chat-apps` capability as not applicable here.

**Why does this repository change when the Python SDK adds a feature?**
The Python SDK is the parity reference. Each consumer records the reference digest it has reviewed, and answers every capability, in `contracts/sdk-parity.json`; the reference cannot release until every consumer has.

**How do I sign a person in from a desktop app or a command-line tool?**
Call `ThalovantControlPlane.InteractiveLoginAsync()`. On a machine with a browser it signs in through it (`BrowserLoginAsync`: PKCE on a `http://127.0.0.1:<port>/callback` redirect); over SSH, in CI (`CI` set), on Linux without `DISPLAY`/`WAYLAND_DISPLAY`, or against an API without `GET /v1/auth/native/config`, it uses a device login. `InteractiveLoginOptions.Method` forces `LoginMethod.Browser` or `LoginMethod.Device`.

**Why browser sign-in rather than a device code?**
A device code can be read off one screen and approved by somebody else (device-code phishing). With a loopback redirect, the browser that approves delivers the code to its own computer's `127.0.0.1`, so a link or code sent to someone on another computer delivers nothing to the sender. That is all it promises: a forwarded callback port (`ssh -L`, a port-forwarding tool) or another user of the same computer can still complete a sign-in. Device login stays for machines with no browser.

**The browser did not open. What now?**
Unless you passed `BrowserLoginOptions.Prompt`, the URL is printed as well (`Opening your browser to sign in to Thalovant. If it does not open, visit:`); open it by hand. A `Prompt` receives the URL in place of the print, so showing it is then up to your callback. Pass `Opener` to open it your own way, or `OpenBrowser = false` to only print it.

**What does a browser sign-in throw?**
`ThalovantDeviceAccessDeniedException` when the person denies it, `ThalovantDeviceCodeExpiredException` after the timeout (300 s by default), both with no status; a `ThalovantApiException` with status 400 and detail `invalid_grant` when the API refuses the code (start again; a code is never reused); a 404 `ThalovantApiException` from `BrowserLoginAsync` against an API without browser sign-in. The code, the verifier, the state and the token never appear in an exception.

**Does it work in Unity, on Android or on iOS?**
The code compiles for netstandard2.1. Android and iOS are neither Windows nor macOS, so the browser rule asks them for `DISPLAY` or `WAYLAND_DISPLAY`, as it asks Linux, and a phone sets neither: `LoginMethod.Auto` picks a device login there. The apps sign in through their own flow (`NativeSignIn.Begin` and `CompleteNativeSignInAsync`); forcing the browser there is not supported.

**How do I keep my hostname off the consent page?**
Pass `DeviceName = ""` (to `BrowserLoginOptions` or `InteractiveLoginOptions`). Only a null name gets the default, `thalovant-dotnet-sdk on <hostname>`; an empty one sends no name, to the browser sign-in and to a device login alike.

**Why was my API's browser sign-in configuration refused?**
`NativeSignInConfig.FromPayload` refuses an address a browser could not safely open: a host that is not an IPv6 literal in brackets, a dotted-quad IPv4 address or ASCII DNS labels (write an international name in its `xn--` form; `%`, `_` and empty labels are refused), port 0, or a token endpoint with a `:` or a broken `%` escape. In `LoginMethod.Auto` that means a device login; `BrowserLoginAsync` throws it as an error with no status.


## Does `JsonSerializer.Serialize(result)` write the access key?

No (0.11.1 and later). The secret properties are `[JsonIgnore, IgnoreDataMember]`; `ToString()` is the type name. Read `result.Identity.AccessKey` or `result.ToJsonObject(includeSecrets: true)` on purpose to persist an identity. 0.11.0 wrote them.

## What does an ask throw when the hub says nothing?

`ThalovantNoReplyException` (0.11.2 and later) when the hub finished the request and spoke nothing, as for "stop" or a command that only acts: `ovos.utterance.handled` for `AskAsync`, `hive.query.complete` for `QueryAsync`. It is a `ThalovantTimeoutException`, so older handlers still catch it, and `HubSession` keeps its connection on it. A hub that never said it finished is never "no reply": with no speech and no failure event, the deadline raises a plain `ThalovantTimeoutException`.

**Managed hub recovery.** `AskAsync` normally waits 12 seconds. Only a matching recovery notice before any answer grants up to 45 additional seconds once. An explicit `timeout` or cancellation still limits the call. On a `HubSession` that includes waiting for the call before it and connecting: a question whose `timeout` passes first is not sent. The client never repeats the command.
