// MatchState.cs
using System;
using System.Collections.Concurrent;
using OVS.Rollback.Core;
using OVS.Rollback.Interfaces;

namespace OVS.Rollback.Models
{
    public class MatchState
    {
        public readonly object Lock = new();

        // ── Match identification ──
        public string MatchId { get; set; } = "";
        public string Key { get; set; } = "";

        // ── Players ──
        public ConcurrentDictionary<string, PlayerInfo> Players { get; } = new();

        // ── Match configuration ──
        public uint DurationInFrames { get; set; }
        public float TickIntervalMs { get; set; }
        public uint CurrentFrame { get; set; }
        public int MaxPlayers { get; set; }

        // Wire-protocol slot count: number of team-side player slots that appear
        // in PlayerInput packets. Equals MaxPlayers minus spectator slots. Set
        // once at match creation from the static match config, NOT derived from
        // the live Players dict — spectators joining mid-handshake must not
        // change the wire format.
        public int TeamSlotCount { get; set; }
        public int NumSpectators
        {
            get {
                if (null == Players || Players.IsEmpty)
                {
                    return 0;
                }

                int count = 0;
                foreach (var player in Players.Values)
                {
                    if (player.IsSpectator)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public int ActualPlayers => Players.Count - NumSpectators;

        // ── Bots: filled in from match config at /ovs_register time. Bots
        //    occupy PlayerIndex slots but never UDP-connect, so we exclude
        //    them from ready-checks and from input-buffering iteration.
        public int NumBots { get; set; }
        public HashSet<int> BotIndices { get; set; } = new();

        // ── Spectators: the config's spectator entries, in config order. Every game
        //    client connects as 8888 whatever its slot (and a config may number them
        //    all 8888), so an entry is claimed by the first endpoint to take it, not
        //    looked up by index (ClaimSpectatorEntry).
        public OvsPlayer[] SpectatorEntries
        {
            get => _spectatorEntries;
            set { lock (_spectatorClaimsLock) { _spectatorEntries = value; _spectatorClaims = new string?[value.Length]; } }
        }
        private OvsPlayer[] _spectatorEntries = [];
        private string?[] _spectatorClaims = [];
        private readonly object _spectatorClaimsLock = new();

        /// <summary>
        /// The config entry of the spectator at <paramref name="endPointKey"/>: the one it claimed before (a reconnect from the
        /// same address keeps it), else the first entry no other endpoint holds. Null when every entry is taken. A client whose
        /// address changes claims another entry; its old one stays taken.
        /// </summary>
        public OvsPlayer? ClaimSpectatorEntry(string endPointKey)
        {
            lock (_spectatorClaimsLock)
            {
                int free = -1;
                for (int i = 0; i < _spectatorClaims.Length; i++)
                {
                    if (_spectatorClaims[i] == endPointKey) return _spectatorEntries[i];
                    if (free < 0 && _spectatorClaims[i] is null) free = i;
                }
                if (free < 0) return null;
                _spectatorClaims[free] = endPointKey;
                return _spectatorEntries[free];
            }
        }

        // ── Per-player-slot input history: frame → input value ──
        public List<ConcurrentDictionary<uint, uint>> Inputs { get; set; } = [];

        // ── Desync detection: frame → (playerIndex → checksum) ──
        public ConcurrentDictionary<uint, ConcurrentDictionary<int, uint>> FrameChecksums { get; } = new();

        // ── Highest frame where every active (non-spectator, non-bot, connected)
        //    player agreed on the checksum. Echoed to clients as ChecksumAckFrame,
        //    which the client only stores (+1) as a statistic; it does not free any
        //    history or change what the client sends. ──
        private uint _lastVerifiedFrame;
        public uint LastVerifiedFrame => Volatile.Read(ref _lastVerifiedFrame);
        public void TryAdvanceVerifiedFrame(uint frame)
        {
            uint current = Volatile.Read(ref _lastVerifiedFrame);
            while (frame > current)
            {
                uint observed = Interlocked.CompareExchange(ref _lastVerifiedFrame, frame, current);
                if (observed == current) break;
                current = observed;
            }
        }

        // ── Highest frame fully evaluated by checksum processing (verified or
        //    desynced). Prevents re-buffering/re-evaluating completed frames and
        //    anchors pruning even when desyncs stall LastVerifiedFrame. ──
        private uint _lastHandledChecksumFrame;
        public uint LastHandledChecksumFrame => Volatile.Read(ref _lastHandledChecksumFrame);
        public void TryAdvanceHandledChecksumFrame(uint frame)
        {
            uint current = Volatile.Read(ref _lastHandledChecksumFrame);
            while (frame > current)
            {
                uint observed = Interlocked.CompareExchange(ref _lastHandledChecksumFrame, frame, current);
                if (observed == current) break;
                current = observed;
            }
        }

        // ── MatchResult comparison happens once per match ──
        private int _matchResultsCompared;
        public bool TryMarkMatchResultsCompared() => Interlocked.Exchange(ref _matchResultsCompared, 1) == 0;

        // ── Sequence & ping tracking ──
        public uint SequenceCounter { get; set; } = uint.MaxValue;
        public uint PingPhaseCount { get; set; }
        public uint PingPhaseTotal { get; set; }

        // ── Ping phase timer (prevents GC) ──
        public System.Threading.Timer? PingPhaseTimer { get; set; }

        // ── Ping phase idempotence: 0 = not started, 1 = started ──
        private int _pingPhaseStarted;
        /// <summary>
        /// True the first time it is called; false on every subsequent call.
        /// Ensures StartPingPhase runs exactly once per match even when multiple
        /// connection packets arrive simultaneously.
        /// </summary>
        public bool TryStartPingPhase() => Interlocked.CompareExchange(ref _pingPhaseStarted, 1, 0) == 0;

        // ── PlayersConfiguration broadcast idempotence: 0 = not sent, 1 = sent ──
        private int _playersConfigurationBroadcast;
        /// <summary>
        /// True the first time it is called; false on every subsequent call.
        /// Ensures PlayersConfiguration is broadcast exactly once per match.
        /// </summary>
        public bool TryBroadcastPlayersConfiguration() =>
            Interlocked.CompareExchange(ref _playersConfigurationBroadcast, 1, 0) == 0;

        /// <summary>PlayersConfiguration has been broadcast (TryBroadcastPlayersConfiguration has returned true once).</summary>
        public bool PlayersConfigurationBroadcast => Volatile.Read(ref _playersConfigurationBroadcast) == 1;

        // ── Tick loop control ──
        private int _tickRunning;
        public bool IsTickRunning => Volatile.Read(ref _tickRunning) == 1;
        public bool TryStartTick() => Interlocked.CompareExchange(ref _tickRunning, 1, 0) == 0;
        public void StopTick() => Volatile.Write(ref _tickRunning, 0);

        // ── Mesh mode (RollbackServer.ConfigureMesh); null for every other match ──
        private MeshMatchState? _mesh;
        public MeshMatchState? Mesh => Volatile.Read(ref _mesh);

        /// <summary>Hangs <paramref name="mesh"/> on the match unless one already hangs there; returns the one that does.</summary>
        internal MeshMatchState AttachMesh(MeshMatchState mesh)
        {
            var existing = Interlocked.CompareExchange(ref _mesh, mesh, null) ?? mesh;
            existing.Match = this;
            return existing;
        }

        // ── NEW: Pre-allocated tick workspace (object pooling) ──
        public TickWorkspace? Workspace { get; set; }

        // ── Input records (RollbackServer.InputRecordDirectory), by path; only this match's tick thread uses them ──
        private Dictionary<string, InputRecord>? _inputRecords;

        /// <summary>
        /// The record of what is sent to <paramref name="player"/>, created on first use as
        /// <c>&lt;directory&gt;/&lt;matchId&gt;.&lt;playerIndex&gt;.inputs</c> (a spectator:
        /// <c>&lt;matchId&gt;.spec&lt;port&gt;.inputs</c>), and cached on the player. A record that failed to open is
        /// kept (off), so it is not retried every tick.
        /// </summary>
        internal InputRecord InputRecordFor(PlayerInfo player, string directory, Microsoft.Extensions.Logging.ILogger? logger)
        {
            string id = string.Join('_', MatchId.Split(Path.GetInvalidFileNameChars()));
            string name = player.IsSpectator
                ? $"{id}.spec{player.EndPoint?.Port}.inputs"
                : $"{id}.{player.PlayerIndex}.inputs";
            string path = Path.Combine(directory, name);
            _inputRecords ??= [];
            if (!_inputRecords.TryGetValue(path, out var record))
            {
                record = new InputRecord(path, TeamSlotCount, logger);
                _inputRecords[path] = record;
            }
            return player.InputRecord = record;
        }

        internal void FlushInputRecords()
        {
            if (_inputRecords == null) return;
            foreach (var record in _inputRecords.Values) record.Flush();
        }

        internal void CloseInputRecords()
        {
            if (_inputRecords == null) return;
            foreach (var record in _inputRecords.Values) record.Dispose();
            _inputRecords = null;
        }
    }
}
