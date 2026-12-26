using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Thalovant
{
    /// <summary>
    /// Tells when this computer has moved: it slept, or its network changed. A
    /// link does not survive either, but no word of that comes through: it looks
    /// up until the system gives up on it, which can take many minutes. One per <see cref="HubSession.RunAsync"/>.
    /// </summary>
    internal sealed class Moves
    {
        /// <summary>A look that took longer than this by the clock on the wall was a sleep.</summary>
        internal static readonly TimeSpan Slept = TimeSpan.FromSeconds(20);

        private readonly Func<(string? V4, string? V6)> _look;
        private readonly Func<DateTime> _clock;
        private readonly TimeSpan _every;
        private (string? V4, string? V6) _here;

        /// <summary>A move seen by <see cref="WhileAsync"/>, for the next <see cref="MovedAsync"/> to tell.</summary>
        private bool _untold;

        internal Moves()
            : this(OwnAddresses, () => DateTime.UtcNow, TimeSpan.FromSeconds(2))
        {
        }

        /// <param name="look">The addresses this computer goes out from.</param>
        /// <param name="clock">The clock on the wall. A monotonic one can stop during a sleep.</param>
        /// <param name="every">How often to look.</param>
        internal Moves(Func<(string? V4, string? V6)> look, Func<DateTime> clock, TimeSpan every)
        {
            _look = look;
            _clock = clock;
            _every = every;
            _here = look();
        }

        /// <summary>From here on, a move is one away from the network of this moment.</summary>
        internal void Settle()
        {
            _here = _look();
            _untold = false;
        }

        /// <summary>
        /// Keeps looking while <paramref name="work"/> runs. A move meanwhile does
        /// not end it, and is told by the next <see cref="MovedAsync"/>. Each look
        /// is timed, not the work: a dial that takes long is not a sleep.
        /// </summary>
        internal async Task WhileAsync(Func<Task> work)
        {
            using var over = new CancellationTokenSource();
            var moved = MovedAsync(over.Token);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                over.Cancel();
                _untold = await moved.ConfigureAwait(false);
            }
        }

        /// <summary>
        /// True once the computer has moved, false when cancelled first.
        /// </summary>
        /// <remarks>
        /// After a sleep every timer is due at once, so another one can end the
        /// wait and cancel this one: a sleep is told even then. Another network
        /// is told by the next call.
        /// </remarks>
        internal async Task<bool> MovedAsync(CancellationToken cancellationToken)
        {
            if (_untold)
            {
                _untold = false;
                return true;
            }
            while (true)
            {
                var now = _look();
                if (now != _here)
                {
                    _here = now;
                    return true;
                }
                var since = _clock();
                await Monotonic.QuietlyAsync(_every, cancellationToken).ConfigureAwait(false);
                if (_clock() - since > Slept)
                {
                    Settle();
                    return true;
                }
                if (cancellationToken.IsCancellationRequested) return false;
            }
        }

        /// <summary>
        /// The addresses this computer goes out from, null where there is no way
        /// out: another address means another network. Nothing is sent: a UDP
        /// socket only looks up its way out, towards addresses kept for documentation.
        /// </summary>
        internal static (string? V4, string? V6) OwnAddresses() =>
            (OwnAddress(AddressFamily.InterNetwork, "192.0.2.1"), OwnAddress(AddressFamily.InterNetworkV6, "2001:db8::1"));

        internal static string? OwnAddress(AddressFamily family, string far)
        {
            try
            {
                using var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(new IPEndPoint(IPAddress.Parse(far), 9));
                return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
            }
            catch (Exception)
            {
                return null; // No such family, no route, no sockets here: no address.
            }
        }
    }
}
