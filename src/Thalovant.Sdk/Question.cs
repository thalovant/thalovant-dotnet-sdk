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
    /// One question's time: the timeout it was asked with, counted from the
    /// call, and the one window it may spend getting its link back. A session
    /// hands this to its client, so neither starts again there.
    /// </summary>
    internal sealed class QuestionBudget
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly TimeSpan _whole;
        private volatile bool _heldBack;

        internal QuestionBudget(TimeSpan whole)
        {
            _whole = whole;
        }

        /// <summary>What is left of the timeout. One that was never positive is returned as given, for the client to refuse.</summary>
        internal TimeSpan Left => _whole <= TimeSpan.Zero ? _whole : _whole - _clock.Elapsed;

        /// <summary>Whether the timeout has passed.</summary>
        internal bool Spent => _whole > TimeSpan.Zero && Left <= TimeSpan.Zero;

        /// <summary>The window for getting the link back; null until the link first fails this question.</summary>
        internal QuestionWait? Wait { get; private set; }

        /// <summary>The question's time passed before it was written; that says nothing against the link.</summary>
        internal bool HeldBack { get => _heldBack; set => _heldBack = value; }

        /// <summary>What is left to write the question in: until its window ends, when one is open, else its timeout.</summary>
        internal TimeSpan SendLeft => Wait is QuestionWait wait && wait.Left < Left ? wait.Left : Left;

        private readonly object _line = new object();
        private SendGate? _gate;
        private bool _left;

        /// <summary>
        /// Takes a new place in line for the connection's send lock, for one
        /// attempt at sending. Throws once the caller has stopped waiting.
        /// <paramref name="gated"/> when the bus asks the place before it
        /// writes, as this SDK's own transport does.
        /// </summary>
        internal void StandInLine(bool gated = false)
        {
            var gate = new SendGate(this, gated);
            lock (_line)
            {
                if (_left) throw new OperationCanceledException("The question was given up before it was sent.");
                _gate = gate;
            }
            SendGate.Current.Value = gate;
        }

        /// <summary>That attempt failed: what the connection sends to come back is not this question.</summary>
        internal static void StepOut() => SendGate.Current.Value = null;

        /// <summary>A new link is up after a failed attempt: the question is in no line now.</summary>
        internal void LinkIsBack() { lock (_line) _gate = null; }

        /// <summary>The caller stopped waiting: a question that is not being written never is, and its link is left alone.</summary>
        internal void LeaveLine()
        {
            SendGate? gate;
            lock (_line)
            {
                _left = true;
                gate = _gate;
            }
            if (gate is null) HeldBack = true;
            else gate.Withdraw();
        }

        internal QuestionWait OpenWait() => Wait ??= new QuestionWait(Left);

        /// <summary>Cancels <paramref name="source"/> when the timeout passes.</summary>
        internal void Bound(CancellationTokenSource source)
        {
            if (_whole <= TimeSpan.Zero) return;
            var left = Left;
            if (left <= TimeSpan.Zero) source.Cancel();
            else if (left.TotalMilliseconds < int.MaxValue) source.CancelAfter(left);
        }
    }

    /// <summary>
    /// One question's place in line for the connection's send lock. The time is
    /// asked again when its turn comes, before the message is sealed: a sealed
    /// message that is not sent would leave a hole in the session's nonces.
    /// </summary>
    internal sealed class SendGate
    {
        /// <summary>The gate of the question being sent here. Not an argument, so that a bus of the caller's own keeps its signatures.</summary>
        internal static readonly AsyncLocal<SendGate?> Current = new AsyncLocal<SendGate?>();

        private readonly object _lock = new object();
        private readonly QuestionBudget _question;
        private bool _waiting;
        private bool _begun;
        private bool _withdrawn;

        internal SendGate(QuestionBudget question, bool waiting = false)
        {
            _question = question;
            _waiting = waiting;
        }

        /// <summary>Waits for <paramref name="line"/>, no longer than the question may still be written.</summary>
        internal async Task EnterAsync(SemaphoreSlim line, CancellationToken cancellationToken)
        {
            lock (_lock) _waiting = true;
            var left = _question.SendLeft;
            if (left <= TimeSpan.Zero) throw TooLate();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (left.TotalMilliseconds < int.MaxValue) limit.CancelAfter(left);
            try { await line.WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw TooLate(); }
        }

        /// <summary>The question's turn, with the lock held. Throws when it may not be written any more.</summary>
        internal void Admit()
        {
            lock (_lock)
            {
                if (_withdrawn) throw new OperationCanceledException("The question was withdrawn before it was sent.");
                if (_question.SendLeft > TimeSpan.Zero) { _begun = true; return; }
            }
            throw TooLate();
        }

        internal void Withdraw()
        {
            lock (_lock)
            {
                if (_begun || !_waiting) return;
                _withdrawn = true;
                _question.HeldBack = true;
            }
        }

        private Exception TooLate()
        {
            Withdraw();
            if (_question.Wait is QuestionWait wait && wait.Left < _question.Left)
                return new ThalovantConnectionException("The link to the hub did not come back in time to send the question.");
            return new ThalovantTimeoutException("The question's timeout passed before it could be sent; it was not sent.");
        }
    }

    /// <summary>Whether a link has come up lately enough for a question to wait for the next one.</summary>
    internal sealed class LinkProof
    {
        private readonly object _lock = new object();
        private long? _at;

        internal bool Holds { get { lock (_lock) return _at.HasValue; } }

        internal void CameUp() { lock (_lock) _at = Stopwatch.GetTimestamp(); }

        internal void Clear() { lock (_lock) _at = null; }

        /// <summary>A whole window ended in vain. A link that came up after it opened is newer proof, and stands.</summary>
        internal void Spent(QuestionWait wait) { lock (_lock) if (_at <= wait.OpenedAt) _at = null; }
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
        private volatile bool _ranOut;

        /// <param name="remaining">What is left of the caller's timeout.</param>
        internal QuestionWait(TimeSpan remaining)
        {
            _whole = Window <= remaining;
            _sendBy = _whole ? Window : remaining;
        }

        /// <summary>When it opened, as <see cref="Stopwatch.GetTimestamp"/> counts.</summary>
        internal long OpenedAt { get; } = Stopwatch.GetTimestamp();

        /// <summary>What is left of it.</summary>
        internal TimeSpan Left => _sendBy - _clock.Elapsed;

        /// <summary>Whether it is too late to send the question.</summary>
        internal bool Expired => _clock.Elapsed >= _sendBy;

        /// <summary>Whether a whole window was spent in vain: the link is gone, and the next question does not wait for it.</summary>
        internal bool RanOut => _ranOut;

        /// <summary>Whether this is a link that may come back. A hub that refused the credentials or changed its key will say so again, and so will a refused ws:// address.</summary>
        internal static bool WorthWaitingFor(Exception error) => error switch
        {
            ThalovantHubRefusedException => false,
            ThalovantHubKeyChangedException => false,
            ThalovantCleartextRefusedException => false,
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
        /// <paramref name="onSpent"/>, and with <see cref="RanOut"/> set, when the window was a whole one) or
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
                    if (_whole)
                    {
                        _ranOut = true;
                        onSpent();
                    }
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
