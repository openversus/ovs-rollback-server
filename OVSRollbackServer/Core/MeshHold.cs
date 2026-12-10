// MeshHold.cs
using System;
using System.Diagnostics;
using System.Threading;
using OVS.Rollback.Models;

namespace OVS.Rollback.Core
{
    /// <summary>
    /// The pure rules of the engine's mesh mode: the rift that keeps the
    /// local game from running too far past what the other players have, and which branch a slot of a PlayerInput takes.
    /// </summary>
    internal static class MeshHold
    {
        /// <summary>
        /// The rift to report: <paramref name="reported"/> unless the game is more than <paramref name="holdFrames"/>
        /// past the frontier; then at least gap - holdFrames, at most <paramref name="maxRift"/>. A frontier of
        /// uint.MaxValue is none.
        /// </summary>
        public static float Apply(float reported, uint clientFrame, uint frontier, int holdFrames, float maxRift)
        {
            float hold = HoldRift(clientFrame, frontier, holdFrames);
            if (hold <= 0f) return reported;
            return MathF.Max(reported, MathF.Min(hold, maxRift));
        }

        /// <summary>The game's frame minus the frontier; 0 when there is no frontier or the game is not past it.</summary>
        public static uint Gap(uint clientFrame, uint frontier)
            => frontier == uint.MaxValue || clientFrame <= frontier ? 0u : clientFrame - frontier;

        /// <summary>The hold's own term, gap - holdFrames, uncapped; 0 or less when it does not engage.</summary>
        public static float HoldRift(uint clientFrame, uint frontier, int holdFrames)
        {
            uint gap = Gap(clientFrame, frontier);
            return gap == 0 ? 0f : (float)((long)gap - holdFrames);
        }

        /// <summary>
        /// Whether a game's ReadyToStartMatch is answered with StartGame: only once the mesh has started, its tick loop
        /// runs and the epoch has passed. Before that the tick's own StartGame loop is the only sender.
        /// </summary>
        public static bool StartGameOnReady(bool started, bool tickRunning, long now, long epoch)
            => started && tickRunning && now >= epoch;

        public enum SlotAction { Send, Resend, Predict }

        /// <summary>
        /// The branch a slot takes: Send when its next frame is held; otherwise the one-frame resend of the last acked
        /// frame, except that the local game's own slot is predicted after <paramref name="missTolerance"/> misses, as
        /// in the relay. Another player's slot is never predicted: its owner's node is its only source.
        /// </summary>
        public static SlotAction For(bool ownSlot, bool hasNextFrame, uint missed, uint missTolerance)
        {
            if (hasNextFrame) return SlotAction.Send;
            if (!ownSlot || missed < missTolerance) return SlotAction.Resend;
            return SlotAction.Predict;
        }
    }
}

namespace OVS.Rollback.Models
{
    /// <summary>
    /// A match's mesh mode (RollbackServer.ConfigureMesh): the engine serves one local game and the other slots are fed
    /// from outside. The setters run on the caller's thread, the readers on the match's tick thread and the receive
    /// thread, so every field is volatile or read through Volatile/Interlocked.
    /// </summary>
    public sealed class MeshMatchState
    {
        private volatile Core.RollbackServer.MeshMatchOptions _options;
        private long _epoch = long.MaxValue;     // Stopwatch ticks of frame 0; long.MaxValue: not yet known
        private int _started;
        private int _localConnected;
        private volatile uint _holdFrontier = uint.MaxValue;
        private volatile short _toldPing = -1;
        private uint _largestGap;
        private long _fullStopSince;             // Stopwatch ticks; 0: the hold is not at its cap

        internal MeshMatchState(Core.RollbackServer.MeshMatchOptions options) => _options = options;

        public Core.RollbackServer.MeshMatchOptions Options
        {
            get => _options;
            internal set => _options = value;
        }

        /// <summary>The local game is a spectator: it has no slot of its own and is not held.</summary>
        public bool LocalIsSpectator => _options.LocalIndex >= 8888;

        /// <summary>The match this state hangs on; null while it is pending (ConfigureMesh before the game connects).</summary>
        internal MatchState? Match { get; set; }

        public long Epoch
        {
            get => Volatile.Read(ref _epoch);
            internal set => Interlocked.Exchange(ref _epoch, value);
        }

        /// <summary>StartMesh was called. Written with a full fence, read after LocalConnected is written (and the reverse).</summary>
        public bool Started => Volatile.Read(ref _started) == 1;
        internal void MarkStarted() => Interlocked.Exchange(ref _started, 1);

        /// <summary>The local game has registered on the match.</summary>
        public bool LocalConnected => Volatile.Read(ref _localConnected) == 1;
        internal void MarkLocalConnected() => Interlocked.Exchange(ref _localConnected, 1);

        public uint HoldFrontier
        {
            get => _holdFrontier;
            internal set => _holdFrontier = value;
        }

        public short ToldPing
        {
            get => _toldPing;
            internal set => _toldPing = value;
        }

        /// <summary>Raises the largest gap seen to <paramref name="gap"/> when it is larger (tick thread).</summary>
        internal void ObserveGap(uint gap)
        {
            uint current = Volatile.Read(ref _largestGap);
            while (gap > current)
            {
                uint observed = Interlocked.CompareExchange(ref _largestGap, gap, current);
                if (observed == current) break;
                current = observed;
            }
        }

        /// <summary>The largest gap since the last call, and resets it.</summary>
        internal uint TakeLargestGap() => Interlocked.Exchange(ref _largestGap, 0u);

        /// <summary>Records whether the hold is at its cap now (tick thread).</summary>
        internal void ObserveFullStop(bool atCap, long now)
        {
            if (!atCap)
            {
                Interlocked.Exchange(ref _fullStopSince, 0);
            }
            else if (Volatile.Read(ref _fullStopSince) == 0)
            {
                Interlocked.Exchange(ref _fullStopSince, now == 0 ? 1 : now);
            }
        }

        internal double FullStopSeconds(long now)
        {
            long since = Volatile.Read(ref _fullStopSince);
            return since == 0 ? 0.0 : Math.Max(0, now - since) / (double)Stopwatch.Frequency;
        }

        /// <summary>
        /// The own-slot frames a tick's prediction stored (its TryAdd won), in the order stored; raised through
        /// MeshLocalInputs after the recipient loop and cleared. The tick thread's only.
        /// </summary>
        internal readonly System.Collections.Generic.List<uint> PredictedFrames = new(Core.Constants.ClientLimits.MaxFramesPerSlot);
    }
}
