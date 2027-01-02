# Suggestions: thalovant-dotnet-sdk

## A handler for tests that says it follows no redirect

- **Problem:** since 2027-01-02 a handler type of the caller's must declare `public bool AllowAutoRedirect => false` before it is given a credential. Every test double needs that line, and nothing in the package says so at compile time.
- **Proposal:** a small public base class, for example `ThalovantTestHandler : HttpMessageHandler`, that declares the property and takes a `Func<HttpRequestMessage, HttpResponseMessage>`; or an interface the SDK looks for before it reflects.
- **Impact:** low; a convenience for people who test against the SDK.

## The `netstandard2.1` build on .NET 6 and earlier

- **Problem:** that build refuses to connect to a hub on .NET Core 3.x, .NET 5 and .NET 6, because their WebSocket follows a redirect and cannot be told not to. Those runtimes are out of support and were never supported here, but an app on one of them stops connecting with the next release.
- **Proposal:** if anyone reports it, send the upgrade request by hand over a `SslStream` for those runtimes, as Unity's class library does, instead of an opt-out that would bring the redirect back.
- **Impact:** unknown; no user on these runtimes is known.

## Pack in a job that never restores the test packages

- **Problem:** since 2027-01-01 the `build` job of `publish.yml` cannot publish or sign, but it packs in the workspace where the test packages were restored and run. One of them could change the package that `publish` then signs and pushes. The Python SDK builds in a job that installs no test dependency.
- **Proposal:** a `test` job (restore the solution, build, test) and a `build` job that restores and builds `src/Thalovant.Sdk/Thalovant.Sdk.csproj` alone, then packs. Try the project-only build in `ci.yml` first: no run has built the package that way.
- **Impact:** low; the test packages are locked by content hash.

## A typed page for `ListClientsAsync`

- **Problem:** it returns a `JsonObject`, because the Python reference names no field of the answer. Callers pick out the list and the next cursor by hand.
- **Proposal:** once the reference names the fields, add a typed page beside the raw call.
- **Impact:** low; blocked on the reference.

## Notice a dead link without a move on .NET 8 and in Unity

- **Problem:** before .NET 9, `ClientWebSocket` sends keep-alive frames that expect no answer, so a link that dies while the computer stays where it is (the hub loses power, a router forgets the connection) looks up for many minutes, and `HubSession.RunAsync` holds it. On .NET 9 and later the ping finds it in about 30 seconds since 0.11.14.
- **Proposal:** a message that every hub answers, which the platform contracts must name first. A browser page needs the same (`thalovant-node-sdk`).
- **Impact:** medium. Home Assistant style links stop missing requests after a hub's power cut.

## Keep a 422's echoed words out of `Problem` and `Body` (after the Python reference)

- **Problem:** `ThalovantApiException.Problem` and `Body` keep the whole answer. On routes outside the API's no-echo list, a 422 echoes the request in `errors[].input` and `ctx`, so a logger that destructures exception properties writes a person's words. The shared `api-error-vectors.json` requires `problem` to keep them today.
- **Proposal:** when the Python reference changes the vectors (its `fix/intercom-problem-privacy` work), port it: drop or mark `input`/`ctx` in `Problem`, and keep `Body` out of serialization (`[JsonIgnore, IgnoreDataMember]`, as 0.11.1 did for secrets).
- **Impact:** medium. Defence in depth for every 422.

## `ai_disclosure`, notifications and fleet devices

- **Problem:** the API sends `ai_disclosure` on sign-in token answers (contract 14) and has `/v1/notifications` and `/v1/fleet/devices`. No SDK has typed access to them, the reference included (2026-12-14 audit). A caller can already read the disclosure from the token answer this SDK keeps, `DeviceLoginResult.Raw["ai_disclosure"]`; only a typed property is missing.
- **Proposal:** port them after the Python reference adds them with vectors. `ai_disclosure` comes first.
- **Impact:** medium for apps that must show the disclosure.

## Decide whether this SDK should manage chat apps

- **Problem:** chat apps (`/v1/bridges`) are not covered here; they are recorded as not applicable.
- **Proposal:** if an app or service built on this SDK needs to connect or pause chat apps, record the obligation in the API's impact file first, then port the Python reference's `chat-apps` capability (models, `SecretValue`, the twelve owner routes, `fields` on the API error).
- **Impact:** low today; avoids a silent gap if such an app appears.

## Drop the old reference digest once the Python producer merges

- **Problem:** `contracts/sdk-parity.json` accepts both `57c7e71f6456` and the final browser-sign-in candidate `6dfb3bb31ac7` during the rollout.
- **Proposal:** once thalovant-python-sdk `main` carries the candidate (python-sdk #113 merged), remove `57c7e71f6456` in a follow-up, re-running `check-sdk-parity.py --consumer thalovant-dotnet-sdk`.
- **Impact:** low; keeps the acceptance honest about what was reviewed.

## Surface `ai_disclosure` when the reference types it

- **Problem:** a browser sign-in's token answer carries `ai_disclosure`; this SDK keeps it only in `DeviceLoginResult.Raw`, as the porting brief asks for this round.
- **Proposal:** add a typed property when the Python reference adds it to `ApiToken`.
- **Impact:** low; a convenience for apps that show the disclosure.

## Share one loopback test server

- **Problem:** `tests/Thalovant.Sdk.Tests/LoopbackApi.cs` and the `TinyHttpServer` in `BrowserLoginVectorTests.cs` both read HTTP/1.1 off a `TcpListener`. They stay separate because `LoopbackApi.cs` is evidence for three capabilities, and the browser vectors have to rewrite the exchange body (the generated verifier) before comparing it.
- **Proposal:** give `LoopbackApi` a body-normalising hook and move the browser tests onto it in a change that re-reviews those three capabilities.
- **Impact:** low; less test code.

## Describe browser sign-in on docs.thalovant.com

- **Problem:** the .NET SDK guide still describes only password and device sign-in.
- **Proposal:** move the README's "Sign in through the browser" section into the guide in the 0.10.0 release train.
- **Impact:** medium; it is the sign-in most desktop callers should use.

## Hub-side deduplication of questions by request id

- **Problem:** a question cut after its first byte cannot be resent safely, because the hub would run a second copy (a light switched twice, two timers).
- **Proposal:** the hub remembers the `request_id` of each utterance it dispatched for a minute and drops a repeat, and says so in its HELLO; only then may the SDKs resend a written question.
- **Impact:** medium effort, hub and all SDKs; closes the remaining case.

## End a question at once when the hub refuses the link

- **Problem:** `AskAsync` on a link the hub refuses waits out its whole timeout and reports a timeout (see `AUDIT.md`, 2026-12-24).
- **Proposal:** after the question is written, let the session's `SessionVerdict` fail the collector when it settles as refused. Do the same for a drop only if the shared contract says so: an answer may still come after a reconnect.
- **Impact:** small; the person sees the real cause in under a second.

**Managed hub recovery.** Keep the late-answer and cancellation checks when changing request deadlines.
