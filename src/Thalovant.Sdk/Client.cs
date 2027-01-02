using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Thalovant
{
    /// <summary>Handle for a registered event handler; <see cref="Close"/> removes it.</summary>
    public sealed class ThalovantSubscription : IDisposable
    {
        private readonly Action _close;
        private int _closed;

        internal ThalovantSubscription(Action close)
        {
            _close = close;
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _close();
            }
        }

        public void Unsubscribe()
        {
            Close();
        }

        public void Dispose()
        {
            Close();
        }
    }

    /// <summary>
    /// Data-plane client for a Thalovant hub using HiveMind v3 Noise over WSS;
    /// requesting the HTTPS or MQTT transport throws
    /// <see cref="ThalovantUnsupportedProtocolException"/>.
    /// </summary>
    public sealed partial class ThalovantClient : IDisposable
    {
        /// <summary>The language queries default to when none is given, as in the sibling SDKs.</summary>
        internal const string DefaultLang = "en-us";

        public ThalovantIdentity Identity { get; }

        /// <summary>The WSS transport this client owns, or null when a test supplied its own bus.</summary>
        internal HiveMindWssTransport? Transport { get; }

        private bool _allowCleartext;

        /// <summary>
        /// Whether this client may dial a plain <c>ws://</c> hub on another
        /// machine. False by default: the access key travels in the address,
        /// so without TLS anyone on the path reads it, and
        /// <see cref="ConnectAsync"/> throws
        /// <see cref="ThalovantCleartextRefusedException"/> before anything is
        /// sent. Set it to true only on a network you trust:
        /// <c>new ThalovantClient(identity) { AllowCleartext = true }</c>.
        /// </summary>
        /// <remarks>
        /// <c>wss://</c> is not affected, and neither is <c>ws://</c> to
        /// <c>localhost</c>, 127.0.0.0/8 or <c>::1</c>. Read at every dial, so
        /// set it before connecting.
        /// </remarks>
        public bool AllowCleartext
        {
            get => Transport?.AllowCleartext ?? _allowCleartext;
            set
            {
                _allowCleartext = value;
                if (Transport is HiveMindWssTransport transport)
                {
                    transport.AllowCleartext = value;
                }
            }
        }

        private readonly IHiveMindBus _bus;
        private readonly TimeSpan _replySettle;
        private readonly TimeSpan _emptyReplyWait;

        /// <summary>The conversation each session id is in the middle of.</summary>
        /// <remarks>
        /// A hub keeps nothing for a named session, so what the last turn activated
        /// comes back on ovos.utterance.handled and has to be sent again with the next
        /// utterance or it is gone. Bounded, because a long-lived client handed a fresh
        /// session id per turn must not accumulate one entry per turn for ever; a
        /// satellite runs one session for its whole life.
        /// </remarks>
        /// <summary>One conversation, however many session ids reach it.</summary>
        /// <remarks>
        /// Filed as an entry per id they aged and were evicted separately, so a
        /// caller continuing under the id it sent could lose the carry while one
        /// using the hub's answering id kept it -- and the cap counted names
        /// rather than conversations.
        /// </remarks>
        private sealed class ConversationEntry
        {
            public ConversationEntry(IReadOnlyList<string> group, JsonObject kept, long sequence)
            {
                Group = group; Kept = kept; Sequence = sequence;
            }

            public IReadOnlyList<string> Group { get; }
            public JsonObject Kept { get; }
            public long Sequence { get; set; }
        }

        private readonly Dictionary<string, ConversationEntry> _conversations = new Dictionary<string, ConversationEntry>();
        private long _conversationSequence;
        private const int MaxRememberedConversations = 32;

        /// <summary>Session ids one conversation answers to.</summary>
        /// <remarks>
        /// The cap above counts a group once, so without this a hub that
        /// re-translates the id every turn could grow a single group for ever.
        /// </remarks>
        private const int MaxConversationAliases = 8;

        /// <summary>Keep the session a hub returned, to send with the next utterance.</summary>
        private void RememberConversation(IReadOnlyList<string> sessionIds, JsonObject? session)
        {
            var kept = new JsonObject();
            foreach (var field in ThalovantContext.ConversationSessionFields)
            {
                if (session is not null
                    && session.TryGetPropertyValue(field, out var value)
                    && value is not null
                    && !(value is JsonArray emptyArray && emptyArray.Count == 0)
                    && !(value is JsonObject emptyObject && emptyObject.Count == 0)
                    // An empty scalar is not carried state: keeping
                    // `response_mode: ""` spent one of the entries the cap
                    // allows on a cleared session, so eviction could drop a
                    // session that still had state.
                    && !(value is JsonValue scalar && scalar.TryGetValue(out string? text) && text?.Length == 0))
                {
                    kept[field] = value.DeepClone();
                }
            }
            lock (_lock)
            {
                var keys = new List<string>();
                foreach (var id in sessionIds)
                {
                    if (!keys.Contains(id)) keys.Add(id);
                }
                if (keys.Count == 0) return;
                // Take over every id these already reach rather than dropping
                // them: a turn continued under the hub's id must not forget the
                // id a satellite still uses for the same conversation.
                for (var index = 0; index < keys.Count; index++)
                {
                    if (!_conversations.TryGetValue(keys[index], out var previous)) continue;
                    foreach (var sibling in previous.Group)
                    {
                        _conversations.Remove(sibling);
                        if (!keys.Contains(sibling)) keys.Add(sibling);
                    }
                    _conversations.Remove(keys[index]);
                }
                // Forgetting is the state, not the absence of one: a turn that ended
                // with nothing active must not leave the old entry to resurrect it.
                if (kept.Count == 0)
                {
                    foreach (var key in keys) _conversations.Remove(key);
                    return;
                }
                // This turn's ids come first and inherited ones after, so the
                // tail is the stalest and the id the next turn sends is kept.
                if (keys.Count > MaxConversationAliases) keys.RemoveRange(MaxConversationAliases, keys.Count - MaxConversationAliases);
                var entry = new ConversationEntry(keys.ToArray(), kept, ++_conversationSequence);
                foreach (var key in keys) _conversations[key] = entry;
                // Evict whole conversations, oldest first. Taking the first key
                // a Dictionary happened to enumerate dropped an arbitrary entry
                // -- enumeration order is unspecified once anything is removed.
                while (DistinctConversations() > MaxRememberedConversations)
                {
                    ConversationEntry? oldest = null;
                    foreach (var candidate in _conversations.Values)
                    {
                        if (oldest is null || candidate.Sequence < oldest.Sequence) oldest = candidate;
                    }
                    if (oldest is null) break;
                    foreach (var sibling in oldest.Group) _conversations.Remove(sibling);
                }
            }
        }

        /// <summary>Conversations held, counting a group of aliases once.</summary>
        private int DistinctConversations()
        {
            var seen = new HashSet<long>();
            foreach (var entry in _conversations.Values) seen.Add(entry.Sequence);
            return seen.Count;
        }

        /// <summary>Put the last turn's conversation state back into this turn.</summary>
        private JsonObject ContinueConversation(JsonObject context, string sessionId)
        {
            JsonObject? previous;
            lock (_lock)
            {
                if (!_conversations.TryGetValue(sessionId, out var entry)) return context;
                // Most recently used: a client juggling more conversations than
                // the cap keeps the ones it is actually using.
                entry.Sequence = ++_conversationSequence;
                previous = entry.Kept;
            }
            var session = context["session"] as JsonObject ?? new JsonObject();
            var next = (JsonObject)context.DeepClone();
            next["session"] = ThalovantContext.CarryConversation(previous, session);
            return next;
        }
        private readonly object _lock = new object();
        private bool _connected;
        // This client has had a ready link since it was last closed and since a
        // question last waited a whole window in vain. Only then does a question
        // wait for the link to come back.
        private readonly LinkProof _linkProof = new LinkProof();
        // How many times the client has been closed; a change ends a question's wait.
        private long _closes;
        // Completed, and replaced, each time the caller closes the client: the
        // sends waiting for the hub's verdict on their session are over then.
        private TaskCompletionSource<bool> _hungUp = NewHangUp();

        private static TaskCompletionSource<bool> NewHangUp() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<string> _activeAskIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _activeQueryIds = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>When each fire-and-forget utterance went out; see <see cref="UtterancesInFlight"/>.</summary>
        private readonly Queue<DateTime> _untrackedSends = new Queue<DateTime>();

        /// <summary>
        /// How many utterances this client may still have refused, for a denial
        /// with no request id: asks and queries while they wait, and a
        /// fire-and-forget utterance for the shared grace window after it went out.
        /// </summary>
        internal (int Asks, int Queries, int Sends) UtterancesInFlight()
        {
            lock (_lock)
            {
                PruneUntrackedSends();
                return (_activeAskIds.Count, _activeQueryIds.Count, _untrackedSends.Count);
            }
        }

        /// <summary>
        /// Notes a fire-and-forget utterance, pruning as it goes: a client that
        /// only ever sends and never asks would otherwise keep one entry per
        /// send for as long as it lives.
        /// </summary>
        private void RecordUntrackedSend()
        {
            lock (_lock)
            {
                _untrackedSends.Enqueue(DateTime.UtcNow);
                PruneUntrackedSends();
            }
        }

        /// <summary>Drops what is past the grace window, and any excess beyond the cap. Caller holds the lock.</summary>
        private void PruneUntrackedSends()
        {
            var cutoff = DateTime.UtcNow - Refusal.UntrackedUtteranceGrace;
            while (_untrackedSends.Count > 0 && _untrackedSends.Peek() <= cutoff) _untrackedSends.Dequeue();
            while (_untrackedSends.Count > 1024) _untrackedSends.Dequeue();
        }

        private IDisposable ReserveRuntimeId(string id, bool query)
        {
            var active = query ? _activeQueryIds : _activeAskIds;
            lock (_lock) {
                if (!active.Add(id)) throw new ThalovantRuntimeException("The correlation ID is already active for this operation type on this client.");
            }
            return new ThalovantSubscription(() => { lock (_lock) active.Remove(id); });
        }

        public ThalovantClient(
            ThalovantIdentity identity,
            HubProtocol hubProtocol = HubProtocol.Wss,
            string? userAgent = null,
            TimeSpan? replySettle = null,
            TimeSpan? emptyReplyWait = null,
            IHiveMindNoiseStore? noiseStore = null)
        {
            switch (hubProtocol)
            {
                case HubProtocol.Wss:
                    break;
                case HubProtocol.Https:
                    throw new ThalovantUnsupportedProtocolException(
                        "The HTTPS data-plane transport is not supported by the .NET SDK yet; use wss.");
                case HubProtocol.Mqtt:
                    throw new ThalovantUnsupportedProtocolException(
                        "The MQTT data-plane transport is not supported by the .NET SDK yet; use wss.");
                default:
                    throw new ArgumentOutOfRangeException(nameof(hubProtocol));
            }
            if (identity.EndpointFor(HubProtocol.Wss) is null)
            {
                throw new ThalovantUnsupportedProtocolException(
                    "WSS is enabled, but the identity does not include a WSS endpoint.");
            }
            Identity = identity;
            Transport = new HiveMindWssTransport(identity, userAgent, noiseStore);
            _bus = Transport;
            _replySettle = replySettle ?? TimeSpan.FromMilliseconds(250);
            _emptyReplyWait = emptyReplyWait ?? TimeSpan.FromSeconds(5);
        }

        /// <summary>
        /// A client over a caller-supplied bus: the test seam, equivalent to the
        /// sibling SDKs' <c>transport</c> parameter. No endpoint is required.
        /// </summary>
        internal ThalovantClient(
            ThalovantIdentity identity,
            IHiveMindBus bus,
            TimeSpan? replySettle = null,
            TimeSpan? emptyReplyWait = null)
        {
            Identity = identity;
            Transport = bus as HiveMindWssTransport;
            _bus = bus;
            _replySettle = replySettle ?? TimeSpan.FromMilliseconds(250);
            _emptyReplyWait = emptyReplyWait ?? TimeSpan.FromSeconds(5);
        }

        public static ThalovantClient FromIdentityFile(string path, HubProtocol hubProtocol = HubProtocol.Wss)
        {
            return new ThalovantClient(ThalovantIdentity.FromFile(path), hubProtocol);
        }

        /// <summary>
        /// Connects, or returns at once when the link is up.
        /// </summary>
        /// <remarks>
        /// Returning means this client finished the handshake. After an XX
        /// handshake (the first connection with a key, or a key the hub has not
        /// pinned) the hub may still refuse it by closing: <see cref="EmitAsync"/>
        /// and the other sends wait for that, and <see cref="HealthcheckAsync"/>
        /// tells it.
        /// </remarks>
        public async Task ConnectAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (_connected && RuntimeConnected && RuntimeHandshakeComplete)
                {
                    _linkProof.CameUp();
                    return;
                }
            }
            await _bus.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _connected = true;
            }
            _linkProof.CameUp();
        }

        public Task CloseAsync()
        {
            // Now, not when the teardown is done: a send that waits for the hub's
            // verdict is told the caller hung up as soon as the caller does.
            HangUp();
            return RetireAsync();
        }

        /// <summary>Ends the waits of the sends already written, quietly: the caller is closing.</summary>
        internal void HangUp() => Interlocked.Exchange(ref _hungUp, NewHangUp()).TrySetResult(true);

        /// <summary>
        /// Takes the link down without the caller having asked for it (a session
        /// dropping a broken client): a send still waiting is told its link ended.
        /// </summary>
        internal async Task RetireAsync()
        {
            Interlocked.Increment(ref _closes);
            _linkProof.Clear();
            await _bus.DisconnectAsync().ConfigureAwait(false);
            lock (_lock)
            {
                _connected = false;
            }
        }

        public void Dispose()
        {
            CloseAsync().GetAwaiter().GetResult();
        }

        // -- Events ----------------------------------------------------------

        /// <summary>
        /// Listens to one of the hive's own frame kinds.
        ///
        /// A hub relays more than this client's conversation: <c>broadcast</c>
        /// is aimed down at every child, <c>propagate</c> walks the whole hive,
        /// <c>escalate</c> goes up to the parent, <c>intercom</c> is addressed
        /// node to node, and <c>rendezvous</c> is the mailbox peers use to find
        /// each other through NAT. See <see cref="ThalovantContext.HiveKinds"/>.
        /// </summary>
        public ThalovantSubscription OnHive(string kind, Action<HiveMessage> handler)
        {
            if (!ThalovantContext.HiveKinds.Contains(kind))
            {
                // Named rather than silently never firing: subscribing to "bus"
                // or to a typo is the kind of mistake that looks like a quiet hub.
                throw new ArgumentException(
                    $"{kind} is not a hive frame kind; expected one of {string.Join(", ", ThalovantContext.HiveKinds)}.",
                    nameof(kind));
            }
            if (_bus is not IHiveMindQueryBus frames)
            {
                throw new ThalovantRuntimeException("This transport does not carry hive frames.");
            }
            var id = frames.AddQueryHandler(message =>
            {
                if (message.MsgType == kind) handler(message);
            });
            return new ThalovantSubscription(() => frames.RemoveQueryHandler(id));
        }

        /// <summary>
        /// Listens for binary frames: rendered speech, and files.
        ///
        /// This is what a hub sends back for <c>speak:synth</c> -- the audio
        /// itself, so a client with no synthesiser can still speak -- and how it
        /// hands over a file. Delivered by subscription and not on a reply,
        /// because a binary frame carries no request id: it cannot be attributed
        /// to one <c>AskAsync</c>. Its <c>Utterance</c> is the only thread back
        /// to a turn.
        /// </summary>
        public ThalovantSubscription OnBinary(Action<ThalovantBinary> handler)
        {
            if (_bus is not IHiveMindQueryBus frames)
            {
                throw new ThalovantRuntimeException("This transport does not carry hive frames.");
            }
            var id = frames.AddQueryHandler(message =>
            {
                if (message.Binary is ThalovantBinary binary) handler(binary);
            });
            return new ThalovantSubscription(() => frames.RemoveQueryHandler(id));
        }

        /// <summary>
        /// Sends an event across the hive; every node sees it once. Returns when the
        /// hub holds the session it was written on, as <see cref="EmitAsync"/> does.
        /// </summary>
        public Task PropagateAsync(string eventType, JsonObject? data = null, JsonObject? context = null,
                                   CancellationToken cancellationToken = default) =>
            SendHiveAsync("propagate", eventType, data, context, cancellationToken);

        /// <summary>
        /// Sends an event up to the parent node. Returns when the hub holds the
        /// session it was written on, as <see cref="EmitAsync"/> does.
        /// </summary>
        public Task EscalateAsync(string eventType, JsonObject? data = null, JsonObject? context = null,
                                  CancellationToken cancellationToken = default) =>
            SendHiveAsync("escalate", eventType, data, context, cancellationToken);

        /// <summary>
        /// Sends an event down to every child of this hub. <b>Admin only.</b>
        ///
        /// A hub requires admin standing and the <c>can_broadcast</c> grant, and
        /// a client that sends one without them is not answered with an error --
        /// it is disconnected for misbehaviour. Nothing here can check first: a
        /// hub's HELLO carries its public key, peer name and node id, and
        /// nothing about what this client may do, so a refusal of the broadcast
        /// arrives as a closed socket on the next read. What returning says is
        /// what it says for <see cref="EmitAsync"/>: the hub holds the session, not
        /// that it allowed the broadcast.
        /// </summary>
        public Task BroadcastAsync(string eventType, JsonObject? data = null, JsonObject? context = null,
                                   CancellationToken cancellationToken = default) =>
            SendHiveAsync("broadcast", eventType, data, context, cancellationToken);

        private async Task SendHiveAsync(string kind, string eventType, JsonObject? data, JsonObject? context,
                                         CancellationToken cancellationToken)
        {
            if (_bus is not IHiveMindQueryBus frames)
            {
                throw new ThalovantRuntimeException("This transport does not carry hive frames.");
            }
            await ConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            // Nested on purpose: a hub reads message.payload as a HiveMessage of
            // its own and rewrites the route on it, so a flat frame loses the route.
            var inner = new JsonObject
            {
                ["msg_type"] = "bus",
                ["payload"] = new JsonObject
                {
                    ["type"] = eventType,
                    ["data"] = data is null ? new JsonObject() : JsonUtil.CloneObject(data),
                    ["context"] = ContextWithIdentityMetadata(context ?? new JsonObject()),
                },
            };
            var frame = new HiveMessage(kind, payload: inner);
            await PublishAsync(frame, () => frames.SendQueryFrameAsync(frame, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        private Task PublishBusAsync(string type, JsonObject data, JsonObject context, CancellationToken cancellationToken) =>
            PublishAsync(HiveWire.BusMessage(type, data, context),
                () => _bus.EmitBusAsync(type, data, context, cancellationToken), cancellationToken);

        /// <summary>
        /// Writes one fire-and-forget frame, then waits until the hub is known to
        /// hold the session it went out on.
        /// </summary>
        /// <remarks>
        /// The handshake ending on this side is not the hub accepting it: after XX
        /// the hub's refusal is a close that reaches this client after the frame is
        /// on the wire, and nothing reads it if the send has returned. The frame
        /// goes out first, so a hub that accepts gets it without delay, and it is
        /// never written twice: the hub may have taken the first one. On a session
        /// the hub is known to hold there is no wait.
        /// </remarks>
        /// <param name="message">The frame to write.</param>
        /// <param name="plain">The write, on a bus that cannot say what became of a session.</param>
        /// <param name="cancellationToken">Ends the write while it is queued, and the wait after it.</param>
        private async Task PublishAsync(HiveMessage message, Func<Task> plain, CancellationToken cancellationToken)
        {
            if (!(_bus is ISessionBus bus))
            {
                await plain().ConfigureAwait(false);
                return;
            }
            // Both are taken hold of before the write: the write can finish, the
            // refusal be read and the caller close the client, all before this
            // looks again.
            var hungUp = Volatile.Read(ref _hungUp).Task;
            var (session, written) = bus.Send(message, cancellationToken);
            try
            {
                await written.ConfigureAwait(false);
            }
            catch (Exception error) when (session != null)
            {
                // The close that refuses the session can win the race against the
                // write. Why the link stopped is the answer, once its reader has
                // taken the close in.
                await VerdictAsync(session, hungUp, cancellationToken).ConfigureAwait(false);
                if (session.Refusal() is ThalovantHubRefusedException refused) throw refused;
                // Neither the caller's cancellation nor its close: the link failed under the write.
                var linkEnded = session.Outcome == SessionOutcome.Dropped
                    || (session.Outcome == SessionOutcome.Abandoned && !hungUp.IsCompleted);
                if (linkEnded && !cancellationToken.IsCancellationRequested
                    && (error is System.Net.WebSockets.WebSocketException || error is System.IO.IOException || error is OperationCanceledException))
                    throw new ThalovantConnectionException(LinkEndedUnconfirmed, error);
                throw;
            }
            if (session is null) return;
            await VerdictAsync(session, hungUp, cancellationToken).ConfigureAwait(false);
            var outcome = session.Outcome;
            if (outcome == SessionOutcome.Accepted) return;
            // The hub's verdict stands, whoever cancels or closes meanwhile.
            if (session.Refusal() is ThalovantHubRefusedException refusal) throw refusal;
            cancellationToken.ThrowIfCancellationRequested();
            if (outcome != SessionOutcome.Dropped && hungUp.IsCompleted) return;
            throw new ThalovantConnectionException(outcome is null
                ? "The hub did not confirm the session in time; the message may not have reached it."
                : LinkEndedUnconfirmed);
        }

        private const string LinkEndedUnconfirmed =
            "The hub link closed right after the handshake, before the hub had confirmed the session; the message may not have reached it.";

        /// <summary>The longest a send waits for the hub's verdict; a test shortens it.</summary>
        internal TimeSpan VerdictWaitLimit { get; set; } = SessionVerdict.WaitLimit;

        /// <summary>
        /// Returns once <paramref name="session"/> is settled, the caller closed the
        /// client or cancelled, or the wait reached its limit. Never throws: the
        /// caller reads the verdict, and running out of time is not acceptance.
        /// </summary>
        private async Task VerdictAsync(SessionVerdict session, Task hungUp, CancellationToken cancellationToken)
        {
            if (session.Settled.IsCompleted || hungUp.IsCompleted || cancellationToken.IsCancellationRequested) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(session.Settled, hungUp, Task.Delay(VerdictWaitLimit, limit.Token)).ConfigureAwait(false);
            limit.Cancel();
        }

        /// <summary>
        /// Registers a handler for a named bus event, optionally filtered by
        /// correlation ids. Returns a subscription; call <see cref="ThalovantSubscription.Close"/>
        /// to remove it.
        /// </summary>
        public ThalovantSubscription On(
            string eventName,
            Action<ThalovantEvent> handler,
            string? sessionId = null,
            string? requestId = null)
        {
            var id = _bus.AddBusHandler(payload =>
            {
                var busEvent = ThalovantEvent.FromBusPayload(payload);
                if (busEvent is null || busEvent.Name != eventName)
                {
                    return;
                }
                // The request id decides when both sides carry one: a hub does
                // not echo a client-declared session id, it substitutes its own
                // (observed live on 2026-09-03), so comparing session ids
                // rejected replies the request id had already identified as
                // ours and Ask() timed out.
                if (requestId is not null && busEvent.RequestId is string eventRequest)
                {
                    if (eventRequest != requestId)
                    {
                        return;
                    }
                }
                else if (sessionId is not null && busEvent.SessionId is string eventSession && eventSession != sessionId)
                {
                    return;
                }
                handler(busEvent);
            });
            var bus = _bus;
            return new ThalovantSubscription(() => bus.RemoveBusHandler(id));
        }

        /// <summary>Emits a bus event to the hub, without waiting for an answer to it.</summary>
        /// <remarks>
        /// <para>
        /// Returning means two things: the event was written to the link, and the
        /// hub holds the session it was written on. The second is not a given on a
        /// link opened a moment ago: after an XX handshake (the first connection
        /// with a key, or a key the hub has not pinned) the hub's refusal arrives
        /// only as a close, after this client is done. So until the hub has sent
        /// anything on such a link, this waits for the close, or for the 750 ms
        /// after the handshake in which a close is still a refusal. A link past
        /// that, one the hub has spoken on, and one opened with KK add no wait.
        /// </para>
        /// <para>
        /// Throws <see cref="ThalovantClientKeyRejectedException"/> when the hub
        /// refused this client's key, <see cref="ThalovantHubRefusedException"/> for
        /// any other refusal of the credentials, and
        /// <see cref="ThalovantConnectionException"/> when the link ended otherwise
        /// before the hub confirmed the session. The event is never written a
        /// second time. Cancelling during the wait throws
        /// <see cref="OperationCanceledException"/>, with the event already
        /// written, unless the hub's verdict is in by then: an accepted session
        /// returns, and a refusal is thrown. Closing the client during the wait
        /// returns at once.
        /// </para>
        /// <para>
        /// What returning cannot say is what the hub did with the event: one it
        /// drops or denies afterwards looks the same here. Use
        /// <see cref="AskAsync"/> when an answer matters.
        /// </para>
        /// </remarks>
        public async Task EmitAsync(
            string eventType,
            JsonObject? data = null,
            JsonObject? context = null,
            CancellationToken cancellationToken = default)
        {
            if (eventType != ThalovantEvents.RecognizerLoopUtterance)
            {
                await ConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                await PublishBusAsync(
                    eventType,
                    data ?? new JsonObject(),
                    ContextWithIdentityMetadata(context ?? new JsonObject()),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            // A fire-and-forget utterance: nothing will wait on it, but the hub
            // may refuse it, and that refusal carries no request id.
            //
            // Recorded once the connection is up and immediately before the
            // publish. Connecting can wait on a transport and its handshake,
            // and starting the window there would spend the grace on it --
            // leaving a denial to land after it, where an unrelated ask would
            // take it. A connect that fails publishes nothing, so it records
            // nothing.
            //
            // A publish that throws keeps its record: a transport can fail
            // after the hub already holds the frame, and the hub refuses what
            // it holds. A record that need not have been there costs an ask its
            // deadline; a missing one ends a question the hub never refused.
            await ConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            RecordUntrackedSend();
            await PublishBusAsync(
                eventType,
                data ?? new JsonObject(),
                ContextWithIdentityMetadata(context ?? new JsonObject()),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Answers a message the hub sent, back along the route it came
        /// (OVOS-MSG-1 §5.2).
        /// </summary>
        /// <remarks>
        /// The reply carries a deep copy of the request's context -- its session,
        /// its request id, everything a skill waiting on it matches -- with
        /// <c>source</c> and <c>destination</c> swapped
        /// (<see cref="ThalovantContext.ReplyContext"/>). <paramref name="context"/>
        /// entries are laid over the copy before the swap.
        /// </remarks>
        public Task ReplyAsync(
            ThalovantEvent request,
            string messageType,
            JsonObject? data = null,
            JsonObject? context = null,
            CancellationToken cancellationToken = default)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(messageType))
            {
                throw new ArgumentException("A reply needs a non-empty message type.", nameof(messageType));
            }
            var basis = JsonUtil.CloneObject(request.Context);
            if (context is not null)
            {
                foreach (var pair in context)
                {
                    basis[pair.Key] = pair.Value?.DeepClone();
                }
            }
            return EmitAsync(messageType.Trim(), data, ThalovantContext.ReplyContext(basis), cancellationToken);
        }

        /// <summary>
        /// Answers every <c>thalovant.home.request</c> this client receives with
        /// one <c>thalovant.home.response</c>, sent as a reply
        /// (<see cref="ThalovantHome"/>). Close the returned subscription to stop;
        /// that cancels the answers still running.
        /// </summary>
        /// <param name="handler">What the home says. It runs off the receive loop, one task per request.</param>
        /// <param name="timeout">How long it has, <see cref="ThalovantHome.DefaultHandlerTimeout"/> by default.</param>
        public ThalovantSubscription AnswerHomeRequests(HomeRequestHandler handler, TimeSpan? timeout = null) =>
            ThalovantHome.AnswerEvery(
                (name, listener) => On(name, listener),
                (request, payload, token) => ReplyAsync(request, ThalovantHome.ResponseEvent, payload, cancellationToken: token),
                handler,
                timeout);

        /// <summary>
        /// Whether the link is up right now, without dialling: the transport is
        /// connected and authenticated. A bus a test supplied is taken at its word.
        /// </summary>
        internal bool LinkUp => Transport is HiveMindWssTransport transport
            ? transport.Connected && transport.HandshakeComplete
            : RuntimeConnected && RuntimeHandshakeComplete;

        /// <summary>Completes when the current link ends; null when the bus cannot say.</summary>
        internal Task? LinkStopped => Transport?.Stopped;

        /// <summary>
        /// Whether the hub is known to have held the last link, up or not. A bus a
        /// test supplied is taken at its word.
        /// </summary>
        internal bool LinkAccepted => !(Transport is ISessionBus transport)
            || (transport.Session is SessionVerdict verdict && verdict.Outcome == SessionOutcome.Accepted && verdict.Refusal() is null);

        /// <summary>Whether the hub ended the last link the way it refuses credentials.</summary>
        internal bool LinkRefused => Transport?.ClosedRefused ?? false;

        /// <summary>
        /// The refusal to raise for a link the hub closed right after its
        /// handshake: <see cref="ThalovantClientKeyRejectedException"/> when the
        /// hub refused this client's own key, otherwise a plain refusal.
        /// </summary>
        internal ThalovantHubRefusedException LinkRefusal() =>
            Transport?.RefusalAfterHandshake()
            ?? new ThalovantHubRefusedException("The hub closed the link right after the handshake: it does not accept these credentials, or not yet.");

        /// <summary>
        /// Sends an utterance without waiting for a reply. Returns when the hub holds
        /// the session it was written on, as <see cref="EmitAsync"/> does.
        /// </summary>
        public Task SendUtteranceAsync(
            string text,
            string lang = "en-us",
            JsonObject? context = null,
            string? sessionId = null,
            string? requestId = null,
            CancellationToken cancellationToken = default)
        {
            var prompt = text.Trim();
            if (prompt.Length == 0)
            {
                throw new ThalovantRuntimeException("SendUtteranceAsync() requires a non-empty text prompt.");
            }
            var correlated = ThalovantContext.WithCorrelation(
                context,
                sessionId ?? ThalovantContext.NewSessionId(),
                Identity.SiteId,
                lang,
                requestId ?? ThalovantContext.NewRequestId());
            return EmitAsync(
                ThalovantEvents.RecognizerLoopUtterance,
                ThalovantContext.UtterancePayload(prompt, lang),
                correlated,
                cancellationToken);
        }

        // -- Ask -------------------------------------------------------------

        /// <summary>
        /// Sends an utterance and aggregates the correlated <c>speak</c> replies into a
        /// single <see cref="ThalovantReply"/>, using the request id for correlation.
        /// Throws <see cref="ThalovantNoReplyException"/> when the hub handled the
        /// utterance with no speech and no failure. When it never said it had, and
        /// there is no speech and no failure event either, the deadline throws a plain
        /// <see cref="ThalovantTimeoutException"/>.
        /// </summary>
        public Task<ThalovantReply> AskAsync(
            string text,
            TimeSpan? timeout = null,
            string lang = "en-us",
            JsonObject? context = null,
            string? sessionId = null,
            string? requestId = null,
            TimeSpan? replySettle = null,
            TimeSpan? emptyReplyWait = null,
            CancellationToken cancellationToken = default) =>
            AskWithinAsync(text, timeout, lang, context, sessionId, requestId, replySettle, emptyReplyWait, cancellationToken, !timeout.HasValue);

        internal async Task<ThalovantReply> AskWithinAsync(string text, TimeSpan? timeout, string lang,
            JsonObject? context, string? sessionId, string? requestId, TimeSpan? replySettle,
            TimeSpan? emptyReplyWait, CancellationToken cancellationToken, bool implicitBudget,
            CancellationToken closing = default, QuestionBudget? budget = null)
        {
            var prompt = text.Trim();
            if (prompt.Length == 0)
            {
                throw new ThalovantRuntimeException("AskAsync() requires a non-empty text prompt.");
            }
            var effectiveTimeout = RuntimeTimeout(timeout);
            var effectiveEmptyReplyWait = emptyReplyWait ?? _emptyReplyWait;
            var effectiveReplySettle = replySettle ?? _replySettle;
            if (effectiveEmptyReplyWait < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(emptyReplyWait), "Reply waits must be non-negative.");
            if (effectiveReplySettle < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(replySettle), "Reply waits must be non-negative.");
            cancellationToken.ThrowIfCancellationRequested();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var graceSeconds = 0;
            TimeSpan Remaining() { var left = effectiveTimeout + TimeSpan.FromSeconds(Volatile.Read(ref graceSeconds)) - clock.Elapsed; return left > TimeSpan.Zero ? left : TimeSpan.Zero; }
            TimeSpan Bounded(TimeSpan wait, long? since) {
                var elapsed = since.HasValue ? TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - since.Value) / (double)System.Diagnostics.Stopwatch.Frequency) : TimeSpan.Zero;
                var phase = wait > elapsed ? wait - elapsed : TimeSpan.Zero;
                var left = Remaining(); return phase < left ? phase : left;
            }
            // The session's close ends the question as the caller's cancellation
            // does, except that a reply already collected is still returned.
            using var collecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(collecting.Token);
            deadline.CancelAfter(effectiveTimeout);
            var question = budget ?? new QuestionBudget(effectiveTimeout);
            var effectiveRequestId = requestId ?? ThalovantContext.NewRequestId();
            using var correlation = ReserveRuntimeId(effectiveRequestId, query: false);
            var effectiveSessionId = sessionId ?? ThalovantContext.NewSessionId();
            var correlatedContext = ThalovantContext.WithCorrelation(
                ContinueConversation(ContextWithIdentityMetadata(context ?? new JsonObject()), effectiveSessionId),
                effectiveSessionId,
                Identity.SiteId,
                lang,
                effectiveRequestId);
            var state = new AskState(Remaining, effectiveEmptyReplyWait, effectiveReplySettle, UtterancesInFlight);
            if (implicitBudget) state.OnQueued = () => Volatile.Write(ref graceSeconds, 45);
            var handlerId = _bus.AddBusHandler(payload =>
            {
                var busEvent = ThalovantEvent.FromBusPayload(payload);
                if (busEvent is not null)
                {
                    state.Process(busEvent, effectiveRequestId);
                }
            });
            var operationToken = deadline.Token;
            // A link that was up and dropped is waited for, briefly: see QuestionWait.
            var closedAt = Interlocked.Read(ref _closes);
            bool Stopped() => Interlocked.Read(ref _closes) != closedAt;
            var proven = _linkProof.Holds;
            async Task Reach(Exception cause)
            {
                if (!QuestionWait.WorthWaitingFor(cause) || Stopped())
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
                var window = question.OpenWait();
                await window.UntilAsync(cause, Stopped, () => _linkProof.Spent(window),
                    (budget, token) => ConnectAsync(budget, token), operationToken).ConfigureAwait(false);
            }
            // Waits for more of the reply; the session's close ends the wait, not the answer.
            async Task CollectAsync(AsyncGate gate, TimeSpan longest)
            {
                try { await gate.WaitAsync(longest, null, collecting.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            // This task retains the physical send lock until transport cleanup completes.
            // The caller can finish at its deadline without replaying or freeing that write.
            _ = Task.Run(async () => {
                try {
                    operationToken.ThrowIfCancellationRequested();
                    var connectBudget = Remaining();
                    if (connectBudget <= TimeSpan.Zero) throw new ThalovantTimeoutException("Request budget expired before connecting.");
                    try {
                        await ConnectAsync(connectBudget, operationToken).ConfigureAwait(false);
                    } catch (Exception error) when (proven && QuestionWait.WorthWaitingFor(error)) {
                        await Reach(error).ConfigureAwait(false);
                    }
                    while (true) {
                        operationToken.ThrowIfCancellationRequested();
                        if (question.Wait is QuestionWait wait && (wait.Expired || Stopped()))
                        {
                            question.HeldBack = !Stopped();
                            throw new ThalovantConnectionException("The link to the hub did not come back in time to send the question.");
                        }
                        try {
                            state.Admitted = true;
                            question.StandInLine(gated: _bus is HiveMindWssTransport);
                            await _bus.EmitBusAsync(ThalovantEvents.RecognizerLoopUtterance,
                                ThalovantContext.UtterancePayload(prompt, lang), correlatedContext, operationToken).ConfigureAwait(false);
                            break;
                        } catch (Exception error) when (error is ThalovantNotSentException
                            || (error is ThalovantNotSentCanceledException && !operationToken.IsCancellationRequested)) {
                            state.Admitted = false;
                            QuestionBudget.StepOut();
                            // Only a send that wrote nothing is tried again.
                            await Reach(error).ConfigureAwait(false);
                            question.LinkIsBack();
                        }
                    }
                } catch (OperationCanceledException) when (operationToken.IsCancellationRequested) {
                    // The collector owns deadline/caller-cancellation precedence.
                } catch (Exception error) { state.Fail(error); }
            });
            try
            {
                try {
                    // A queued answer belongs to this authenticated connection.
                    // Recheck the clock and link without repeating a command.
                    while (!state.ProgressGate.IsOpen) {
                        var left = Remaining();
                        if (left <= TimeSpan.Zero)
                            throw new ThalovantTimeoutException("Hub did not finish handling the utterance within the request budget.");
                        if (Volatile.Read(ref graceSeconds) > 0 && (!LinkUp || Stopped()))
                            throw new ThalovantConnectionException("Hub disconnected while the question was queued.");
                        var slice = TimeSpan.FromMilliseconds(250);
                        await state.ProgressGate.WaitAsync(left < slice ? left : slice, null, collecting.Token).ConfigureAwait(false);
                    }
                } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                    var captured = state.Snapshot();
                    if (captured.Fragments.Count == 0 && captured.FailureEvent == null && captured.SoftFailureEvent == null && !closing.IsCancellationRequested)
                        throw new ThalovantTimeoutException("Hub did not finish handling the utterance within the request budget.");
                } catch (ThalovantTimeoutException) {
                    var captured = state.Snapshot();
                    if (captured.Fragments.Count == 0 && captured.FailureEvent == null && captured.SoftFailureEvent == null) throw;
                }
                var afterProgress = state.Snapshot();
                if (afterProgress.Fragments.Count == 0 && afterProgress.FailureEvent is null)
                    await CollectAsync(state.ReplyGate, Bounded(effectiveEmptyReplyWait, afterProgress.EmptyStartedAt)).ConfigureAwait(false);
                // Optional settling shares the original budget and hard failure interrupts it.
                var afterEmpty = state.Snapshot();
                if (afterEmpty.FailureEvent is null && afterEmpty.Fragments.Count > 0)
                    await CollectAsync(state.TerminalGate, Bounded(effectiveReplySettle, afterEmpty.FirstSpeechAt)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var final = state.Finish();
                if (final.Error != null) throw final.Error;
                // A soft intent-miss becomes the surfaced failure only if no reply
                // (not even a fallback) arrived; a reply means a fallback recovered.
                var effectiveFailure = final.FailureEvent ?? (final.Fragments.Count == 0 ? final.SoftFailureEvent : null);
                if (effectiveFailure is null && final.Fragments.Count == 0)
                {
                    closing.ThrowIfCancellationRequested();
                    // "Nothing to say" is only the hub's own ovos.utterance.handled.
                    // A hub that never said so is a plain timeout.
                    if (!final.Handled)
                        throw new ThalovantTimeoutException("Hub did not finish handling the utterance within the request budget.");
                    // A silent turn still says what the conversation now is,
                    // and a HubSession keeps this client for the next ask.
                    RememberHandledTurn(final.Events, effectiveSessionId);
                    throw new ThalovantNoReplyException(
                        $"Hub handled the utterance but did not emit a speak reply within {(int)effectiveEmptyReplyWait.TotalMilliseconds}ms.");
                }
                if (effectiveFailure is ThalovantEvent failure && final.Fragments.Count == 0)
                {
                    // Typed: a refusal, a question the hub has nothing for, and
                    // a fault need three different sentences.
                    throw Refusal.ErrorFor(failure);
                }
                RememberHandledTurn(final.Events, effectiveSessionId);
                var replyText = string.Join(" ", final.Fragments);
                return new ThalovantReply(
                    replyText,
                    ThalovantContext.StripSsml(replyText),
                    final.Fragments,
                    handled: effectiveFailure is null,
                    ok: effectiveFailure is null,
                    sessionId: final.ResponseSessionId ?? effectiveSessionId,
                    requestId: effectiveRequestId,
                    events: final.Events,
                    failureEvent: effectiveFailure) { DroppedMedia = final.DroppedMedia };
            }
            finally
            {
                question.LeaveLine();
                deadline.Cancel();
                _bus.RemoveBusHandler(handlerId);
            }
        }

        /// <summary>
        /// The end of the turn is the one place a hub states what the
        /// conversation now is, and it keeps none of it for a named session.
        /// </summary>
        private void RememberHandledTurn(IReadOnlyList<ThalovantEvent> events, string sessionId)
        {
            foreach (var collected in events)
            {
                if (collected.Name == ThalovantEvents.UtteranceHandled)
                {
                    var carried = collected.Context?["session"] as JsonObject;
                    // Both ids in one call: the id the request used, which
                    // a satellite reuses, and the one the hub answered with,
                    // which is what a reply's SessionId hands an ordinary
                    // caller. Filed separately they aged and were evicted
                    // separately, so with the cache full the second could
                    // evict the first and the next AskAsync carried nothing.
                    var answeredWith = collected.SessionId;
                    var keys = new List<string> { sessionId };
                    if (!string.IsNullOrEmpty(answeredWith) && answeredWith != sessionId)
                    {
                        keys.Add(answeredWith!);
                    }
                    RememberConversation(keys, carried);
                }
            }
        }

        // -- Intents ---------------------------------------------------------

        /// <summary>
        /// The skills that answer whatever nothing else matched, read from
        /// <c>ovos.skills.list</c> (the hub's own skills declaring the
        /// <c>fallback</c> capability), in skill id order. Null means the hub could
        /// not say; empty means it said there are none. No priority comes back:
        /// see <see cref="HubFallback.Priority"/>.
        /// </summary>
        public Task<IReadOnlyList<HubFallback>?> ListFallbacksAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            HubIntentQueries.ListFallbacksAsync(this, timeout ?? TimeSpan.FromSeconds(5), cancellationToken);



        /// <summary>
        /// Everything the hub can be asked, per language, grouped by skill.
        /// <para>
        /// Read from the runtime's intent manifest over this session, so no
        /// control-plane credential is involved. Each intent carries the sentences
        /// a person says to reach it, as the skill's locale files wrote them,
        /// <c>{slot}</c> placeholders included. <paramref name="languages"/>
        /// defaults to <c>en-us</c>.
        /// </para>
        /// <para>
        /// Throws <see cref="ThalovantPolicyDeniedException"/> when the hub refuses
        /// the query and <see cref="IntentInventoryOptions.Fallback"/> is off; with
        /// it on (the default), a hub allowed for only the engines' manifests yields
        /// intent names with <see cref="HubIntentInventory.Source"/> set to
        /// <see cref="HubIntentInventory.SourceEngineManifests"/>.
        /// </para>
        /// </summary>
        public Task<HubIntentInventory> IntentsAsync(
            IEnumerable<string>? languages = null,
            IntentInventoryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var chosen = new List<string>();
            if (languages is not null)
            {
                chosen.AddRange(languages);
            }
            if (chosen.Count == 0)
            {
                chosen.Add(DefaultLang);
            }
            return HubIntentQueries.InventoryAsync(this, chosen, options ?? new IntentInventoryOptions(), cancellationToken);
        }

        /// <summary>
        /// The hub's intent manifest for one language, one row per registration.
        /// A hub that answers <c>ovos.intent.list</c> with <c>ok: false</c> has
        /// refused the query, not reported an empty hub: that throws
        /// <see cref="ThalovantRuntimeException"/> carrying the hub's error.
        /// </summary>
        public Task<IReadOnlyList<IntentRegistration>> ListIntentsAsync(
            string? lang = null,
            IntentListOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return HubIntentQueries.ListIntentsAsync(this, lang ?? DefaultLang, options ?? new IntentListOptions(), cancellationToken);
        }

        /// <summary>
        /// The registrations behind one intent in one language, sentences
        /// included. Empty when the hub answers <c>ok: false</c>, which there is
        /// a real answer: it does not know that registration.
        /// </summary>
        public Task<IReadOnlyList<IntentDefinition>> DescribeIntentAsync(
            string skillId,
            string intentName,
            string? lang = null,
            IntentDescribeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return HubIntentQueries.DescribeIntentAsync(
                this, skillId, intentName, lang ?? DefaultLang, options ?? new IntentDescribeOptions(), cancellationToken);
        }

        private JsonObject ContextWithIdentityMetadata(JsonObject context)
        {
            if (Identity.Metadata.Count == 0)
            {
                return context;
            }
            var merged = JsonUtil.CloneObject(Identity.Metadata);
            if (JsonUtil.AsObject(context["metadata"]) is JsonObject existing)
            {
                foreach (var pair in JsonUtil.CloneObject(existing))
                {
                    merged[pair.Key] = pair.Value?.DeepClone();
                }
            }
            var next = JsonUtil.CloneObject(context);
            next["metadata"] = merged;
            return next;
        }
    }

    /// <summary>Accumulates correlated events for one <see cref="ThalovantClient.AskAsync"/> call.</summary>
    internal sealed class AskState
    {
        internal volatile bool Admitted;
        internal Action? OnQueued { get; set; }
        internal sealed class StateSnapshot
        {
            internal IReadOnlyList<string> Fragments { get; }
            internal IReadOnlyList<ThalovantEvent> Events { get; }
            internal ThalovantEvent? FailureEvent { get; }
            internal ThalovantEvent? SoftFailureEvent { get; }
            internal bool Handled { get; }
            internal string? ResponseSessionId { get; }
            internal long? FirstSpeechAt { get; }
            internal long? EmptyStartedAt { get; }
            internal Exception? Error { get; }
            internal int DroppedMedia { get; set; }

            internal StateSnapshot(IReadOnlyList<string> fragments, IReadOnlyList<ThalovantEvent> events, ThalovantEvent? failureEvent, ThalovantEvent? softFailureEvent, bool handled, long? firstSpeechAt, long? emptyStartedAt, string? responseSessionId, Exception? error)
            {
                Fragments = fragments;
                Events = events;
                FailureEvent = failureEvent;
                SoftFailureEvent = softFailureEvent;
                Handled = handled; FirstSpeechAt = firstSpeechAt; EmptyStartedAt = emptyStartedAt; ResponseSessionId = responseSessionId; Error = error;
            }
        }

        private readonly object _lock = new object();
        private readonly List<string> _fragments = new List<string>();
        private readonly List<ThalovantEvent> _events = new List<ThalovantEvent>();
        private readonly ReplyMediaBudget _mediaBudget = new ReplyMediaBudget();
        private ThalovantEvent? _failureEvent;
        // An intent miss is a soft failure: it ends phase 1 but leaves _failureEvent
        // null so the empty-reply wait still runs and a fallback reply can win.
        private ThalovantEvent? _softFailureEvent;
        private bool _handled;
        private long? _firstSpeechAt, _emptyStartedAt;
        private string? _responseSessionId;
        private Exception? _error;
        private bool _stopped;
        private readonly Func<TimeSpan>? _remaining;
        private readonly TimeSpan _emptyReplyWait, _replySettle;

        /// <summary>Asks, queries and recent fire-and-forget utterances, for a denial the hub could not correlate.</summary>
        private readonly Func<(int Asks, int Queries, int Sends)> _utterancesInFlight;

        internal AskState(
            Func<TimeSpan>? remaining = null,
            TimeSpan emptyReplyWait = default,
            TimeSpan replySettle = default,
            Func<(int Asks, int Queries, int Sends)>? utterancesInFlight = null)
        {
            _remaining = remaining;
            _emptyReplyWait = emptyReplyWait;
            _replySettle = replySettle;
            // One ask and nothing else is what a lone collector is: the tests
            // that build one directly mean exactly that.
            _utterancesInFlight = utterancesInFlight ?? (() => (1, 0, 0));
        }

        private bool Expired()
        {
            if (_remaining == null) return false;
            if (_remaining() <= TimeSpan.Zero) return true;
            var started = _firstSpeechAt ?? _emptyStartedAt;
            if (!started.HasValue) return false;
            var elapsed = TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - started.Value) / (double)System.Diagnostics.Stopwatch.Frequency);
            return elapsed >= (_firstSpeechAt.HasValue ? _replySettle : _emptyReplyWait);
        }

        internal void Fail(Exception error)
        {
            lock (_lock) {
                if (_stopped || _failureEvent != null || Expired()) return;
                _error = error; _stopped = true;
                // All phases wake, even when an earlier progress gate is open.
                // Store the exception once instead of faulting unobserved gates.
                ProgressGate.Open(); ReplyGate.Open(); TerminalGate.Open();
            }
        }

        internal StateSnapshot Finish()
        {
            lock (_lock) { _stopped = true; return Snapshot(); }
        }


        /// <summary>Opens when the utterance is handled or the first fragment arrives.</summary>
        internal AsyncGate ProgressGate { get; } = new AsyncGate();

        /// <summary>Opens when the first speak fragment arrives.</summary>
        internal AsyncGate ReplyGate { get; } = new AsyncGate();
        internal AsyncGate TerminalGate { get; } = new AsyncGate();

        internal StateSnapshot Snapshot()
        {
            lock (_lock)
            {
                return new StateSnapshot(_fragments.ToArray(), _events.ToArray(), _failureEvent, _softFailureEvent, _handled, _firstSpeechAt, _emptyStartedAt, _responseSessionId, _error) { DroppedMedia = _mediaBudget.Dropped };
            }
        }

        /// <summary>
        /// Correlation rule (mirrors the Node SDK): only events carrying the
        /// matching request id participate in the reply.
        /// </summary>
        internal void Process(ThalovantEvent busEvent, string requestId)
        {
            if (busEvent.Name == ThalovantEvents.PolicyDenied)
            {
                // The one reply the hub cannot correlate. A denial carries no
                // request id, only the type it refused, and dropping it here
                // turned a refusal the hub made at once into a full timeout.
                var (asks, queries, sends) = _utterancesInFlight();
                if (!Refusal.BelongsToAsk(
                        busEvent.RequestId,
                        requestId,
                        JsonUtil.OptionalString(busEvent.Data["denied_type"]),
                        asks,
                        queries,
                        sends))
                {
                    return;
                }
            }
            else if (busEvent.RequestId != requestId)
            {
                return;
            }
            lock (_lock)
            {
                if (_stopped || _failureEvent != null || Expired()) return;
                if (busEvent.Name == "thalovant.runtime.waiting") {
                    if (Admitted && _events.Count == 0 && busEvent.Context["thalovant_interim"] is JsonValue marker &&
                        marker.TryGetValue<bool>(out var interim) && interim) {
                        OnQueued?.Invoke();
                        OnQueued = null;
                    }
                    return;
                }
                if (!_mediaBudget.Accept(busEvent)) return;
                switch (busEvent.Name)
                {
                    case ThalovantEvents.AudioQueue:
                        _events.Add(busEvent); break;
                    case ThalovantEvents.Speak:
                    case ThalovantEvents.OvosUtteranceSpeak:
                        _events.Add(busEvent);
                        var normalized = NormalizeFragment(busEvent.Text);
                        if (normalized.Length > 0 && (_fragments.Count == 0 || _fragments[_fragments.Count - 1] != normalized))
                        {
                            _firstSpeechAt ??= System.Diagnostics.Stopwatch.GetTimestamp();
                            _fragments.Add(normalized); ReplyGate.Open(); ProgressGate.Open();
                        }
                        break;
                    case ThalovantEvents.UtteranceHandled:
                        _emptyStartedAt ??= System.Diagnostics.Stopwatch.GetTimestamp();
                        _events.Add(busEvent); _handled = true; ProgressGate.Open(); break;
                    case ThalovantEvents.IntentFailure:
                    case ThalovantEvents.IntentUnmatched:
                        _emptyStartedAt ??= System.Diagnostics.Stopwatch.GetTimestamp();
                        _events.Add(busEvent); _softFailureEvent = busEvent; _handled = true; ProgressGate.Open(); break;
                    case ThalovantEvents.PolicyDenied:
                    case ThalovantEvents.QueryTimeout:
                        _events.Add(busEvent); _failureEvent = busEvent; _handled = true;
                        ProgressGate.Open(); ReplyGate.Open(); TerminalGate.Open(); break;
                    default: return;
                }
                if (_responseSessionId == null && !string.IsNullOrWhiteSpace(busEvent.SessionId)) _responseSessionId = busEvent.SessionId;
            }
        }

        private static string NormalizeFragment(string text)
        {
            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", parts);
        }
    }
}
