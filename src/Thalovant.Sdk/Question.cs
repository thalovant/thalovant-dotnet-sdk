using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Thalovant
{
    /// <summary>A send that failed before any of it was written.</summary>
    internal sealed class ThalovantNotSentException : ThalovantConnectionException
    {
        internal ThalovantNotSentException(string message) : base(message)
        {
        }
    }

    /// <summary>A send given up, because its connection was replaced, before any of it was written.</summary>
    internal sealed class ThalovantNotSentCanceledException : OperationCanceledException
    {
        internal ThalovantNotSentCanceledException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// One question's window for getting its link back. A question asked while
    /// the link is down for a moment (a hub restart, a network roam) waits for
    /// the link and is sent then. It is sent at most once: only a send that
    /// failed before its first byte is tried again, because the hub runs every
    /// copy it receives -- a light switched twice, two timers.
    /// </summary>
    internal sealed class QuestionWait
    {
        /// <summary>How long a question waits for its link, from the first failure. The caller's own timeout shortens it.</summary>
        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(6);

        // How long before the window ends the last attempt is made, so a link
        // back late in the window is still used.
        private static readonly TimeSpan LastLook = TimeSpan.FromMilliseconds(250);

        // The waits between two attempts, in milliseconds; the last one repeats.
        private static readonly int[] PausesMs = { 250, 500, 1000, 1500, 2000 };

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly TimeSpan _sendBy;
        // The window was not shortened by the caller's timeout, so running out
        // of it says the link is really gone.
        private readonly bool _whole;
        private int _step;

        /// <param name="remaining">What is left of the caller's timeout.</param>
        internal QuestionWait(TimeSpan remaining)
        {
            _whole = Window <= remaining;
            _sendBy = _whole ? Window : remaining;
        }

        /// <summary>Whether it is too late to send the question.</summary>
        internal bool Expired => _clock.Elapsed >= _sendBy;

        /// <summary>Whether this is a link that may come back. A hub that refused the credentials or changed its key will say so again.</summary>
        internal static bool WorthWaitingFor(Exception error) => error switch
        {
            ThalovantHubRefusedException => false,
            ThalovantHubKeyChangedException => false,
            ThalovantNoReplyException => false,
            ThalovantConnectionException => true,
            ThalovantNotSentCanceledException => true,
            ThalovantTimeoutException => true,
            System.IO.IOException => true,
            System.Net.WebSockets.WebSocketException => true,
            _ => false,
        };

        /// <summary>
        /// Calls <paramref name="attempt"/>, pausing before each call, until one
        /// succeeds. Throws the last failure once the window is spent (after
        /// <paramref name="onSpent"/>, when the window was a whole one) or
        /// <paramref name="stopped"/> says so, and at once a failure that waiting
        /// cannot help.
        /// </summary>
        internal async Task UntilAsync(Exception cause, Func<bool> stopped, Action onSpent,
            Func<TimeSpan, CancellationToken, Task> attempt, CancellationToken cancellationToken)
        {
            var last = cause;
            void Rethrow() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(last).Throw();
            while (true)
            {
                var now = _clock.Elapsed;
                var latest = _sendBy - now - LastLook;
                if (latest <= TimeSpan.FromMilliseconds(10))
                {
                    if (_whole) onSpent();
                    Rethrow();
                }
                var pause = TimeSpan.FromMilliseconds(PausesMs[Math.Min(_step, PausesMs.Length - 1)]);
                var resume = now + (pause < latest ? pause : latest);
                _step++;
                while (true)
                {
                    if (stopped()) Rethrow();
                    var left = resume - _clock.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    await Task.Delay(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
                }
                var budget = _sendBy - _clock.Elapsed;
                if (budget < TimeSpan.FromMilliseconds(1)) continue;
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bounded.CancelAfter(budget);
                try
                {
                    await attempt(budget, bounded.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && bounded.IsCancellationRequested)
                {
                    // The window ended during the attempt.
                }
                catch (Exception error) when (WorthWaitingFor(error))
                {
                    if (!Expired) last = error;
                }
            }
        }
    }
}
