// MeshSession.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// What a mesh session is built with. Player indexes are the game's slots (a bot occupies a slot no player has);
    /// spectators have indexes from <see cref="P2PProtocol.FirstSpectatorIndex"/>. Times are microseconds.
    /// </summary>
    public sealed record MeshOptions(
        ushort MyIndex, ushort Coordinator, IReadOnlyList<ushort> Players, IReadOnlyList<ushort> Spectators,
        int TeamSlots, ulong MatchHash, bool CarryUnpunched,
        long NegotiationMicros, long PunchDeadlineMicros, long VanishMicros,
        bool ParityMedian, long ParityWindowMicros, float PingAlpha,   // RiftCalculation.PingParitySource, PingParityMedianWindowMs, PingAlpha
        Func<int, int, int, short> ToldPing,     // (slowest ms, sum ms, pair count) -> the told value; the node passes PingParity.Told
        Func<uint, uint, uint> Predict,          // (last word, frames since) -> word; the node passes InputPredictor.Predict with the grace setting
        long FrameMicros);                       // the match's frame time (0 or less: no ack compensation and no clock moves)

    public enum MeshMode
    {
        /// <summary>No verdict yet.</summary>
        Deciding,
        /// <summary>Every node runs its own engine and exchanges inputs with every other.</summary>
        Mesh,
        /// <summary>The coordinator found an older node: host + forwarders, as today.</summary>
        Host,
        /// <summary>No P2P for this match: the coordinator's verdict (its node also sends the existing fallback), or its beacon saying so.</summary>
        Relay,
        /// <summary>Not the coordinator: the coordinator speaks no mesh, so it is an older host; forward to it as today.</summary>
        OlderHost
    }

    /// <summary>
    /// The whole mesh protocol of one node for one match, driven by time and datagrams
    /// passed in, like <see cref="PeerPath"/>: no socket, no clock, no thread. The node routes every mesh datagram that
    /// arrives on a peer's live path to <see cref="OnDatagram"/>, calls <see cref="Tick"/> often (every millisecond or
    /// so), sends what <see cref="TryDequeueOutgoing"/> gives, and hands its engine what <see cref="TryDequeueAccepted"/>
    /// gives. Single-threaded.
    ///
    /// The coordinator (the config's host) decides the mode, the start epoch, the told ping and the final frames,
    /// and publishes them in a beacon that every node forwards and repeats. Inputs travel on every open path: each
    /// MeshInputs carries the sender's acks and, per slot, up to 30 frames the receiver lacks by its last ack, so resends,
    /// healing through a third node and carrying an unpunched pair need no separate mechanism.
    /// </summary>
    public sealed class MeshSession
    {
        private const long StatusBeforeStartMicros = 250_000;
        /// <summary>After the start each send carries a new record of mine (a fresh seq, the current lag): a record newer than the one held is how the coordinator knows a node is still there.</summary>
        private const long StatusAfterStartMicros = 250_000;
        /// <summary>While any slot is frozen here, the status table (which carries the frozen report) goes out this often.</summary>
        private const long StatusFrozenMicros = 100_000;
        private const long TimeRequestMicros = 250_000;
        private const long BeaconBeforeStartMicros = 250_000;
        private const long BeaconAfterStartMicros = 1_000_000;
        private const long BeaconFreezeMicros = 100_000;
        private const long HeartbeatMicros = 16_000;
        private const long StartLeadMicros = 100_000;
        /// <summary>The epoch moves at most 500 us per second after the start: 1 us per 2,000 us.</summary>
        private const long SlewMicrosPerMicro = 2_000;
        private const int MaxFramesPerDatagram = 200;
        private const int MaxFramesPerRun = 30;
        private const uint FixedLeadFrames = 30;
        private const int LeaveSends = 5;
        private const long LeaveIntervalMicros = 200_000;
        private const int MaxStatusRecords = 16;
        private const int MaxStatusPaths = 16;
        private const int MaxSlots = 8;

        /// <summary>
        /// The clock follows the slowest sustainable pace: when every live player's game is more than this many frames
        /// behind the frame clock, the coordinator moves the clock back by the smallest lag (less one). Up to about 10
        /// frames the rift's ordinary range brings a game back gently; beyond that it would be sped up hard for seconds,
        /// and moving the clock is kinder.
        /// </summary>
        private const int RebaseAboveFrames = 12;
        private const long LagCheckMicros = 250_000;
        /// <summary>
        /// No move this soon after the last one. A lag report can predate its node's hearing of the last move by a beacon
        /// trip plus a status interval plus a trip back, and the seq check cannot tell; a second of patience costs
        /// nothing, a second move on a stale report overshoots the clock.
        /// </summary>
        private const long RebaseGuardMicros = 1_000_000;
        /// <summary>A player whose newest record is older than this neither blocks nor triggers a move.</summary>
        private const long LiveRecordMicros = 1_000_000;

        private sealed class Peer(ushort index, int teamSlots)
        {
            public readonly ushort Index = index;
            public readonly bool IsPlayer = index < P2PProtocol.FirstSpectatorIndex;
            public byte PathState;
            public long OpenedAt;
            /// <summary>The peer's highest contiguous frame per slot, as it last reported (0: nothing).</summary>
            public readonly uint[] Acks = new uint[teamSlots];
            public byte FrozenMask;
            public bool OffsetValid;
            /// <summary>The coordinator's clock minus the peer's, as the peer last reported.</summary>
            public long OffsetToCoordinator;
            /// <summary>When the last datagram of any kind came from it on its direct path (long.MinValue: never).</summary>
            public long LastHeard = long.MinValue;
            public bool Open => PathState == MeshPathStates.Open;
        }

        private readonly MeshOptions _o;
        private readonly long _created;
        private readonly bool _isCoordinator;
        private readonly int _mySlot;   // -1 on a spectator's session
        private readonly HashSet<ushort> _players;
        private readonly bool[] _playerSlot;
        private readonly Dictionary<ushort, Peer> _peerByIndex = [];
        private readonly List<Peer> _peers = [];   // ascending index: a fixed order for every send
        private readonly MeshInputLog _log;
        private readonly MeshClock _clock;
        private readonly Queue<(ushort To, byte[] Datagram)> _outgoing = new();
        private readonly Queue<(int Slot, uint Start, uint[] Words)> _accepted = new();
        /// <summary>The highest frame of each slot put in the accepted queue.</summary>
        private readonly uint[] _fed;

        // Status: my record and the newest of every other node's (higher seq wins).
        private readonly Dictionary<ushort, MeshNodeStatus> _table = [];
        private MeshNodeStatus _myRecord;
        private bool _gameConnected, _gameReady;
        private sbyte _winningTeam = -1;
        private bool _recordDirty = true;

        // The beacon held (the coordinator's own, or the newest received).
        private MeshBeaconMessage? _beacon;
        private byte[]? _beaconDatagram;
        private bool _beaconStarted;
        private long _beaconEpoch;   // coordinator clock

        // Coordinator decisions not in Mode: the freeze round and the fixes (FreezeSlot, FixSlot).
        private byte _freezeMask;
        private readonly SortedDictionary<byte, uint> _finals = [];
        /// <summary>Per slot: when the slot's freeze began (coordinator).</summary>
        private readonly long[] _freezeBegan;
        /// <summary>Per slot: when a new frame of it last became contiguous here, from anyone (long.MinValue: never).</summary>
        private readonly long[] _lastNewFrame;
        private long _startedAt;
        /// <summary>The newest time passed in (for FreezeSlot called without one).</summary>
        private long _lastNow;
        /// <summary>Per slot: since when every counted node has reported but I still lack frames up to the highest report.</summary>
        private readonly long[] _waitingForFrames;
        /// <summary>Coordinator: leaves not yet honored, by slot: the frame named, fixed once I hold every frame up to it.</summary>
        private readonly SortedDictionary<int, uint> _pendingLeaves = [];

        private long _slewFrom;
        private long _nextStatus, _nextTime, _nextBeacon, _nextHeartbeat;

        // Lag: my game's, as the node reports it; per node, when a newer record of it last arrived (by any route); and on
        // the coordinator the time of the last move and each player's record seq at that moment.
        private int _localLag;
        private readonly Dictionary<ushort, long> _recordArrived = [];
        private long _lastRebaseAt = long.MinValue;
        private readonly uint[] _seqAtRebase;
        private long _nextLagCheck;

        // Leaving.
        private bool _left;
        private uint _leftFrame;
        private int _leaveSendsLeft;
        private long _nextLeave;
        private readonly HashSet<(ushort, uint)> _leavesSeen = [];

        public MeshSession(MeshOptions options, long nowMicros)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.TeamSlots is < 1 or > MaxSlots)
                throw new ArgumentOutOfRangeException(nameof(options), $"TeamSlots {options.TeamSlots}: 1 to {MaxSlots}");
            _players = [];
            _playerSlot = new bool[options.TeamSlots];
            foreach (var p in options.Players)
            {
                if (p >= options.TeamSlots) throw new ArgumentException($"player index {p} is not a slot below {options.TeamSlots}", nameof(options));
                if (!_players.Add(p)) throw new ArgumentException($"player index {p} is listed twice", nameof(options));
                _playerSlot[p] = true;
            }
            foreach (var s in options.Spectators)
                if (s < P2PProtocol.FirstSpectatorIndex) throw new ArgumentException($"spectator index {s} is below {P2PProtocol.FirstSpectatorIndex}", nameof(options));
            if (!_players.Contains(options.Coordinator)) throw new ArgumentException("the coordinator is not a player", nameof(options));

            IsSpectator = options.MyIndex >= P2PProtocol.FirstSpectatorIndex;
            if (!IsSpectator && !_players.Contains(options.MyIndex))
                throw new ArgumentException($"my index {options.MyIndex} is neither a player nor a spectator", nameof(options));

            _o = options;
            _created = nowMicros;
            _isCoordinator = options.MyIndex == options.Coordinator;
            _mySlot = IsSpectator ? -1 : options.MyIndex;
            _log = new MeshInputLog(options.TeamSlots);
            _clock = new MeshClock(options.PingAlpha);
            _fed = new uint[options.TeamSlots];
            _freezeBegan = new long[options.TeamSlots];
            _lastNewFrame = new long[options.TeamSlots];
            Array.Fill(_lastNewFrame, long.MinValue);
            _waitingForFrames = new long[options.TeamSlots];
            Array.Fill(_waitingForFrames, long.MinValue);
            _seqAtRebase = new uint[options.TeamSlots];
            _lastNow = nowMicros;

            foreach (var index in options.Players.Concat(options.Spectators).Distinct().Where(i => i != options.MyIndex).OrderBy(i => i))
            {
                var peer = new Peer(index, options.TeamSlots);
                _peerByIndex[index] = peer;
                _peers.Add(peer);
            }

            _myRecord = new MeshNodeStatus(options.MyIndex, 0, 0, -1, []);
            _table[options.MyIndex] = _myRecord;
            _nextStatus = _nextTime = _nextBeacon = _nextHeartbeat = nowMicros;
        }

        internal bool IsSpectator { get; }

        /// <summary>OlderHost only on the others. Once it leaves Deciding it never changes.</summary>
        public MeshMode Mode { get; private set; } = MeshMode.Deciding;
        public string ModeReason { get; private set; } = "Deciding.";
        public bool Started { get; private set; }

        /// <summary>
        /// Frame 0 on this node's clock; after Started it moves at most 500 us per second, except in one step by exactly
        /// the amount the coordinator moves the beacon's epoch (RebaseEpoch).
        /// </summary>
        public long EpochLocalMicros { get; private set; }

        /// <summary>The sum of every step the epoch has taken after the start (RebaseEpoch here, or a re-based beacon applied): never the slew.</summary>
        public long EpochSteppedMicros { get; private set; }

        /// <summary>The one ping every game is told; -1: none yet.</summary>
        public short ToldPing { get; private set; } = -1;

        /// <summary>
        /// The frame this node's game must not run far past (uint.MaxValue: nothing to hold on): the lowest of the
        /// contiguous frontier of every other player slot that is not fixed, and the ack of my slot from every player
        /// peer I have an open direct path to (a carried peer's ack never reaches me) whose slot is not fixed, advanced
        /// by the frames one trip takes (CompensatedAck). Before the start, and on a spectator's session, uint.MaxValue.
        /// </summary>
        public uint HoldFrontier
        {
            get
            {
                if (!Started || IsSpectator) return uint.MaxValue;
                uint hold = uint.MaxValue;
                foreach (var p in _o.Players)
                {
                    if (p == _mySlot || _log.IsFixed(p)) continue;
                    hold = Math.Min(hold, _log.Frontier(p));
                    var peer = _peerByIndex[p];
                    if (peer.Open) hold = Math.Min(hold, CompensatedAck(peer));
                }
                return hold;
            }
        }

        internal uint CompensatedAck(ushort peer) => CompensatedAck(_peerByIndex[peer]);

        /// <summary>
        /// What the peer holds of my slot now, as best I can tell: an ack arrives one trip after it was sent, and the
        /// peer has had a trip's worth of my frames since. So the ack plus half the lowest recent round trip to the peer,
        /// in whole frames (rounded down, so it errs small), and never past my own slot's frontier. No round-trip sample
        /// yet: the ack itself.
        /// </summary>
        private uint CompensatedAck(Peer peer)
        {
            uint ack = peer.Acks[_mySlot];
            if (_o.FrameMicros <= 0 || !_clock.TryLowRttMicros(peer.Index, out var rtt)) return ack;
            long ahead = rtt / 2 / _o.FrameMicros;
            long mine = Math.Max(ack, _log.Frontier(_mySlot));
            return (uint)Math.Min((long)ack + ahead, mine);
        }

        public bool AllPlayersFixed
        {
            get
            {
                foreach (var p in _o.Players)
                    if (!_log.IsFixed(p)) return false;
                return true;
            }
        }

        /// <summary>
        /// This node's game has been told something the match will not have, so the node stops answering its game: my
        /// own slot was fixed below what my game has been told (I did not ask to leave), or any slot was fixed below a
        /// frame I had already handed my engine (a node, player or spectator, that was ahead at a vanish and did not
        /// count in the round). A slot fixed at exactly my frontier (I left, or the coordinator fixed itself) is not out.
        /// </summary>
        public bool OutOfMatch { get; private set; }

        /// <summary>
        /// A bit per slot being frozen right now: on the coordinator the slots whose freeze round is running, on the
        /// others the freeze mask of the beacon they hold. 0 when none. A slot's bit clears once it is fixed.
        /// </summary>
        public byte FreezeMask => _isCoordinator ? _freezeMask : _beacon?.FreezeMask ?? 0;

        /// <summary>
        /// True once the slot is fixed (from a beacon, or by the coordinator itself), with the last real frame it was
        /// fixed at; false (and 0) for a slot not fixed or out of range.
        /// </summary>
        public bool TryGetFixed(int slot, out uint lastFrame)
        {
            if (slot < 0 || slot >= _o.TeamSlots || !_log.IsFixed(slot))
            {
                lastFrame = 0;
                return false;
            }
            lastFrame = _log.FixedAt(slot);
            return true;
        }

        // ── For tests ──

        internal MeshInputLog Log => _log;
        internal int Conflicts => _log.Conflicts;
        internal uint PeerAck(ushort peer, int slot) => _peerByIndex[peer].Acks[slot];
        internal byte PeerFrozenMask(ushort peer) => _peerByIndex[peer].FrozenMask;

        /// <summary>The frozen report of a node as this session holds it (its own record, however it arrived).</summary>
        internal bool ReportsFrozen(ushort node, int slot, out uint frontier)
        {
            frontier = 0;
            return _table.TryGetValue(node, out var record) && record.TryGetFrozenFrontier(slot, out frontier);
        }

        internal bool LeavePending(int slot) => _pendingLeaves.ContainsKey(slot);
        internal byte[]? BeaconDatagram => _beaconDatagram;

        /// <summary>
        /// Coordinator only: starts the slot's freeze round. Its bit goes in the beacon's freeze mask (published on the
        /// next Tick), and this node stops taking frames of it past what it holds at once. A fixed slot, or one already
        /// being frozen, is left as it is. The vanish detection and the round itself call this.
        /// </summary>
        internal void FreezeSlot(int slot) => FreezeSlot(slot, _lastNow);

        private void FreezeSlot(int slot, long nowMicros)
        {
            if (!_isCoordinator) throw new InvalidOperationException("only the coordinator freezes a slot");
            byte bit = (byte)(1 << slot);
            if (_log.IsFixed(slot) || (_freezeMask & bit) != 0) return;
            _freezeMask |= bit;
            _freezeBegan[slot] = nowMicros;
            _log.Freeze(slot);
        }

        /// <summary>
        /// Coordinator only: fixes the slot's last real frame in the beacon's Final list (published on the next Tick)
        /// and ends its freeze round (its freeze bit is cleared). A fix never moves.
        /// </summary>
        internal void FixSlot(int slot, uint lastFrame)
        {
            if (!_isCoordinator) throw new InvalidOperationException("only the coordinator fixes a slot");
            if (_finals.ContainsKey((byte)slot)) return;
            _finals[(byte)slot] = lastFrame;
            _freezeMask &= (byte)~(1 << slot);
            ApplyFix(slot, lastFrame);
        }

        /// <summary>
        /// Coordinator only: a leave is a request to fix the slot at the frame its node named. It is ignored when the
        /// slot is already fixed or being frozen (the freeze round decides then); otherwise it waits until I hold every
        /// frame up to it (the leaver keeps resending them), see <see cref="SettleLeaves"/>.
        /// </summary>
        private void RequestLeaveFix(int slot, uint lastFrame)
        {
            if (_log.IsFixed(slot) || (_freezeMask & (1 << slot)) != 0) return;
            _pendingLeaves.TryAdd(slot, lastFrame);
            SettleLeaves();
        }

        /// <summary>
        /// Fixes each pending leave whose frames up to its frame I hold. A leave for a slot fixed or frozen meanwhile is
        /// dropped (a leaver that went silent first is settled by the vanish rule, below its frame), and so is one naming
        /// a frame below what I already hold, which no fix can honor without contradicting a frame handed on.
        /// </summary>
        private void SettleLeaves()
        {
            if (_pendingLeaves.Count == 0) return;
            foreach (var (slot, lastFrame) in _pendingLeaves.ToList())
            {
                if (_log.IsFixed(slot) || (_freezeMask & (1 << slot)) != 0 || _log.Frontier(slot) > lastFrame)
                    _pendingLeaves.Remove(slot);
                else if (_log.Frontier(slot) == lastFrame)
                {
                    _pendingLeaves.Remove(slot);
                    FixSlot(slot, lastFrame);
                }
            }
        }

        // ── Inputs from the node ──

        public void PathChanged(ushort peer, byte pathState, long nowMicros)
        {
            if (!_peerByIndex.TryGetValue(peer, out var p)) return;
            bool opened = pathState == MeshPathStates.Open && !p.Open;
            if (opened) p.OpenedAt = nowMicros;
            p.PathState = pathState;
            UpdateMyRecord(nowMicros);
            if (!opened) return;

            // Greet a new path at once rather than on the next timer: status, the held beacon, a time request.
            Send(peer, BuildStatus());
            if (_beaconDatagram != null) Send(peer, _beaconDatagram);
            Send(peer, BuildTimeRequest(nowMicros));
        }

        public void LocalGame(bool connected, bool ready, int winningTeam)
        {
            _gameConnected = connected;
            _gameReady = ready;
            _winningTeam = (sbyte)Math.Clamp(winningTeam, sbyte.MinValue, sbyte.MaxValue);
            _recordDirty = true;
        }

        /// <summary>
        /// How many frames my game is behind the mesh frame clock (0 when level or ahead). Reported in my status record
        /// after the start; a spectator, and any node before the start, reports 0 whatever is passed.
        /// </summary>
        public void LocalLag(int frames) => _localLag = Math.Clamp(frames, 0, ushort.MaxValue);

        /// <summary>Own slot, frames from 1; what is new goes out at once. Ignored after LocalLeft and on a spectator.</summary>
        public void LocalInputs(uint start, ReadOnlySpan<uint> words, long nowMicros)
        {
            if (IsSpectator || _left) return;
            if (!_log.Offer(_mySlot, start, words, out _, out _)) return;
            if (Mode != MeshMode.Mesh) return;
            foreach (var peer in _peers)
                if (peer.Open) Send(peer.Index, BuildInputs(peer));
        }

        /// <summary>
        /// My game has left: my slot is pinned at its frontier (later LocalInputs are ignored), my status says GameLeft,
        /// and MeshLeave goes to every open path five times 200 ms apart. The session lives on (it still carries,
        /// acks and forwards).
        /// </summary>
        public void LocalLeft(long nowMicros)
        {
            if (IsSpectator || _left) return;
            _left = true;
            _leftFrame = _log.Frontier(_mySlot);
            _leavesSeen.Add((_o.MyIndex, _leftFrame));
            _leaveSendsLeft = LeaveSends;
            _nextLeave = nowMicros;
            _recordDirty = true;
            SendLeaveIfDue(nowMicros);
            // A coordinator fixes its own slot in its beacons (it holds every frame of it).
            if (_isCoordinator) RequestLeaveFix(_mySlot, _leftFrame);
        }

        public void OnDatagram(ushort fromPeer, ReadOnlySpan<byte> datagram, long nowMicros)
        {
            _lastNow = nowMicros;
            if (!P2PProtocol.IsP2P(datagram)) return;
            if (!_peerByIndex.TryGetValue(fromPeer, out var peer) || !peer.Open) return;
            peer.LastHeard = nowMicros;   // silence is what a vanish is detected by
            switch (P2PProtocol.KindOf(datagram))
            {
                case P2PMessageKind.MeshStatus:
                    OnStatus(P2PProtocol.DecodeMeshStatus(datagram), nowMicros);
                    break;
                case P2PMessageKind.MeshBeacon:
                    OnBeacon(peer, P2PProtocol.DecodeMeshBeacon(datagram), nowMicros);
                    break;
                case P2PMessageKind.MeshInputs:
                    OnInputs(peer, P2PProtocol.DecodeMeshInputs(datagram), nowMicros);
                    break;
                case P2PMessageKind.MeshTime:
                    OnTime(peer, P2PProtocol.DecodeMeshTime(datagram), nowMicros);
                    break;
                case P2PMessageKind.MeshLeave:
                    OnLeave(peer, P2PProtocol.DecodeMeshLeave(datagram));
                    break;
            }
        }

        public void Tick(long nowMicros)
        {
            _lastNow = nowMicros;
            if (_recordDirty) UpdateMyRecord(nowMicros);
            DecideMode(nowMicros);
            if (_isCoordinator) CoordinatorTick(nowMicros);
            TryStart(nowMicros);
            Slew(nowMicros);
            FeedFixedSlots();

            if (nowMicros >= _nextStatus)
            {
                UpdateMyRecord(nowMicros, fresh: Started);
                SendToOpen(BuildStatus());
                _nextStatus = nowMicros + (AnyFrozen() ? StatusFrozenMicros : Started ? StatusAfterStartMicros : StatusBeforeStartMicros);
            }
            if (nowMicros >= _nextTime)
            {
                SendToOpen(BuildTimeRequest(nowMicros));
                _nextTime = nowMicros + TimeRequestMicros;
            }
            if (_beaconDatagram != null && nowMicros >= _nextBeacon)
            {
                SendToOpen(_beaconDatagram);
                _nextBeacon = nowMicros + BeaconInterval();
            }
            if (Mode == MeshMode.Mesh && (Started || IsSpectator) && nowMicros >= _nextHeartbeat)
            {
                foreach (var peer in _peers)
                    if (peer.Open) Send(peer.Index, BuildInputs(peer));
                _nextHeartbeat = nowMicros + HeartbeatMicros;
            }
            SendLeaveIfDue(nowMicros);
        }

        public bool TryDequeueOutgoing(out ushort toPeer, out byte[] datagram)
        {
            if (_outgoing.TryDequeue(out var item))
            {
                (toPeer, datagram) = item;
                return true;
            }
            toPeer = 0;
            datagram = [];
            return false;
        }

        /// <summary>Other slots' frames for the engine: contiguous from frame 1, each once, in order.</summary>
        public bool TryDequeueAccepted(out int slot, out uint start, out uint[] words)
        {
            if (_accepted.TryDequeue(out var item))
            {
                (slot, start, words) = item;
                return true;
            }
            slot = 0;
            start = 0;
            words = [];
            return false;
        }

        // ── Received messages ──

        /// <summary>
        /// A status table: every record newer than the one held is kept, whoever sent the table (so the coordinator
        /// learns of a node it has no path to). My own record is mine alone. When a newer record arrives is kept: a
        /// table repeats a vanished node's last record, so only a newer one says the node is still there.
        /// </summary>
        private void OnStatus(MeshStatusMessage? m, long nowMicros)
        {
            if (m == null || m.MatchHash != _o.MatchHash) return;
            foreach (var record in m.Nodes)
            {
                if (record.Node == _o.MyIndex || !_peerByIndex.ContainsKey(record.Node)) continue;
                if (!_table.TryGetValue(record.Node, out var held) || record.Seq > held.Seq)
                {
                    _table[record.Node] = record;
                    _recordArrived[record.Node] = nowMicros;
                }
            }
        }

        /// <summary>A newer beacon is kept, applied and forwarded once to every other open path. The coordinator makes its own.</summary>
        private void OnBeacon(Peer from, MeshBeaconMessage? b, long nowMicros)
        {
            if (b == null || b.MatchHash != _o.MatchHash || b.Coordinator != _o.Coordinator || _isCoordinator) return;
            if (_beacon != null && b.Generation <= _beacon.Generation) return;
            _beacon = b;
            _beaconDatagram = P2PProtocol.Encode(b);
            ApplyBeacon(b, nowMicros);
            foreach (var peer in _peers)
                if (peer.Open && peer != from) Send(peer.Index, _beaconDatagram);
        }

        private void ApplyBeacon(MeshBeaconMessage b, long nowMicros)
        {
            if (Mode == MeshMode.Deciding)
            {
                if (b.Mode == MeshModes.Mesh) SetMode(MeshMode.Mesh, "The coordinator's beacon says mesh.");
                else if (b.Mode == MeshModes.Host) SetMode(MeshMode.Host, "The coordinator's beacon says host.");
                else if (b.Mode == MeshModes.Relay) SetMode(MeshMode.Relay, "The coordinator's beacon says relay.");
            }
            ToldPing = b.ToldPing == MeshBeaconMessage.NoPing ? (short)-1 : (short)Math.Min(b.ToldPing, (ushort)short.MaxValue);
            if (b.Started)
            {
                // A started beacon whose epoch differs from the one held is a re-base: a started node moves its frame 0 by
                // exactly that difference, at once. Slew compares the epoch with the clock estimate, and both have moved
                // by the same amount, so it neither undoes nor repeats the step.
                long previous = _beaconEpoch;
                bool hadStarted = _beaconStarted;
                _beaconStarted = true;
                _beaconEpoch = b.EpochMicros;
                if (Started && hadStarted && previous != b.EpochMicros)
                {
                    EpochLocalMicros += b.EpochMicros - previous;
                    EpochSteppedMicros += b.EpochMicros - previous;
                }
            }
            for (int slot = 0; slot < _o.TeamSlots; slot++)
            {
                if ((b.FreezeMask & (1 << slot)) == 0 || _log.IsFrozen(slot)) continue;
                _log.Freeze(slot);
                _nextStatus = nowMicros;   // report it at once: my status table carries the frozen report
            }
            foreach (var f in b.Final)
                if (f.Slot < _o.TeamSlots) ApplyFix(f.Slot, f.LastFrame);
            TryStart(nowMicros);
        }

        private void ApplyFix(int slot, uint lastFrame)
        {
            if (_log.IsFixed(slot)) return;   // a fix never moves
            // My own slot fixed below what my game has been told: frames my game played are not the match's. Fixed at
            // exactly my frontier (I left, or I am the coordinator fixing myself), I stay in and feed nothing for it.
            if (slot == _mySlot && lastFrame < _log.Frontier(slot)) OutOfMatch = true;
            // Any slot fixed below a frame I already handed my engine: the same, for a node that did not count.
            if (slot != _mySlot && _fed[slot] > lastFrame) OutOfMatch = true;
            _log.Fix(slot, lastFrame);
        }

        private void OnInputs(Peer from, MeshInputsMessage? m, long nowMicros)
        {
            if (m == null || m.MatchHash != _o.MatchHash || m.FromIndex != from.Index) return;
            if (Mode is not (MeshMode.Deciding or MeshMode.Mesh)) return;

            if (m.Acks.Length == _o.TeamSlots)
            {
                // Acks only rise: a reordered datagram must not pull one back.
                for (int i = 0; i < m.Acks.Length; i++)
                    if (m.Acks[i] > from.Acks[i]) from.Acks[i] = m.Acks[i];
            }
            from.FrozenMask = m.FrozenMask;

            foreach (var run in m.Runs)
            {
                // Only other player slots: never my own (I am its only source), never a bot's or an unknown one.
                if (run.Slot >= _o.TeamSlots || !_playerSlot[run.Slot] || run.Slot == _mySlot) continue;
                if (_log.Offer(run.Slot, run.Start, run.Values, out var start, out var words))
                {
                    Accepted(run.Slot, start, words, nowMicros);
                }
            }
        }

        private void OnTime(Peer from, MeshTimeMessage? m, long nowMicros)
        {
            if (m == null || m.MatchHash != _o.MatchHash || m.FromIndex != from.Index) return;
            from.OffsetValid = m.OffsetValid;
            from.OffsetToCoordinator = m.OffsetToCoordinator;
            if (!m.Reply)
            {
                bool valid = TryOffsetToCoordinator(out var offset);
                Send(from.Index, P2PProtocol.Encode(new MeshTimeMessage(_o.MatchHash, _o.MyIndex, true, m.T1, nowMicros, nowMicros, valid, offset)));
                return;
            }
            // A reply to one of mine: t1 is on my clock and cannot be in the future or before this session.
            if (m.T1 > nowMicros || m.T1 < _created || m.T3 < m.T2) return;
            _clock.Sample(from.Index, m.T1, m.T2, m.T3, nowMicros);
        }

        /// <summary>
        /// A leave is forwarded once per (slot, lastFrame) to every other open path, whoever passed it on, until a beacon
        /// has fixed the slot. The coordinator fixes the slot at the frame named (unless it is frozen or fixed already).
        /// </summary>
        private void OnLeave(Peer from, MeshLeaveMessage? m)
        {
            if (m == null || m.MatchHash != _o.MatchHash || !_players.Contains(m.FromIndex)) return;
            if (!_leavesSeen.Add((m.FromIndex, m.LastFrame))) return;
            if (_isCoordinator)
            {
                RequestLeaveFix(m.FromIndex, m.LastFrame);
                return;
            }
            if (_log.IsFixed(m.FromIndex)) return;
            var datagram = P2PProtocol.Encode(m);
            foreach (var peer in _peers)
                if (peer.Open && peer != from) Send(peer.Index, datagram);
        }

        // ── Mode ──

        private void SetMode(MeshMode mode, string reason)
        {
            Mode = mode;
            ModeReason = reason;
            _recordDirty = true;
        }

        private void DecideMode(long nowMicros)
        {
            if (Mode != MeshMode.Deciding) return;
            if (_isCoordinator)
            {
                var view = new MeshView(_o.Players,
                    Heard: p => _table.ContainsKey(p),
                    Older: p => p != _o.MyIndex && _peerByIndex[p].Open && nowMicros - _peerByIndex[p].OpenedAt >= _o.NegotiationMicros
                                && !_table.ContainsKey(p),
                    Pair: PairOf,
                    DeadlinePassed: nowMicros - _created >= _o.PunchDeadlineMicros);
                var verdict = MeshDecision.Decide(view, _o.CarryUnpunched, out var reason);
                switch (verdict)
                {
                    case MeshVerdict.Wait: ModeReason = reason; break;
                    case MeshVerdict.Mesh: SetMode(MeshMode.Mesh, reason); break;
                    case MeshVerdict.Host: SetMode(MeshMode.Host, reason); break;
                    case MeshVerdict.Relay: SetMode(MeshMode.Relay, reason); break;
                }
                return;
            }

            // Not the coordinator: a coordinator whose path has been open for the negotiation time without one mesh
            // word of its own (no record of it, no beacon) runs an older node.
            if (_beacon == null && !_table.ContainsKey(_o.Coordinator)
                && _peerByIndex.TryGetValue(_o.Coordinator, out var coordinator) && coordinator.Open
                && nowMicros - coordinator.OpenedAt >= _o.NegotiationMicros)
            {
                SetMode(MeshMode.OlderHost, $"The coordinator (player {_o.Coordinator}) sent no mesh message within the negotiation time, so it runs an older node.");
            }
        }

        private byte ReportOf(ushort a, ushort b)
        {
            if (!_table.TryGetValue(a, out var record)) return 0;
            foreach (var path in record.Paths)
                if (path.Peer == b) return path.PathState;
            return 0;
        }

        private MeshPair PairOf(ushort a, ushort b)
        {
            byte ab = ReportOf(a, b), ba = ReportOf(b, a);
            if (ab == MeshPathStates.Failed || ba == MeshPathStates.Failed) return MeshPair.Failed;
            if (ab == MeshPathStates.Open && ba == MeshPathStates.Open) return MeshPair.Open;
            return MeshPair.Unresolved;
        }

        // ── Coordinator ──

        private void CoordinatorTick(long nowMicros)
        {
            if (Mode == MeshMode.Mesh)
            {
                if (!_beaconStarted && EveryPlayerReady())
                {
                    _beaconStarted = true;
                    _beaconEpoch = nowMicros + StartLeadMicros;
                }
                ToldPing = ComputeToldPing();
                SettleLeaves();
                if (Started)
                {
                    DetectVanished(nowMicros);
                    RunFreezeRounds(nowMicros);
                    FollowTheSlowest(nowMicros);
                }
            }
            if (Mode is MeshMode.Mesh or MeshMode.Host or MeshMode.Relay) PublishBeaconIfChanged();
        }

        /// <summary>
        /// A player node not fixed and not being frozen has vanished when, for VanishMicros, nothing came from it on its
        /// direct path (or it has none open) and no new frame of its slot became contiguous here from anyone.
        /// </summary>
        private void DetectVanished(long nowMicros)
        {
            foreach (var p in _o.Players)
            {
                if (p == _mySlot || _log.IsFixed(p) || (_freezeMask & (1 << p)) != 0) continue;
                long last = Math.Max(_startedAt, _lastNewFrame[p]);
                var peer = _peerByIndex[p];
                if (peer.Open) last = Math.Max(last, peer.LastHeard);
                if (nowMicros - last >= _o.VanishMicros) FreezeSlot(p, nowMicros);
            }
        }

        /// <summary>
        /// The freeze round of every slot being frozen. Only player nodes count: every player not fixed and not itself
        /// being frozen (a spectator never counts and nothing waits for one). A node reports a slot frozen, with the
        /// frontier it froze it at, in its own status record however that reaches me. The target is the highest of
        /// those reports and my own frontier; my log takes frames of the slot up to the target (the ordinary resend
        /// brings them), and I fix the slot only once I hold every frame up to it, so a fix never names a frame nobody
        /// can fetch. A counted node that has not reported VanishMicros into the round is frozen in turn and stops
        /// counting; one that goes silent is frozen by the vanish rule. When everyone has reported but frames up to
        /// the target stay out of my reach for VanishMicros (only a node I cannot fetch from holds them), the nodes
        /// reporting past what I hold are frozen too and the target is recomputed from those left.
        /// </summary>
        private void RunFreezeRounds(long nowMicros)
        {
            for (int slot = 0; slot < _o.TeamSlots; slot++)
            {
                byte bit = (byte)(1 << slot);
                if ((_freezeMask & bit) == 0) continue;
                if (_log.IsFixed(slot))
                {
                    _freezeMask &= (byte)~bit;
                    continue;
                }
                bool late = nowMicros - _freezeBegan[slot] >= _o.VanishMicros;
                bool everyoneReported = true;
                uint target = _log.Frontier(slot);
                List<(ushort Node, uint Frontier)> reports = [];
                List<ushort>? toFreeze = null;
                foreach (var p in _o.Players)
                {
                    if (p == _mySlot || p == slot || _log.IsFixed(p) || (_freezeMask & (1 << p)) != 0) continue;
                    if (ReportsFrozen(p, slot, out var frontier))
                    {
                        reports.Add((p, frontier));
                        target = Math.Max(target, frontier);
                        continue;
                    }
                    if (!late) everyoneReported = false;
                    else (toFreeze ??= []).Add(p);
                }
                if (toFreeze != null)
                    foreach (var p in toFreeze) FreezeSlot(p, nowMicros);

                if (_log.AcceptFrozenUpTo(slot, target, out var start, out var words))
                    Accepted(slot, start, words, nowMicros);
                if (!everyoneReported)
                {
                    _waitingForFrames[slot] = long.MinValue;
                    continue;
                }
                uint held = _log.Frontier(slot);
                if (held >= target)
                {
                    _waitingForFrames[slot] = long.MinValue;
                    FixSlot(slot, held);
                    continue;
                }
                if (_waitingForFrames[slot] == long.MinValue)
                {
                    _waitingForFrames[slot] = nowMicros;
                }
                else if (nowMicros - _waitingForFrames[slot] >= _o.VanishMicros)
                {
                    foreach (var (node, frontier) in reports)
                        if (frontier > held) FreezeSlot(node, nowMicros);
                    _waitingForFrames[slot] = long.MinValue;
                }
            }
        }

        /// <summary>
        /// The frame clock follows the slowest sustainable pace of the match. Every live player (not fixed, not being
        /// frozen, and a newer record of it arrived within the last second; my own lag counts as it stands) reports how
        /// far its game is behind the clock; when there are at least two and the smallest lag is above RebaseAboveFrames,
        /// the clock moves back by that lag less one. A record not newer than the one held at the last move may predate
        /// it, so while any live player has only such a record nothing is decided. Checked every 250 ms, never within
        /// RebaseGuardMicros (1 s) of the last move. A hold only one node had leaves the clock alone: the others' lag is near 0.
        /// </summary>
        private void FollowTheSlowest(long nowMicros)
        {
            if (nowMicros < _nextLagCheck) return;
            _nextLagCheck = nowMicros + LagCheckMicros;
            if (_o.FrameMicros <= 0) return;
            if (_lastRebaseAt != long.MinValue && nowMicros - _lastRebaseAt < RebaseGuardMicros) return;

            int live = 0, smallest = int.MaxValue;
            foreach (var p in _o.Players)
            {
                if (_log.IsFixed(p) || (_freezeMask & (1 << p)) != 0) continue;
                int lag;
                if (p == _mySlot)
                {
                    lag = _localLag;
                }
                else
                {
                    if (!_table.TryGetValue(p, out var record) || !_recordArrived.TryGetValue(p, out var arrived)
                        || nowMicros - arrived > LiveRecordMicros) continue;
                    if (record.Seq <= _seqAtRebase[p]) return;
                    lag = record.LagFrames;
                }
                live++;
                smallest = Math.Min(smallest, lag);
            }
            if (live >= 2 && smallest > RebaseAboveFrames) RebaseEpoch((smallest - 1) * _o.FrameMicros, nowMicros);
        }

        /// <summary>New contiguous frames of another slot: to the engine, and the slot is not silent.</summary>
        private void Accepted(int slot, uint start, uint[] words, long nowMicros)
        {
            _accepted.Enqueue((slot, start, words));
            _fed[slot] = start + (uint)words.Length - 1;
            _lastNewFrame[slot] = nowMicros;
        }

        /// <summary>Any slot frozen and not yet fixed here, or a freeze bit in the beacon I hold.</summary>
        private bool AnyFrozen()
        {
            if (FreezeMask != 0) return true;
            for (int s = 0; s < _o.TeamSlots; s++)
                if (_log.IsFrozen(s) && !_log.IsFixed(s)) return true;
            return false;
        }

        private bool EveryPlayerReady()
        {
            foreach (var p in _o.Players)
                if (!_table.TryGetValue(p, out var record) || (record.State & MeshState.GameReady) == 0) return false;
            return true;
        }

        /// <summary>Per pair: the larger of the two ends' figures; a pair with none counts as its best carrier's two legs.</summary>
        private short ComputeToldPing()
        {
            int slowest = 0, sum = 0, count = 0;
            var players = _o.Players;
            for (int i = 0; i < players.Count; i++)
            {
                for (int j = i + 1; j < players.Count; j++)
                {
                    int rtt = MeshDecision.EffectiveRttMs(players, players[i], players[j], PairRttMs);
                    if (rtt < 0) continue;
                    slowest = Math.Max(slowest, rtt);
                    sum += rtt;
                    count++;
                }
            }
            return count == 0 ? (short)-1 : _o.ToldPing(slowest, sum, count);
        }

        private int PairRttMs(ushort a, ushort b) => Math.Max(ReportedRttMs(a, b), ReportedRttMs(b, a));

        private int ReportedRttMs(ushort a, ushort b)
        {
            if (!_table.TryGetValue(a, out var record)) return -1;
            foreach (var path in record.Paths)
                if (path.Peer == b && path.PathState == MeshPathStates.Open && path.RttMs != MeshBeaconMessage.NoPing) return path.RttMs;
            return -1;
        }

        /// <summary>A new generation whenever the content changes; it goes to every open path at once.</summary>
        private void PublishBeaconIfChanged()
        {
            byte mode = Mode switch { MeshMode.Mesh => MeshModes.Mesh, MeshMode.Relay => MeshModes.Relay, _ => MeshModes.Host };
            ushort told = ToldPing < 0 ? MeshBeaconMessage.NoPing : (ushort)ToldPing;
            long epoch = _beaconStarted ? _beaconEpoch : 0;
            var finals = _finals.Select(f => new MeshFinal(f.Key, f.Value)).ToList();
            var b = _beacon;
            if (b != null && b.Mode == mode && b.Started == _beaconStarted && b.EpochMicros == epoch && b.ToldPing == told
                && b.FreezeMask == _freezeMask && b.Final.SequenceEqual(finals))
                return;
            _beacon = new MeshBeaconMessage(_o.MatchHash, _o.MyIndex, (b?.Generation ?? 0) + 1, mode, _beaconStarted, epoch, told, _freezeMask, finals);
            _beaconDatagram = P2PProtocol.Encode(_beacon);
            SendToOpen(_beaconDatagram);
            // The repeat follows the new beacon's interval (100 ms once a freeze is in it), not the one already scheduled.
            _nextBeacon = Math.Min(_nextBeacon, _lastNow + BeaconInterval());
        }

        // ── Clock and start ──

        /// <summary>The coordinator's clock minus mine: direct, else through a peer that reports its own.</summary>
        private bool TryOffsetToCoordinator(out long offset)
        {
            offset = 0;
            if (_isCoordinator) return true;
            if (_clock.TryOffset(_o.Coordinator, out offset)) return true;
            foreach (var peer in _peers)
            {
                if (!peer.Open || !peer.OffsetValid || !_clock.TryOffset(peer.Index, out var toPeer)) continue;
                offset = toPeer + peer.OffsetToCoordinator;
                return true;
            }
            return false;
        }

        private void TryStart(long nowMicros)
        {
            if (Started || !_beaconStarted || Mode != MeshMode.Mesh) return;
            if (!TryOffsetToCoordinator(out var offset)) return;
            EpochLocalMicros = _beaconEpoch - offset;
            Started = true;
            _startedAt = nowMicros;
            _slewFrom = nowMicros;
            _recordDirty = true;
        }

        /// <summary>
        /// The coordinator moves frame 0 later by <paramref name="laterByMicros"/>: its own epoch at once, and every other
        /// node's when the new beacon (sent at once) reaches it. For games that are behind the frame clock (FollowTheSlowest),
        /// so they go on from where they are. Ignored on any other node, before the start, and for an amount not above 0.
        /// </summary>
        public void RebaseEpoch(long laterByMicros, long nowMicros)
        {
            if (!_isCoordinator || !Started || laterByMicros <= 0) return;
            _lastNow = nowMicros;
            _beaconEpoch += laterByMicros;
            EpochLocalMicros += laterByMicros;
            EpochSteppedMicros += laterByMicros;
            _lastRebaseAt = nowMicros;
            foreach (var p in _o.Players)
                _seqAtRebase[p] = _table.TryGetValue(p, out var record) ? record.Seq : 0;
            PublishBeaconIfChanged();
        }

        /// <summary>After the start the epoch follows the clock estimate by at most 500 us per second, never in a step (RebaseEpoch aside).</summary>
        private void Slew(long nowMicros)
        {
            if (!Started || _isCoordinator) return;
            long allowed = (nowMicros - _slewFrom) / SlewMicrosPerMicro;
            if (allowed <= 0) return;
            _slewFrom += allowed * SlewMicrosPerMicro;
            if (!TryOffsetToCoordinator(out var offset)) return;
            long diff = _beaconEpoch - offset - EpochLocalMicros;
            EpochLocalMicros += Math.Clamp(diff, -allowed, allowed);
        }

        // ── Fixed slots ──

        /// <summary>
        /// After a slot's fix at F and once its real frames up to F are held, the engine gets the shared rule's words,
        /// Predict(word[F], f - F), up to 30 frames past the highest frontier of the player slots not fixed.
        /// </summary>
        private void FeedFixedSlots()
        {
            uint highest = 0;
            bool anyLive = false;
            foreach (var p in _o.Players)
            {
                if (_log.IsFixed(p)) continue;
                anyLive = true;
                highest = Math.Max(highest, _log.Frontier(p));
            }
            if (!anyLive) return;
            uint until = highest + FixedLeadFrames;

            foreach (var p in _o.Players)
            {
                if (p == _mySlot || !_log.IsFixed(p)) continue;
                uint fixedAt = _log.FixedAt(p);
                if (_fed[p] < fixedAt || until <= _fed[p]) continue;   // real frames still missing, or far enough
                uint last = 0;
                if (fixedAt > 0 && !_log.TryGet(p, fixedAt, out last)) continue;
                uint from = _fed[p] + 1;
                var words = new uint[until - from + 1];
                for (int i = 0; i < words.Length; i++)
                    words[i] = _o.Predict(last, from + (uint)i - fixedAt);
                _accepted.Enqueue((p, from, words));
                _fed[p] = until;
            }
        }

        // ── Building and sending ──

        private void Send(ushort to, byte[] datagram) => _outgoing.Enqueue((to, datagram));

        private void SendToOpen(byte[] datagram)
        {
            foreach (var peer in _peers)
                if (peer.Open) Send(peer.Index, datagram);
        }

        private long BeaconInterval() =>
            _beacon != null && _beacon.FreezeMask != 0 ? BeaconFreezeMicros
            : Started ? BeaconAfterStartMicros : BeaconBeforeStartMicros;

        /// <summary>A new record (seq + 1) when anything in it changed, or always when <paramref name="fresh"/>.</summary>
        private void UpdateMyRecord(long nowMicros, bool fresh = false)
        {
            _recordDirty = false;
            byte state = 0;
            if (_gameConnected) state |= MeshState.GameConnected;
            if (_gameReady) state |= MeshState.GameReady;
            if (Mode != MeshMode.Deciding) state |= MeshState.ModeSeen;
            if (Started) state |= MeshState.Started;
            if (_left) state |= MeshState.GameLeft;

            var paths = new List<MeshPathReport>();
            foreach (var peer in _peers)
            {
                if (peer.PathState == 0 || paths.Count == MaxStatusPaths) continue;
                ushort rtt = MeshBeaconMessage.NoPing;
                if (peer.Open && _clock.TryParityRttMs(peer.Index, nowMicros, _o.ParityMedian, _o.ParityWindowMicros, out var ms))
                    rtt = (ushort)Math.Clamp(ms, 0, MeshBeaconMessage.NoPing - 1);
                paths.Add(new MeshPathReport(peer.Index, peer.PathState, rtt));
            }

            // My frozen report: each slot frozen and not yet fixed here, with the frontier I froze it at.
            byte frozenMask = 0;
            var frozenFrontiers = new List<uint>();
            for (int s = 0; s < _o.TeamSlots; s++)
            {
                if (!_log.IsFrozen(s) || _log.IsFixed(s)) continue;
                frozenMask |= (byte)(1 << s);
                frozenFrontiers.Add(_log.Frontier(s));
            }

            ushort lag = Started && !IsSpectator ? (ushort)_localLag : (ushort)0;

            var old = _myRecord;
            if (!fresh && old.Seq > 0 && old.State == state && old.WinningTeam == _winningTeam && old.Paths.SequenceEqual(paths)
                && old.FrozenMask == frozenMask && old.FrozenFrontiers.SequenceEqual(frozenFrontiers) && old.LagFrames == lag) return;
            _myRecord = new MeshNodeStatus(_o.MyIndex, old.Seq + 1, state, _winningTeam, paths, frozenMask, frozenFrontiers, lag);
            _table[_o.MyIndex] = _myRecord;
        }

        /// <summary>My record first, then the players', then the spectators', as many as fit (16 records, 1024 bytes).</summary>
        private byte[] BuildStatus()
        {
            const int fixedBytes = P2PProtocol.HeaderLength + 8 + 2 + 1;
            var records = new List<MeshNodeStatus> { _myRecord };
            int size = fixedBytes + RecordBytes(_myRecord);
            foreach (var peer in _peers)   // players sort before spectators: their indexes are lower
            {
                if (records.Count == MaxStatusRecords) break;
                if (!_table.TryGetValue(peer.Index, out var record)) continue;
                int bytes = RecordBytes(record);
                if (size + bytes > P2PProtocol.MaxDatagram || record.Paths.Count > MaxStatusPaths) continue;
                records.Add(record);
                size += bytes;
            }
            return P2PProtocol.Encode(new MeshStatusMessage(_o.MatchHash, _o.MyIndex, records));
        }

        private static int RecordBytes(MeshNodeStatus r) => 2 + 4 + 1 + 1 + 1 + 5 * r.Paths.Count + 1 + 4 * r.FrozenFrontiers.Count + 2;

        private byte[] BuildTimeRequest(long nowMicros)
        {
            bool valid = TryOffsetToCoordinator(out var offset);
            return P2PProtocol.Encode(new MeshTimeMessage(_o.MatchHash, _o.MyIndex, false, nowMicros, 0, 0, valid, offset));
        }

        /// <summary>
        /// My acks of every slot, my frozen slots, and per slot (mine first) up to 30 frames the peer lacks by its last
        /// ack, at most 200 frames in all. A spectator sends acks only. Never the peer's own slot: it is its source.
        /// </summary>
        private byte[] BuildInputs(Peer to)
        {
            var acks = new uint[_o.TeamSlots];
            byte frozen = 0;
            for (int s = 0; s < acks.Length; s++)
            {
                acks[s] = _log.Frontier(s);
                if (_log.IsFrozen(s)) frozen |= (byte)(1 << s);
            }

            var runs = new List<MeshRun>();
            if (!IsSpectator)
            {
                int budget = MaxFramesPerDatagram;
                AddRun(to, _mySlot, runs, ref budget);
                foreach (var p in _o.Players)
                    if (p != _mySlot) AddRun(to, p, runs, ref budget);
            }
            return P2PProtocol.Encode(new MeshInputsMessage(_o.MatchHash, _o.MyIndex, acks, frozen, runs));
        }

        private void AddRun(Peer to, int slot, List<MeshRun> runs, ref int budget)
        {
            if (budget <= 0 || slot == to.Index) return;
            uint after = to.Acks[slot];
            uint frontier = _log.Frontier(slot);
            if (frontier <= after) return;
            int count = (int)Math.Min((uint)Math.Min(MaxFramesPerRun, budget), frontier - after);
            var values = new uint[count];
            _log.CopyRun(slot, after, values);
            runs.Add(new MeshRun((byte)slot, 0, after + 1, values));
            budget -= count;
        }

        private void SendLeaveIfDue(long nowMicros)
        {
            if (_leaveSendsLeft <= 0 || nowMicros < _nextLeave) return;
            SendToOpen(P2PProtocol.Encode(new MeshLeaveMessage(_o.MatchHash, _o.MyIndex, _leftFrame)));
            _leaveSendsLeft--;
            _nextLeave = nowMicros + LeaveIntervalMicros;
        }
    }
}
