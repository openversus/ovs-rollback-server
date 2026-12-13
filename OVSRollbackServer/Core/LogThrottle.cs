// LogThrottle.cs
namespace OVS.Rollback.Core
{
    /// <summary>
    /// The pure rule that keeps a repeated log line from filling a log: within a window of windowTicks (Stopwatch
    /// ticks) that opens at its first event, the first limit events are logged one by one and the rest are only
    /// counted (events and their summed weight). Once a window with counted events has ended, TryTakeSummary hands
    /// its numbers out exactly once; an event that opens the next window never loses them. The caller passes the
    /// time; the class never reads a clock. Not thread safe by design: only a match's tick thread uses it.
    /// </summary>
    internal sealed class LogThrottle
    {
        private readonly int _limit;
        private readonly long _windowTicks;

        private bool _hasWindow;
        private long _windowStart;
        private int _logged;
        private int _suppressedEvents;
        private long _suppressedWeight;

        // Suppressed numbers of windows that have ended and were not taken yet.
        private int _pendingEvents;
        private long _pendingWeight;

        public LogThrottle(int limit, long windowTicks)
        {
            _limit = limit;
            _windowTicks = windowTicks;
        }

        /// <summary>
        /// Records one event of the given weight at now: true when it is to be logged (one of the first limit events
        /// of its window), false when it is only counted for the window's summary.
        /// </summary>
        public bool Record(long now, long weight)
        {
            CloseIfEnded(now);
            if (!_hasWindow)
            {
                _hasWindow = true;
                _windowStart = now;
                _logged = 0;
            }
            if (_logged < _limit)
            {
                _logged++;
                return true;
            }
            _suppressedEvents++;
            _suppressedWeight += weight;
            return false;
        }

        /// <summary>
        /// True exactly once for the counted-but-unlogged events of a window that has ended by now, with their count
        /// and summed weight; false when nothing was suppressed or the window is still open.
        /// </summary>
        public bool TryTakeSummary(long now, out int events, out long weight)
        {
            CloseIfEnded(now);
            return TakePending(out events, out weight);
        }

        /// <summary>
        /// Every counted-but-unlogged event, whether its window has ended or not (the match is torn down and there will
        /// be no later tick to report them). True when there were any.
        /// </summary>
        public bool TryTakeAll(out int events, out long weight)
        {
            _pendingEvents += _suppressedEvents;
            _pendingWeight += _suppressedWeight;
            _suppressedEvents = 0;
            _suppressedWeight = 0;
            return TakePending(out events, out weight);
        }

        private void CloseIfEnded(long now)
        {
            if (!_hasWindow || now - _windowStart < _windowTicks) return;
            _pendingEvents += _suppressedEvents;
            _pendingWeight += _suppressedWeight;
            _suppressedEvents = 0;
            _suppressedWeight = 0;
            _hasWindow = false;
        }

        private bool TakePending(out int events, out long weight)
        {
            events = _pendingEvents;
            weight = _pendingWeight;
            if (events == 0) return false;
            _pendingEvents = 0;
            _pendingWeight = 0;
            return true;
        }
    }
}
