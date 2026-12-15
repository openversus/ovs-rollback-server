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
        long FrameMicros,                        // the match's frame time (0 or less: no ack compensation and no clock moves)
        int MinPlayers = 3);                     // Node.MeshMinPlayers: the fewest players a match goes on with after a loss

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
        /// <summary>P2PProtocol's limit of runs in one MeshInputs datagram.</summary>
        private const int MaxRunsPerDatagram = 8;
        /// <summary>
        /// A vanish is decided only once no other playing player is within the settling window of the limit (two status
        /// intervals): silences that began together on a node whose inbound died end up to a heartbeat or a status
        /// interval apart. The window is this, or half the vanish limit when that is shorter (see SettleMicros).
        /// </summary>
        private const long MaxSettleMicros = 500_000;

        /// <summary>
        /// The settling window: MaxSettleMicros, never more than half the vanish limit, so a healthy player heard within
        /// the last half of the limit is never doubtful however short the limit.
        /// </summary>
        private long SettleMicros => Math.Min(MaxSettleMicros, _o.VanishMicros / 2);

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
            /// <summary>The acting coordinator's clock minus the peer's, as the peer last reported.</summary>
            public long OffsetToCoordinator;
            /// <summary>The term whose coordinator OffsetToCoordinator refers to.</summary>
            public byte OffsetTerm;
            /// <summary>When the last datagram of any kind came from it on its direct path (long.MinValue: never).</summary>
            public long LastHeard = long.MinValue;
            /// <summary>When a MeshInputs datagram from it was last read (long.MinValue: never): its acks arrive only in those.</summary>
            public long LastInputs = long.MinValue;
            public bool Open => PathState == MeshPathStates.Open;
        }

        private readonly MeshOptions _o;
        private readonly long _created;
        /// <summary>The config's host: it alone decides the mode and the start (succession begins only after the start).</summary>
        private readonly bool _isCoordinator;
        /// <summary>The order of coordinators (MeshDecision.SuccessionOrder) and my place in it (-1 on a spectator).</summary>
        private readonly IReadOnlyList<ushort> _order;
        private readonly int _myPlace;
        /// <summary>I speak as coordinator: the host from creation, a later node once it took over.</summary>
        private bool _acting;
        /// <summary>A term above my place was seen (in a beacon or in any record): I never coordinate again.</summary>
        private bool _deposed;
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
        // Per slot, when the coordinator first saw its leave (message or record); long.MinValue before.
        private readonly long[] _leaveSeenAt;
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

        // The group and the minimum (coordinator): slots whose freeze round drops a playing player (a vanish, or a
        // node frozen in turn), slots fixed by such a round, and slots fixed at the frame their leave named.
        private byte _vanishRounds;
        private byte _vanishFixed;
        private byte _fixedByLeave;
        /// <summary>A vanish decision is waiting for a doubtful player to be heard again or to reach the limit.</summary>
        private bool _settling;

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
            _order = MeshDecision.SuccessionOrder(options.Coordinator, options.Players);
            _myPlace = IsSpectator ? -1 : _order.ToList().IndexOf(options.MyIndex);
            _acting = _isCoordinator;
            _mySlot = IsSpectator ? -1 : options.MyIndex;
            _log = new MeshInputLog(options.TeamSlots);
            _clock = new MeshClock(options.PingAlpha);
            _fed = new uint[options.TeamSlots];
            _freezeBegan = new long[options.TeamSlots];
            _lastNewFrame = new long[options.TeamSlots];
            Array.Fill(_lastNewFrame, long.MinValue);
            _waitingForFrames = new long[options.TeamSlots];
            Array.Fill(_waitingForFrames, long.MinValue);
            _leaveSeenAt = new long[options.TeamSlots];
            Array.Fill(_leaveSeenAt, long.MinValue);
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

        /// <summary>The term followed: that of the beacon held (0 before any, the config's host's).</summary>
        public byte Term => _beacon?.Term ?? 0;

        /// <summary>The node whose term this node follows: the player at the term's place in the order.</summary>
        public ushort ActingCoordinator => _order[Term];

        /// <summary>
        /// This node makes the coordinator's decisions: the host from creation, a later node once it took over (spec
        /// "Taking over"); never once a higher term was seen, and never while stepped down (cut off, out of the match, or
        /// its own slot frozen while its game plays).
        /// </summary>
        public bool IsActingCoordinator => _acting && !_deposed && !SteppedDown;

        internal MeshBeaconMessage? Beacon => _beacon;
        internal bool TryCoordinatorOffset(out long offset) => TryOffsetToCoordinator(out offset);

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
        /// by the frames one trip takes (CompensatedAck). A direct path silent for the vanish limit (DirectPathSilent)
        /// counts as carried: its acks have stopped, while the peer's frames go on reaching me through the others.
        /// Before the start, and on a spectator's session, uint.MaxValue.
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
                    if (peer.Open && !DirectPathSilent(peer)) hold = Math.Min(hold, CompensatedAck(peer));
                }
                return hold;
            }
        }

        /// <summary>
        /// A bit per other player whose direct path is open but silent for the vanish limit (DirectPathSilent): its ack is
        /// not waited on. 0 before the start and on a spectator's session. Read by the node to tell when a path is heard again.
        /// </summary>
        public byte SilentDirectPathMask
        {
            get
            {
                if (!Started || IsSpectator) return 0;
                byte mask = 0;
                foreach (var p in _o.Players)
                    if (p != _mySlot && _peerByIndex[p].Open && DirectPathSilent(_peerByIndex[p])) mask |= (byte)(1 << p);
                return mask;
            }
        }

        /// <summary>
        /// The bits of SilentDirectPathMask whose player this node is still in contact with by another route (a new frame of
        /// its slot became contiguous here, or a newer status record of it arrived, since its direct path became silent and
        /// within the vanish limit): only there is anything carried. A dead node, the peers of a node that hears nobody, and the other side of a split are
        /// silent but not carried. Read by the node to log each change.
        /// </summary>
        public byte CarriedPlayerMask
        {
            get
            {
                byte silent = SilentDirectPathMask;
                if (silent == 0) return 0;
                byte mask = 0;
                foreach (var p in _o.Players)
                    if ((silent & (1 << p)) != 0 && ContactByAnotherRoute(_peerByIndex[p])) mask |= (byte)(1 << p);
                return mask;
            }
        }

        /// <summary>
        /// No MeshInputs datagram (the only kind that carries acks) read from the peer for the vanish limit, at the
        /// session's clock, counted from the latest of the last one read, when the path opened and the start (SilentSince):
        /// no MeshInputs is sent before the start, so a path opened seconds before it is not silent on the first ticks.
        /// Never before the start. Other datagrams on the path do not end the silence: the ack held would still be the
        /// one from before it.
        /// </summary>
        private bool DirectPathSilent(Peer peer) =>
            Started && _lastNow - SilentSince(peer) >= _o.VanishMicros;

        /// <summary>Where DirectPathSilent counts a peer's silence from.</summary>
        private long SilentSince(Peer peer) => Math.Max(_startedAt, Math.Max(peer.LastInputs, peer.OpenedAt));

        /// <summary>
        /// For a peer whose direct path is silent (DirectPathSilent): a new frame of its slot became contiguous here or a
        /// newer status record of it arrived (by any route) since the silence reached the vanish limit, and within the
        /// limit. Unlike InContact, the direct path's own datagrams do not count, nor does what arrived through the others
        /// before the silence counted: a peer whose last direct inputs were lost and that then died still had frames
        /// carried for a moment after them, and is not carried now.
        /// </summary>
        private bool ContactByAnotherRoute(Peer peer)
        {
            long last = _lastNewFrame[peer.Index];
            if (_recordArrived.TryGetValue(peer.Index, out var arrived)) last = Math.Max(last, arrived);
            long silentFrom = SilentSince(peer) + _o.VanishMicros;
            return last >= silentFrom && _lastNow - last < _o.VanishMicros;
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
        /// own slot was fixed while my game had not left (at any frame), or below what my game has been told; any slot
        /// was fixed below a frame I had already handed my engine (a node, player or spectator, that was ahead at a
        /// vanish and did not count in the round); or a beacon I follow names a fix at another frame than the one I hold
        /// (I keep mine). My own slot fixed at exactly my frontier after my game left (or the coordinator fixing itself)
        /// is not out. My record then says SteppedDown.
        /// </summary>
        public bool OutOfMatch { get; private set; }

        /// <summary>
        /// A bit per slot being frozen right now: on the coordinator the slots whose freeze round is running, on the
        /// others the freeze mask of the beacon they hold. 0 when none. A slot's bit clears once it is fixed.
        /// </summary>
        public byte FreezeMask => IsActingCoordinator ? _freezeMask : _beacon?.FreezeMask ?? 0;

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

        /// <summary>
        /// Latched once, after the start, when a vanish decision finds this node alone: no other playing player has been
        /// heard from, directly or through anyone, for the vanish limit. From then this session never freezes, fixes or
        /// publishes a beacon, and its record says SteppedDown. The node ends its game (LocalLeft).
        /// </summary>
        public bool CutOff { get; private set; }

        /// <summary>
        /// Latched with CutOff: true when the other playing players could not go on by the rule among themselves (fewer
        /// than 2 of them, or they and the players who left cleanly fewer than the minimum), so the match is over for
        /// everyone.
        /// </summary>
        public bool MatchOverAtCutOff { get; private set; }

        /// <summary>
        /// Latched when this node, coordinating, finds at a vanish decision (or inside a freeze round, or when a give-up
        /// leave is settled) that the players in contact and those who left cleanly no longer make the minimum (it then
        /// publishes a beacon whose mode says so), or when the beacon it follows says so. From then the coordinator decides nothing more.
        /// </summary>
        public bool CalledOff { get; private set; }

        /// <summary>
        /// Within the vanish limit a datagram came on the player's open direct path, a new frame of its slot became
        /// contiguous here, or a newer status record of it arrived by any route; before the start, and for myself,
        /// always. The count runs from the start.
        /// </summary>
        internal bool InContact(ushort player) => player == _o.MyIndex || SilenceMicros(player, _lastNow) < _o.VanishMicros;

        /// <summary>The player's slot is neither fixed nor frozen and its record says neither that its game left nor that it stepped down.</summary>
        internal bool Playing(ushort player)
        {
            if (!_players.Contains(player) || _log.IsFixed(player) || _log.IsFrozen(player)) return false;
            if (player == _o.MyIndex) return !_left && !SteppedDown;
            return !_table.TryGetValue(player, out var record) || (record.State & (MeshState.GameLeft | MeshState.SteppedDown)) == 0;
        }

        /// <summary>The players in contact that are playing, this node included if it is playing.</summary>
        internal int Group => GroupWithout(null);

        /// <summary>Cut off, out of the match, or my own slot frozen while my game had not left (spec "Taking over": such a node marks itself stepped down and never coordinates).</summary>
        private bool SteppedDown => CutOff || OutOfMatch || _frozenWhilePlaying;

        /// <summary>A beacon froze my own slot while my game had not left (latched).</summary>
        private bool _frozenWhilePlaying;

        /// <summary>
        /// A bit per slot ever frozen here: by this node's own freeze round, or by a freeze bit in a beacon it held. A
        /// slot fixed by a leave never sets it; a slot fixed after a vanish (or a leave settled by a round) always has.
        /// </summary>
        public byte EverFrozenMask { get; private set; }

        /// <summary>
        /// The match ended for everyone: my game has reported a winning team, and so has the newest record held of every
        /// other player that is still in the match. A player is no longer in it when its slot is fixed (after a leave or a
        /// vanish) or its record says its game left or it stepped down. False while my game has reported no end.
        /// </summary>
        public bool EveryPlayerReportedTheEnd
        {
            get
            {
                if (_winningTeam < 0) return false;
                foreach (var p in _o.Players)
                {
                    if (p == _o.MyIndex || _log.IsFixed(p)) continue;
                    if (!_table.TryGetValue(p, out var record)) return false;
                    if ((record.State & (MeshState.GameLeft | MeshState.SteppedDown)) != 0) continue;
                    if (record.WinningTeam < 0) return false;
                }
                return true;
            }
        }

        // ── Read-only facts for the in-match notices (nothing here decides anything) ──

        /// <summary>This node's leave was the player's own (LocalLeft with playerQuit).</summary>
        private bool _playerQuit;

        /// <summary>This node's leave was a give-up after a hold that went on too long (LocalLeft with gaveUp).</summary>
        private bool _gaveUp;

        /// <summary>My game has reported a winning team.</summary>
        public bool LocalReportedEnd => _winningTeam >= 0;

        /// <summary>Why OutOfMatch latched (the first cause); None while it has not.</summary>
        public MeshOutCause OutOfMatchCause { get; private set; }

        /// <summary>
        /// Another player as this node holds it now: its newest record's state (game left, stepped down, the quit mark,
        /// a reported end), its slot (fixed; frozen and not yet fixed; ever frozen here) and how long it has been out of
        /// contact (0 before the start). Myself, a spectator or an index that is no player: default.
        /// </summary>
        public MeshPlayerFacts Facts(ushort player)
        {
            if (player == _o.MyIndex || !_players.Contains(player)) return default;
            bool hasRecord = _table.TryGetValue(player, out var record);
            byte state = hasRecord ? record!.State : (byte)0;
            bool isFixed = _log.IsFixed(player);
            return new MeshPlayerFacts(
                HasRecord: hasRecord,
                Fixed: isFixed,
                Frozen: _log.IsFrozen(player) && !isFixed,
                EverFrozen: (EverFrozenMask & (1 << player)) != 0,
                GameLeft: (state & MeshState.GameLeft) != 0,
                SteppedDown: (state & MeshState.SteppedDown) != 0,
                PlayerQuit: (state & MeshState.PlayerQuit) != 0,
                GaveUp: (state & MeshState.GaveUp) != 0,
                ReportedEnd: hasRecord && record!.WinningTeam >= 0,
                SilenceMicros: SilenceMicros(player, _lastNow));
        }

        /// <summary>
        /// Another player's contiguous frontier as this node holds it now (read by the notices, which compare it with the
        /// frontier at the start of a hold). Myself, a spectator or an index that is no player: 0.
        /// </summary>
        public uint FrontierOf(ushort player) =>
            player == _o.MyIndex || !_players.Contains(player) ? 0 : _log.Frontier(player);

        /// <summary>
        /// The other players this node has lost: frozen, fixed or left without the quit mark, stepped down, or out of
        /// contact for longer than the vanish limit less the settling time. Never a player whose record carries the
        /// quit mark or the give-up mark. Ascending index.
        /// </summary>
        public IReadOnlyList<ushort> LostPlayers()
        {
            var lost = new List<ushort>();
            if (IsSpectator) return lost;
            foreach (var p in _o.Players.OrderBy(p => p))
            {
                if (p == _o.MyIndex) continue;
                var f = Facts(p);
                if (f.PlayerQuit || f.GaveUp) continue;
                if (f.Frozen || f.Fixed || f.GameLeft || f.SteppedDown || f.SilenceMicros > _o.VanishMicros - SettleMicros)
                    lost.Add(p);
            }
            return lost;
        }

        // ── For tests ──

        /// <summary>The newest record held of the node (my own included); null before any.</summary>
        internal MeshNodeStatus? RecordOf(ushort node) => _table.TryGetValue(node, out var record) ? record : null;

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
        internal void FreezeSlot(int slot) => FreezeSlot(slot, _lastNow, vanish: true);

        /// <param name="vanish">The round drops a playing player (a vanish, or a node frozen in turn): the minimum holds for it.</param>
        private void FreezeSlot(int slot, long nowMicros, bool vanish)
        {
            if (!IsActingCoordinator) throw new InvalidOperationException("only the acting coordinator freezes a slot");
            byte bit = (byte)(1 << slot);
            if (_log.IsFixed(slot) || (_freezeMask & bit) != 0) return;
            _freezeMask |= bit;
            EverFrozenMask |= bit;
            if (vanish) _vanishRounds |= bit;
            _freezeBegan[slot] = nowMicros;
            _log.Freeze(slot);
        }

        /// <summary>
        /// Coordinator only: fixes the slot's last real frame in the beacon's Final list (published on the next Tick)
        /// and ends its freeze round (its freeze bit is cleared). A fix never moves.
        /// </summary>
        internal void FixSlot(int slot, uint lastFrame)
        {
            if (!IsActingCoordinator) throw new InvalidOperationException("only the acting coordinator fixes a slot");
            if (_finals.ContainsKey((byte)slot)) return;
            _finals[(byte)slot] = lastFrame;
            if ((_freezeMask & _vanishRounds & (1 << slot)) != 0) _vanishFixed |= (byte)(1 << slot);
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
            if (_pendingLeaves.TryAdd(slot, lastFrame) && _leaveSeenAt[slot] == long.MinValue) _leaveSeenAt[slot] = _lastNow;
            SettleLeaves();
        }

        /// <summary>
        /// Fixes each pending leave whose frames up to its frame I hold. A leave for a slot fixed or frozen meanwhile is
        /// dropped (a leaver that went silent first is settled by the vanish rule, below its frame), and so is one naming
        /// a frame below what I already hold, which no fix can honor without contradicting a frame handed on. One still
        /// unsettled VanishMicros after I first saw it (its frames never arrive, though its node may still be sending)
        /// is settled by a freeze round for its slot; nobody playing is dropped, so the round does not check the minimum.
        /// Once the slot is fixed, a lost player's leave (LostLeaver) has the minimum checked, see CheckMinimumAfterLostLeaves.
        /// </summary>
        private void SettleLeaves()
        {
            if (_pendingLeaves.Count == 0 || CutOff || CalledOff) return;
            foreach (var (slot, lastFrame) in _pendingLeaves.ToList())
            {
                if (_log.IsFixed(slot) || (_freezeMask & (1 << slot)) != 0 || _log.Frontier(slot) > lastFrame)
                    _pendingLeaves.Remove(slot);
                else if (_log.Frontier(slot) == lastFrame)
                {
                    _pendingLeaves.Remove(slot);
                    if (!_finals.ContainsKey((byte)slot)) _fixedByLeave |= (byte)(1 << slot);
                    FixSlot(slot, lastFrame);
                }
                else if (Started && _lastNow - _leaveSeenAt[slot] >= _o.VanishMicros)
                {
                    _pendingLeaves.Remove(slot);
                    FreezeSlot(slot, _lastNow, vanish: false);
                }
            }
        }

        /// <summary>
        /// Coordinator: a record that says its node's game left is a leave at the frame it names, as the leave message
        /// is (whichever arrives first); a record says so for as long as its node lives.
        /// </summary>
        private void LeaveFromRecord(MeshNodeStatus record)
        {
            if (!IsActingCoordinator || Mode != MeshMode.Mesh || CalledOff || (record.State & MeshState.GameLeft) == 0) return;
            if (!_players.Contains(record.Node)) return;
            RequestLeaveFix(record.Node, record.LeftFrame);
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
        /// acks and forwards). <paramref name="playerQuit"/>: the player chose to leave; my record then also says
        /// PlayerQuit (read by the other nodes' notices only, never by a decision). <paramref name="gaveUp"/>: the node
        /// abandoned its game after a hold that went on too long; my record then also says GaveUp (read by the notices,
        /// and by the minimum: a giver is a lost player, see GaveUpLeaver). The quit mark wins if both are passed. The first leave decides.
        /// </summary>
        public void LocalLeft(long nowMicros, bool playerQuit = false, bool gaveUp = false)
        {
            if (IsSpectator || _left) return;
            _left = true;
            _playerQuit = playerQuit;
            _gaveUp = gaveUp && !playerQuit;
            _leftFrame = _log.Frontier(_mySlot);
            _leavesSeen.Add((_o.MyIndex, _leftFrame));
            _leaveSendsLeft = LeaveSends;
            _nextLeave = nowMicros;
            _recordDirty = true;
            SendLeaveIfDue(nowMicros);
            // A coordinator fixes its own slot in its beacons (it holds every frame of it).
            if (IsActingCoordinator && !CalledOff) RequestLeaveFix(_mySlot, _leftFrame);
        }

        /// <summary>
        /// My record, brought up to date, goes to every open path in this call (queued for TryDequeueOutgoing), outside
        /// the status schedule (which is left as it is). For a leave that must be out before the node may die.
        /// </summary>
        public void SendStatusNow(long nowMicros)
        {
            UpdateMyRecord(nowMicros, fresh: Started);
            SendToOpen(BuildStatus());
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
            if (IsActingCoordinator) CoordinatorTick(nowMicros);
            else
            {
                CheckCutOff(nowMicros);
                if (TryTakeOver(nowMicros)) CoordinatorTick(nowMicros);
            }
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
            // A cut-off node publishes no beacon again: not even a repeat of its own.
            if (_beaconDatagram != null && nowMicros >= _nextBeacon && !(CutOff && _beacon?.Coordinator == _o.MyIndex))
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
                    // A term above my place, even only in a record: someone after me has taken over, so I never coordinate again.
                    if (_myPlace >= 0 && record.BeaconTerm > _myPlace) Depose();
                    PushBeaconIfOlder(record);
                    LeaveFromRecord(record);
                }
            }
        }

        /// <summary>
        /// Spec "Taking over": a node whose record holds an older beacon than mine (by term, then generation) gets mine at
        /// once, on its direct path, once per record (only a newer record comes here). So a successor holds what its group
        /// holds within a status interval. After the start only, and never from a cut-off node.
        /// </summary>
        private void PushBeaconIfOlder(MeshNodeStatus record)
        {
            if (!Started || CutOff || _beacon == null || _beaconDatagram == null) return;
            if (!IsOlder(record.BeaconTerm, record.BeaconGeneration, _beacon.Term, _beacon.Generation)) return;
            if (_peerByIndex.TryGetValue(record.Node, out var peer) && peer.Open) Send(peer.Index, _beaconDatagram);
        }

        /// <summary>(term, generation) a is older than b.</summary>
        private static bool IsOlder(byte termA, uint generationA, byte termB, uint generationB) =>
            termA < termB || (termA == termB && generationA < generationB);

        /// <summary>A term above my place was seen: I stop coordinating for good.</summary>
        private void Depose()
        {
            if (_deposed) return;
            _deposed = true;
            _acting = false;
        }

        /// <summary>
        /// A newer beacon (by term, then generation) is kept, applied and forwarded once to every other open path. Its
        /// speaker must be the player at its term's place in the order. A beacon of a lower term than the one held is
        /// ignored whole, its fixes included. A term above my place ends my coordinating for good. The acting
        /// coordinator makes its own.
        /// </summary>
        private void OnBeacon(Peer from, MeshBeaconMessage? b, long nowMicros)
        {
            if (b == null || b.MatchHash != _o.MatchHash) return;
            if (b.Term >= _order.Count || _order[b.Term] != b.Coordinator || b.Coordinator == _o.MyIndex) return;
            if (_beacon != null && b.Term < _beacon.Term) return;
            if (_beacon != null && b.Term == _beacon.Term && b.Generation <= _beacon.Generation) return;
            if (_myPlace >= 0 && b.Term > _myPlace) Depose();
            byte? previousTerm = _beacon?.Term;
            _beacon = b;
            _beaconDatagram = P2PProtocol.Encode(b);
            _recordDirty = true;
            if (previousTerm != b.Term) _nextStatus = nowMicros;   // my record says the new term at once (the handshake)
            ApplyBeacon(b, nowMicros, sameTerm: previousTerm == b.Term);
            foreach (var peer in _peers)
                if (peer.Open && peer != from) Send(peer.Index, _beaconDatagram);
        }

        /// <param name="sameTerm">The beacon held before was of the same term: only then is a change of epoch a re-base (a step).</param>
        private void ApplyBeacon(MeshBeaconMessage b, long nowMicros, bool sameTerm)
        {
            if (Mode == MeshMode.Deciding)
            {
                if (b.Mode == MeshModes.Mesh) SetMode(MeshMode.Mesh, "The coordinator's beacon says mesh.");
                else if (b.Mode == MeshModes.Host) SetMode(MeshMode.Host, "The coordinator's beacon says host.");
                else if (b.Mode == MeshModes.Relay) SetMode(MeshMode.Relay, "The coordinator's beacon says relay.");
            }
            if (b.Mode == MeshModes.CalledOff) CalledOff = true;
            ToldPing = b.ToldPing == MeshBeaconMessage.NoPing ? (short)-1 : (short)Math.Min(b.ToldPing, (ushort)short.MaxValue);
            if (b.Started)
            {
                // A started beacon of the same term whose epoch differs from the one held is a re-base: a started node
                // moves its frame 0 by exactly that difference, at once. Slew compares the epoch with the clock estimate,
                // and both have moved by the same amount, so it neither undoes nor repeats the step. A new term's epoch is
                // on its coordinator's clock: nothing steps, and Slew absorbs the rest.
                long previous = _beaconEpoch;
                bool hadStarted = _beaconStarted;
                _beaconStarted = true;
                _beaconEpoch = b.EpochMicros;
                if (Started && hadStarted && sameTerm && previous != b.EpochMicros)
                {
                    EpochLocalMicros += b.EpochMicros - previous;
                    EpochSteppedMicros += b.EpochMicros - previous;
                }
            }
            EverFrozenMask |= (byte)(b.FreezeMask & ((1 << _o.TeamSlots) - 1));
            for (int slot = 0; slot < _o.TeamSlots; slot++)
            {
                if ((b.FreezeMask & (1 << slot)) == 0 || _log.IsFrozen(slot)) continue;
                _log.Freeze(slot);
                if (slot == _mySlot && !_left && !_log.IsFixed(slot))
                {
                    _frozenWhilePlaying = true;   // dropped by a round: I step down
                    _recordDirty = true;
                }
                _nextStatus = nowMicros;   // report it at once: my status table carries the frozen report
            }
            foreach (var f in b.Final)
                if (f.Slot < _o.TeamSlots) ApplyFix(f.Slot, f.LastFrame);
            TryStart(nowMicros);
        }

        private void ApplyFix(int slot, uint lastFrame)
        {
            if (_log.IsFixed(slot))
            {
                // A fix never moves: one named at another frame than the one I hold means I followed something the
                // match does not have. I keep mine and am out.
                if (_log.FixedAt(slot) != lastFrame) LeaveTheMatch(MeshOutCause.Other);
                return;
            }
            // My own slot fixed while my game did not leave, at whatever frame, or below what my game has been told: frames
            // my game played (or goes on playing) are not the match's. Fixed at exactly my frontier after I left (or I am
            // the coordinator fixing myself), I stay in and feed nothing for it.
            if (slot == _mySlot && (!_left || lastFrame < _log.Frontier(slot))) LeaveTheMatch(MeshOutCause.OwnSlot);
            // Any slot fixed below a frame I already handed my engine: the same, for a node that did not count.
            if (slot != _mySlot && _fed[slot] > lastFrame) LeaveTheMatch(MeshOutCause.Other);
            _log.Fix(slot, lastFrame);
        }

        /// <summary>Latches OutOfMatch (and the first cause, OutOfMatchCause); my record says SteppedDown at once.</summary>
        private void LeaveTheMatch(MeshOutCause cause)
        {
            if (OutOfMatch) return;
            OutOfMatchCause = cause;
            OutOfMatch = true;
            _recordDirty = true;
            _nextStatus = _lastNow;
        }

        private void OnInputs(Peer from, MeshInputsMessage? m, long nowMicros)
        {
            if (m == null || m.MatchHash != _o.MatchHash || m.FromIndex != from.Index) return;
            if (Mode is not (MeshMode.Deciding or MeshMode.Mesh)) return;
            from.LastInputs = nowMicros;   // the hold counts its ack only while these keep coming (DirectPathSilent)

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
            from.OffsetTerm = m.Term;
            if (!m.Reply)
            {
                bool valid = TryOffsetToCoordinator(out var offset);
                Send(from.Index, P2PProtocol.Encode(new MeshTimeMessage(_o.MatchHash, _o.MyIndex, true, m.T1, nowMicros, nowMicros, valid, offset, Term)));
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
            if (IsActingCoordinator)
            {
                if (!CutOff && !CalledOff) RequestLeaveFix(m.FromIndex, m.LastFrame);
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
            if (CutOff) return;   // it decides nothing and publishes no beacon again
            if (Mode == MeshMode.Mesh && !CalledOff)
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
                    CheckMinimumAfterLostLeaves();
                    if (!CutOff && !CalledOff) DetectVanished(nowMicros);
                    if (!CutOff && !CalledOff) RunFreezeRounds(nowMicros);
                    if (!CutOff && !CalledOff) FollowTheSlowest(nowMicros);
                }
            }
            if (CutOff) return;
            if (Mode is MeshMode.Mesh or MeshMode.Host or MeshMode.Relay) PublishBeaconIfChanged();
        }

        /// <summary>
        /// A vanish decision is due when a playing player has been out of contact (InContact) for the vanish limit. While
        /// another playing player has been silent for more than the limit less SettleMicros, nothing is decided: it is heard
        /// again or reaches the limit within that window. Then, with every silent playing player set aside as one,
        /// the minimum (HoldsMinimum) decides: a round freezes all of them, or the match is called off, or this node is
        /// cut off. A silent player that is not playing (its record says its game left) is frozen as before: nobody
        /// playing is dropped, so the minimum is not checked for it.
        /// </summary>
        private void DetectVanished(long nowMicros)
        {
            List<ushort>? silent = null;
            bool settling = false;
            foreach (var p in _o.Players)
            {
                if (p == _mySlot || _log.IsFixed(p) || (_freezeMask & (1 << p)) != 0) continue;
                long silence = SilenceMicros(p, nowMicros);
                if (!Playing(p))
                {
                    if (silence >= _o.VanishMicros) FreezeSlot(p, nowMicros, vanish: false);
                    continue;
                }
                if (silence >= _o.VanishMicros) (silent ??= []).Add(p);
                else if (silence > _o.VanishMicros - SettleMicros) settling = true;
            }
            _settling = settling;
            if (silent == null || settling) return;
            // The silent players are out of contact, so the group already leaves them out.
            if (!HoldsMinimum(null)) return;
            foreach (var p in silent) FreezeSlot(p, nowMicros, vanish: true);
        }

        /// <summary>How long since the player was last in contact (InContact); before the start, 0.</summary>
        private long SilenceMicros(ushort p, long nowMicros)
        {
            if (!Started) return 0;
            long last = Math.Max(_startedAt, _lastNewFrame[p]);
            if (_recordArrived.TryGetValue(p, out var arrived)) last = Math.Max(last, arrived);
            if (_peerByIndex.TryGetValue(p, out var peer) && peer.Open) last = Math.Max(last, peer.LastHeard);
            return Math.Max(0, nowMicros - last);
        }

        private int GroupWithout(IReadOnlyCollection<ushort>? without)
        {
            int group = 0;
            foreach (var p in _o.Players)
            {
                if (without != null && without.Contains(p)) continue;
                if (Playing(p) && InContact(p)) group++;
            }
            return group;
        }

        /// <summary>
        /// The players who left cleanly: a record that says its game left and not that it stepped down, or a slot fixed at
        /// the frame its leave named; never a slot fixed by a round that dropped a playing player, nor a node whose record
        /// says it stepped down (cut off, out of the match), nor a player whose leave carries the give-up mark
        /// (GaveUpLeaver). A player whose record carries the quit mark is one even when the record also says it stepped
        /// down: the quit came first (the first leave decides the mark), and a quit counts whatever its node does after.
        /// This node counts when its own game left that way.
        /// </summary>
        private int CleanLeavers()
        {
            int count = 0;
            foreach (var p in _o.Players)
            {
                if ((_vanishFixed & (1 << p)) != 0) continue;
                bool left, steppedDown;
                if (p == _o.MyIndex)
                {
                    left = _left;
                    steppedDown = SteppedDown;
                }
                else if (_table.TryGetValue(p, out var record))
                {
                    left = (record.State & MeshState.GameLeft) != 0;
                    steppedDown = (record.State & MeshState.SteppedDown) != 0 && !QuitLeaver(p);
                }
                else
                {
                    left = steppedDown = false;
                }
                if (steppedDown || GaveUpLeaver(p)) continue;
                if (left || (_fixedByLeave & (1 << p)) != 0) count++;
            }
            return count;
        }

        /// <summary>
        /// A player whose leave carries the give-up mark (its node gave up
        /// on a game held too long) is a lost player for the minimum, never one who left cleanly. Myself from my own leave;
        /// another player from the newest record held of it. A quit or an unmarked leave is not one.
        /// </summary>
        private bool GaveUpLeaver(ushort p)
        {
            if (p == _o.MyIndex) return _left && _gaveUp;
            return _table.TryGetValue(p, out var record)
                   && (record.State & (MeshState.GameLeft | MeshState.GaveUp)) == (MeshState.GameLeft | MeshState.GaveUp);
        }

        /// <summary>
        /// A player lost by its own leave: its leave carries the give-up mark (GaveUpLeaver), or another player whose
        /// record says it stepped down (cut off or out of the match: it kicked its own game and left while the others
        /// still heard it, so it never vanished for them) and does not carry the quit mark (QuitLeaver: its player quit
        /// before its node stepped down, and a quit counts toward the minimum whatever its node does after).
        /// </summary>
        private bool LostLeaver(ushort p) =>
            GaveUpLeaver(p)
            || (p != _o.MyIndex && _table.TryGetValue(p, out var record) && (record.State & MeshState.SteppedDown) != 0
                && !QuitLeaver(p));

        /// <summary>
        /// Another player whose newest record held carries the quit mark (its game left because its player quit). The
        /// first leave decides the mark, so with SteppedDown it is always a quit followed by a step-down, never a cut-off.
        /// </summary>
        private bool QuitLeaver(ushort p) =>
            p != _o.MyIndex && _table.TryGetValue(p, out var record)
            && (record.State & (MeshState.GameLeft | MeshState.PlayerQuit)) == (MeshState.GameLeft | MeshState.PlayerQuit);

        /// <summary>A bit per slot whose settled lost leave the minimum has been checked for (by this coordinator).</summary>
        private byte _lostLeavesChecked;

        /// <summary>
        /// Coordinator, after the start: when the leave of a lost player (LostLeaver) is settled (its slot fixed and the
        /// mark held, in either order), the minimum is checked as at a vanish decision: a group of at least 2 that, with
        /// the players who left cleanly, makes the minimum plays on; anything less calls the match off for everyone still
        /// playing. Never cut off here: nobody is out of contact, the players are gone because they left.
        /// </summary>
        private void CheckMinimumAfterLostLeaves()
        {
            bool due = false;
            foreach (var p in _o.Players)
            {
                byte bit = (byte)(1 << p);
                if ((_lostLeavesChecked & bit) != 0 || !_log.IsFixed(p) || !LostLeaver(p)) continue;
                _lostLeavesChecked |= bit;
                due = true;
            }
            if (!due) return;
            int group = Group;
            if (group >= 2 && group + CleanLeavers() >= Needed) return;
            CalledOff = true;
        }

        /// <summary>The minimum: MinPlayers, and more than half of the players the match started with.</summary>
        public int MinimumPlayers => Needed;

        /// <summary>The minimum: MinPlayers, and more than half of the players the match started with.</summary>
        private int Needed => Math.Max(_o.MinPlayers, _o.Players.Count / 2 + 1);

        /// <summary>
        /// The rule after a loss, with the players in <paramref name="without"/> dropped as well: a node with no other
        /// playing player in contact (playing itself or not) is cut off; otherwise a group of at least 2 that, with the players who left cleanly, makes the
        /// minimum goes on (true); anything less calls the match off. Latches CutOff or CalledOff when it returns false.
        /// </summary>
        private bool HoldsMinimum(IReadOnlyCollection<ushort>? without)
        {
            int group = GroupWithout(without);
            // No other playing player in contact: cut off, whether or not my own game still plays (a coordinator whose
            // game left and that then hears nobody steps down; it does not call the match off for everyone).
            int others = group - (Playing(_o.MyIndex) ? 1 : 0);
            if (others <= 0)
            {
                LatchCutOff(_lastNow);
                return false;
            }
            if (group >= 2 && group + CleanLeavers() >= Needed) return true;
            CalledOff = true;
            return false;
        }

        /// <summary>
        /// Not the coordinator: the same contact arithmetic, only to find myself cut off. Due when another playing player
        /// has been silent for the limit and none of the others is in contact (the group is me alone).
        /// </summary>
        private void CheckCutOff(long nowMicros)
        {
            if (!Started || Mode != MeshMode.Mesh || IsSpectator || CutOff || CalledOff) return;
            bool due = false;
            foreach (var p in _o.Players)
                if (p != _mySlot && Playing(p) && SilenceMicros(p, nowMicros) >= _o.VanishMicros) due = true;
            // Whether or not my own game still plays (as HoldsMinimum): cut off when no other playing player is in contact.
            if (due && Group - (Playing(_o.MyIndex) ? 1 : 0) <= 0) LatchCutOff(nowMicros);
        }

        /// <summary>
        /// Spec "Taking over": the node at place k takes the role when the match has started; it is not out of the match,
        /// not cut off, not called off, never saw a higher term, and its own slot is not frozen; every node placed from the
        /// term it holds up to its own place has stepped down (its record says so) or has been out of contact for the
        /// vanish limit (a node placed below the term held was deposed for good and blocks nobody); at least one other
        /// playing player is in contact with it, and not doubtful (not within SettleMicros of the limit: a deaf node's
        /// silences end a heartbeat or a status interval apart, and a deaf node must never publish a higher term); and the
        /// beacon it holds is at least as new as the one any member of its group reports holding. It then publishes a
        /// beacon of term k carrying forward everything it holds, and makes every coordinator decision from then on.
        /// </summary>
        private bool TryTakeOver(long nowMicros)
        {
            if (!Started || Mode != MeshMode.Mesh || IsSpectator || _myPlace <= 0 || _deposed || SteppedDown || CalledOff) return false;
            if (_beacon == null || _myPlace <= _beacon.Term || _log.IsFrozen(_mySlot)) return false;
            for (int place = _beacon.Term; place < _myPlace; place++)
            {
                ushort earlier = _order[place];
                bool steppedDown = _table.TryGetValue(earlier, out var record) && (record.State & MeshState.SteppedDown) != 0;
                if (!steppedDown && SilenceMicros(earlier, nowMicros) < _o.VanishMicros) return false;
            }
            bool someoneHeard = false;
            foreach (var p in _o.Players)
            {
                if (p == _o.MyIndex || !Playing(p) || !InContact(p)) continue;
                if (_table.TryGetValue(p, out var record) && IsOlder(_beacon.Term, _beacon.Generation, record.BeaconTerm, record.BeaconGeneration))
                    return false;   // a member of my group holds a newer beacon: it reaches me within a status interval
                if (SilenceMicros(p, nowMicros) <= _o.VanishMicros - SettleMicros) someoneHeard = true;
            }
            if (!someoneHeard) return false;
            TakeOver(nowMicros);
            return true;
        }

        /// <summary>
        /// Carries forward what the beacon held says (mode, started, told ping, the fixes, the freeze bits of the slots held
        /// frozen and not fixed), rebuilds the pending leaves from the records held and the leaves seen, and publishes the
        /// first beacon of my term (a generation above the one held). Its epoch is my own frame 0: a change of term steps
        /// nobody's clock, and their Slew absorbs the rest. An inherited round is a vanish round unless its slot's player
        /// left cleanly; it starts again here (the counted nodes report again, at my term).
        /// </summary>
        private void TakeOver(long nowMicros)
        {
            _acting = true;
            _finals.Clear();
            _freezeMask = 0;
            for (int slot = 0; slot < _o.TeamSlots; slot++)
            {
                byte bit = (byte)(1 << slot);
                _waitingForFrames[slot] = long.MinValue;
                bool leftCleanly = _table.TryGetValue((ushort)slot, out var record)
                                   && (record.State & (MeshState.GameLeft | MeshState.SteppedDown)) == MeshState.GameLeft;
                if (_log.IsFixed(slot))
                {
                    _finals[(byte)slot] = _log.FixedAt(slot);
                    if ((EverFrozenMask & bit) == 0) _fixedByLeave |= bit;
                    else if (!leftCleanly) _vanishFixed |= bit;
                    continue;
                }
                if (!_log.IsFrozen(slot)) continue;
                _freezeMask |= bit;
                EverFrozenMask |= bit;
                _freezeBegan[slot] = nowMicros;
                if (!leftCleanly) _vanishRounds |= bit;
            }

            // Pending leaves: every record held that says its game left, the leaves seen, and my own.
            foreach (var (node, record) in _table)
                if (node != _o.MyIndex && _players.Contains(node) && (record.State & MeshState.GameLeft) != 0)
                    RequestLeaveFix(node, record.LeftFrame);
            foreach (var (node, lastFrame) in _leavesSeen)
                if (node != _o.MyIndex && _players.Contains(node)) RequestLeaveFix(node, lastFrame);
            if (_left) RequestLeaveFix(_mySlot, _leftFrame);

            // Lag reports held may predate the last move of the clock: the same guard as after a move of my own.
            _lastRebaseAt = nowMicros;
            foreach (var p in _o.Players)
                _seqAtRebase[p] = _table.TryGetValue(p, out var held) ? held.Seq : 0;

            _beaconStarted = true;
            _beaconEpoch = EpochLocalMicros;
            _recordDirty = true;
            _nextStatus = nowMicros;
            PublishBeaconIfChanged();
        }

        private void LatchCutOff(long nowMicros)
        {
            if (CutOff) return;
            int others = 0;
            foreach (var p in _o.Players)
                if (p != _o.MyIndex && Playing(p)) others++;
            CutOff = true;
            MatchOverAtCutOff = others < 2 || others + CleanLeavers() < Needed;
            _recordDirty = true;
            _nextStatus = nowMicros;   // my record says SteppedDown at once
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
            // While a round drops a playing player, the minimum must hold throughout (a counted node that steps down or is
            // lost meanwhile ends it), except while a vanish decision is settling: that decision comes first.
            if ((_freezeMask & _vanishRounds) != 0 && !_settling && !HoldsMinimum(null)) return;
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
                    // The handshake: a frozen report counts only from a record that holds this round's term (mine).
                    if (ReportsFrozen(p, slot, out var frontier) && _table[p].BeaconTerm == _myPlace)
                    {
                        reports.Add((p, frontier));
                        target = Math.Max(target, frontier);
                        continue;
                    }
                    if (!late) everyoneReported = false;
                    else (toFreeze ??= []).Add(p);
                }
                if (toFreeze != null)
                {
                    // Frozen in turn only while the rule still holds without them; otherwise called off or cut off.
                    if (!HoldsMinimum(toFreeze)) return;
                    foreach (var p in toFreeze) FreezeSlot(p, nowMicros, vanish: Playing(p));
                }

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
                    var ahead = reports.Where(r => r.Frontier > held).Select(r => r.Node).ToList();
                    if (!HoldsMinimum(ahead)) return;
                    foreach (var node in ahead) FreezeSlot(node, nowMicros, vanish: Playing(node));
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
            byte mode = CalledOff ? MeshModes.CalledOff : Mode switch { MeshMode.Mesh => MeshModes.Mesh, MeshMode.Relay => MeshModes.Relay, _ => MeshModes.Host };
            ushort told = ToldPing < 0 ? MeshBeaconMessage.NoPing : (ushort)ToldPing;
            long epoch = _beaconStarted ? _beaconEpoch : 0;
            var finals = _finals.Select(f => new MeshFinal(f.Key, f.Value)).ToList();
            byte term = (byte)_myPlace;
            var b = _beacon;
            if (b != null && b.Term == term && b.Mode == mode && b.Started == _beaconStarted && b.EpochMicros == epoch && b.ToldPing == told
                && b.FreezeMask == _freezeMask && b.Final.SequenceEqual(finals))
                return;
            // A new term's first beacon has a generation above the one held (its predecessor's).
            _beacon = new MeshBeaconMessage(_o.MatchHash, _o.MyIndex, (b?.Generation ?? 0) + 1, mode, _beaconStarted, epoch, told, _freezeMask, finals, term);
            _beaconDatagram = P2PProtocol.Encode(_beacon);
            _recordDirty = true;
            SendToOpen(_beaconDatagram);
            // The repeat follows the new beacon's interval (100 ms once a freeze is in it), not the one already scheduled.
            _nextBeacon = Math.Min(_nextBeacon, _lastNow + BeaconInterval());
        }

        // ── Clock and start ──

        /// <summary>
        /// The acting coordinator's clock minus mine: direct while the coordinator's direct path is not silent
        /// (DirectPathSilent; always before the start); else through a peer whose own direct path is not silent and that
        /// reports its own offset for the term I follow (an offset to another term's coordinator is not used); and only
        /// when no peer offers one, the direct offset as it stood when the path went silent. The direct offset has no age
        /// limit, so a node cut from the coordinator would otherwise run on with it frozen at the cut. The epoch follows
        /// whichever is used only by Slew, so a switch between the two moves it by at most 500 us per second.
        /// </summary>
        private bool TryOffsetToCoordinator(out long offset)
        {
            offset = 0;
            ushort coordinator = ActingCoordinator;
            if (coordinator == _o.MyIndex) return true;
            bool hasDirect = _clock.TryOffset(coordinator, out long direct);
            bool directSilent = Started && _peerByIndex.TryGetValue(coordinator, out var toCoordinator)
                && (!toCoordinator.Open || DirectPathSilent(toCoordinator));
            if (hasDirect && !directSilent)
            {
                offset = direct;
                return true;
            }
            byte term = Term;
            foreach (var peer in _peers)
            {
                if (peer.Index == coordinator || !peer.Open || DirectPathSilent(peer) || !peer.OffsetValid || peer.OffsetTerm != term
                    || !_clock.TryOffset(peer.Index, out var toPeer)) continue;
                offset = toPeer + peer.OffsetToCoordinator;
                return true;
            }
            offset = direct;
            return hasDirect;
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
            if (!IsActingCoordinator || !Started || laterByMicros <= 0) return;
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
            if (!Started) return;
            if (IsActingCoordinator)
            {
                _slewFrom = nowMicros;   // my own clock is the epoch's; a node deposed later slews from then, not from its start
                return;
            }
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
            if (_left && _playerQuit) state |= MeshState.PlayerQuit;
            if (_left && _gaveUp) state |= MeshState.GaveUp;
            if (SteppedDown) state |= MeshState.SteppedDown;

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
            uint leftFrame = _left ? _leftFrame : 0;
            byte beaconTerm = _beacon?.Term ?? 0;
            uint beaconGeneration = _beacon?.Generation ?? 0;

            var old = _myRecord;
            if (!fresh && old.Seq > 0 && old.State == state && old.WinningTeam == _winningTeam && old.Paths.SequenceEqual(paths)
                && old.FrozenMask == frozenMask && old.FrozenFrontiers.SequenceEqual(frozenFrontiers) && old.LagFrames == lag
                && old.LeftFrame == leftFrame && old.BeaconTerm == beaconTerm && old.BeaconGeneration == beaconGeneration) return;
            _myRecord = new MeshNodeStatus(_o.MyIndex, old.Seq + 1, state, _winningTeam, paths, frozenMask, frozenFrontiers, lag, leftFrame,
                beaconTerm, beaconGeneration);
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

        /// <summary>A record's encoded size: node, seq, state, winning team, paths, frozen report, lag, then the left frame (4), the beacon term (1) and generation (4).</summary>
        private static int RecordBytes(MeshNodeStatus r) => 2 + 4 + 1 + 1 + 1 + 5 * r.Paths.Count + 1 + 4 * r.FrozenFrontiers.Count + 2 + 4 + 1 + 4;

        private byte[] BuildTimeRequest(long nowMicros)
        {
            bool valid = TryOffsetToCoordinator(out var offset);
            return P2PProtocol.Encode(new MeshTimeMessage(_o.MatchHash, _o.MyIndex, false, nowMicros, 0, 0, valid, offset, Term));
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
                // After my game left, the rest of my slot (from the peer's ack up to the frame it left at) in as many
                // runs as fit, not only the first 30: a node that hears no acks still delivers its last frames.
                uint after = to.Acks[_mySlot];
                do
                {
                    after = AddRun(to, _mySlot, after, runs, ref budget);
                } while (_left && after < _log.Frontier(_mySlot) && budget > 0 && runs.Count < MaxRunsPerDatagram);
                foreach (var p in _o.Players)
                    if (p != _mySlot && runs.Count < MaxRunsPerDatagram) AddRun(to, p, to.Acks[p], runs, ref budget);
            }
            return P2PProtocol.Encode(new MeshInputsMessage(_o.MatchHash, _o.MyIndex, acks, frozen, runs));
        }

        /// <summary>Up to 30 frames of the slot after <paramref name="after"/>; returns the last frame added (after itself when none).</summary>
        private uint AddRun(Peer to, int slot, uint after, List<MeshRun> runs, ref int budget)
        {
            if (budget <= 0 || slot == to.Index) return after;
            uint frontier = _log.Frontier(slot);
            if (frontier <= after) return after;
            int count = (int)Math.Min((uint)Math.Min(MaxFramesPerRun, budget), frontier - after);
            var values = new uint[count];
            _log.CopyRun(slot, after, values);
            runs.Add(new MeshRun((byte)slot, 0, after + 1, values));
            budget -= count;
            return after + (uint)count;
        }

        private void SendLeaveIfDue(long nowMicros)
        {
            if (_leaveSendsLeft <= 0 || nowMicros < _nextLeave) return;
            SendToOpen(P2PProtocol.Encode(new MeshLeaveMessage(_o.MatchHash, _o.MyIndex, _leftFrame)));
            _leaveSendsLeft--;
            _nextLeave = nowMicros + LeaveIntervalMicros;
        }
    }

    /// <summary>Another player as a mesh session holds it now (MeshSession.Facts); read by the notices only.</summary>
    public readonly record struct MeshPlayerFacts(bool HasRecord, bool Fixed, bool Frozen, bool EverFrozen, bool GameLeft,
        bool SteppedDown, bool PlayerQuit, bool GaveUp, bool ReportedEnd, long SilenceMicros);

    /// <summary>
    /// Why a session is out of the match. OwnSlot: this node's slot was fixed while its game had not left, or below what
    /// its game was told. Other: another slot fixed below a frame already handed to the engine, or a beacon naming
    /// another frame for a fix already held.
    /// </summary>
    public enum MeshOutCause : byte { None = 0, OwnSlot = 1, Other = 2 }
}
