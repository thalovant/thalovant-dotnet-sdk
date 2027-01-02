using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace Thalovant
{
    /// <summary>How a session waits: the retry ladder, the probe cadence and the refusal grace, in seconds.</summary>
    public sealed class HubSessionPolicy
    {
        /// <summary>After a failed connect, the wait before the next unattended attempt.</summary>
        public double RetrySeconds { get; }

        /// <summary>The ladder doubles towards this and stays there.</summary>
        public double RetryCeilingSeconds { get; }

        /// <summary>How often a held session is checked for having died while idle.</summary>
        public double ProbeSeconds { get; }

        /// <summary>How often the probe comes round while no session is held.</summary>
        public double ProbeDownSeconds { get; }

        /// <summary>
        /// How long <see cref="HubSession.RunAsync"/> keeps trying through refusals
        /// before it gives up. A connection just created is refused until its hub
        /// has admitted it -- about ninety seconds -- so a refusal is only final
        /// once it has lasted this long. 600 by default.
        /// </summary>
        public double RefusalGraceSeconds { get; }

        public HubSessionPolicy(double retrySeconds = 10, double retryCeilingSeconds = 120, double probeSeconds = 60, double probeDownSeconds = 5)
            : this(retrySeconds, retryCeilingSeconds, probeSeconds, probeDownSeconds, 600)
        {
        }

        public HubSessionPolicy(double retrySeconds, double retryCeilingSeconds, double probeSeconds, double probeDownSeconds, double refusalGraceSeconds)
        {
            foreach (var value in new[] { retrySeconds, retryCeilingSeconds, probeSeconds, probeDownSeconds }) if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) throw new ArgumentOutOfRangeException(nameof(retrySeconds));
            if (double.IsNaN(refusalGraceSeconds) || double.IsInfinity(refusalGraceSeconds) || refusalGraceSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(refusalGraceSeconds));
            if (retryCeilingSeconds < retrySeconds) throw new ArgumentOutOfRangeException(nameof(retryCeilingSeconds));
            RetrySeconds = retrySeconds; RetryCeilingSeconds = retryCeilingSeconds; ProbeSeconds = probeSeconds; ProbeDownSeconds = probeDownSeconds; RefusalGraceSeconds = refusalGraceSeconds;
        }

        public double NextWait(double current) => Math.Min(current * 2, RetryCeilingSeconds);
    }

    /// <summary>What one attempt to keep a link up came to.</summary>
    internal enum LinkOutcome
    {
        /// <summary>The link came up.</summary>
        Up,

        /// <summary>An established link went down.</summary>
        Dropped,

        /// <summary>The hub or the network could not be reached.</summary>
        Failed,

        /// <summary>The hub turned the credentials away.</summary>
        Refused,

        /// <summary>The hub's Noise key is not the pinned one.</summary>
        KeyChanged,

        /// <summary>The hub pinned another key for this client, and refused this one as an XX handshake ended.</summary>
        ClientKeyRejected,
    }

    internal enum LinkAction
    {
        Hold,
        Retry,
        GiveUp,
    }

    /// <summary>What to do after an outcome: hold, retry after <see cref="Wait"/>, or give up for <see cref="Reason"/>.</summary>
    internal readonly struct LinkDecision
    {
        internal LinkDecision(LinkAction action, TimeSpan wait = default, string? reason = null)
        {
            Action = action;
            Wait = wait;
            Reason = reason;
        }

        internal LinkAction Action { get; }
        internal TimeSpan Wait { get; }
        internal string? Reason { get; }
    }

    /// <summary>
    /// How a long-lived link is kept up, as a pure function of what happened and
    /// when: <see cref="HubSession.RunAsync"/> asks it after every attempt, and
    /// <c>link-keeping-vectors.json</c> holds every SDK to the same answers.
    /// </summary>
    internal sealed class LinkSupervisor
    {
        private readonly HubSessionPolicy _policy;
        private double _wait;
        private double? _refusedSince;

        internal LinkSupervisor(HubSessionPolicy policy)
        {
            _policy = policy;
            _wait = policy.RetrySeconds;
        }

        /// <summary>The decision after <paramref name="outcome"/>, observed at <paramref name="now"/> seconds on any monotonic origin.</summary>
        internal LinkDecision After(LinkOutcome outcome, double now)
        {
            switch (outcome)
            {
                case LinkOutcome.Up:
                    _wait = _policy.RetrySeconds;
                    _refusedSince = null;
                    return new LinkDecision(LinkAction.Hold);
                case LinkOutcome.Dropped:
                    return new LinkDecision(LinkAction.Retry, TimeSpan.Zero);
                case LinkOutcome.KeyChanged:
                    return new LinkDecision(LinkAction.GiveUp, reason: "key_changed");
                case LinkOutcome.ClientKeyRejected:
                    // No handshake can change which key the hub pinned.
                    return new LinkDecision(LinkAction.GiveUp, reason: "client_key_rejected");
                case LinkOutcome.Refused:
                    _refusedSince ??= now;
                    if (now - _refusedSince.Value >= _policy.RefusalGraceSeconds)
                    {
                        return new LinkDecision(LinkAction.GiveUp, reason: "refused");
                    }
                    break;
                case LinkOutcome.Failed:
                    _refusedSince = null;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(outcome));
            }
            var wait = _wait;
            _wait = _policy.NextWait(_wait);
            return new LinkDecision(LinkAction.Retry, TimeSpan.FromSeconds(wait));
        }

        /// <summary>
        /// The computer slept or changed network: the ladder counted failures of
        /// another one. The refusal clock goes on, for a refusal is the hub's own word.
        /// </summary>
        internal void Moved() => _wait = _policy.RetrySeconds;
    }

    /// <summary>One managed connection. Failed admitted calls are never replayed.</summary>
    /// <remarks>
    /// <para>
    /// Calls (<see cref="AskAsync"/>, <see cref="EmitAsync"/>) connect for
    /// themselves; a broken connection costs one failed call and is rebuilt
    /// before the next. Subscriptions made with <see cref="On"/> are wired onto
    /// every client the session builds.
    /// </para>
    /// <para>
    /// A link that has to stay up -- one a hub sends requests down, such as the
    /// Home Assistant link (<see cref="AnswerHomeRequests"/>) -- is kept by
    /// <see cref="RunAsync"/>: after a failed attempt it waits
    /// <see cref="HubSessionPolicy.RetrySeconds"/>, doubling up to
    /// <see cref="HubSessionPolicy.RetryCeilingSeconds"/>, and a held link is
    /// looked at every <see cref="HubSessionPolicy.ProbeSeconds"/> as well as the
    /// moment it drops. A hub that refuses the credentials is retried like any
    /// other failure until the refusals have lasted
    /// <see cref="HubSessionPolicy.RefusalGraceSeconds"/>. When the computer has
    /// slept or changed network, it replaces a held link without waiting for
    /// the system to give up on it, once the question under way is over; with no
    /// link, it dials at once and starts the ladder afresh. The SDK logs nothing;
    /// <see cref="OnStateChange"/> tells the application when the link comes up
    /// or goes down, and what deserves saying is the application's call.
    /// </para>
    /// </remarks>
    public sealed class HubSession : IAsyncDisposable
    {
        private readonly Func<CancellationToken, Task<ThalovantClient>> _connect;
        private readonly Func<double> _clock;
        private readonly object _state = new object();
        private readonly SemaphoreSlim _busy = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private ThalovantClient? _client, _retired;
        private bool _closed;
        // The session has held a client since a question last waited a whole window for one in vain.
        private readonly LinkProof _linkProof = new LinkProof();
        private Task? _warming;
        private double _retryAt, _retryWait;
        private bool _up;
        private TimeSpan _settle = TimeSpan.FromSeconds(0.75);
        private readonly List<Action<bool>> _stateCallbacks = new List<Action<bool>>();
        private sealed class Listener { public string Name = ""; public Action<ThalovantEvent> Handler = _ => { }; public ThalovantSubscription? Bound; }
        private readonly List<Listener> _listeners = new List<Listener>();
        public HubSessionPolicy Policy { get; }
        public HubSession(Func<CancellationToken, Task<ThalovantClient>> connect, HubSessionPolicy? policy = null, Func<double>? clock = null, bool warm = true)
        {
            _connect = connect ?? throw new ArgumentNullException(nameof(connect)); Policy = policy ?? new HubSessionPolicy(); _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency); _retryWait = Policy.RetrySeconds;
            if (warm) _ = WarmAsync();
        }

        /// <summary>
        /// A session whose clients connect over WSS with <paramref name="identity"/>.
        /// It does not dial until <see cref="ConnectAsync"/>, <see cref="RunAsync"/>
        /// or a call asks it to.
        /// </summary>
        public static HubSession ForIdentity(
            ThalovantIdentity identity,
            HubSessionPolicy? policy = null,
            TimeSpan? connectTimeout = null,
            IHiveMindNoiseStore? noiseStore = null,
            string? userAgent = null)
        {
            return ForIdentity(identity, false, policy, connectTimeout, noiseStore, userAgent);
        }

        /// <summary>
        /// <see cref="ForIdentity(ThalovantIdentity, HubSessionPolicy?, TimeSpan?, IHiveMindNoiseStore?, string?)"/>
        /// with the choice to dial a plain <c>ws://</c> hub on another machine.
        /// </summary>
        /// <param name="identity">The identity every client of the session connects with.</param>
        /// <param name="allowCleartext">
        /// <see cref="ThalovantClient.AllowCleartext"/> for every client the
        /// session makes. False refuses <c>ws://</c> to a host that is not
        /// loopback with <see cref="ThalovantCleartextRefusedException"/>,
        /// which <see cref="RunAsync"/> throws at once; true sends the access
        /// key unencrypted, for a network you trust.
        /// </param>
        /// <param name="policy">The retry ladder and probe times; null for the defaults.</param>
        /// <param name="connectTimeout">The bound of each dial; null for the client's default.</param>
        /// <param name="noiseStore">Where the Noise key and hub pins are kept; null for the default store.</param>
        /// <param name="userAgent">The user agent sent to the hub; null for the SDK's own.</param>
        public static HubSession ForIdentity(
            ThalovantIdentity identity,
            bool allowCleartext,
            HubSessionPolicy? policy = null,
            TimeSpan? connectTimeout = null,
            IHiveMindNoiseStore? noiseStore = null,
            string? userAgent = null)
        {
            if (identity is null) throw new ArgumentNullException(nameof(identity));
            async Task<ThalovantClient> Connect(CancellationToken cancellationToken)
            {
                var client = ClientForIdentity(identity, allowCleartext, noiseStore, userAgent);
                try
                {
                    await client.ConnectAsync(connectTimeout, cancellationToken).ConfigureAwait(false);
                    return client;
                }
                catch
                {
                    try { await client.CloseAsync().ConfigureAwait(false); } catch (Exception) { /* The connect failure is the one to report. */ }
                    throw;
                }
            }
            return new HubSession(Connect, policy, warm: false);
        }

        /// <summary>The client a session made by <c>ForIdentity</c> dials with, not yet connected.</summary>
        internal static ThalovantClient ClientForIdentity(ThalovantIdentity identity, bool allowCleartext, IHiveMindNoiseStore? noiseStore, string? userAgent) =>
            new ThalovantClient(identity, HubProtocol.Wss, userAgent, noiseStore: noiseStore) { AllowCleartext = allowCleartext };

        public static bool Alive(ThalovantClient? client) { if (client == null) return false; try { var phase = client.ConnectionInfo().Phase; return phase != "closed" && phase != "error"; } catch { return true; } }
        public bool Held { get { lock (_state) return _client != null; } }

        /// <summary>Whether a client is held and its link is up right now.</summary>
        public bool Connected { get { ThalovantClient? client; lock (_state) client = _client; return client != null && client.LinkUp; } }

        public double RetryAt { get { lock (_state) return _retryAt; } }
        public double RetryWait { get { lock (_state) return _retryWait; } }
        public double ProbeDelay() => Held ? Policy.ProbeSeconds : Policy.ProbeDownSeconds;

        /// <summary>
        /// How long a new link must stay up before <see cref="ConnectAsync"/>
        /// counts it: a hub that does not know the client's static key says so
        /// only by closing right after the handshake. Such a close counts only
        /// while the hub has sent nothing that decrypts under the new session's
        /// keys; after a frame from the hub it is a drop. 0.75 seconds by default;
        /// zero turns the check off.
        /// </summary>
        public TimeSpan SettleWindow
        {
            get { lock (_state) return _settle; }
            set { if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(value)); lock (_state) _settle = value; }
        }

        public ThalovantSubscription On(string eventName, Action<ThalovantEvent> handler)
        {
            lock (_state)
            {
                if (_closed) throw new ObjectDisposedException(nameof(HubSession)); var listener = new Listener { Name = eventName, Handler = handler, Bound = _client?.On(eventName, handler) }; _listeners.Add(listener);
                return new ThalovantSubscription(() => { lock (_state) { listener.Bound?.Close(); _listeners.Remove(listener); } });
            }
        }

        /// <summary>
        /// Calls <paramref name="callback"/> with <c>true</c> when the link comes up
        /// and <c>false</c> when it goes down. A callback that throws does not stop
        /// the others. Close the subscription to stop.
        /// </summary>
        public ThalovantSubscription OnStateChange(Action<bool> callback)
        {
            if (callback is null) throw new ArgumentNullException(nameof(callback));
            lock (_state) _stateCallbacks.Add(callback);
            return new ThalovantSubscription(() => { lock (_state) _stateCallbacks.Remove(callback); });
        }

        private void SetState(bool up)
        {
            Action<bool>[] callbacks;
            lock (_state) { if (_up == up) return; _up = up; callbacks = _stateCallbacks.ToArray(); }
            foreach (var callback in callbacks)
            {
                try { callback(up); } catch (Exception) { /* One observer's failure is not the link's. */ }
            }
        }

        // A caller that gives up on a slow close leaves it running; the client
        // stays retired, so the next call waits for it before dialling.
        private async Task CleanupAsync(CancellationToken cancellationToken = default)
        {
            if (!(_retired is ThalovantClient old)) return;
            await EndOf(old.RetireAsync(), cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(_retired, old)) _retired = null;
        }

        private static async Task EndOf(Task ending, CancellationToken cancellationToken)
        {
            var given = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => given.TrySetResult(true)))
            {
                if (await Task.WhenAny(ending, given.Task).ConfigureAwait(false) != ending)
                {
                    _ = ending.ContinueWith(late => late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            await ending.ConfigureAwait(false);
        }

        private async Task DropAsync(CancellationToken cancellationToken = default)
        {
            bool dropped;
            lock (_state) { dropped = _client != null; if (_client != null) { _retired = _client; _client = null; } foreach (var listener in _listeners) { listener.Bound?.Close(); listener.Bound = null; } }
            if (dropped) SetState(false);
            await CleanupAsync(cancellationToken).ConfigureAwait(false);
        }
        /// <summary>Drops the client and waits for its close until the token says so. The failure that led here is the one to report.</summary>
        private async Task DropWithinAsync(CancellationToken cancellationToken)
        {
            try { await DropAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        private async Task<ThalovantClient> EnsureAsync(CancellationToken cancellationToken, bool settle = false)
        {
            lock (_state) { if (_closed) throw new ObjectDisposedException(nameof(HubSession)); }
            await CleanupAsync(cancellationToken).ConfigureAwait(false); if (_client != null) return _client;
            ThalovantClient? fresh = null;
            // A dial ends with the caller that asked for it, or with the session:
            // CloseAsync waits for the attempt in progress, which may have nobody
            // else to end it.
            using var dial = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            try
            {
                fresh = await _connect(dial.Token).ConfigureAwait(false); cancellationToken.ThrowIfCancellationRequested(); if (fresh == null) throw new InvalidOperationException("Hub factory returned no client");
                lock (_state) { if (_closed) throw new ObjectDisposedException(nameof(HubSession)); foreach (var listener in _listeners) listener.Bound = fresh.On(listener.Name, listener.Handler); if (!settle) _client = fresh; }
                if (settle)
                {
                    // Held only once it has settled: until then it is an attempt,
                    // not a link, and nothing may report it as connected.
                    await SettleAsync(fresh, dial.Token).ConfigureAwait(false);
                    lock (_state) { if (_closed) throw new ObjectDisposedException(nameof(HubSession)); _client = fresh; }
                }
                lock (_state) { _retryAt = 0; _retryWait = Policy.RetrySeconds; }
                _linkProof.CameUp();
                SetState(true);
                return fresh;
            }
            catch { lock (_state) { _retryAt = _clock() + _retryWait; _retryWait = Policy.NextWait(_retryWait); } _retired = fresh; await DropWithinAsync(cancellationToken).ConfigureAwait(false); if (IsClosed && !cancellationToken.IsCancellationRequested) throw new ObjectDisposedException(nameof(HubSession)); throw; }
        }

        /// <summary>A new link that closes inside the settle window was refused, or dropped, rather than opened.</summary>
        private async Task SettleAsync(ThalovantClient client, CancellationToken cancellationToken)
        {
            TimeSpan settle;
            lock (_state) settle = _settle;
            var stopped = client.LinkStopped;
            if (stopped is null || settle <= TimeSpan.Zero) return;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var first = await Task.WhenAny(stopped, Monotonic.QuietlyAsync(settle, timer.Token)).ConfigureAwait(false);
            timer.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (first != stopped) return;
            if (client.LinkRefused)
                throw client.LinkRefusal();
            throw new ThalovantConnectionException("The hub closed the link right after the handshake.");
        }

        public Task WarmAsync(CancellationToken cancellationToken = default)
        {
            lock (_state)
            {
                if (_closed || _clock() < _retryAt) return Task.CompletedTask; if (_warming != null && !_warming.IsCompleted) return _warming;
                _warming = Task.Run(async () => { try { await _busy.WaitAsync(cancellationToken).ConfigureAwait(false); try { await EnsureAsync(cancellationToken).ConfigureAwait(false); } finally { _busy.Release(); } } catch {/* Off-path state exposes backoff; foreground calls surface failures. */} }, CancellationToken.None); return _warming;
            }
        }
        public async Task ProbeAsync(CancellationToken cancellationToken = default)
        {
            if (!await _busy.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
            try { lock (_state) { if (_closed) return; } if (_client != null && !Alive(_client)) await DropAsync().ConfigureAwait(false); } finally { _busy.Release(); }
            if (!Held) await WarmAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Makes one attempt: returns with a live link, or throws why there is none.
        /// A link already up is kept.
        /// </summary>
        /// <remarks>
        /// Throws <see cref="ThalovantHubRefusedException"/> when the hub turns the
        /// credentials away -- including by closing inside <see cref="SettleWindow"/>
        /// right after the handshake, before it has sent anything -- and
        /// <see cref="ThalovantClientKeyRejectedException"/>, one kind of refusal,
        /// when that close came as an XX handshake ended: the hub pinned another
        /// key for this client. <see cref="ThalovantConnectionException"/>
        /// or <see cref="ThalovantTimeoutException"/> for everything else. A failed
        /// attempt moves the retry ladder on.
        /// </remarks>
        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            await _busy.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThalovantClient? held;
                lock (_state) { if (_closed) throw new ObjectDisposedException(nameof(HubSession)); held = _client; }
                if (held != null && held.LinkUp) return;
                if (held != null) await DropAsync().ConfigureAwait(false);
                await EnsureAsync(cancellationToken, settle: true).ConfigureAwait(false);
            }
            finally { _busy.Release(); }
        }

        /// <summary>
        /// Stays connected until the session is closed (then it returns) or
        /// <paramref name="cancellationToken"/> is cancelled (then it throws
        /// <see cref="OperationCanceledException"/>). A link <see cref="ConnectAsync"/>
        /// already opened is the one this keeps.
        /// </summary>
        /// <remarks>
        /// After every attempt it does what <c>link-keeping-vectors.json</c> says:
        /// a link that came up is held, and resets the ladder and the refusal
        /// clock; one that dropped is dialled again at once; a failed attempt waits
        /// the ladder's step (<see cref="HubSessionPolicy.RetrySeconds"/>, doubling
        /// to <see cref="HubSessionPolicy.RetryCeilingSeconds"/>); refusals wait the
        /// same way until they have lasted <see cref="HubSessionPolicy.RefusalGraceSeconds"/>,
        /// then this throws <see cref="ThalovantHubRefusedException"/>; and a
        /// changed hub key throws <see cref="ThalovantHubKeyChangedException"/> at
        /// once, since retrying cannot change it, as does a hub that refuses this
        /// client's own key (<see cref="ThalovantClientKeyRejectedException"/>). A fault that will not fix itself
        /// -- a factory that cannot build a client, or a plain <c>ws://</c>
        /// address that is refused (<see cref="ThalovantCleartextRefusedException"/>)
        /// -- is thrown at once too.
        /// <para>
        /// A sleep of more than 20 seconds, and another address of this computer
        /// (looked up every 2 seconds, sending nothing), count as a move: see the
        /// remarks on <see cref="HubSession"/>.
        /// </para>
        /// </remarks>
        public Task RunAsync(CancellationToken cancellationToken = default) => RunWatchingAsync(new Moves(), cancellationToken);

        internal async Task RunWatchingAsync(Moves moves, CancellationToken cancellationToken)
        {
            using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            var token = running.Token;
            var supervisor = new LinkSupervisor(Policy);
            while (!IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThalovantClient? held;
                lock (_state) held = _client;
                var stopped = held?.LinkStopped;
                if (held != null && held.LinkUp)
                {
                    var moved = await MovedMeanwhileAsync(moves, stopped, TimeSpan.FromSeconds(Policy.ProbeSeconds), token).ConfigureAwait(false);
                    if (IsClosed) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    // A question may have dialled this one, without waiting to see whether the hub refuses it.
                    if (held.LinkAccepted) supervisor.After(LinkOutcome.Up, _clock());
                    if (moved || !held.LinkUp)
                    {
                        try
                        {
                            await DropIfHeldAsync(held, stopped, moved, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (IsClosed)
                        {
                            break;
                        }
                        supervisor.After(LinkOutcome.Dropped, _clock()); // dial again at once
                    }
                    continue;
                }
                moves.Settle();
                LinkOutcome outcome;
                Exception failure;
                try
                {
                    // No ping would find a link the computer slept on while it was dialled.
                    await moves.WhileAsync(() => ConnectAsync(token)).ConfigureAwait(false);
                    supervisor.After(LinkOutcome.Up, _clock());
                    continue;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (IsClosed) break;
                    throw;
                }
                catch (ObjectDisposedException) when (IsClosed)
                {
                    break;
                }
                catch (ThalovantHubKeyChangedException error)
                {
                    outcome = LinkOutcome.KeyChanged;
                    failure = error;
                }
                catch (ThalovantClientKeyRejectedException error)
                {
                    outcome = LinkOutcome.ClientKeyRejected;
                    failure = error;
                }
                catch (ThalovantHubRefusedException error)
                {
                    outcome = LinkOutcome.Refused;
                    failure = error;
                }
                catch (Exception error) when (Retryable(error))
                {
                    outcome = LinkOutcome.Failed;
                    failure = error;
                }
                var decision = supervisor.After(outcome, _clock());
                if (decision.Action == LinkAction.GiveUp)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }
                // A question can bring the link up meanwhile: it is watched from then on.
                var up = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var watching = OnStateChange(isUp => { if (isUp) up.TrySetResult(true); });
                if (!Connected && await MovedMeanwhileAsync(moves, up.Task, decision.Wait, token).ConfigureAwait(false))
                {
                    supervisor.Moved();
                }
            }
        }

        private bool IsClosed { get { lock (_state) return _closed; } }

        /// <summary>What a kept link retries: the hub or the network, not the configuration.</summary>
        private static bool Retryable(Exception error) =>
            // A refused ws:// address is the configuration: the next dial is refused the same way.
            !(error is ThalovantCleartextRefusedException)
            && (error is ThalovantConnectionException || error is ThalovantTimeoutException
            || error is System.IO.IOException || error is System.Net.WebSockets.WebSocketException
            || error is System.Net.Http.HttpRequestException);

        /// <summary>
        /// Waits until <paramref name="ended"/> completes, <paramref name="wait"/>
        /// has passed, the computer moved or the run ends; returns whether it
        /// moved. Nothing it started outlives it.
        /// </summary>
        private static async Task<bool> MovedMeanwhileAsync(Moves moves, Task? ended, TimeSpan wait, CancellationToken token)
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            var over = Monotonic.QuietlyAsync(wait, timer.Token);
            var moved = moves.MovedAsync(timer.Token);
            await (ended is null ? Task.WhenAny(over, moved) : Task.WhenAny(ended, over, moved)).ConfigureAwait(false);
            timer.Cancel();
            await over.ConfigureAwait(false);
            return await moved.ConfigureAwait(false);
        }

        /// <summary>
        /// Once no call holds the session, drops <paramref name="held"/> when it is
        /// down, or when the computer <paramref name="moved"/> away from it. A call
        /// may have replaced it meanwhile, or dialled again in its place:
        /// <paramref name="stopped"/> tells which link it was.
        /// </summary>
        private async Task DropIfHeldAsync(ThalovantClient held, Task? stopped, bool moved, CancellationToken token)
        {
            await _busy.WaitAsync(token).ConfigureAwait(false);
            try
            {
                bool current;
                lock (_state) current = ReferenceEquals(_client, held);
                var leftBehind = moved && ReferenceEquals(held.LinkStopped, stopped);
                if (current && (leftBehind || !held.LinkUp)) await DropAsync().ConfigureAwait(false);
            }
            finally { _busy.Release(); }
        }

        /// <summary>
        /// <see cref="EnsureAsync"/> for an ask: when the session has had a link
        /// and cannot dial one now, keep trying for the question's window. The
        /// retry ladder counts the whole wait as the one failure it began with.
        /// Every attempt, the first included, ends with the question's timeout,
        /// and so does closing a dead link before it.
        /// </summary>
        private async Task<ThalovantClient> EnsureForQuestionAsync(QuestionBudget question, CancellationToken cancellationToken)
        {
            var proven = _linkProof.Holds;
            Exception cause;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            question.Bound(limit);
            try
            {
                if (_client != null && !Alive(_client)) await DropAsync(limit.Token).ConfigureAwait(false);
                return await EnsureAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw NotSentInTime();
            }
            catch (Exception error) when (proven && !IsClosed && QuestionWait.WorthWaitingFor(error))
            {
                cause = error;
            }
            double at, step;
            lock (_state) { at = _retryAt; step = _retryWait; }
            ThalovantClient? made = null;
            try
            {
                var window = question.OpenWait();
                await window.UntilAsync(cause, () => IsClosed, () => _linkProof.Spent(window),
                    async (_, token) => made = await EnsureAsync(token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_state) { _retryAt = at; _retryWait = step; }
                throw;
            }
            return made!;
        }

        private static ThalovantTimeoutException NotSentInTime() =>
            new ThalovantTimeoutException("The question's timeout passed before it could be sent; it was not sent.");

        /// <summary>Takes this session's turn; a question gives up its place when its timeout passes.</summary>
        private async Task EnterAsync(QuestionBudget? question, CancellationToken cancellationToken)
        {
            if (question == null)
            {
                await _busy.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            question.Bound(limit);
            try
            {
                await _busy.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw NotSentInTime();
            }
        }

        private async Task<T> CallAsync<T>(Func<ThalovantClient, Task<T>> call, CancellationToken cancellationToken, QuestionBudget? question = null, bool send = false)
        {
            await EnterAsync(question, cancellationToken).ConfigureAwait(false);
            try
            {
                if (question != null && question.Spent) throw NotSentInTime();
                if (question == null && _client != null && !Alive(_client)) await DropAsync().ConfigureAwait(false);
                var client = question == null
                    ? await EnsureAsync(cancellationToken).ConfigureAwait(false)
                    : await EnsureForQuestionAsync(question, cancellationToken).ConfigureAwait(false);
                // Too late, but nothing was sent and nothing is wrong with the
                // link: it stays, for the calls after this one.
                if (question != null && question.Spent) throw NotSentInTime();
                // A refusal, or a request handled with nothing to say: either one is
                // the hub answering, which proves a live, authenticated session.
                // A send its caller gave up on leaves the link as it was: a frame
                // already being written is finished, and the wait after it is only
                // that caller's.
                try { return await call(client).ConfigureAwait(false); } catch (ThalovantRuntimeException) { throw; } catch (ThalovantNoReplyException) { throw; } catch (OperationCanceledException) when (send && cancellationToken.IsCancellationRequested && client.LinkUp) { throw; }
                // Nothing was sent and the link is up: it stays, for the calls beside and after this one.
                catch when (question?.HeldBack == true && client.LinkUp) { throw; }
                catch (NoiseMessageTooLargeException) when (client.LinkUp) { throw; }
                catch
                {
                    // The client waited a whole window in vain; the session does not wait another.
                    if (question?.Wait is QuestionWait spent && spent.RanOut) _linkProof.Spent(spent);
                    using var limit = new CancellationTokenSource();
                    question?.Bound(limit);
                    await DropWithinAsync(limit.Token).ConfigureAwait(false);
                    throw;
                }
            }
            finally { _busy.Release(); }
        }

        /// <summary>
        /// <see cref="ThalovantClient.AskAsync"/> on this session, one call at a
        /// time. A <paramref name="timeout"/> bounds the whole call: waiting for
        /// the call before it, connecting, sending and collecting. A question
        /// whose time passes before it is sent is not sent, and leaves the link
        /// up. Closing the session ends the question; the part of a reply already
        /// here is returned, otherwise it throws <see cref="OperationCanceledException"/>.
        /// </summary>
        public Task<ThalovantReply> AskAsync(string text, TimeSpan? timeout = null, string lang = "en-us", JsonObject? context = null, string? sessionId = null, string? requestId = null, TimeSpan? replySettle = null, TimeSpan? emptyReplyWait = null, CancellationToken cancellationToken = default)
        {
            // Time spent queueing and getting the link back is the question's own time.
            var question = new QuestionBudget(timeout ?? TimeSpan.FromSeconds(12));
            return CallAsync(client =>
            {
                var left = question.Left;
                if (question.Spent && left <= TimeSpan.Zero)
                {
                    // It ran out since CallAsync looked.
                    question.HeldBack = true;
                    throw NotSentInTime();
                }
                return client.AskWithinAsync(text, left, lang, context, sessionId, requestId,
                    replySettle, emptyReplyWait, cancellationToken, !timeout.HasValue, _closing.Token, question);
            }, cancellationToken, question);
        }

        /// <summary>
        /// <see cref="ThalovantClient.EmitAsync"/> on this session: returns when the
        /// hub holds the session the event was written on, and throws its refusal.
        /// </summary>
        public async Task EmitAsync(string eventType, JsonObject? data = null, JsonObject? context = null, CancellationToken cancellationToken = default) { await CallAsync(async client => { await client.EmitAsync(eventType, data, context, cancellationToken).ConfigureAwait(false); return true; }, cancellationToken, send: true).ConfigureAwait(false); }

        /// <summary>
        /// <see cref="ThalovantClient.ReplyAsync"/> on this session: answers a
        /// message the hub sent, back along the route it came.
        /// </summary>
        /// <remarks>
        /// A reply goes out on the link that is up without queueing behind a call
        /// in flight, because the hub waiting on it keeps its own clock. With no
        /// link up it connects first, like any call.
        /// </remarks>
        public async Task ReplyAsync(ThalovantEvent request, string messageType, JsonObject? data = null, JsonObject? context = null, CancellationToken cancellationToken = default)
        {
            ThalovantClient? held;
            lock (_state) { if (_closed) throw new ObjectDisposedException(nameof(HubSession)); held = _client; }
            if (held != null && held.LinkUp)
            {
                await held.ReplyAsync(request, messageType, data, context, cancellationToken).ConfigureAwait(false);
                return;
            }
            await CallAsync(async client => { await client.ReplyAsync(request, messageType, data, context, cancellationToken).ConfigureAwait(false); return true; }, cancellationToken, send: true).ConfigureAwait(false);
        }

        /// <summary>
        /// Answers every <c>thalovant.home.request</c> on every client this session
        /// builds with one <c>thalovant.home.response</c> (<see cref="ThalovantHome"/>).
        /// Pair it with <see cref="RunAsync"/> to keep the link up. Close the
        /// returned subscription to stop; that cancels the answers still running.
        /// </summary>
        /// <param name="handler">What the home says. It runs off the receive loop, one task per request.</param>
        /// <param name="timeout">How long it has, <see cref="ThalovantHome.DefaultHandlerTimeout"/> by default.</param>
        public ThalovantSubscription AnswerHomeRequests(HomeRequestHandler handler, TimeSpan? timeout = null) =>
            ThalovantHome.AnswerEvery(
                (name, listener) => On(name, listener),
                (request, payload, token) => ReplyAsync(request, ThalovantHome.ResponseEvent, payload, cancellationToken: token),
                handler,
                timeout);

        public async Task CloseAsync() { ThalovantClient? held; lock (_state) { _closed = true; held = _client; } _closing.Cancel(); held?.HangUp(); await _busy.WaitAsync().ConfigureAwait(false); try { await DropAsync().ConfigureAwait(false); lock (_state) { _listeners.Clear(); } } finally { _busy.Release(); } }
        public ValueTask DisposeAsync() => new ValueTask(CloseAsync());
    }
    public sealed class OriginAttempt
    {
        public string Host { get; }
        public string? Address { get; }
        public TimeSpan ConnectTimeout { get; }
        public TimeSpan? HandshakeTimeout { get; }
        public OriginAttempt(string host, TimeSpan connectTimeout, TimeSpan? handshakeTimeout = null, string? address = null) { Host = host; ConnectTimeout = connectTimeout; HandshakeTimeout = handshakeTimeout; Address = address; }
    }
    /// <summary>The builder owns per-transport address binding and failed-attempt cleanup, preserving URL host and TLS/SNI.</summary>
    public sealed class OriginPreference
    {
        public string Address { get; }
        public TimeSpan HandshakeTimeout { get; }
        public TimeSpan Cooldown { get; }
        private readonly Func<double> _clock; private readonly object _state = new object(); private double _quietUntil;
        public OriginPreference(string address, TimeSpan? handshakeTimeout = null, TimeSpan? cooldown = null, Func<double>? clock = null) { Address = address; HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(1.5); Cooldown = cooldown ?? TimeSpan.FromMinutes(5); if (HandshakeTimeout <= TimeSpan.Zero || Cooldown <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(handshakeTimeout)); _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency); }
        public bool CoolingDown { get { lock (_state) return _clock() < _quietUntil; } }
        public async Task<T> ConnectAsync<T>(OriginAttempt options, Func<OriginAttempt, CancellationToken, Task<T>> build, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(Address) && !string.IsNullOrWhiteSpace(options.Host) && !CoolingDown)
            {
                try { var client = await build(new OriginAttempt(options.Host, options.ConnectTimeout, HandshakeTimeout, Address), cancellationToken).ConfigureAwait(false); lock (_state) { _quietUntil = 0; } return client; }
                catch (OperationCanceledException) { throw; }
                catch { cancellationToken.ThrowIfCancellationRequested(); lock (_state) { _quietUntil = _clock() + Cooldown.TotalSeconds; } }
            }
            return await build(new OriginAttempt(options.Host, options.ConnectTimeout, options.HandshakeTimeout), cancellationToken).ConfigureAwait(false);
        }
        public static string HubHostname(string? master) { if (string.IsNullOrWhiteSpace(master)) return ""; var text = master!.Trim(); return Uri.TryCreate(text.Contains("://") ? text : "wss://" + text, UriKind.Absolute, out var uri) ? uri.Host : ""; }
    }
}
