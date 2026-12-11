// MeshClock.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// Clock offset and round trip to each mesh peer, from timed exchanges (t1 my send, t2 peer receive, t3 peer send,
    /// t4 my receive; microseconds, each on its own node's clock). It serves two readers that want different things.
    /// The start epoch wants the offset least spoiled by queuing, so the offset comes from the lowest-round-trip
    /// sample of the last 16 (a delayed leg skews the offset by half the delay). The told ping wants the round trip as
    /// the player feels it, following the existing PingParitySource dials, so it reads a separate, time-stamped series
    /// (median over a window) or a PingAlpha-weighted running average.
    /// </summary>
    public sealed class MeshClock(float pingAlpha)
    {
        private const int OffsetSamples = 16;
        private const int RttSamples = 64;

        private sealed class PeerClock
        {
            public readonly Queue<(long Offset, long Rtt)> Recent = new(OffsetSamples);
            public readonly Queue<(long At, long Rtt)> Series = new(RttSamples);
            public double AverageRtt;
        }

        private readonly Dictionary<ushort, PeerClock> _peers = [];

        /// <summary>Records one exchange; t4 is also when the sample was taken (for the median window).</summary>
        public void Sample(ushort peer, long t1, long t2, long t3, long t4)
        {
            long offset = ((t2 - t1) + (t3 - t4)) / 2;
            long rtt = Math.Max(0, (t4 - t1) - (t3 - t2));

            if (!_peers.TryGetValue(peer, out var p))
            {
                p = new PeerClock { AverageRtt = rtt };
                _peers[peer] = p;
            }
            else
            {
                p.AverageRtt += pingAlpha * (rtt - p.AverageRtt);
            }

            if (p.Recent.Count == OffsetSamples) p.Recent.Dequeue();
            p.Recent.Enqueue((offset, rtt));
            if (p.Series.Count == RttSamples) p.Series.Dequeue();
            p.Series.Enqueue((t4, rtt));
        }

        /// <summary>The peer's clock minus mine, from the lowest-round-trip sample of the last 16 (the newest on a tie).</summary>
        public bool TryOffset(ushort peer, out long offsetMicros)
        {
            offsetMicros = 0;
            if (!_peers.TryGetValue(peer, out var p) || p.Recent.Count == 0) return false;
            long best = long.MaxValue;
            foreach (var (offset, rtt) in p.Recent)
            {
                if (rtt > best) continue;
                best = rtt;
                offsetMicros = offset;
            }
            return true;
        }

        /// <summary>
        /// The lowest round trip of the last 16 samples (the one the offset comes from), in microseconds: an estimate that
        /// errs small, for a reader that must not overshoot.
        /// </summary>
        public bool TryLowRttMicros(ushort peer, out long rttMicros)
        {
            rttMicros = 0;
            if (!_peers.TryGetValue(peer, out var p) || p.Recent.Count == 0) return false;
            rttMicros = long.MaxValue;
            foreach (var (_, rtt) in p.Recent) rttMicros = Math.Min(rttMicros, rtt);
            return true;
        }

        /// <summary>
        /// The round trip to report for the told ping, in ms: the (lower) median of the samples taken in the last
        /// windowMicros (the newest one when the window holds none), or the pingAlpha-weighted running average when
        /// not median.
        /// </summary>
        public bool TryParityRttMs(ushort peer, long nowMicros, bool median, long windowMicros, out int rttMs)
        {
            rttMs = 0;
            if (!_peers.TryGetValue(peer, out var p) || p.Series.Count == 0) return false;

            double micros;
            if (median)
            {
                var inWindow = new List<long>(p.Series.Count);
                long newest = 0;
                foreach (var (at, rtt) in p.Series)
                {
                    newest = rtt;
                    if (at >= nowMicros - windowMicros) inWindow.Add(rtt);
                }
                if (inWindow.Count == 0)
                {
                    micros = newest;
                }
                else
                {
                    inWindow.Sort();
                    micros = inWindow[(inWindow.Count - 1) / 2];
                }
            }
            else
            {
                micros = p.AverageRtt;
            }
            rttMs = (int)Math.Round(micros / 1000.0, MidpointRounding.AwayFromZero);
            return true;
        }
    }
}
