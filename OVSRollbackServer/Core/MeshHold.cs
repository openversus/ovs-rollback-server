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
        // The game's rate law (its fixed-timestep and correction functions): for a rift r above 1 it adds n/1200 s to
        // every tick on which it simulates a frame, n = |r| up to 10 and 3 x |r| above 10 (truncated). In game time a
        // frame then costs 1/60 + n/1200 s, so the game runs at 20/(20+n) of the match's own rate (SpeedAt), whatever
        // that rate is (a faster match dilates game time; it does not change the ratio): rift 10 is 66.7 %, rift 11 is
        // 37.7 %, rift 20 is 25 %, rift 45 is 12.9 %. No rift stops it, and above 50 it disconnects. Everything the hold
        // decides is in frames, the unit of the game's limits, so it holds at 60, 66 or 72 frames a second alike.

        /// <summary>
        /// Where the hold's ramp starts, so that its first step (a term of 1) is already above it. Up to rift 10 the game is
        /// slowed by a third at most, which does not keep a held game from running on past the silent player; above 10
        /// the factor of 3 applies.
        /// </summary>
        public const float RampBase = 10f;

        /// <summary>The ramp's rise per frame of term: one frame past the threshold is rift 16 (29 %), two is 22 (23 %).</summary>
        public const float RampSlope = 6f;

        /// <summary>
        /// The largest rift the hold ever reports, whatever MeshHoldMaxRift says: above 50 the game disconnects ("Rift
        /// unrecoverable").
        /// </summary>
        public const float RiftCeiling = 49f;

        /// <summary>
        /// The share of real time below which a held game is given up (GiveUp). A game held at the default cap of 45 still
        /// runs at about an eighth of the match's rate, so the line must sit above that; a quarter does, and a game that is only
        /// being paced by a slower player (it moves with that player) stays above it.
        /// </summary>
        public const double GiveUpRealTimeShare = 0.25;

        /// <summary>
        /// The rift to report: <paramref name="reported"/> unless the game is more than <paramref name="holdFrames"/>
        /// past the frontier. Then, with term = gap - holdFrames, the hold is RampBase + RampSlope x term, at most
        /// <paramref name="maxRift"/> and never above RiftCeiling, and the larger of the hold and
        /// <paramref name="reported"/> is reported. A frontier of uint.MaxValue is none.
        /// </summary>
        public static float Apply(float reported, uint clientFrame, uint frontier, int holdFrames, float maxRift)
        {
            float term = Term(clientFrame, frontier, holdFrames);
            if (term < 1f) return reported;
            float hold = MathF.Min(RampBase + RampSlope * term, MathF.Min(maxRift, RiftCeiling));
            return MathF.Max(reported, hold);
        }

        /// <summary>The game's frame minus the frontier; 0 when there is no frontier or the game is not past it.</summary>
        public static uint Gap(uint clientFrame, uint frontier)
            => frontier == uint.MaxValue || clientFrame <= frontier ? 0u : clientFrame - frontier;

        /// <summary>The hold's term, gap - holdFrames; 0 or less when it does not engage.</summary>
        public static float Term(uint clientFrame, uint frontier, int holdFrames)
        {
            uint gap = Gap(clientFrame, frontier);
            return gap == 0 ? 0f : (float)((long)gap - holdFrames);
        }

        /// <summary>
        /// The share of the match's own rate the game runs at when told <paramref name="rift"/>, by its rate law: 20/(20+n). For
        /// comments, tests and log text only; nothing decides on it. A rift of 1 or less (including a negative one, which
        /// makes the game catch up instead) is reported as 1.
        /// </summary>
        public static double SpeedAt(float rift)
        {
            if (!(rift > 1f)) return 1.0;
            int n = rift <= 10f ? (int)rift : (int)(3f * rift);
            return 20.0 / (20.0 + n);
        }

        /// <summary>
        /// Whether a game's ReadyToStartMatch is answered with StartGame: only once the mesh has started, its tick loop
        /// runs and the epoch has passed. Before that the tick's own StartGame loop is the only sender.
        /// </summary>
        public static bool StartGameOnReady(bool started, bool tickRunning, long now, long epoch)
            => started && tickRunning && now >= epoch;

        /// <summary>
        /// Whether a tick sends StartGame to every recipient and no PlayerInput: some non-bot slot holds fewer than the
        /// minimum input frames. In a mesh match that is a start gate only: once it has passed it stays open, because the
        /// history cleanup can prune a dead player's slot (never predicted in mesh mode) below the minimum mid-match.
        /// </summary>
        public static bool SendStartGameOnly(bool isMesh, bool gatePassedBefore, bool everySlotHasMinimum)
        {
            if (isMesh && gatePassedBefore) return false;
            return !everySlotHasMinimum;
        }

        public enum SlotAction { Send, Resend, Predict }

        /// <summary>
        /// The branch a slot takes: Send when its next frame is held; otherwise the one-frame resend of the last acked
        /// frame, except that the local game's own slot is predicted after <paramref name="missTolerance"/> misses, as
        /// in the relay. Another player's slot is never predicted: its owner's node is its only source. Nor is the own
        /// slot while the hold is engaged for its game (<paramref name="held"/>): the game is not sending because it is
        /// being held, and a prediction would run its slot up to the frame clock and publish it.
        /// </summary>
        public static SlotAction For(bool ownSlot, bool hasNextFrame, uint missed, uint missTolerance, bool held)
        {
            if (hasNextFrame) return SlotAction.Send;
            if (!ownSlot || held || missed < missTolerance) return SlotAction.Resend;
            return SlotAction.Predict;
        }

        /// <summary>
        /// Whether a Resend counts as a miss toward the own slot's prediction. Not while the game is held: otherwise the
        /// misses of a long hold would make the first tick after it predict the slot up to the frame clock.
        /// </summary>
        public static bool CountsMiss(bool ownSlot, bool held) => !(ownSlot && held);

        /// <summary>
        /// Whether a node gives up its held game: held without a break for at least <paramref name="abandonSeconds"/>, and
        /// over that stretch the game advanced less than GiveUpRealTimeShare (a quarter) of real time. A game held at the cap
        /// creeps on at about an eighth and is given up; one that keeps pace with a slower player is kept.
        /// </summary>
        public static bool GiveUp(double heldSeconds, int heldFrames, double abandonSeconds, double frameMicros)
        {
            if (heldSeconds <= 0 || heldSeconds < abandonSeconds || frameMicros <= 0) return false;
            double realTimeFrames = heldSeconds * 1_000_000.0 / frameMicros;
            return heldFrames < realTimeFrames * GiveUpRealTimeShare;
        }

        /// <summary>Whether the hold is engaged: its own term, gap - holdFrames, is 1 or more.</summary>
        public static bool Engaged(uint clientFrame, uint frontier, int holdFrames)
            => Term(clientFrame, frontier, holdFrames) >= 1f;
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
        private long _heldSince;                 // Stopwatch ticks; 0: the hold is not engaged
        private uint _heldFromFrame, _heldLastFrame;   // the game's reported frame when the stretch began, and now
        private volatile bool _startGatePassed;  // written by the tick thread only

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

        /// <summary>Records whether the hold is engaged on this tick (tick thread); a tick without it ends the stretch.</summary>
        internal void ObserveHeld(bool engaged, long now, uint clientFrame)
        {
            if (!engaged)
            {
                Interlocked.Exchange(ref _heldSince, 0);
                return;
            }
            if (Volatile.Read(ref _heldSince) == 0)
            {
                // The frame first, so a reader that sees the stretch begun sees its starting frame.
                Volatile.Write(ref _heldFromFrame, clientFrame);
                Volatile.Write(ref _heldLastFrame, clientFrame);
                Interlocked.Exchange(ref _heldSince, now == 0 ? 1 : now);
            }
            else
            {
                Volatile.Write(ref _heldLastFrame, clientFrame);
            }
        }

        /// <summary>How many frames the game's reported frame advanced since the hold became engaged; 0 when it is not engaged.</summary>
        internal int HeldFrames()
        {
            if (Volatile.Read(ref _heldSince) == 0) return 0;
            uint from = Volatile.Read(ref _heldFromFrame), last = Volatile.Read(ref _heldLastFrame);
            return last > from ? (int)Math.Min(last - from, int.MaxValue) : 0;
        }

        /// <summary>Seconds since the hold last became engaged, without a break; 0 when it is not engaged.</summary>
        internal double HeldSeconds(long now)
        {
            long since = Volatile.Read(ref _heldSince);
            return since == 0 ? 0.0 : Math.Max(0, now - since) / (double)Stopwatch.Frequency;
        }

        /// <summary>The start gate has passed for this match (every non-bot slot held the minimum input frames once).</summary>
        public bool StartGatePassed => _startGatePassed;

        /// <summary>
        /// The tick's start gate (tick thread): whether this tick sends StartGame only, given whether every non-bot slot
        /// holds the minimum now. The first tick on which they all do latches the gate open for the rest of the match.
        /// </summary>
        internal bool SendStartGameOnly(bool everySlotHasMinimum)
        {
            if (Core.MeshHold.SendStartGameOnly(true, _startGatePassed, everySlotHasMinimum)) return true;
            _startGatePassed = true;
            return false;
        }

        /// <summary>
        /// The own-slot frames a tick's prediction stored (its TryAdd won), in the order stored; raised through
        /// MeshLocalInputs after the recipient loop and cleared. The tick thread's only.
        /// </summary>
        internal readonly System.Collections.Generic.List<uint> PredictedFrames = new(Core.Constants.ClientLimits.MaxFramesPerSlot);
    }
}
