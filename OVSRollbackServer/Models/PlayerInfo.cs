// PlayerInfo.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace OVS.Rollback.Models
{
    public class PlayerInfo
    {
        public readonly object Lock = new();

        // ── Connection state ──
        public volatile bool Disconnected;
        public IPEndPoint EndPoint { get; set; } = null!;
        public string MatchId { get; set; } = String.Empty;
        public ushort PlayerIndex { get; set; }
        public string PlayerId { get; set; } = String.Empty;
        public string PlayerName { get; set; } = String.Empty;
        public string PlayerCharacter { get; set; } = String.Empty;
        public bool IsSpectator { get; set; } = false;
        /// <summary>The game is on this machine (loopback): the P2P host's own game.</summary>
        public bool IsLocal { get; set; }
        /// <summary>
        /// The ping to report instead of the measured one; -1 for the measured one. The P2P host's game is told
        /// the slowest remote round trip (RiftCalculation.HostPingParity) so its input delay matches theirs.
        /// </summary>
        public short PingOverride { get; set; } = -1;
        /// <summary>
        /// What the engine sent this recipient, when RollbackServer.InputRecordDirectory is set; owned and closed by
        /// MatchState (a reconnect gets a new PlayerInfo and the same record).
        /// </summary>
        internal OVS.Rollback.Core.InputRecord? InputRecord;

        // ── Sequence tracking ──
        public uint LastSeqRecv { get; set; }
        public uint LastSeqSent { get; set; }

        // ── Frame acknowledgement ──
        public List<uint> AckedFrames { get; set; } = [];
        public volatile bool Ready;

        // ── Timing (Stopwatch monotonic timestamps) ──
        public long LastInputTimestamp { get; set; } = Stopwatch.GetTimestamp();
        public long LastPacketTimestamp { get; set; } = Stopwatch.GetTimestamp();
        public long LastAckTimestamp { get; set; }
        public long LastSentTimestamp { get; set; }
        public bool InputSilenceLogged { get; set; }
        /// <summary>
        /// Throttles the Information line logged when the engine predicts this player's inputs (RollbackServer
        /// PredictionLogLimit lines per PredictionLogWindowSeconds, the rest summed into one line). Tick thread only.
        /// </summary>
        internal OVS.Rollback.Core.LogThrottle PredictionLog { get; } = new(
            OVS.Rollback.Core.RollbackServer.PredictionLogLimit,
            OVS.Rollback.Core.RollbackServer.PredictionLogWindowSeconds * Stopwatch.Frequency);

        // ── Ping smoothing ──
        public float SmoothedPing { get; set; }
        public float SmoothRift { get; set; }
        /// <summary>The value last sent as PlayerInput.Rift: SmoothRift after clamping and the algorithm's report step.</summary>
        public float ReportedRift { get; set; }
        /// <summary>ClientMatched hysteresis latch: this client is currently being sent a correction.</summary>
        public bool RiftCorrecting { get; set; }
        /// <summary>Winning team from this client's first MatchResult; -1 until it sends one.</summary>
        public int ReportedWinningTeam { get; set; } = -1;
        public bool PingInitialized { get; set; }
        public bool HasNewPing { get; set; }
        public bool RiftInit { get; set; }
        public short Ping { get; set; }
        /// <summary>Ring of recent raw round trips (ms), for ReportedPing = Peak.</summary>
        public readonly short[] RecentPings = new short[256];
        public int RecentPingCount { get; set; }
        public int RecentPingNext { get; set; }

        // ── Client frame tracking ──
        public uint LastClientFrame { get; set; }
        public bool HasNewFrame { get; set; }
        public float Rift { get; set; }

        // ── Thread-safe maps (replaces ThreadSafeMap) ──
        public ConcurrentDictionary<uint, uint> MissedInputs { get; } = new();
        public ConcurrentDictionary<uint, long> PendingPings { get; } = new();
        /// <summary>The PlayerInputs sent to this player that were acknowledged or lost, over the last seconds (Core/PacketLoss).</summary>
        public Core.PacketLossWindow PacketLoss { get; } = new();
        /// <summary>The packet loss told to this player in PlayerInput (hundredths of a percent); 0 with RiftCalculation.ReportPacketLoss off.</summary>
        public short PacketLossWire { get; set; }

        // ── Desync detection ──
        public int DesyncCount { get; set; }
        public uint FirstDesyncFrame { get; set; }

        // ── Connection stability (Welford online variance) ──
        // Updated each time CalcRiftVariableTick commits a ping/rift sample.
        // Maintains a running mean and sum of squared deviations with no stored
        // history. Variance = M2 / count; lower = more stable connection.
        // Only written while player.Lock is held, so no extra synchronisation.
        public long   PingVarianceSampleCount { get; set; }
        public double PingVarianceMean        { get; set; }
        public double PingVarianceM2          { get; set; }

        public long   RiftVarianceSampleCount { get; set; }
        public double RiftVarianceMean        { get; set; }
        public double RiftVarianceM2          { get; set; }

        // Minimum samples before variance is a reliable tiebreaker; below this
        // the instantaneous fallback score is used instead.
        public const int VarianceMinSamples = 10;

        public double PingVariance => PingVarianceSampleCount >= VarianceMinSamples
            ? PingVarianceM2 / PingVarianceSampleCount
            : double.MaxValue;

        public double RiftVariance => RiftVarianceSampleCount >= VarianceMinSamples
            ? RiftVarianceM2 / RiftVarianceSampleCount
            : double.MaxValue;

        // ── Future: Input rate limiting (not yet implemented) ──
        #pragma warning disable CS0649 // Field is never assigned to
        public int InputsSentThisSecond { get; set; }
        public long LastInputRateLimitReset { get; set; } = Stopwatch.GetTimestamp();
        #pragma warning restore CS0649

        public static float ClampFloat(float value, float maxRange)
            => Math.Clamp(value, -maxRange, maxRange);
    }
}
