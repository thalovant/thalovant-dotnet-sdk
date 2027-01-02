# Maintenance Report

## 2027-01-02 - No redirect is followed on the hub link or on a handler the SDK cannot ask

Why: the hub address holds the access key, and API requests carry the token or a password. A redirect that is followed repeats them at the address the answer names. Two paths could still follow one: the hub link's own `ClientWebSocket`, and an HTTP handler of a type the SDK did not know.

Caveats first:

- **This breaks handlers of your own.** An `HttpMessageHandler` type without a public `bool AllowAutoRedirect` that reads false is no longer given a token, a password or a body: `ThalovantApiException` before anything is sent. Test doubles are the usual case; seven in this repository needed the property.
- **The `netstandard2.1` build no longer connects to a hub on .NET Core 3.x, .NET 5 or .NET 6**, which were never supported. Unity and .NET 7 and later connect as before.
- A handler is taken at its word: one that says false and follows anyway is not caught.
- Not run: Unity, a browser (WebAssembly), Windows, macOS, a real hub, a real proxy, `tools/interop`. The tests ran on Linux only. The `netstandard2.1` build has no test project: it was run by hand, once (below).

Changed:

- `src/Thalovant.Sdk/Redirects.cs` (new): `HandlerRedirects.TurnOff` and `WebSocketDial`.
- `src/Thalovant.Sdk/ControlPlane.cs`: `DisableAutomaticRedirects` is gone; the constructor and `BuildRequest` call `HandlerRedirects.TurnOff`, and `BuildRequest` refuses a request with a credential when redirects cannot be shown to be off.
- `src/Thalovant.Sdk/Transport.cs`: `ConnectAttemptAsync` connects through `WebSocketDial.ConnectAsync`; a 3xx is `ThalovantConnectionException` with the status alone.
- Review finding, same day (CodeRabbit, pull request 83), checked and fixed: a `DelegatingHandler` with no inner handler was refused before its property was looked at, so one that answers by itself could not be made to work. It is now asked like any other transport.
- `tests/Thalovant.Sdk.Tests/RedirectRefusalTests.cs` (new). Seven test files whose fake handler now declares `AllowAutoRedirect`: `ApiErrorModelTests.cs`, `ApiErrorVectorTests.cs`, `BrowserLoginTests.cs`, `ConnectorConnectionsTests.cs`, `Parity0142Tests.cs`, `PythonParityTests.cs`, `RequestBuildingTests.cs`.
- `contracts/sdk-parity.json`: the sha256 of the changed files, `Redirects.cs` and `RedirectRefusalTests.cs` under `runtime` and `control`, a sentence in each, and the reference digest `8fffb9096b07` (thalovant-python-sdk #145: a redirect of a hub request is never followed).
- `README.md` ("No redirect is followed"), `CHANGELOG.md`, `AUDIT.md` (the declined entry is updated), `FAQ.md`, `QUICK_FACTS.md`, `SUGGESTIONS.md`.

Not changed: the version (the release workflow bumps it), the dependencies and the lock files, the public API (both new classes are internal), an injected `HttpClient` (still refused for requests with a credential), `contracts/conformance-results.json`.

Verification, on a pod of the test cluster (Linux x64, .NET SDK 9.0.321, runtimes 8.0.34 and 9.0.23); nothing ran on GitHub Actions, which was switched off:

- `dotnet restore Thalovant.Sdk.sln --locked-mode`, then `dotnet build --configuration Release --no-restore`: `net9.0`, `net8.0` and `netstandard2.1`, 0 warnings, 0 errors.
- `dotnet test --configuration Release --no-build`, on the final tree: 1302 passed on `net8.0`, 1309 on `net9.0`, 0 failed, 0 skipped. Of these, 47 on each are `RedirectRefusalTests.cs`.
- The 46 of the first version with `ControlPlane.cs` and `Transport.cs` as on `main` (`a4a1ac1`): 20 fail on each target, the 15 on the hub link and 5 on handlers. The 15 API cases on `HttpClientHandler`, `SocketsHttpHandler` and the SDK's own handler pass there too: `main` already switched those off.
- The built `netstandard2.1` assembly in a console app (not in the repository) on .NET 6.0.36, 7.0.20 and 8.0.34, two loopback listeners, 301, 302, 303, 307 and 308. The runtime's own connect contacted the address the redirect named, on all three. Through the SDK: nothing sent on .NET 6 (`ThalovantConnectionException`, "This .NET runtime (6.0.36) follows a redirect ..."); on .NET 7 and 8 the first address asked once, the named one never, and the "redirect (HTTP <code>), which is not followed" error.
- `check-sdk-parity.py --workspace <dir> --consumer thalovant-dotnet-sdk` with the Python SDK at `cc20a98`: "acceptance records verified". Without the new digest it answers "one reference behind; re-review and record 8fffb9096b07".

Read, not run: `WebSocketHandle.Managed.cs` and `RedirectHandler.cs` of .NET Core 3.1, .NET 5, 6, 7, 8.0.0 and 9.0.0, and the Mono class library of Unity 2021.3, for what each does with a 3xx: `AUDIT.md`.

Transparency Report. AI model: Claude Fable 5.2 (Claude Code). Actions: read the SDK and the runtimes' source, wrote the change, the tests and these notes, ran the tests on a pod of the test cluster, at the owner's request. Oversight: reviewed through the pull request.

## 2027-01-01 - The build and the tests no longer run in the job that publishes

Why: the job `publish` of `publish.yml` can get the NuGet key and sign attestations, and it also restored the packages, built and ran the tests. The test packages and every build target ran where a package can be published (security review after the theft of CI secrets on 2026-12-31). The lock files lowered that risk; this removes it.

Caveats first: `publish.yml` cannot run without publishing, so the next release is its first run. The package is still built in the job that restores and runs the test packages; that job can no longer publish or sign. The approval for `nuget` is now asked once the tests have passed, not before they start.

Changed: `.github/workflows/publish.yml`.

- `build` (new; `contents: read`, no environment, no `id-token`): restore from the lock files, build, test, pack, the same commands in the same order. It hands the `.nupkg` and the `.snupkg` on as an artifact.
- `sbom`: as it was.
- `publish` (environment `nuget`): no checkout, no restore, no build, no test. It takes the two artifacts and checks them before it signs: the version against the tag, that the folder holds the two expected files and no other, and that each of the two names itself `Thalovant.Sdk` at that version in its one `.nuspec`, read as XML. The check matters because the NuGet key is good for more than this package. Then, as before: the SBOM fields, the two attestations, the NuGet login, `dotnet nuget push`, the wait for the index, the release assets.
- `publish` asks nuget.org whether the version exists by itself, since it may start long after `build`. Its `gh` calls name the repository, since there is no checkout.
- `actions/setup-dotnet` stays in `publish`, for `dotnet nuget push` alone.

Not changed: what starts a release, the environment and its approval, the trusted publishing policy (same workflow file, same environment), the package, the version, `auto-release.yml`, `ci.yml`. `contracts/sdk-parity.json` records no workflow file, so no digest moved.

Review finding, same day: the first version of that check searched the `.nuspec` as text, so the right words in a comment passed for another package. It now reads the XML and wants one `.nuspec`, one `id` and one `version`.

Verification: `actionlint` 1.7.12 with shellcheck passes on the file. The step that checks the files was run by hand on the `.nupkg` and `.snupkg` of the 0.11.15 release, which pass, and on made-up packages (another id with the right words in a comment, two `.nuspec` files, two `id` elements, a third file in the folder, another tag), which are refused. Read: the log of the 0.11.15 release, where `dotnet pack` wrote exactly the two files. The pull request's checks (CI, SDK parity) do not run `publish.yml`. Not run: `publish.yml`, `dotnet`.

Transparency Report. Actions: split the workflow, wrote these notes.
AI: Claude Fable 5.2 (Claude Code), at the owner's request, reviewed through the pull request

## 2027-01-01 - A `ws://` link to this computer takes no proxy

Why: `ws://` to this computer is allowed because the access key does not leave it. With `HTTP_PROXY` or `ALL_PROXY` set and no matching `NO_PROXY`, .NET sent that link through the proxy, key included. The Go and Python SDKs had the same fault.

Caveats first: nothing was compiled or tested; the first run is CI. With `AllowCleartext`, a link to another machine still uses the proxy, which can then read the key.

Changed: `Transport.cs` (`ConnectAttemptAsync` sets `Options.Proxy` to null for such a link), `Wire.cs` (`IsCleartextLoopback`, the same test as the refusal), `CleartextRefusalTests.cs`, `contracts/sdk-parity.json` (sha256 and a sentence), `CHANGELOG.md`, `AUDIT.md`, `QUICK_FACTS.md`. No public API.

Verification: read, in the source of .NET 8.0.0 and 9.0.0, how `ClientWebSocket` picks its proxy. `check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes; it compares hashes only. Not run: `dotnet`, a real proxy, Unity.

Transparency Report: AI models Claude Fable 5.2 and Claude Opus 5.6 (Claude Code). Actions: read the runtime's source, wrote the change, the tests and these notes, at the owner's request. Oversight: reviewed through the pull request.

## 2027-01-01 - Releases restore from lock files

Why: a release built with whatever nuget.org served for the written versions, and checked no content hash. The SBOM tool was also installed in the job that can publish.

Caveats first: none of this has run. The three `packages.lock.json` are generated on another machine with the .NET 9 SDK and are a separate commit; until they are on the branch, every build stops at the check for them. `publish.yml` runs for real only at the next release. Tags up to `v0.11.14` have no lock files, so this `publish.yml` refuses them.

Changed:

- `Thalovant.Sdk.csproj`, `Thalovant.Sdk.Tests.csproj`, `tools/interop/Interop.csproj`: `RestorePackagesWithLockFile`.
- `ci.yml`, `auto-release.yml`, `publish.yml`, `tools/interop/run.sh`: a check that the lock files exist, `dotnet restore --locked-mode`, then `dotnet build --no-restore`. `dotnet test` and `dotnet pack` already had `--no-build`, which restores nothing.
- `publish.yml`: the `publish` job sets `RestoreLockedMode`, so a restore added later is locked too. New job `sbom`, read-only, for CycloneDX 6.2.0 (the version was already exact), told not to restore by itself. `publish` downloads its artifact outside the folder it pushes from, and copies one JSON file out of it. The two artifact actions are pinned to the commits the Python SDK uses.
- `RELEASING.md`, `QUICK_FACTS.md`, `AUDIT.md`, `SUGGESTIONS.md`.

Not changed: the version, the dependencies, the permissions of every existing job. The version bump of `auto-release.yml` does not make a lock file stale: NuGet records a project reference without its version.

Verification: the workflows parse as YAML, the projects as XML, and `bash -n` accepts `run.sh`. Read in the source: NuGet's lock file code (no version for a project; a missing file passes in locked mode) and CycloneDX 6.2.0 (it restores unless told not to). Not run: `dotnet`, any workflow.

Transparency Report: AI models Claude Fable 5.2 and Claude Opus 5.6 (Claude Code). Actions: wrote the change and these notes, at the owner's request. Oversight: reviewed through the pull request.

## 2027-01-01 - No `ws://` to another machine without `AllowCleartext`; `ListClientsAsync`

Why: a security and parity review found that the SDK took `ws://` for any host while the access key is part of the address, and that the Python SDK's `list_clients` had no counterpart here.

Caveats first: nothing was compiled or tested. This machine may not build, so the code and its tests are unproven until the pull request's CI runs. A `ws://` address to another machine that worked yesterday is now refused. That is the point, and it breaks such a setup until it moves to `wss://` or sets `AllowCleartext`.

Changed:

- `Wire.cs`: `AuthorizedEndpoint` refuses `ws://` off loopback, an overload takes `allowCleartext`, `IsLoopbackHost` (new).
- `Transport.cs`, `Client.cs`: the property `AllowCleartext`. `Session.cs`: an overload of `HubSession.ForIdentity` that takes it.
- `Errors.cs`: `ThalovantCleartextRefusedException`. `Session.cs` (`Retryable`) and `Question.cs` (`WorthWaitingFor`) do not retry it. `Runtime.cs`: `DoctorAsync` names it.
- `ControlPlane.cs`: `ListClientsAsync` (`GET /v1/clients`). It returns the raw object, because the Python SDK names none of its fields.
- `CleartextRefusalTests.cs` and `ListClientsTests.cs`, both new. `HubPeer.cs` and `NoiseTransportTests.cs`: their in-memory hub is now at `wss://test.invalid`, since `ws://` there would be refused.
- `contracts/sdk-parity.json`: new sha256 of the changed files wherever they are evidence; the two test files and `Wire.cs` added, with a sentence each in the reasons. No reference digest added: the Python SDK's own change is recorded when it is published.
- `CHANGELOG.md`, `README.md`, `QUICK_FACTS.md`, `FAQ.md`, `AUDIT.md`, `SUGGESTIONS.md`.

Not changed: the version, the dependencies, the workflows. The lock files came in the next change, above.

Verification:

- Run: `sha256sum` of the evidence files, and `check-sdk-parity.py --consumer thalovant-dotnet-sdk` against the Python SDK at `c2bbc97`, which passes. It compares hashes and says nothing about whether the tests pass. The contract asks for the suites to be rerun before evidence is refreshed; that was not done here, so CI has to make up for it before merge.
- Not run: `dotnet build`, `dotnet test`, `dotnet pack`, the Node interop check, any real hub, Unity.
- Read, not run: the APIs used exist in `netstandard2.1`, and every other test that uses `ws://` dials 127.0.0.1.

Transparency Report: AI models Claude Fable 5.2 and Claude Opus 5.6 (Claude Code). Actions: wrote the change, the tests and these notes, at the owner's request. Oversight: reviewed through the pull request.

## 2027-01-01 - The version commit is pushed by an app; main takes pull requests only

Why: since 2027-01-01 every default branch of the organisation refuses a direct push (rule "pull request required", after the intruder's pushes of 2026-12-31). Auto Release pushed its version commit to `main` with the workflow token, so every release would have stopped at that push.

Changed: `.github/workflows/auto-release.yml`, job `plan`. The commit is made as before and pushed with a GitHub App token (`actions/create-github-app-token`, pinned to a commit). The app's client id and key are the variable `VERSION_COMMIT_APP_CLIENT_ID` and the secret `VERSION_COMMIT_APP_PRIVATE_KEY` of the new environment `release-commit`, which hands them to runs on `main` only. The token is made only when there is a commit to push and is limited to this repository. The commit message ends with `[skip ci]`: an app's push starts workflows, the workflow token's did not, and the `release` job already tests that commit. The checkout no longer keeps the workflow token.

Not changed: what is released and when.

Verification: the workflow parses and its plan script compiles (checked on a cluster pod). Not run: Actions is off in this repository since 2026-12-31, and the environment has no key yet. The first release after both is the real test.

Transparency Report: AI model Claude Fable 5.2 (Claude Code). Actions: rewrote the push, wrote this entry. Oversight: the owner's decision of 2027-01-01 on who pushes the version commit; pull request review.

## 2026-12-26 - a sign-in test no longer stops a release, and tests alone no longer make one

Why: the publish run of 0.11.14 (52021074570) failed in `BrowserLoginTests.TheAcceptedTabWaitsAsLongAsTheSignInTakes`, though CI had passed on the same commit. The test waits 300 ms and then required the clock to show 300 ms; a timer can fire a moment early.

Changed: that last assertion is gone. The one before it, that the tab has no answer yet after the delay, is what the test is about. `auto-release.yml` no longer counts `tests` as a reason for a release: the package does not contain them, so a new version would have been the old one again. `contracts/sdk-parity.json` has the new digest of the test file. No SDK source, no version.

Verification: on the net9.0 build, the 279 browser sign-in tests pass, the changed test 20 times in a row, and the 119 recorded sign-in cases equal `contracts/conformance-results.json`. The rest is left to CI.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: read the failed run, changed the test and the release rule, wrote this entry. Oversight: task set by the owner; CI; no line-by-line human review.

## 2026-12-26 - 0.11.14, the WebSocket link pings its hub on .NET 9 and later

Why: a hub that vanished while the computer stayed put was found out only by a question that failed. The Python, Rust and Kotlin SDKs already ping.

Changed: `Thalovant.Sdk.csproj` (a `net9.0` build, 0.11.14), `Transport.cs` (`PingAfter`, `PingWait`, `HubSilent`, `ConnectAttemptAsync`, `ReceiveLoopAsync`, `RunOwnedSendAsync`), `PingTests.cs` (new), `SilencingProxy.cs` (`Stall`), `ci.yml` (the interop job gets the .NET 9 SDK, which the new build needs), `AGENTS.md`, README, FAQ, AUDIT, SUGGESTIONS, QUICK_FACTS. The times are those of the Python SDK (`WSS_HEARTBEAT_SECONDS`).

Considered and left out: ping frames written by hand under `ClientWebSocket` on .NET 8. It would put this SDK's own frames between the runtime's; .NET 8 gets no more updates since November 2026.

Verification, on loopback hubs with shortened times only: the five new tests pass four times in a row, and each part switched off (the wait for an answer, a read, a handler, a write that end with the link) makes one fail. The full suite passes on net9.0, and the net8.0 build of it on the .NET 9 runtime. `dotnet pack` holds the three builds. The first CI run failed two of the new tests: the hub's key derivation outlasted the shortened times on a small machine. It is done before them now, and they also pass on one processor. The second found a fault: a socket given up between two frames of a message threw `ObjectDisposedException` at the caller. It is a lost connection now (`AWriteOnASocketThatWasGivenUpFailsAsALostConnection`). The full suite with that fix ran in CI only. `check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes. The Node interop check runs in CI only.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: wrote the change, the tests and these notes. Oversight: task set by the owner; no line-by-line human review.

## 2026-12-26 - Python reference ebc9e9832711 recorded, no code change

Why: the review of thalovant-python-sdk #139 changed its session code, so its reference moved from `526244e701c4`, which was never released, to `ebc9e9832711`. Compared with this SDK: the looks during a dial (`Moves.WhileAsync`), following a link that another call made (`DropIfHeldAsync` compares the link itself) and a failed `ReplyAsync` that leaves the link to a question are already here. So is taking a handler off an old link: `DropAsync` closes the bindings before it closes the link, and no close goes on in the background, so there is none for `CloseAsync` to cancel. One small gap found on the way is in `AUDIT.md`.

Changed: `contracts/sdk-parity.json`, `AUDIT.md`. Verification: `check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes; no other test was run, for no code changed.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: compared the two sessions, recorded the reference, wrote these notes. Oversight: task set by the owner; no line-by-line human review.

## 2026-12-26 - 0.11.13, review of the change below

Why: three automated review comments on #76, all valid, and one gap found on the Go port: a sleep during a dial was lost, and this SDK has no ping that would find the dead link later.

Changed: `Moves.cs` (`WhileAsync`: the 2 s looks go on during a dial; the dial as a whole is not timed), `Session.cs` and `Client.cs` (`LinkAccepted`: a link that a question brought up resets the run's refusal clock once the hub has accepted it, not as soon as it is up), README, FAQ, AUDIT and CHANGELOG (a VPN counts only when it changes one of the two addresses), `contracts/sdk-parity.json`. `LookingUpTheWayOutNeverFails` no longer compares two live lookups.

Verification: `MovesTests`, now 22 cases, passed 10 times in a row on net9.0. Each fix taken out fails its own tests, and so do two tempting shortcuts: resetting the refusal clock on any link that came up, and timing the whole dial. The full suite passes on net9.0, and the net8.0 build of it on the .NET 9 runtime: 1182 tests each. `dotnet pack` and `check-sdk-parity.py --consumer thalovant-dotnet-sdk` pass. The Node interop check and the freeze measurement were not run again. Not tried: a real sleep, a real hub, Windows, Unity.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: checked each comment against the code, wrote the fixes, the tests and these notes. Oversight: task set by the owner; no line-by-line human review.

## 2026-12-26 - 0.11.13, a session follows a sleep and a new network

Why: a link does not survive a sleep or a change of network, but nothing says so, and `HubSession.RunAsync` held the dead one. Ported from the Python SDK (`docs/follow-the-computer-porting.md` there) and the Rust one (0.19.22).

Changed: `Moves.cs` (new: the watcher), `Session.cs` (`RunWatchingAsync`, `MovedMeanwhileAsync`, `DropIfHeldAsync`, `LinkSupervisor.Moved`), `MovesTests.cs` and `SilencingProxy.cs` (new), `contracts/sdk-parity.json` (reference 526244e701c4), the version, README, FAQ, AUDIT, QUICK_FACTS, SUGGESTIONS. `ReplyAsync` already went out beside a question, so it only got a test. `RunAsync` now also wakes up when a question brings the link up while it waits for its next attempt; without that, a move could leave that link in place.

Verification: `MovesTests` (14 cases) passed 10 times in a row on net9.0. With the watcher switched off 6 of them fail, and each of four smaller faults put in on purpose fails at least one. The full suite passes on net9.0, and the net8.0 build of it on the .NET 9 runtime (no .NET 8 runtime on that computer): 1174 tests each. `dotnet pack`, the Node interop check and `check-sdk-parity.py --consumer thalovant-dotnet-sdk` pass. A process with a session on the loopback hub was frozen for 25 s: a new link 1.01 s after it woke up, of which 0.75 s is the settle window. With the old connection silent and unclosed, a new link 1.97 s after the move. One measurement each. Not tried: a real sleep, a real hub, Windows, Unity.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: wrote the change, the tests and these notes. Oversight: task set by the owner; no line-by-line human review.

## 2026-12-25 - 0.11.12, the rest of the gap before the line

Why: the automated review of the Swift port (thalovant-swift-sdk #69) found the same gap there. `SendGate` counted as waiting only once the transport called `EnterAsync`, so a question given up just before that was not marked held back.

Changed: `Question.cs` (`StandInLine`, `SendGate`), `Client.cs` (`AskWithinAsync` says when the bus is this SDK's own transport, which asks the place before every write), one test case in `QuestionDeadlineTests.cs`, the evidence hashes in `contracts/sdk-parity.json`, the version. A bus of the caller's own keeps the old rule.

Verification: `QuestionDeadlineTests` on net9.0, 8 tests, 0 failures. The case is tested directly on `QuestionBudget`; the moment itself was not reproduced through a session. The whole suite runs in CI. Not tried against a real hub.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: implementation, test and these notes. Oversight: task set by the owner; CI on the PR; no line-by-line human review.

## 2026-12-25 - 0.11.11, a question given up before it joins the line

Why: the automated review of #72 pointed out that `QuestionBudget.LeaveLine` did nothing for a question without a place in line, so `HeldBack` stayed false and `HubSession.CallAsync` dropped a healthy client.

Changed: `Question.cs` (`StandInLine`, `StepOut`, `LinkIsBack`, `LeaveLine`), `Client.cs` (`AskWithinAsync`), one test in `QuestionDeadlineTests.cs`, the evidence hashes in `contracts/sdk-parity.json`, the version. An attempt whose send failed keeps its place until a new link is up, so a link that fails a write is still dropped. A bus of the caller's own never says that it waits, so a question given up there still counts as possibly sent.

Verification: `QuestionDeadlineTests` and `ReviewFollowupTests` on net9.0, 57 tests, 0 failures. The new test calls `LeaveLine` before `StandInLine` directly; the moment itself was not reproduced through a session. The whole suite runs in CI. Not tried against a real hub.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: implementation, test and these notes. Oversight: task set by the owner; CI on the PR; no line-by-line human review.

## 2026-12-25 - Review findings on merged pull requests

Before: 14 automated review comments on #62, #63, #67, #68 and #69 had no answer. Each was checked against `main` (75fa376). Thirteen were still true and are fixed here, and one was fixed earlier (leading whitespace before a URL). The last rules of the Python reference (thalovant-python-sdk #135, `docs/question-deadlines-porting.md`) are ported with them: the time asked again under the send lock, newer proof of a link, bounded closes, redaction and the identity's port.

Changed: `Question.cs` (`QuestionBudget`), `Session.cs`, `Client.cs` (`AskWithinAsync`), `Transport.cs`, `Noise.cs`, `Errors.cs`, `Protocols.cs`, `Identity.cs`, `BrowserLogin.cs` (`ScrubBody`). Version 0.11.10. Found while checking which serializers redact: `MqttBrokerCredentials.ToJsonObject()` printed the login in its `endpoint`; it no longer does. Reference digest 6b71813d4c50 added.

Correction to the entry of 2026-12-17 on reference 3518b4993cd9: it left the bound on a queued question and on `CloseAsync` for later. Both are in this change, except for a client factory that ignores its cancellation token.

Verification: the first 17 cases of `ReviewFollowupTests.cs` pass; on unfixed `main` 15 of them fail and the other 2 pin what must not change. 360 cases of the session, client, redaction, error and Noise classes were run on net9.0. 358 passed, and the other 2 needed their tests changed, not the code; both pass now. `NoiseTests` expects the oversize error by its own type. `SessionVerdictTests.ASessionDroppingItsClientIsNotTheCallerHangingUp` never connected its client, so its question sat in the queue behind the reply for 10 seconds and the session dropped nothing; it now connects, tests what its name says, and passes on `main` and here in 0.1 s. Review of the pull request added 5 cases to `ReviewFollowupTests.cs` and tightened one; 4 of them fail on its first version. The rules taken from Python have 7 cases of `QuestionDeadlineTests.cs` and its redaction and port tables in `ReviewFollowupTests.cs`; 17 of them fail on this branch before the port. The full suite passes on net9.0: 1159 of 1159. net8.0 runs in CI. Not tried against a real hub.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: checked each comment against the code, wrote the fixes, the tests and these notes. Oversight: delegated task; CI and automated review on the pull request; no line-by-line human review before it was opened.

## 2026-12-24 - A send that returns means the hub holds the session

Before: `EmitAsync` and the other sends that wait for no answer returned when the frame was written. On a first contact the hub refuses a client's key by closing just after this client considers the handshake done, so a message to a hub that was refusing the link was reported as sent and was lost. `HealthcheckAsync` and `DoctorAsync` called the same link healthy.

Changed: `SessionVerdict.cs` (new: one object per session, settled once), `Transport.cs` (settles it: KK, a frame that decrypts, the refusal window, or the end of the link), `Client.cs` (`PublishAsync`: write once, then wait for the verdict of the session it was written on), `Runtime.cs` (health and doctor, `ThalovantHealth.Confirmed`), `Session.cs` (a session dropping a broken client is not the caller hanging up; closing the session ends a wait at once). Version 0.11.9.

"Still open after 750 ms" is decided after the socket's reader had its turn: a starved thread pool makes the timer and the hub's close due together, and the timer alone accepted a refused link in every run of the test that starves it. One prompt look after the timer was not enough either: in about 1 run in 50 it began just before the stall ended and finished with it. It now takes three prompt looks in a row (60 ms); 60 starved runs then gave the refusal every time.

Verification: `SentMeansAcceptedTests.cs` runs every send against a loopback hub that completes the real Noise handshake, reads the message and then closes (1008, and no status). On `main` (8c6da4f) 47 of its first 53 cases fail, among them all 24 sends and all 8 health and doctor cases; the 6 that pass pin what must not change. With the fix all 53 pass, and so do 2 added in review, which fail without their fix (a cancelled send keeps the session's link), as do the 19 cases of `SessionVerdictTests.cs`. The classes that use the changed files were run on net9.0 (535 passed, 0 failed); the full suite and net8.0 run in CI. Python's `check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes. Not tried against a real hub, on Unity, or on Windows outside CI.

Transparency Report: AI model Claude Opus 5.6 (Claude Code). Actions: implementation, tests and these notes, ported from the Python change (thalovant-python-sdk #134). Oversight: task delegated by the owner; CI and automated review on the PR; merged by someone other than the agent that wrote it.

## 2026-12-17: records Python reference 3518b4993cd9

Changed: `contracts/sdk-parity.json` only. In the Python SDK a connection attempt no longer holds the session's lock, so a redial that hangs blocks neither later questions nor `close()` (thalovant-python-sdk #131). Read, not reproduced: `WarmAsync`, `ConnectAsync` and `RunAsync` hold `_busy` across `EnsureAsync`, and `CallAsync` and `CloseAsync` wait for it with no bound of the question's own (`Session.cs`). No code change in this entry; it is listed for a follow-up.

Verification: `check-sdk-parity.py --workspace` with all eight consumers; CI.

Transparency Report: AI model Claude Sonnet 5.5 (Claude Code). Actions: read the reference change and this SDK's session, appended the digest, this entry. Oversight: task set by the owner; CI; no line-by-line human review.

## 2026-12-17 - A question waits for a connection that dropped

Before: a question asked while the link was down for a second or two (a hub restart, a wifi roam), or whose link died before its first byte went out, failed at once and was lost. Now `AskAsync` and `HubSession.AskAsync` wait for the link, at most 6 s, and send it then. Nothing is sent again once any byte of it may have been written: the hub does not deduplicate by request id, and a second copy could switch a light twice or set two timers.

Verification: `tests/Thalovant.Sdk.Tests/QuestionOverADroppedLinkTests.cs` cuts a real local connection (down for a while, dead before the first byte, dead after the question arrived, never back), plus the full test suite. `contracts/sdk-parity.json` records Python reference `74308d18b1bf` and the new evidence hashes. Not tried against a production hub or on a device.

Transparency Report: AI model Claude Sonnet 5.5 (Claude Code). Actions: implementation, tests and these notes. Oversight: task delegated by the owner; CI on the PR; no line-by-line human review before merge.

## 2026-12-15: records Python reference 1d789d9a59ea

Changed: `contracts/sdk-parity.json` only. Python now also reads `defaultPort` (thalovant-python-sdk #129); this SDK already defaults to 5679 and reads every spelling, so its behavior is unchanged.

Verification: `check-sdk-parity.py --release` over all eight consumers.

Transparency Report: AI model Claude Sonnet 5.5 (Claude Code). Actions: read the port default and aliases in this SDK, appended the digest. Oversight: decision confirmed by the owner; PR review and CI.

## 2026-12-15: `https:user:pw@host` kept its password in redacted output

Changed: `UrlPrefix` in `Protocols.cs`, `Parity0142Tests.cs`, `contracts/sdk-parity.json` (evidence digests and the Python reference `1e106dbdbdbb`), `CHANGELOG.md`, `AUDIT.md`. A special scheme needs no slash for URL readers, so the password stayed; it is now removed. A non-special scheme still needs a slash.

Verification: the new test cases pass with the rest of the suite; `check-sdk-parity.py --consumer thalovant-dotnet-sdk` verifies against the Python branch of #128.

Transparency Report: AI model Claude Sonnet 5.5 (Claude Code). Actions: ported the Python pattern change, wrote the tests, refreshed the parity record and notes. Oversight: PR review and CI; not merged by the agent before checks pass.


## 2026-12-15 - Records Python reference 2638e2de626f

thalovant-python-sdk#127 fixed `repr(ThalovantIdentity)` printing `user:password@` from `default_master` and `_redact_credentials` missing `https:/user:pw@host` and `https:\\user:pw@host`. Re-reviewed here: the identity's printed form redacts `default_master`, and its URL redaction cuts userinfo from `scheme://`, `https:/user:pw@host` and `https:\\user:pw@host` (read, not run). Not covered: `https:user:pw@host`, a special scheme with no slash, which URL parsers read as `https://user:pw@host`; the same gap is in Python 0.14.2 and the Node SDK covers it. No code changed; `contracts/sdk-parity.json` records the new reference digest so Python's release gate can pass.

Verification: `check-sdk-parity.py --workspace . --release` over all eight local consumers: "SDK parity reference and all consumers acceptance records verified". Tests of this SDK were not run for this change (no code touched).

Transparency Report: AI model Claude Sonnet 5.5 (Claude Code). Actions: read this SDK's identity printing and URL redaction, recorded the digest. Oversight: none yet; PR review pending, not merged by the agent.

## 2026-12-14 - Redaction by scheme, from the original text (0.11.5)

CodeRabbit on thalovant-rust-sdk #108 found two gaps in the shared redaction approach; this SDK had both. `HubEndpoints.RedactedCredentials` (`src/Thalovant.Sdk/Protocols.cs`) now finds the userinfo with `TryUserinfoSpan` (a scheme-aware authority: a backslash is a boundary only for special schemes) and, for the retry without tabs and newlines, cuts from the original text. `System.Uri` stays as the last resort. The branch also carries the commit written for #62's CodeRabbit thread, which #62's squash merge missed (it was pushed after the merge). New theory in `tests/Thalovant.Sdk.Tests/Parity0142Tests.cs`. `contracts/sdk-parity.json` carries the new hashes.

Verification: `dotnet test` on net9.0 passes (1015 tests); `check-sdk-parity.py --consumer thalovant-dotnet-sdk` verifies.

Transparency Report: AI model Claude Sonnet 5.5; actions: wrote the change and its tests, updated the parity file and docs; oversight: PR review and CI.

## 2026-12-14 - Redaction reads the spellings lenient parsers accept (CodeRabbit on #62)

CodeRabbit on #62 (discussion_r4920088001): `HubEndpoints.UrlAuthority` anchored at index 0, so `" https://user:pw@host"`
(leading whitespace, which `System.Uri` ignores) kept its password in default identity serialization. The pattern now
allows leading whitespace and one slash or backslashes after the scheme (`https:/user:pw@host`, `https:\\user:pw@host`);
when it finds no userinfo, `System.Uri` is asked as a last resort. The same class of gap was found in the Node SDK.

Verification: `dotnet test -f net9.0`: the new theory covers leading space and tab, one slash, backslashes and an
upper-case scheme; the whole suite passes on net9.0 (no .NET 8 runtime on the laptop; CI runs net8.0).

### Transparency Report

- **AI Model**: Claude Opus 5.5 (`claude-opus-5-5`) in Claude Code.
- **Actions Taken**: widened the authority pattern, added the `Uri` fallback and the tests, after the porting agent
  stopped at its usage limit.
- **Oversight**: the owner asked to fix CodeRabbit findings; verified against the code before the fix.

## 2026-12-14: port of Python 0.14.2 parity changes (0.11.4)

Brief: acknowledge the newest Python reference, `1c4d9d53a07d` (Python `origin/main` `4c1bf61`; `docs/0.14.2-porting.md` plus #124 and #126), as thalovant-node-sdk#123 did. Needed: (1) `Detail` falls back to `message` (`Errors.cs` `SentenceIn`), (4) an unreachable API keeps no `InnerException` (`ControlPlane.cs`, `BrowserLogin.cs`, new `ThalovantApiUnreachableException(string)`), (5) `NativeSignIn.CodeFrom` compares the port, (6) `HubEndpoints.RedactedCredentials` cuts only `user:password@`, host as written, unparseable and scheme-less values included (`Protocols.cs`). Already there, now tested: (2) `Fields` (a top list wins even when empty); the shared `api-error-vectors.json` is re-vendored byte for byte and `ApiErrorVectorTests` records `fields`. Not applicable: (3) intercom, as there is no intercom route (`intercom` is not-applicable). Version 0.11.4; `contracts/sdk-parity.json` (digest, new hashes, `Parity0142Tests.cs` as evidence), `contracts/conformance-results.json` (regenerated), CHANGELOG, QUICK_FACTS, FAQ and AUDIT updated.

Verification: `dotnet test tests/Thalovant.Sdk.Tests -f net9.0`: 1005 passed, 0 failed (full suite, once). `dotnet build -c Release` of the library (net8.0 and netstandard2.1): 0 warnings, 0 errors. Tested on net9.0 only: this laptop has only the .NET 9 runtime and no .NET 8 (nothing was installed); the net8.0 test target compiles and CI runs it. `check-sdk-parity.py --consumer thalovant-dotnet-sdk` from a Python `4c1bf61` checkout: verified. Not run on Windows or against a live API. Nothing packed, tagged or published.

Transparency Report: AI model Claude Sonnet 5.5. Actions: read the Python porting notes and the Node PR, checked each of the six items against the code, wrote the four code changes, `Parity0142Tests.cs`, the vendored vectors, the parity record and the docs. Oversight: none yet; PR review pending, not merged.

## 2026-12-14: CodeRabbit review of PR 61: an unreadable 429 is still a rate limit

Changed: `src/Thalovant.Sdk/BrowserLogin.cs` `BrowserSignIn.Failure` returns `ThalovantRateLimitedException` for a 429 whose body cannot be read (its `InvalidOperationException` fallback built the base `ThalovantApiException`), keeping the header wait; `SUGGESTIONS.md` says `ai_disclosure` is readable today through `DeviceLoginResult.Raw` and only typed access is missing. Why: CodeRabbit traced `{"\uD800":1}` on a 429 from `/v1/auth/native/config` to the base type, against the CHANGELOG, README and FAQ promise that every 429 is the subtype. Test: `BrowserLoginTests.ARateLimitWhoseNamesCannotBeReadIsStillARateLimit`. `contracts/sdk-parity.json` carries the new hashes of both files.

Verification: `dotnet test tests/Thalovant.Sdk.Tests`: net9.0 979 passed, 0 failed. The net8.0 target did not run here (no .NET 8 runtime on this machine); CI runs it.

Transparency Report: AI model Claude Opus 5.5. Actions: checked both CodeRabbit findings against the code, changed the fallback, added the test, corrected the suggestion and refreshed the parity hashes. Oversight: none yet; PR review pending.

## 2026-12-14: parity audit; `Fields`, `ThalovantRateLimitedException`, `GetProfileAsync` (0.11.3)

Audited against the Python reference (`origin/main` `2d5a1bc`, digest `e1c20e173380`), the Rust SDK (`40ef4fa`) and thalovant-api (`8b37b8c`). The local clone was at 0.8.4 (2026-09-21) and GitHub at 0.11.2, so the clone was the gap. The parity gate verified every capability. `chat-apps`, `intercom` and `link-carriers` stay not applicable, as recorded. Changed: `Errors.cs` (`ThalovantApiException.Fields`; `ThalovantRateLimitedException` for every 429, built in `FromResponse`), `ControlPlane.cs` (`GetProfileAsync`), the csproj version (0.11.3), `ApiErrorModelTests.cs` (11 tests, made-up accented names), and `contracts/sdk-parity.json` (new hashes for `Errors.cs` and `ControlPlane.cs`; the new tests as evidence for `api-errors` and `control`). README, QUICK_FACTS, FAQ, AUDIT, SUGGESTIONS and CHANGELOG are updated. The `docs.thalovant.com` .NET page is not. Nothing was packed, tagged or published.

Verification: `dotnet build -c Release` (net8.0 and netstandard2.1): 0 warnings, 0 errors. `dotnet test -c Release -f net9.0`: 977 of 978 passed. The one failure was the load-sensitive `HomeLinkSessionTests.AHubThatClosesRightAfterTheHandshakeRefusedTheCredentials` (AUDIT), which passed on rerun with its class and the API-error tests (64/64). The net8.0 test target was not run: this laptop has only the .NET 9 runtime, and nothing was installed (CI runs both). The parity gate (`check-sdk-parity.py --consumer thalovant-dotnet-sdk`) is verified. Not verified on Windows or against a live API.

Transparency Report: AI model Claude Opus 5.5. Actions: ran the parity gate and a route and error-model comparison, wrote `Fields`, `ThalovantRateLimitedException`, `GetProfileAsync` and their tests, refreshed the parity evidence, bumped the version and updated the docs. Oversight: none yet; PR review pending, not merged.

## 2026-11-29: an ask the hub finishes without speaking (0.11.2)

Ports thalovant-python-sdk#119. Changed: `Errors.cs` (`ThalovantNoReplyException`; `ThalovantTimeoutException` unsealed), `Client.cs` (`AskAsync`), `Runtime.cs` (`QueryAsync`), `Session.cs` (`HubSession` keeps its link), `Client.cs` again after review (a silent turn's conversation state is recorded before the throw; `QueryAsync` carries no conversation state, so it needed nothing), the csproj version, `NoReplyVectorTests.cs`, `RuntimeTests.cs`, the vendored `no-reply-vectors.json` and `contracts/sdk-parity.json`.

Verification: in a container with the .NET 9 SDK and the .NET 8 runtime, `dotnet build`, `dotnet test` (967 passed on net8.0 and on net9.0) and `dotnet pack` of 0.11.2; the interop script against the pinned Node SDK passed; the parity check passed against the Python main and branch references. With the behaviour removed the new tests fail. Not run on Windows (CI does) and not against a live hub.

Transparency Report: AI model Claude Sonnet 5.5; actions: ported the behaviour, wrote tests and docs; oversight: PR review pending.

## 2026-11-15: serializers no longer write secrets (0.11.1)

Installed `Thalovant.Sdk` 0.11.0 from NuGet and ran the connector flow against a local mock. `ToString()` and `ToJsonObject()` were safe, but `System.Text.Json.JsonSerializer.Serialize` of `BootstrapIdentityResult`, `ThalovantIdentity`, `ThalovantControlPlane`, `DeviceAuthorization` and `DeviceLoginResult` wrote their secrets (`ControlPlane.cs`, `Identity.cs`, `DeviceLogin.cs`, `NativeSignIn.cs`). Fix: `[JsonIgnore, IgnoreDataMember]` on the secret properties; values are still readable and `ToJsonObject(includeSecrets: true)` still persists. `contracts/sdk-parity.json` has the new hashes for the four changed files (no error-path change); the parity check passes. The csproj `<Version>` is bumped by the Auto Release workflow.

Verification: `dotnet test` on net9.0: 954 passed, 0 failed (net8.0 not runnable on this machine, which has the 9.0 runtime only; CI runs it); `netstandard2.1` builds; four new tests in `SerializationRedactionTests.cs`. Not verified against a live API.

Transparency Report: AI model Claude Sonnet 5.5; actions: reproduced the leak from the NuGet package, added the attributes, tests and docs; oversight: PR review and CI only.

## 2026-11-14: connector-connections (0.11.0)

Ports the Python reference's `connector-connections` capability (digest `8687c8429e28`, thalovant-python-sdk 0.13.0; thalovant-api #521, not deployed yet). Changed: `Errors.cs` (typed refusals, `ConnectionProblemCode`, `ThalovantUnsupportedConnectionTypeException` unsealed), `ControlPlane.cs` (replay detection from the `Idempotent-Replayed` header or `replay.code`, `Serves`, `ServesWarning`, `Replayed`), `Home.cs` (`ThalovantConnectionTypes.Connector`), `BrowserLogin.cs` (one call-site tuple), and `tests/Thalovant.Sdk.Tests/ConnectorConnectionsTests.cs`. The version is 0.11.0. `contracts/sdk-parity.json` gains the digest and the `connector-connections` capability.

Transparency Report: AI model Claude Sonnet 5.5; actions: ported the capability and wrote its tests and the parity entry; oversight: none yet, review pending.

## 2026-11-12: Python reference digests acknowledged on the intercom branch

`contracts/sdk-parity.json` lists five reference digests that thalovant-python-sdk `feature/intercom-v1` (PR 114) published while it moved. Each is the digest of the `reference` object of that repository's `contracts/sdk-parity.json` (`scripts/check-sdk-parity.py`, `digest(reference)`), and each was reviewed by reading the Python diff of the `intercom` capability for impact on this SDK, then confirmed with `check-sdk-parity.py --workspace <checkouts> --consumer thalovant-dotnet-sdk`. This SDK has no control-plane announce client, so the `intercom` capability stays `not-applicable` (the reason is in the file) and every acknowledgement is a review, not a port:

| Digest | Python commit | What moved in the Python reference | Review here |
|---|---|---|---|
| `690784dbb9af` | `a07ed9f` | the `intercom` capability: announce, speakers and settings on the control plane (0.12.0) | no control-plane announce client in this SDK: `not-applicable` |
| `66bfb1ac5879` | `6e4e9da` | review round 1: `wait` and targets and DND validated before the POST, docs | Python diff read for impact on this SDK: none; no file here changed |
| `a82b669bc2cb` | `375b822` | amendment 2: `cancel_announcement`, safe ids, the announce timeout, key replay docs | read; none; no file here changed |
| `69badc4fb072` | `577cb4b` | the final API: `intercom:urgent`, speaker `kind`, `can_play`, `policy_synced`, typed problem codes, one text rule | read; none; no file here changed |
| `a0722fec2c54` | `cc33f67` | review round 2: a requests-style session read off the event loop, the urgent-scope code before the generic scope refusal, nested problem members, docs aligned with the API | read; none; no file here changed |

The first digest, `690784dbb9af`, was recorded on 2026-11-11 (below); the other four are recorded here. No source, test or version file changed, so no release is made from this change.

Transparency Report: AI model Claude Sonnet 5.5; actions: added the digest `a0722fec2c54` to `contracts/sdk-parity.json` and recorded the revision and review of every added digest in this report; oversight: none yet, review pending.

## 2026-11-11: intercom (no SDK impact)

The Python reference moved to digest `690784dbb9af` (thalovant-python-sdk 0.12.0, the `intercom` capability). This SDK records the digest and marks `intercom` `not-applicable` in `contracts/sdk-parity.json`, with the reason written there: announcements are sent from the console, the Python, Node, Go and Rust SDKs and the MCP server (intercom contract, section F), never from this SDK. No source, test, documentation or version change; `scripts/check-sdk-parity.py --workspace <checkouts> --consumer thalovant-dotnet-sdk` passes.

Transparency Report: AI model Claude Sonnet 5.5; actions: edited `contracts/sdk-parity.json` and this report; oversight: none yet, review pending.

## 2026-11-08 — CodeRabbit re-review of #54 at `b36a198`

The contract is the final reference (python-sdk `39e31d8`, digest `6dfb3bb31ac7`, 119 vectors). Nothing here changes what a vector observes.

| # | Finding | Outcome |
| :--- | :--- | :--- |
| 1 | Origin guarantee vs a caller's own redirecting handler (major) | Wording qualified in QUICK_FACTS and README. The SDK checks every URL it sends to, switches redirects off on every handler it can reach, and refuses an injected `HttpClient` for credential-bearing requests; a caller's terminal handler that follows redirects itself is outside that. |
| 2 | README: "set" means a non-empty value | Fixed |
| 3 | Refuse a `0x…` final label | Declined: the reference accepts `example.0x1` (and `0x7f`); reported to the lead |
| 4 | An unreadable property name escapes as `InvalidOperationException` | Fixed for the configuration, the token answer and a failed exchange; 3 tests |
| 5 | A caller's handler that buffers the body bypasses the send-once guard (major) | Declined: out of the SDK's reach, and the brief leaves a caller's POST retry policy with the caller; reported to the lead |
| 6 | Token values in a non-JSON failed answer (major) | Fixed: such a body is withheld; test |
| 7 | A callback could be evicted before its handler reads it | Fixed: bytes waiting, or first bytes read, protect it; churn test |
| 8 | Answered rejections never free their slot | Fixed: answered connections are evicted first; test |
| 9 | Drain the accepted tab before close | Fixed: drained inside the accepted path, so close waits for it, at most `CloseGrace`; test |
| 10 | Clamp drain reads to the budget | Fixed (`NextDrainRead`); test |
| 11 | Bind the expected status per input | Fixed |
| nit | Callback admitted during churn | Added `ACallbackIsNotEvictedWhileSilentConnectionsKeepArriving` |
| note | Encoded spellings of a code | The code is redacted as a URL or form would spell it too; test |

Writing the tests caught a real bug: the outer redaction scrubbed a one-letter code out of the SDK's own withheld-body marker. The marker is now kept as it is.

### Verification

- `dotnet build --configuration Release`: 0 warnings, 0 errors.
- `DOTNET_ROLL_FORWARD=Major THALOVANT_CONFORMANCE_OUT=$PWD/contracts/conformance-results.json dotnet test --configuration Release --no-build`: net8.0 929/929, net9.0 929/929.
- The conformance record is unchanged from `b36a198` and equals the reference (119/119).
- The 278 browser-login tests passed 10 runs in a row.
- Mutations that keep answered connections unevictable, or drain the accepted tab after signalling, each fail their test.
- `dotnet pack … --no-build`: 0.10.0.
- `check-sdk-parity.py --consumer thalovant-dotnet-sdk`: verified against a clean clone of `39e31d8` and against `main`.
- Evidence was refreshed for the three changed files only (`BrowserLogin.cs`, `BrowserLoopback.cs`, `BrowserLoginTests.cs`). The digests are unchanged.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:** read the 11 threads and the review body; checked each against the code and the reference at `39e31d8` (probing it in Python); made the fixes and tests above, with mutation checks; updated the docs; replied on and resolved every thread.
- **Oversight:** hosted CI and CodeRabbit gate the merge; the platform owner's coordinating agent merges. Nothing was merged, tagged or released.

## 2026-11-08 — Browser sign-in against the final reference (python-sdk `39e31d8`)

The producer finished #113 at `39e31d8`. Its porting brief lists what changed since the first head (`49744ee385bf`), each change with the vector case or the Python test that pins it. This entry ports every one.

| # | Change | Implementation | Test |
| :--- | :--- | :--- | :--- |
| 1 | No request leaves the API's origin | `ThalovantControlPlane.RequireApiOrigin`, called by `BuildRequest` for every request (ControlPlane.cs) | `sign_ins/a token endpoint that would leave the API is refused before anything is opened`; `NoRequestLeavesTheApiOrigin`, `ARequestOffTheApiOriginIsRefusedWithNoStatus`, `AnOrdinaryApiPathStillReachesTheApi` |
| 2 | `token_endpoint`: no colon, whole `%` escapes | `NativeSignInConfig.UsableTokenEndpoint` | five new `config` vectors; `ATokenEndpointThatIsNotAPathOnTheApiIsUnusable`, `ATokenEndpointWithWholePercentEscapesIsUsable` |
| 3 | `authorization_endpoint` openable: no port 0, a real host as written | `UsablePort`, `RealHost`, `DottedQuad`, `DnsLabel`, `BracketedHost` (IPv6 only) | nine new `config` vectors; the endpoint theories, `AHostnameIsAtMost253CharactersOf63CharacterLabels` |
| 4 | Only RFC 6749's error codes are kept | `LoopbackListener.OAuthErrors` in `Classify` | three new `callbacks` vectors and `sign_ins/an error that repeats the state never reaches the error`; `QueryValuesAreDecodedOnceAsAFormDecodesThem` |
| 5 | Only a missing device name gets the default | `RunBrowserLoginAsync`, `InteractiveLoginAsync` | `sign_ins/an empty device name keeps the hostname off the consent page`, `chooser/an empty device name is not sent to a device login either` |
| 6 | No 60 s bound on the accepted tab | `ServeAsync` waits on the answer; `AnswerTimeout` removed | `TheAcceptedTabWaitsAsLongAsTheSignInTakes`, `ClosingTheListenerAnswersATabThatIsStillWaiting` |
| 7 | `HEAD` answers carry no body | `ResponseBytes(..., headOnly)` | `AHeadRequestGetsTheHeadersAndNoBody` |
| 8 | Redact before formatting; a new error | `Redactor` (one pass, longest first, never inside `[redacted]`) in `ExchangeBrowserCodeAsync` before `ApiError`; `WithoutSecrets` always new, no inner exception | `AMessageCutToLengthKeepsNoPartOfASecret`, `ScrubbingIsOnePassLongestFirstAndLeavesItsMarkerAlone`, `ATransportFailureDuringTheExchangeCarriesNothingOfTheRequest`, `ARedactedErrorIsAlwaysANewOneWithNothingRidingAlong`, `EverySecretIsWrittenTheSameWayPercentEncoded` |
| 9 | Drain before closing: 2 s / 1 MiB | `AnswerAsync`/`DrainAsync` with `DrainTimeout` and `DrainLimit` | `AnEarlyAnswerIsNotLostToAReset` (oversized head, unread body), `DrainingAConnectionIsBounded`, `TheDrainBoundsAreTheBriefs` |
| 10 | Wording: "a link or code sent to someone on another computer delivers nothing to the sender" | README, CHANGELOG, FAQ, XML docs | — |
| — | The exchange is never retried | `SendExchangeOnceAsync` with a single-use body (`SocketsHttpHandler` can resend a request on a reused connection) | `TheExchangeIsWrittenOnceEvenIfThePipelineResendsIt` (a mutation disabling the guard fails it) |

Two first-round CodeRabbit threads are settled by the final reference:

- `https://%/authorize` is now refused (row 3).
- The accepted tab no longer has a 60-second bound (row 6).

The first round's own guard against an `error` carrying the state is replaced by the reference's RFC 6749 allow-list.

### Verification

- `dotnet build --configuration Release`: 0 warnings, 0 errors.
- `DOTNET_ROLL_FORWARD=Major THALOVANT_CONFORMANCE_OUT=$PWD/contracts/conformance-results.json dotnet test --configuration Release --no-build`: net8.0 921/921 and net9.0 921/921.
- `tests/Thalovant.Sdk.Tests/Fixtures/browser-login-vectors.json` is re-vendored byte for byte from `39e31d8` (sha256 `b0c73f808c4f`, 119 cases).
- All 119 recorded case digests and the file digest (`855c37cbc055`) equal the reference's `contracts/conformance-results.json`. The 98 earlier cases record exactly what they did, and every other vector file's results are unchanged.
- `dotnet pack … --no-build`: `Thalovant.Sdk.0.10.0.nupkg` and `.snupkg`.
- `check-sdk-parity.py --workspace … --consumer thalovant-dotnet-sdk`: verified against a clean clone of the Python PR head (`39e31d8`) and against Python `main` (`44b6e2b`).
- `contracts/sdk-parity.json`:
  - `reference_digests` keeps `57c7e71f6456…` and replaces the never-published `49744ee385bf…` with the final `6dfb3bb31ac7…`.
  - Evidence was refreshed only for the files that changed: `BrowserLogin.cs`, `BrowserLoopback.cs`, the two browser test files and the vectors in `browser-login`.
  - `ControlPlane.cs` was refreshed in every capability that binds it (`api-errors`, `browser-login`, `connection-admission`, `connection-kinds`, `control`, `device-login`), whose suites were all re-run above.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:**
  - read the final brief's change table and the reference's source and test diffs since `e3999cb`, in a fresh clone;
  - checked every endpoint expectation against the reference's own functions before encoding it;
  - ported the ten changes and the send-once exchange, with the tests above, and re-vendored and re-recorded the vectors;
  - refreshed the changed evidence, and updated the README, CHANGELOG, FAQ, QUICK_FACTS, AUDIT and SUGGESTIONS.
- **Oversight:** hosted CI and CodeRabbit gate the merge; the platform owner's coordinating agent merges. Nothing was merged, tagged or released.

## 2026-11-08 — CodeRabbit review on #54 (browser sign-in)

Each finding was checked against the code, the porting brief and the committed reference (`e3999cb`) before acting. A finding that would change what the shared vectors or the porting brief fix was answered as the cross-SDK contract and reported to the lead rather than diverged on.

| # | Finding | Outcome |
| :--- | :--- | :--- |
| 1 | AUDIT test counts 836 vs 837 | Fixed: the audit names the revision and the counts (846 now, 837 at `5cd79dd`) |
| 2 | General Open says "None recorded" | Fixed: it points at the browser sign-in Open list |
| 3 | QUICK_FACTS: "a 404 means device login" | Fixed: only `LoginMethod.Auto` falls back; `BrowserLoginAsync` and `LoginMethod.Browser` throw |
| 4 | README example used an undeclared `cancellationToken` | Fixed |
| 5 | Docs said Android and iOS "never" | Docs fixed to the brief (they follow the rule for elsewhere, and a phone sets no display variable); code unchanged; `APhoneFollowsTheRuleForEverywhereElse` pins it |
| 6 | "Always printed" ignores `Prompt` | Fixed in README, FAQ and the `BrowserLoginAsync`/`OpenBrowser` docs |
| 7 | Reject a host such as `https://%/authorize` | Declined: the brief's unusable list is the contract and the reference accepts it; reported to the lead |
| 8 | The page's `error` can carry the state | Fixed: an error containing the state or verifier is dropped; test |
| 9 | A token in a failed exchange's body | Fixed: token values are redacted too; test |
| 10 | A caller's handler could follow a redirect | Declined: the SDK-wide transport policy for every credential-bearing request (redirects off on every handler it can reach, 3xx an error, injected `HttpClient` refused) |
| 11 | Non-object JSON bodies kept escaped secrets | Fixed: JSON of any shape is rewritten from its clean values; test |
| 12 | Unbounded silent connections | Fixed: at most 32, the oldest silent one closed to make room, lazy buffers; test |
| 13 | "Pending" page after the 60 s answer wait | Declined: the brief fixes "Sign-in was not completed." for that case; reported to the lead |
| 14 | Test slept instead of waiting for the accept | Fixed: it waits on `LoopbackListener.ConnectionCount` |
| 15 | "Cannot be relayed" is categorical | Fixed in README, CHANGELOG, FAQ and the XML docs: a forwarded callback address still relays; reported to the lead for the shared wording |
| 16 | Token kept before the result is read | Fixed in the browser path (device login left as it is); test |
| nit | Opener check on the custom-prompt vector path | Fixed: counted, asserted zero |
| nit | A non-default token path | Fixed: `TheTokenPathTheConfigurationNamesIsTheOneUsed` (the shared vectors are not edited) |

Writing the test for row 9 showed a real bug: secrets were replaced one after another, so a one-letter code also matched inside an earlier `[redacted]`. Redaction is now one pass, longest first (`AShortSecretNeverCutsIntoAnotherOnesMarker`).

The live API (thalovant-api #501) was checked once through `BrowserLoginAsync` with `OpenBrowser = false` and a 2 s timeout. `GET https://api.thalovant.com/v1/auth/native/config` read as usable, and the URL was built against `https://dash.thalovant.com/authorize` with `client_id=thalovant-sdk`. It expired as expected: nothing was opened and no token was minted.

### Verification

- `dotnet build --configuration Release`: 0 warnings, 0 errors.
- `DOTNET_ROLL_FORWARD=Major THALOVANT_CONFORMANCE_OUT=$PWD/contracts/conformance-results.json dotnet test --configuration Release --no-build`: net8.0 846/846, net9.0 846/846. The conformance record is byte-identical to the one committed at `5cd79dd`.
- The 195 browser-login tests passed 10 runs in a row on net9.0.
- `dotnet pack … --no-build`: `Thalovant.Sdk.0.10.0.nupkg` and `.snupkg`.
- `check-sdk-parity.py --consumer thalovant-dotnet-sdk`: verified against a fresh clone of the Python PR head (`e3999cb`) and of Python `main` (`44b6e2b`). The `browser-login` evidence hashes were refreshed for the four changed files after the suite was re-run. The reference digests are as they were: the lead sends the final candidate.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:** read the 16 threads and the review body; checked each against the code, the brief and the reference (probing the reference in Python); made the fixes and tests above; corrected the docs; checked the live configuration once; replied on and resolved every thread.
- **Oversight:** hosted CI and CodeRabbit gate the merge; the platform owner's coordinating agent merges. Nothing was merged, tagged or released.

## 2026-11-08 — Browser sign-in (`browser-login`, 0.10.0)

**What changed:** a port of the Python reference's browser sign-in (thalovant-python-sdk#113, `e3999cb`, porting brief `docs/browser-login-porting.md`).

| Area | Change |
| :--- | :--- |
| `src/Thalovant.Sdk/BrowserLogin.cs` (new) | `ThalovantControlPlane.BrowserLoginAsync` and `InteractiveLoginAsync` (a partial of the class), `BrowserLoginOptions`, `InteractiveLoginOptions`, `LoginMethod`, `NativeSignInConfig.FromPayload`, and `BrowserSignIn` (URL, redirect, state, verifier, challenge, browser rule, device name, opener) |
| `src/Thalovant.Sdk/BrowserLoopback.cs` (new) | the internal `LoopbackListener`: `TcpListener` on `127.0.0.1` port 0 (exclusive on Windows), `Classify` without a socket, the page and its headers, the accepted tab answered after the sign-in ends |
| `src/Thalovant.Sdk/Thalovant.Sdk.csproj` | `<Version>` 0.10.0 (next minor) |
| Unchanged | `ControlPlane.cs`, `DeviceLogin.cs`, `Errors.cs`, `NativeSignIn.cs`: the new code reuses `AcceptDeviceToken`/`KeepToken`, `SendAsync`, `ApiError`, `LoginWithBrowserAsync`, the device-login exception types and `RequireSecureTokenExchange` from the partial, so no evidence another capability binds was touched |
| Tests (new) | `BrowserLoginVectorTests.cs` (126 test cases: all 98 vectors, the 24 callbacks through a real listener as well, and 4 checks of the file itself) and `BrowserLoginTests.cs` (60 test cases beyond the vectors); `Fixtures/browser-login-vectors.json` vendored byte for byte (sha256 `9058adf2ad30`) |
| Contracts | `sdk-parity.json`: `reference_digests` keeps `57c7e71f6456` and adds the candidate `49744ee385bf`; `capabilities["browser-login"]` is `required` with implementation, test and vector evidence. `conformance-results.json`: the browser-login results (98 cases), every other file's results unchanged |
| Docs | README "Sign in through the browser", CHANGELOG 0.10.0, AGENTS.md rule, QUICK_FACTS, FAQ, AUDIT, SUGGESTIONS |

**Why:** a device code can be relayed to somebody else (device-code phishing); a loopback redirect cannot. On a machine with a browser the SDK now signs in through it, and keeps device login for machines with none.

**How each porting-brief decision is met:** listener on `127.0.0.1:0` before the URL, `ExclusiveAddressUse` on Windows; only `GET /callback`, a 400 that keeps waiting for a missing, repeated or wrong state (`CryptographicOperations.FixedTimeEquals` over UTF-8), a 400 for a head with no request line or over 16 KiB; error before code, form decoding once; the port stops on the first accepted callback; the tab is answered after the sign-in ends (60 s cap, 1 s grace on close), idle connections closed without waiting, the five page headers on every answer, nothing logged. URL parameters in the contract's order with RFC 3986 encoding (upper-case hex, `%20`), scope left out when empty, device name cut to 120 code points; the URL always printed, the browser opened on a background thread (`ShellExecute`, `open`, `xdg-open`, never `cmd /c start`), `Prompt` and `Opener` injectable. The exchange sends exactly four fields and is never retried; results are `DeviceLoginResult`; denied and expired reuse the device-login types with no status; the code, verifier and state are redacted from any error. The chooser follows the rule (CI, SSH, display; Android and iOS get a device login), falls back only before anything is opened, and a null timeout is each method's own default. The timeout is measured with `Stopwatch`, and every waiting call takes a `CancellationToken` (a cancelled sign-in closes its port).

### Verification

- `dotnet build --configuration Release`: 0 warnings, 0 errors (net8.0 and netstandard2.1 library; net8.0 and net9.0 tests).
- `DOTNET_ROLL_FORWARD=Major THALOVANT_CONFORMANCE_OUT=$PWD/contracts/conformance-results.json dotnet test --configuration Release --no-build`: net8.0 837 passed, 0 failed; net9.0 837 passed, 0 failed (651 before this change). The workstation has only the .NET 9 runtime, so the net8.0 build ran on it by roll-forward; CI runs both on ubuntu-latest and windows-latest.
- The 186 browser-login tests passed 10 runs in a row on net9.0. A mutation that skips the secret redaction fails `AnEchoedCodeAndVerifierNeverReachTheError` and `ARedactedErrorKeepsItsKindAndItsFields`.
- Every recorded `browser-login-vectors.json` case digest (98) and the file digest (`b17cb43466c0`) equal the Python reference's `contracts/conformance-results.json` on `feat/browser-sign-in`.
- `dotnet pack src/Thalovant.Sdk/Thalovant.Sdk.csproj --configuration Release --no-build`: `Thalovant.Sdk.0.10.0.nupkg` and `.snupkg`; the packed README carries the new section.
- `check-sdk-parity.py --workspace <checkouts> --consumer thalovant-dotnet-sdk`: verified against the Python PR head (`e3999cb`, candidate reference) and against Python `main` (`44b6e2b`, where `browser-login` is reported as not known yet, the expected rollout state).
- Not run locally: the `interop` CI job (Node Noise peer; no transport code changed) and a real .NET 8 runtime. No test opened a real browser.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:** read the porting brief, the Python reference (`native_auth.py`, `_loopback.py`, `control.py`, both test files, the vectors and the parity checker) and this SDK's device login; probed the reference's parsing edges (`urlsplit`, `parse_qsl`) in Python to mirror them; wrote `BrowserLogin.cs`, `BrowserLoopback.cs`, both test files and the docs; vendored the vectors; recorded the conformance results by running the suite; computed the evidence hashes the checker's way; ran the build, tests, pack and parity checker.
- **Oversight:** hosted CI and the CodeRabbit review gate the merge; the platform owner's coordinating agent merges. Nothing was merged, tagged or released.

## 2026-11-07 — CodeRabbit review-body items (#10, #11, #12, #26, #37, #41, #42)

CodeRabbit left eight items in review bodies (nitpicks and outside-diff comments) on merged pull requests, which GitHub does not show as threads. Each was checked against `main` (ef3a0c5) before acting.

| PR | Item | Outcome |
| :--- | :--- | :--- |
| #10 | `Intents.cs`: one engine's denial or timeout in the engine-manifest fallback discards the other engine's names | Fixed since 81dd907 (#17): `IntentNamesAsync` keeps each engine that answers and rethrows the first failure only when none did. Test: `IntentInventoryTests.EngineFallbackRetainsTheOtherEngineWhenOneIsUnavailable` |
| #11 | `Intents.cs` and README: say `Fallback` covers a denial, and `ok: false` throws regardless | Fixed since 81dd907 (#17): the `IntentInventoryOptions.Fallback` doc says a negative `ok: false` listing still throws and does not trigger fallback; the README said which queries each path needs until bad56ba (#44) moved that text to the docs site |
| #12 | README: "WSS-only in 0.1.x" was a stale version label in the packaged README | The label was corrected in c69bda5 (#13) and the passage left the README in bad56ba (#44). The same staleness was back in the install line (`--version 0.7.1`, packed into the NuGet package); fixed here by dropping the pin |
| #12 | `Fixtures/noise-node.json`: the two `25519_ChaChaPoly_SHA256` exchanges are unused | Not changed: the file is the Node peer's whole transcript and is byte-identical to the Kotlin SDK's copy; trimming one copy would make the shared vectors diverge. `NoiseTests` selects the suite this SDK speaks |
| #26 | `ControlPlane.DeviceVerificationUri`: allow plain HTTP only for loopback | Not changed: the Python reference (`_safe_browser_url`) and the Go port (`validateBrowserURL`) accept HTTP or HTTPS without credentials, and so does this port. The URL comes from the API the caller chose; an endpoint able to inject one can inject an HTTPS phishing page as easily, and a loopback-only rule would refuse a self-hosted control plane on a LAN. The risk that remains, an on-path attacker replacing a remote plain-HTTP page, is recorded in `AUDIT.md`, and `ControlPlaneSecurityTests.DeviceVerificationUrlMayBePlainHttpAsInTheReference` now pins the behaviour. A stricter rule belongs in the reference first |
| #37 | `HubIntentInventory.ToJsonObject()` drops `ListedIn` | Fixed since b22d188 (#48): it writes `listed_in`. Test: `IntentInventoryTests.TheSerialisedInventorySaysWhichLanguageItListedIn` |
| #41 | Admission wait: back off, or honour `Retry-After`, on repeated 5xx | Not changed: the reference's `wait_for_operation` and the shared `connection-admission-vectors.json` ("A 5xx is ridden out", and each vector counts the GETs sent) poll at the interval, and the Go port does the same. The wait is bounded by its timeout (90 s at a 2 s interval by default). Changing it is a cross-SDK contract change that starts in the reference vectors |
| #42 | `NoiseStore`: an existing but unwritable folder beside the identity does not fall back to the shared default | Not changed: deliberate and documented in bc57222 (#42) itself, where `contracts/sdk-parity.json` says a noise folder that exists is kept even when it cannot be written, as in the reference (`default_state_dir` returns the folder when `beside.is_dir()`) |

### Verification

- `dotnet test tests/Thalovant.Sdk.Tests -c Release -f net9.0` on this branch: 651 passed, 0 failed (net8.0 runs in CI; no net8 runtime on the workstation). No source file changes; the one new test pins existing behaviour, and it fails when `DeviceVerificationUri` is made to refuse remote HTTP.
- `contracts/sdk-parity.json`: the evidence hash of `ControlPlaneSecurityTests.cs` is refreshed, and the reference's `check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:** read each review body and the current code, traced each fix to its commit with `git log -S`, compared the declined items with the Python reference and the Go port, dropped the README's stale install pin, added a test pinning the plain-HTTP verification URL behaviour (from CodeRabbit's review of this follow-up), and wrote this entry, the changelog line and the audit decisions.
- **Oversight:** hosted CI gates the merge; the platform owner's coordinating agent merges.

## 2026-11-03 — Chat apps parity acknowledgment

**What changed:** `contracts/sdk-parity.json` records the Python reference digest `1e56099da5db` (thalovant-python-sdk#108) and answers its new `chat-apps` capability as not applicable, with the reason the reference gives:

> The API's impact records for chat apps record no .NET obligation: the owner routes are offered in the Python, Node, Go and Rust SDKs and the MCP server. A .NET port is a separate decision to record in the API's impact file first, not a silent gap.

No source, test or version file changes, so `auto-release.yml` publishes nothing.

**Why:** the reference's release gate refuses to publish while any consumer has not answered a capability. Chat apps (the `/v1/bridges` owner routes) ship in the Python, Node, Go and Rust SDKs and the MCP server.

**Verification:** `check-sdk-parity.py --workspace <checkouts> --consumer thalovant-dotnet-sdk` verifies this acceptance against the reference branch, and against `main` (where the new digest is only a candidate). The language suite runs in hosted CI on this PR.

### Transparency Report

- **AI Model:** Claude Opus 5.5 (claude-opus-5-5), as a Claude Code agent.
- **Actions Taken:** added the digest and the `chat-apps` entry; wrote this entry and the quick facts, FAQ and suggestions files.
- **Oversight:** hosted CI and the CodeRabbit review gate the merge; the platform owner's coordinating agent merges.

## 2026-11-03 — CodeRabbit follow-ups (#35, #36)

Two review threads were still open on merged pull requests. Each was checked against `main` (b22d188) before acting.

| Thread | Finding | Outcome |
| :--- | :--- | :--- |
| #36 `src/Thalovant.Sdk/Errors.cs` | `WholeInRange` compared a double with `long.MaxValue`, which rounds to 2^63, so 2^63 reached the cast | Fixed: exclusive `PastLong` (2^63) bound in `ThalovantPolicyDeniedException.WholeInRange`; 2^63 added to `NumericShapes` |
| #35 `tests/Thalovant.Sdk.Tests/ConformanceRecord.cs` | Use RFC 8785 (JCS) for the conformance digest | Not applied: the digest must match the Python reference's `json.dumps(sort_keys=True, separators=(",", ":"), ensure_ascii=False)`; JCS orders keys by UTF-16 unit and spells numbers as doubles, so it would disagree. Answered on the thread |

The 2^63 value never produced a wrong quota: `WholeCount` caps counts at `MaxCount` (2^53 - 1), and the cast's result at 2^63 (`long.MinValue` on x64 before .NET 9, `long.MaxValue` where it saturates) falls outside that range either way. The helper is now correct on its own.

### Verification

- `dotnet test tests/Thalovant.Sdk.Tests -f net9.0`: 650 passed, 0 failed (net8.0 runs in CI; no net8 runtime on the workstation).
- With the old bound restored, `RefusalVectorTests.AWholeDoubleIsReadOnlyWhileItFitsInALong(9.2233720368547758E+18, 0)` fails with `Actual: 9223372036854775807`; with the fix it passes.
- `THALOVANT_CONFORMANCE_OUT` run: the produced record is identical to `contracts/conformance-results.json`.
- The reference's `scripts/check-sdk-parity.py --consumer thalovant-dotnet-sdk` passes after refreshing the evidence hashes of `Errors.cs` and `RefusalVectorTests.cs`, and fails without the refresh.

## Transparency Report

- **AI Model**: Claude Opus 5.5.
- **Actions Taken**: Read both threads and the current code, changed the bound in `WholeInRange` and made it `internal` for a direct test, added the boundary tests, refreshed the two evidence hashes in `contracts/sdk-parity.json`, wrote the CHANGELOG entry, this report and `AUDIT.md`, and replied on the threads.
- **Oversight**: Run by an agent on the repository owner's request to handle every open CodeRabbit thread; merged through the normal CI gates. No release was cut by hand; `auto-release.yml` patches the version on merge as it does for every change under `src/`.

**Managed hub recovery.** Keep the deadline and correlation cases in tests/Thalovant.Sdk.Tests/AskCorrelationTests.cs alongside the shared vectors.
