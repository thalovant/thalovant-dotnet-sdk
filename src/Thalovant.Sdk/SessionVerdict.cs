using System;
using System.Threading.Tasks;

namespace Thalovant
{
    /// <summary>How the doubt a finished handshake leaves was settled.</summary>
    internal enum SessionOutcome
    {
        /// <summary>The hub is known to hold the session.</summary>
        Accepted,

        /// <summary>The hub closed it the way it refuses credentials.</summary>
        Refused,

        /// <summary>The link ended some other way before the hub was known to hold it.</summary>
        Dropped,

        /// <summary>This side took the link down while the hub had said nothing.</summary>
        Abandoned,
    }

    /// <summary>
    /// What the hub made of one session, kept for whoever waits on that session.
    /// </summary>
    /// <remarks>
    /// In XXpsk2 this client's static key travels in the last handshake message:
    /// a hub that accepts it says nothing, and one that refuses it closes. So the
    /// handshake being over on this side is not the hub accepting it. A send takes
    /// hold of the verdict of the session it writes on, and a redial or a
    /// disconnect that moves the transport on meanwhile changes neither what the
    /// send is told nor when it is woken. It settles once.
    /// </remarks>
    internal sealed class SessionVerdict
    {
        /// <summary>
        /// The longest a send waits for a verdict: the refusal window, plus ten
        /// seconds for a reader that is starved or a socket slow to hand its close
        /// over. Reaching it is an error, never acceptance.
        /// </summary>
        internal static readonly TimeSpan WaitLimit = TimeSpan.FromMilliseconds(HiveMindWssTransport.RefusalSettleMs + 10_000);

        // Settled under the transport's lock; continuations must not run there.
        private readonly TaskCompletionSource<SessionOutcome> _settled =
            new TaskCompletionSource<SessionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<ThalovantHubRefusedException> _refusal;
        private volatile bool _refused;

        /// <param name="refusal">Builds the error for a refusal of this session: a new one for each caller.</param>
        internal SessionVerdict(Func<ThalovantHubRefusedException> refusal)
        {
            _refusal = refusal;
        }

        /// <summary>Completes, and never faults, once the verdict is known.</summary>
        internal Task<SessionOutcome> Settled => _settled.Task;

        /// <summary>The verdict, or null while there is none.</summary>
        internal SessionOutcome? Outcome => _settled.Task.IsCompleted ? _settled.Task.Result : (SessionOutcome?)null;

        /// <summary>The hub is known to hold the session.</summary>
        internal void Accept() => _settled.TrySetResult(SessionOutcome.Accepted);

        /// <summary>
        /// The link ended. A refusal is kept even when the session counted as held:
        /// after KK a close in the refusal window is still the hub's refusal, for a
        /// send that could not be written because of it.
        /// </summary>
        internal void End(bool refused)
        {
            if (refused) _refused = true;
            _settled.TrySetResult(refused ? SessionOutcome.Refused : SessionOutcome.Dropped);
        }

        /// <summary>This side is taking the link down.</summary>
        internal void Abandon() => _settled.TrySetResult(SessionOutcome.Abandoned);

        /// <summary>The hub's refusal, when it closed this session as one; otherwise null.</summary>
        internal ThalovantHubRefusedException? Refusal() => _refused ? _refusal() : null;
    }

    /// <summary>A transport that can say which session a frame went out on, and what the hub made of it.</summary>
    internal interface ISessionBus
    {
        /// <summary>
        /// Writes <paramref name="message"/> once, on the session that is up now.
        /// The session's verdict comes back at once, before the write is done; it
        /// is null when there is no session, or nothing to wait for.
        /// </summary>
        (SessionVerdict? Session, Task Written) Send(HiveMessage message, System.Threading.CancellationToken cancellationToken);

        /// <summary>The verdict on the session last opened; null while a dial has not finished its handshake.</summary>
        SessionVerdict? Session { get; }

        /// <summary>The link's flags, all read at the same moment.</summary>
        (bool Connected, bool HandshakeComplete, bool Confirmed) LinkState { get; }
    }
}
