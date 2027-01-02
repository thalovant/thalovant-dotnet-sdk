# Quick facts: thalovant-dotnet-sdk

| Fact | Value |
| :--- | :--- |
| Package | Thalovant.Sdk (NuGet) |
| Version | 0.11.15 (src/Thalovant.Sdk/Thalovant.Sdk.csproj) |
| Targets | net9.0, net8.0, netstandard2.1 (Unity 2021+); tests on net8.0 and net9.0 |
| Public surface | ThalovantClient, ThalovantControlPlane (src/Thalovant.Sdk) |
| Sign-in | `BrowserLoginAsync` (PKCE on a loopback redirect), `InteractiveLoginAsync` (`LoginMethod.Auto`/`Browser`/`Device`), `LoginWithBrowserAsync` (device login), `LoginAsync` (password) |
| Browser sign-in pieces | `BrowserSignIn` (URL, redirect, state, browser rule, device name), `NativeSignInConfig` (BrowserLogin.cs); `LoopbackListener` (internal, BrowserLoopback.cs) |
| Browser sign-in API | `GET /v1/auth/native/config`, `POST {token_endpoint}` (thalovant-api #501, live); a config 404 falls back to device login only in `InteractiveLoginAsync` with `LoginMethod.Auto`; `BrowserLoginAsync` and `LoginMethod.Browser` throw it |
| Parity | consumer of the Python reference; acknowledges `57c7e71f6456` and the final candidate `6dfb3bb31ac7` (python-sdk #113 at `39e31d8`) in `contracts/sdk-parity.json` |
| Conformance | `contracts/conformance-results.json`, written by `THALOVANT_CONFORMANCE_OUT=... dotnet test`; browser-login: 119 cases |
| Request origin | every URL the SDK sends to is refused off the API's origin (`ThalovantControlPlane.RequireApiOrigin`), and a redirect is an error, not followed: the SDK switches automatic redirects off on every handler it can reach and refuses an injected `HttpClient` for credential-bearing requests. A terminal `HttpMessageHandler` of the caller's own that follows redirects by itself is outside both |
| Cleartext link | `ws://` is refused unless the host is `localhost`, in 127.0.0.0/8 or `::1`: `ThalovantCleartextRefusedException` (a `ThalovantConnectionException`; `Host`), before any dial, never retried by `RunAsync` (`Wire.cs` `AuthorizedEndpoint`, `IsLoopbackHost`). Opt in, default false: `ThalovantClient.AllowCleartext`, `HiveMindWssTransport.AllowCleartext`, `HubSession.ForIdentity(identity, allowCleartext: true)`. `ws://` to this computer takes no proxy. `wss://` unchanged. Python: `allow_cleartext` |
| Connections of an account | `ListClientsAsync(hubId, limit = 100, cursor, ownerId, includeSpec = true)` -> `GET /v1/clients`, raw `JsonObject`, no typed page (`ControlPlane.cs`; Python `list_clients`). Also `GetClientAsync`, `DeleteClientAsync` |
| Dependency lock | `packages.lock.json` beside each of the three projects; CI and releases restore with `--locked-mode`. After a dependency change: `RELEASING.md`, "Locked packages" |
| Silent ask | `ThalovantNoReplyException` (a `ThalovantTimeoutException`): the hub finished (`ovos.utterance.handled` / `hive.query.complete`) and spoke nothing; `HubSession` keeps its link. No finish, no speech and no failure event by the deadline: plain `ThalovantTimeoutException`; a silent turn's conversation state is kept |
| Sleep, new network | `HubSession.RunAsync` replaces its link (0.11.13): 2 to 3 s after a new network, about 1 s after a sleep of more than 20 s; after a question under way, never under it (`Moves.cs`, `Session.cs` `RunWatchingAsync`) |
| Ping (`net9.0` build, 0.11.14) | after 20 s with nothing heard; no answer within 10 s ends the link, `LastError` "The hub stopped answering." (`Transport.cs` `PingAfter`, `PingWait`). Not in the `net8.0` build, whatever the runtime, and not in Unity |
| Fire-and-forget sends | returning means written, and the hub holds the session (0.11.9): KK handshake, a frame from the hub, or 750 ms without a close; closing the client during the wait returns at once (`SessionVerdict.cs`, `ThalovantClient.PublishAsync`); a refusal throws `ThalovantClientKeyRejectedException` (after XX) or `ThalovantHubRefusedException` |
| Health | `HealthcheckAsync` throws a refusal; `ThalovantHealth.Confirmed`, `HiveMindWssTransport.SessionConfirmed` (0.11.9); `Ok` needs `Confirmed` |
| API errors | `ThalovantApiException`: `StatusCode`, `ErrorCode`, `Detail` (the body's `detail`, else its `message`, 0.11.4), `Fields` (0.11.3; a list at the top wins even when empty), `RetryAfter`, `Problem` (a copy per read), `Body`; `Message` and `ToString()` never carry what a 422 echoed (`Errors.cs`) |
| 429 | `ThalovantRateLimitedException` (0.11.3), still a `ThalovantApiException`; wait in `RetryAfter` |
| Who is signed in | `GetProfileAsync()` -> `GET /v1/users/profile` (0.11.3) |
| Parity reference | 0.11.4 acknowledges `1c4d9d53a07d` (Python main `4c1bf61`, 0.14.2); `docs/0.14.2-porting.md` there is the brief; `intercom` stays not applicable (no intercom route, so nothing to scrub) |
| Unreachable API | `ThalovantApiUnreachableException` carries no `InnerException` (0.11.4): the transport error can hold the request |
| Redacted URLs | `ThalovantIdentity.ToJsonObject()`, `MqttBrokerCredentials.ToJsonObject()` (0.11.10) and `BootstrapIdentityResult.ToJsonObject()` cut `user:password@` by default; `HubDataPlaneEndpoints.ToJsonObject()` only with `redactCredentials: true`. Only the userinfo goes: host as written, scheme-less `//user:pw@host` included, no trailing slash added (0.11.4; `HubEndpoints.RedactedCredentials`) |
| Parity audit | 2026-12-14: every capability acknowledged against `e1c20e173380`; report `SmartGic/audit/SDK_PARITY_2026-12-14.md` |
| Chat apps (`/v1/bridges`) | not covered (`chat-apps` not applicable); see the Python, Node, Go or Rust SDK or the MCP server |
| Release | merge to `main` with release-relevant changes -> `auto-release.yml` |
| Publish jobs | `publish.yml`: `build` (restore, build, test, pack) and `sbom` can only read; `publish` (environment `nuget`, approval) takes their files, checks them, attests and runs `dotnet nuget push`. No restore, build or test runs in `publish` |
- Serialization (0.11.1): secret properties of `ThalovantIdentity` (`AccessKey`, `Password`, `CryptoKey`, `DefaultMaster`, ...), `MqttBrokerCredentials`, `BootstrapIdentityResult`, `ThalovantControlPlane` (`AccessToken`), `DeviceAuthorization` (`DeviceCode`, `Raw`), `DeviceLoginResult` (`AccessToken`, `Raw`) and `NativeSignIn` (`State`, `Verifier`) carry `[JsonIgnore, IgnoreDataMember]`. Persist an identity with `ThalovantIdentity.ToJsonObject(includeSecrets: true)` (also on `MqttBrokerCredentials` and `BootstrapIdentityResult`); for the others read the property on purpose (`authorization.DeviceCode`, `login.AccessToken`).

**Managed hub recovery.** `AskAsync` normally waits 12 seconds. Only a matching recovery notice before any answer grants up to 45 additional seconds once. An explicit `timeout` or cancellation still limits the call. On a `HubSession` that includes waiting for the call before it and connecting: a question whose `timeout` passes first is not sent. The client never repeats the command.
