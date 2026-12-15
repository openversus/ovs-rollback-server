// Node.cs
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OVS.Rollback.Common;
using OVS.Rollback.Configuration;
using OVS.Rollback.Core;
using OVS.Rollback.Models;
using OVS.Rollback.P2P;
using OVS.Rollback.Utils;

namespace OVS.Rollback.Node
{
    /// <summary>
    /// One UDP socket, shared three ways: the local game talks to it as its rollback server (over loopback), peers'
    /// nodes talk to it with the P2P protocol and, once a path is open, with game traffic, and the rendezvous
    /// answers registrations on it. The game's first NewConnection names the match; the match config names the
    /// host; the host's node runs the engine for everyone, every other node forwards its game to the host.
    /// </summary>
    internal sealed class Node : IAsyncDisposable
    {
        /// <summary>Mesh: this node's engine serves its own game, and the other slots come from the mesh session.</summary>
        private enum Role { Unknown, Host, Forwarder, Mesh }

        private enum Phase
        {
            /// <summary>Fetching the match config to learn the role.</summary>
            Resolving,
            /// <summary>
            /// Registering with the rendezvous and probing peers. The local game's datagrams are dropped meanwhile
            /// (it resends NewConnection every ~22 ms for 45 s), so that the fallback decision, when it comes, is
            /// the same for every node: a host whose game were already on the local engine could not follow its
            /// guest to the relay.
            /// </summary>
            Punching,
            /// <summary>Host: every expected path open, serving. Forwarder: forwarding to the host's open path, or to the relay.</summary>
            Serving,
            /// <summary>No path and no relay: nothing can be done for this match.</summary>
            Stuck
        }

        private sealed class Session(string matchId, string key, ushort myIndex, TimeSpan now)
        {
            public readonly string MatchId = matchId;
            public readonly string Key = key;
            /// <summary>The index the game connected with; the engine (the host's, or the relay) sees only this one.</summary>
            public readonly ushort GameIndex = myIndex;
            /// <summary>This node's index among the nodes: the game's, until the rendezvous gives a spectator its own (OnPeers).</summary>
            public ushort MyIndex = myIndex;
            public readonly ulong Hash = P2PProtocol.HashMatch(matchId, key);
            public readonly TimeSpan Started = now;
            public Phase Phase = Phase.Resolving;
            public Role Role = Role.Unknown;
            public ushort HostIndex = PeersMessage.NoHost;
            public OVSMatchConfig? Config;
            public Task<ConfigAnswer>? ConfigFetch;
            public readonly Dictionary<ushort, PeerPath> Peers = [];
            public HashSet<ushort> Expected = [];
            public IPEndPoint? GameEndPoint;
            public IPEndPoint? Target;          // forwarder: where the game's datagrams go
            public bool TargetIsRelay;
            public IPEndPoint? Relay;
            public Task<IPEndPoint?>? RelayLookup;
            /// <summary>FallBack has run: the match is on the relay (or waits for the server to name it) and stays there.</summary>
            public bool FellBack;
            public IPEndPoint? PublicEndPoint;
            public TimeSpan NextRegister;
            public TimeSpan LastGame = now;
            public bool PeersComplete;
            public bool GameDisconnecting;
            /// <summary>When the game last sent play traffic (an Input or a MatchResult), in NowMicros; -1 before any. Not LastGame: acks and quality data move that in every state.</summary>
            public long GameLastPlayMicros = -1;
            /// <summary>The game sent a Disconnecting with a reason other than 0 in this session (its own session failed).</summary>
            public bool GameFailedDisconnecting;
            public bool HeardFromTarget;       // forwarder: a game datagram has come back from its target
            public bool NotifyFallback;         // was the host and fell back: tell the peers on open paths
            public TimeSpan NoticesUntil, NextNotice;

            // Spectators in the host design: each logged once.
            public bool ServedWithoutSpectatorLogged, SpectatorGaveUpLogged;

            // ── Mesh. Eligible: a path to every node and a MeshSession, until the verdict. ──
            public bool Eligible;
            /// <summary>Null when the match is not eligible, after a verdict other than Mesh (the coordinator keeps it for Host), or before a spectator's index is known.</summary>
            public MeshSession? Mesh;
            /// <summary>Set when the node fell back on a Relay verdict: until then the session only ticks and sends (its Relay beacon repeats for a node that missed it), then it is dropped.</summary>
            public TimeSpan? MeshLingerUntil;
            /// <summary>The verdict has been acted on (or the mesh was dropped): the host-design transitions run as today.</summary>
            public bool MeshActed;
            public bool MeshGameConnected, MeshGameReady;
            public int MeshWinningTeam = -1;
            public bool MeshEngineStarted;
            public long MeshEpochMicros;
            public short MeshToldPing = -1;
            /// <summary>The told ping last logged at Information; short.MinValue: none yet.</summary>
            public short MeshToldPingLogged = short.MinValue;
            /// <summary>This match's frame time in microseconds (the engine's tick interval for it).</summary>
            public long MeshFrameMicros;
            /// <summary>The session's EpochSteppedMicros as last logged.</summary>
            public long MeshEpochStepped;
            public uint MeshHoldFrontier = uint.MaxValue;
            public bool MeshLeft;
            public TimeSpan MeshLeftAt;
            public TimeSpan? MeshFixedAt;
            /// <summary>Kicked (cut off, called off, out of the match) or held too long: the game's datagrams are no longer delivered, and AbandonMesh has been called.</summary>
            public bool MeshStopServing;
            /// <summary>This match's vanish limit in microseconds, as given to the session.</summary>
            public long MeshVanishMicros;
            /// <summary>Whether the game is kicked, decided once (MeshNodeRules.KickGame) when the first of cut off, called off or out of the match is seen; null before.</summary>
            public bool? MeshKick;
            /// <summary>Cut off, called off and out of the match, each acted on once.</summary>
            public bool MeshCutOffActed, MeshCalledOffActed, MeshOutOfMatchActed;
            /// <summary>When the call-off was acted on: the session ends two seconds later (its beacon repeated), like a finished match.</summary>
            public TimeSpan? MeshCalledOffAt;
            /// <summary>The end-of-match notice has been posted (MeshNodeRules.PostEndOfMatch): once per session.</summary>
            public bool MeshEndPosted;
            /// <summary>The acting coordinator as last seen; null before the first look.</summary>
            public ushort? MeshCoordinatorSeen;
            public TimeSpan NextHoldSample, HoldSince;
            public bool InHold;
            public uint HoldLargestGap;
            /// <summary>Freeze bits as last polled, and the slots whose fix has been logged.</summary>
            public byte MeshFreezeLast, MeshFixedLogged;
            /// <summary>Carried player bits as last polled, and those whose "carried" line was logged (a fixed player's is not).</summary>
            public byte MeshCarriedLast, MeshCarriedLogged;

            // ── In-match notices (MeshNoticeRules) ──
            /// <summary>
            /// The other players decided for this match: a Left or LostConnection notice was sent about them, or they gave
            /// up waiting (MeshNoticeRules.IsGiveUpLeave: no notice, ever). Nothing more about them this match.
            /// </summary>
            public readonly HashSet<ushort> NoticeAnnounced = [];
            /// <summary>When each other player was first seen out of the match (fixed, left or stepped down), in NowMicros.</summary>
            public readonly Dictionary<ushort, long> NoticeOutSince = [];
            /// <summary>This player's own end has been explained (once per match).</summary>
            public bool NoticeOwnEndExplained;
            /// <summary>This player was told its own game froze (notice 10, MeshNoticeRules.IsOwnFreeze; once per match).</summary>
            public bool NoticeOwnFreezeTold;
            /// <summary>The engine's hold is on (MeshHeldSeconds above 0), this hold was announced, and the slots fixed when it began.</summary>
            public bool NoticeHoldOn, NoticeHoldAnnounced;
            public byte NoticeHoldFixedAtStart;
            /// <summary>Each other mesh player's frontier here when this hold began (MeshSession.FrontierOf); empty while no hold is on.</summary>
            public readonly Dictionary<ushort, uint> NoticeHoldFrontierAtStart = [];
        }

        /// <summary>An engine event of a mesh match, queued from the engine's threads and handled on the node's loop thread.</summary>
        private sealed record MeshEngineEvent(MeshEngineEventKind Kind, string MatchId, uint Start = 0, uint[]? Words = null, bool Ready = false, int Team = -1);

        private enum MeshEngineEventKind { Inputs, Ready, Result, Gone }

        /// <summary>A match config fetch: the config when the server sent one this node trusts; why not, when it sent one it does not.</summary>
        private sealed record ConfigAnswer(OVSMatchConfig? Config, string? Rejected);

        /// <summary>A told-ping change at least this far (ms) from the last value logged is logged; a smaller one is not.</summary>
        private const int MeshToldPingLogStepMs = 5;

        private readonly ILogger _log;
        private readonly ServerConfiguration _config;
        private readonly NodeSettings _settings;
        private ushort _port;
        private readonly Socket _socket;
        private readonly RollbackServer _engine;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly PuncherOptions _puncher;
        private readonly IPEndPoint? _rendezvous;
        private readonly IPEndPoint? _relay;
        private readonly byte[] _buffer = new byte[2048];
        private Session? _session;
        private IReadOnlyList<IPEndPoint> _localCandidates = [];
        /// <summary>The watchdog token the parent's keepalives must carry; null when there is no watchdog.</summary>
        private readonly ulong? _parentToken;
        private TimeSpan _lastParent;
        /// <summary>Where the parent's last valid keepalive came from: the in-match notices go there. Null before one.</summary>
        private IPEndPoint? _parentEndPoint;
        /// <summary>The last notice id sent (counting up from 1 for the node's lifetime).</summary>
        private uint _noticeId;
        /// <summary>Set when the node decides to stop (the parent is gone); the loop ends and RunAsync returns.</summary>
        private string? _stopReason;
        /// <summary>The engine raises its mesh events on its receive and tick threads; MeshSession is single-threaded.</summary>
        private readonly System.Collections.Concurrent.ConcurrentQueue<MeshEngineEvent> _meshEvents = new();

        /// <summary>
        /// A game this node sent a mesh Kick (AbandonMesh): kept outside the session, which (with the engine's match) may
        /// end while the game, frozen when the Kick came, still plays on. Its Input and MatchResult are answered with the
        /// same Kick again (MeshNodeRules.ResendKick) until it sends Disconnecting, a NewConnection for another match
        /// comes, or the re-send window passes.
        /// </summary>
        private sealed class KickedGame(string matchId, IPEndPoint endPoint, byte[] kick, TimeSpan firstKick)
        {
            public readonly string MatchId = matchId;
            public readonly IPEndPoint EndPoint = endPoint;
            /// <summary>The Kick datagram as the engine sent it.</summary>
            public readonly byte[] Kick = kick;
            public readonly TimeSpan FirstKick = firstKick;
            /// <summary>The last send: the first Kick, then each re-send.</summary>
            public TimeSpan LastSend = firstKick;
            public int Resends;
        }

        /// <summary>The game last kicked, while its Kick may still be sent again; null otherwise.</summary>
        private KickedGame? _kicked;

        public Node(ILogger logger, ServerConfiguration config, ushort port)
        {
            _log = logger;
            _config = config;
            _settings = config.Node;
            _port = port;
            _puncher = new PuncherOptions(
                TimeSpan.FromMilliseconds(Math.Max(20, _settings.ProbeIntervalMilliseconds)),
                TimeSpan.FromSeconds(Math.Max(1, _settings.PunchTimeoutSeconds)),
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KeepAliveIntervalMilliseconds)),
                TimeSpan.FromSeconds(Math.Max(5, _settings.PeerTimeoutSeconds)));
            _rendezvous = LocalCandidates.Parse(_settings.Rendezvous);
            _relay = LocalCandidates.Parse(_settings.RelayFallback);
            AddressMask.AddInfra(_rendezvous);
            AddressMask.AddInfra(_relay);
            if (!string.IsNullOrWhiteSpace(_settings.Rendezvous) && _rendezvous is null)
                _log.LogError("Node.Rendezvous {Value} does not resolve; P2P is off until it does", _settings.Rendezvous);
            if (!string.IsNullOrWhiteSpace(_settings.RelayFallback) && _relay is null)
                _log.LogError("Node.RelayFallback {Value} does not resolve; there is no fallback", _settings.RelayFallback);
            if (!string.IsNullOrWhiteSpace(_settings.ParentToken))
            {
                // A token that cannot be read is a misconfiguration, not "no watchdog": a node that outlives its
                // game is the failure the watchdog exists for, so refuse to start rather than run without it.
                if (!ulong.TryParse(_settings.ParentToken.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var token))
                    throw new ArgumentException($"Node.ParentToken \"{_settings.ParentToken}\" is not an unsigned 64-bit number");
                _parentToken = token;
                _lastParent = _clock.Elapsed;
            }

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            UdpSockets.IgnoreConnectionReset(_socket);
            SocketConfigurator.ConfigureForLowLatency(_socket, _log, config.Networking);
            // Port 0 asks for any free port (the mod reports the one taken through Node.PortFile and /identify).
            try
            {
                _socket.Bind(new IPEndPoint(IPAddress.Any, _port));
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // The fixed port is taken: take any free one. The rendezvous and the relay only ever see the
                // public mapping, so the port is nobody's business but the game's, which is told what the client
                // reported at /identify (from Node.PortFile), or the fixed port by a client that reports none.
                _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                _log.LogWarning("UDP {Fixed} is in use; listening on {Port} instead. A client that does not report its node's port will not find this node.",
                    port, ((IPEndPoint)_socket.LocalEndPoint!).Port);
            }
            _port = (ushort)((IPEndPoint)_socket.LocalEndPoint!).Port;
            _engine = new RollbackServer(Utilities.NewLogger<RollbackServer>(), _socket, config.Server.MaxPlayers);
            // Only the configs this node checked and preloaded (FetchConfigAsync); the engine fetching its own would skip the check.
            _engine.FetchUnloadedConfigs = false;
            // The server tells the cloud a match started through its authenticated status events; a node has no
            // such key, so it posts the key-checked route the TS server has for this instead.
            _engine.MatchStarted += (matchId, key) => _ = Singletons.SharedHTTPHelper.PostMatchKeyedAsync(Constants.Endpoints.OVSMatchStarted, matchId, key);
            _engine.InputRecordDirectory = _settings.InputRecordDirectory;
            // Mesh matches only (the engine raises none for another match): queued, handled in MeshTick.
            _engine.MeshLocalInputs += (matchId, _, start, words) => _meshEvents.Enqueue(new(MeshEngineEventKind.Inputs, matchId, start, words));
            _engine.MeshLocalReady += (matchId, ready) => _meshEvents.Enqueue(new(MeshEngineEventKind.Ready, matchId, Ready: ready));
            _engine.MeshLocalResult += (matchId, team) => _meshEvents.Enqueue(new(MeshEngineEventKind.Result, matchId, Team: team));
            _engine.MeshLocalGone += matchId => _meshEvents.Enqueue(new(MeshEngineEventKind.Gone, matchId));
        }

        public async Task RunAsync(CancellationToken ct)
        {
            _engine.Start();
            _localCandidates = LocalCandidates.Discover(_port);
            _log.LogInformation("Node listening on UDP {Port}; rendezvous {Rendezvous}; relay {Relay}; LAN candidates: {Lan}",
                _port, _rendezvous?.ToString() ?? "none", _relay?.ToString() ?? "none", string.Join(", ", _localCandidates));
            _log.LogInformation("Waiting for the game to connect to 127.0.0.1:{Port}", _port);
            if (_parentToken is not null)
            {
                _log.LogInformation("Watchdog on: exiting after {Seconds} s without the parent's keepalive", ParentTimeout.TotalSeconds);
            }
            WritePortFile();

            await Task.Factory.StartNew(() => Loop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (_stopReason is not null)
            {
                _log.LogInformation("Node stopping: {Reason}", _stopReason);
            }
        }

        private TimeSpan ParentTimeout => TimeSpan.FromSeconds(Math.Max(2, _settings.ParentTimeoutSeconds));

        /// <summary>
        /// Writes the bound port to Node.PortFile, whole or not at all (written beside it, then renamed over it),
        /// so a reader never sees a half-written number. A failure is logged and the node runs on: the mod then
        /// reports no port, and the server names the fixed one.
        /// </summary>
        private void WritePortFile()
        {
            if (string.IsNullOrWhiteSpace(_settings.PortFile)) return;
            string path = Path.GetFullPath(_settings.PortFile);
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(temp, _port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
                File.Move(temp, path, overwrite: true);
                _log.LogInformation("Port {Port} written to {Path}", _port, path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogError("Could not write the port file {Path}: {Error}", path, e.Message);
                try { File.Delete(temp); } catch (Exception) { }
            }
        }

        private void Loop(CancellationToken ct)
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            EndPoint from = any;
            TimeSpan? stopAt = null;
            while (true)
            {
                if (stopAt is null && (ct.IsCancellationRequested || _stopReason is not null))
                {
                    // A mesh node whose game is still in the match sends its leave first: one more second of the loop.
                    stopAt = _clock.Elapsed + (LeaveMeshOnStop(_clock.Elapsed) ? TimeSpan.FromSeconds(1) : TimeSpan.Zero);
                }
                if (stopAt is { } until && _clock.Elapsed >= until) break;

                // Poll instead of a receive timeout: no exception per idle interval. A mesh session is ticked every
                // millisecond or so: the engine's own-slot predictions arrive on its tick thread and wait for this loop.
                if (_socket.Poll(_session is { } ms && ms.Mesh is not null && (ms.Role == Role.Mesh || MeshDeciding(ms)) ? 1_000 : 10_000, SelectMode.SelectRead))
                {
                    int n;
                    try
                    {
                        from = any;
                        n = _socket.ReceiveFrom(_buffer, ref from);
                    }
                    catch (SocketException e)
                    {
                        _log.LogDebug("Receive failed: {Error}", e.SocketErrorCode);
                        continue;
                    }
                    try
                    {
                        OnDatagram(_buffer, n, (IPEndPoint)from, _clock.Elapsed);
                    }
                    catch (Exception e)
                    {
                        _log.LogError(e, "Handling a datagram from {From} failed", from);
                    }
                }
                try
                {
                    Tick(_clock.Elapsed);
                }
                catch (Exception e)
                {
                    _log.LogError(e, "Tick failed");
                }
            }
        }

        // ── Datagrams ──

        private void OnDatagram(byte[] buffer, int length, IPEndPoint from, TimeSpan now)
        {
            var data = buffer.AsSpan(0, length);
            if (P2PProtocol.IsP2P(data))
            {
                OnP2P(data, from, now);
            }
            else if (IPAddress.IsLoopback(from.Address))
            {
                OnGameDatagram(buffer, length, from, now);
            }
            else
            {
                OnRemoteDatagram(buffer, length, from, now);
            }
        }

        /// <summary>From the local game. A NewConnection names the match (and may start a new session).</summary>
        private void OnGameDatagram(byte[] buffer, int length, IPEndPoint from, TimeSpan now)
        {
            byte[] decompressed;
            try { decompressed = CompressionHelper.Decompress(buffer.AsSpan(0, length).ToArray()); }
            catch (Exception) { decompressed = buffer.AsSpan(0, length).ToArray(); }
            if (decompressed.Length == 0) return;

            var type = (ClientMessageType)decompressed[0];
            if (type == ClientMessageType.NewConnection)
            {
                var parsed = MessageSerializer.ParseClientMessage(decompressed);
                if (parsed?.Payload is not NewConnectionPayload nc || string.IsNullOrEmpty(nc.MatchData.MatchId))
                {
                    _log.LogWarning("Unparseable NewConnection ({Bytes} bytes) from the game at {From}", length, from);
                    return;
                }
                if (_kicked is { } old && old.MatchId != nc.MatchData.MatchId)
                    StopKickResend(old, "a new match");
                if (_session is null || _session.MatchId != nc.MatchData.MatchId)
                {
                    StartSession(nc, from, now);
                }
            }

            // A kicked game still playing is told again, with or without a session.
            AnswerKickedGame(type, from, now);

            var s = _session;
            if (s is null) return;
            s.LastGame = now;
            s.GameEndPoint = from;
            // Only Input and MatchResult count as play: a failed game keeps sending acks and quality data.
            if (type is ClientMessageType.Input or ClientMessageType.MatchResult)
                s.GameLastPlayMicros = NowMicros();
            if (type == ClientMessageType.Disconnecting)
            {
                // The reason byte after the header (1 type + 4 sequence, MessageSerializer.HeaderSize; ReadDisconnecting reads
                // it unchecked, so it is read here with a length check). Null when missing: then neither a quit nor a failure.
                byte? reason = decompressed.Length > 5 ? decompressed[5] : null;
                bool failedBefore = s.GameFailedDisconnecting;
                if (reason is { } r && r != 0)
                    s.GameFailedDisconnecting = true;
                if (!s.GameDisconnecting)
                {
                    s.GameDisconnecting = true;
                    _log.LogInformation("Match {Match}: the game is leaving (reason {Reason})", s.MatchId, reason?.ToString() ?? "unreadable");
                    if (s.Role == Role.Mesh)
                    {
                        bool served = !s.MeshStopServing, kicked = s.MeshKick == true;
                        // The game's own session failed: told to this player once, before the leave, as its own end.
                        if (reason is { } failure && s.Mesh is { } failedMesh && IsPlayerNode(s.MyIndex) && !s.MeshLeft && !s.NoticeOwnEndExplained
                            && MeshNoticeRules.IsOwnFailure(served, kicked, failedMesh.LocalReportedEnd, failure))
                        {
                            s.NoticeOwnEndExplained = true;
                            SendNotice(s, MatchNotices.Dropped());
                        }
                        // The player's own quit: reason 0 from a game still served, not kicked, no end reported, no failure
                        // before, and play traffic within MeshNoticeRules.QuitLiveMicros.
                        LeaveMesh(s, now, "the game sent Disconnecting",
                            playerQuit: reason is { } quitReason && s.Mesh is { } leaving
                                && MeshNoticeRules.IsPlayerQuit(served, kicked, leaving.LocalReportedEnd, quitReason, failedBefore, MicrosSinceLastPlay(s)));
                    }
                }
            }

            switch (s.Role)
            {
                case Role.Host when s.Phase == Phase.Serving:
                    _engine.Deliver(buffer, length, from);
                    break;
                case Role.Mesh when !s.MeshStopServing:
                    // Its own inputs come back through MeshLocalInputs, inside this call; the Tick after it sends them.
                    _engine.Deliver(buffer, length, from);
                    break;
                case Role.Forwarder when s.Target is not null:
                    Send(buffer, length, s.Target);
                    break;
                default:
                    // Not ready: the game resends NewConnection every ~22 ms, and nothing else is sent before the reply.
                    break;
            }
        }

        /// <summary>From a peer's node (game traffic over an open path) or anything else on the internet.</summary>
        private void OnRemoteDatagram(byte[] buffer, int length, IPEndPoint from, TimeSpan now)
        {
            var s = _session;
            if (s is null) return;
            switch (s.Role)
            {
                case Role.Host when s.Phase == Phase.Serving:
                    foreach (var path in s.Peers.Values)
                    {
                        if (from.Equals(path.Live)) { path.Heard(now); break; }
                    }
                    // The engine checks the match id and key in the NewConnection and knows later senders by address.
                    _engine.Deliver(buffer, length, from);
                    break;
                case Role.Forwarder when s.Target is not null && from.Equals(s.Target):
                    s.HeardFromTarget = true;
                    if (!s.TargetIsRelay && s.Peers.TryGetValue(s.HostIndex, out var host)) host.Heard(now);
                    if (s.GameEndPoint is not null) Send(buffer, length, s.GameEndPoint);
                    break;
                default:
                    break;
            }
        }

        private void OnP2P(ReadOnlySpan<byte> data, IPEndPoint from, TimeSpan now)
        {
            var s = _session;
            switch (P2PProtocol.KindOf(data))
            {
                case P2PMessageKind.Peers:
                    if (s is not null && _rendezvous is not null && from.Equals(_rendezvous) && P2PProtocol.DecodePeers(data) is { } peers)
                    {
                        OnPeers(s, peers, now);
                    }
                    break;

                case P2PMessageKind.Probe:
                    if (s is not null && P2PProtocol.DecodeProbe(data) is { } probe && s.Peers.TryGetValue(probe.FromIndex, out var probed))
                    {
                        var ack = probed.OnProbe(probe, from, now);
                        if (ack is not null) Send(ack, ack.Length, from);
                    }
                    break;

                case P2PMessageKind.ProbeAck:
                    if (s is not null && P2PProtocol.DecodeProbe(data) is { } acked && s.Peers.TryGetValue(acked.FromIndex, out var path))
                    {
                        bool wasOpen = path.State == PeerPathState.Open;
                        if (path.OnAck(acked, from, now) && !wasOpen)
                        {
                            _log.LogInformation("Match {Match}: path to player {Peer} open at {Live} after {Elapsed:F1} s",
                                s.MatchId, path.PeerIndex, path.Live, (now - s.Started).TotalSeconds);
                            s.Mesh?.PathChanged(path.PeerIndex, MeshPathStates.Open, NowMicros());
                            // While the mesh verdict is pending, neither transition: the verdict decides (MeshAct).
                            if (MeshDeciding(s)) break;
                            // Never after a fallback: the match is on the relay (or waits for its address) and stays there.
                            if (s.Role == Role.Forwarder && !s.FellBack && path.PeerIndex == s.HostIndex) UseTarget(s, path.Live!, relay: false);
                            TryHostServe(s);
                        }
                    }
                    break;

                case P2PMessageKind.MeshStatus:
                case P2PMessageKind.MeshBeacon:
                case P2PMessageKind.MeshInputs:
                case P2PMessageKind.MeshTime:
                case P2PMessageKind.MeshLeave:
                    // Only on the live address of an open path, which names the sender; anything else is dropped.
                    if (s?.Mesh is { } mesh)
                    {
                        foreach (var peerPath in s.Peers.Values)
                        {
                            if (peerPath.State == PeerPathState.Open && from.Equals(peerPath.Live))
                            {
                                peerPath.Heard(now);
                                mesh.OnDatagram(peerPath.PeerIndex, data, NowMicros());
                                break;
                            }
                        }
                    }
                    break;

                case P2PMessageKind.Fallback:
                    // Only from the host, on the path this node opened to it, for this match.
                    if (s is not null && s.Role == Role.Forwarder && !s.TargetIsRelay && P2PProtocol.DecodeFallback(data) is { } fallback
                        && fallback.MatchHash == s.Hash && fallback.FromIndex == s.HostIndex
                        && s.Peers.TryGetValue(s.HostIndex, out var hostPath) && from.Equals(hostPath.Live))
                    {
                        FallBack(s, "the host's node fell back to the relay");
                    }
                    break;

                case P2PMessageKind.KeepAlive:
                    if (s is not null && P2PProtocol.DecodeKeepAlive(data) is { } alive && s.Peers.TryGetValue(alive.FromIndex, out var kept))
                    {
                        kept.OnKeepAlive(alive, from, now);
                    }
                    break;

                case P2PMessageKind.Register:
                    // Only the rendezvous receives these.
                    break;

                case P2PMessageKind.Parent:
                    // Only from this machine, and only with this launch's token: anything else is noise.
                    if (_parentToken is { } expected && IPAddress.IsLoopback(from.Address) && P2PProtocol.DecodeParent(data) is { } parent && parent.Token == expected)
                    {
                        _lastParent = now;
                        // Where the notices go: the mod reads its keepalive socket.
                        _parentEndPoint = new IPEndPoint(from.Address, from.Port);
                    }
                    break;

                case P2PMessageKind.ParentQuit:
                    // The mod: the player is closing the game. Accepted exactly as Parent is; anything else is noise.
                    if (_parentToken is { } quitToken && IPAddress.IsLoopback(from.Address) && P2PProtocol.DecodeParentQuit(data) is { } quit && quit.Token == quitToken)
                    {
                        if (s is not null && s.Role == Role.Mesh && s.Mesh is { } quitMesh && !s.MeshLeft)
                        {
                            // Always a leave (a clean one for the others, not a vanish); the quit mark only when the game
                            // was still playing (MeshNoticeRules.IsPlayerQuit), not for a frozen game or one that reported the end.
                            LeaveMesh(s, now, "the player is closing the game",
                                playerQuit: MeshNoticeRules.IsPlayerQuit(gameStillServed: !s.MeshStopServing, kicked: s.MeshKick == true,
                                    quitMesh.LocalReportedEnd, reason: 0, failedBefore: s.GameFailedDisconnecting, MicrosSinceLastPlay(s)));
                            // The record and the leave out before the answer: on Windows the node dies with the game.
                            quitMesh.SendStatusNow(NowMicros());
                            FlushMesh(s, quitMesh);
                        }
                        var ack = P2PProtocol.Encode(new ParentQuitAckMessage(quitToken));
                        Send(ack, ack.Length, from);
                    }
                    break;
            }
        }

        // ── Session lifecycle ──

        private void StartSession(NewConnectionPayload nc, IPEndPoint game, TimeSpan now)
        {
            var old = _session;
            if (old is not null)
            {
                _log.LogInformation("Match {Old}: replaced by match {New} (role was {Role}, phase {Phase})", old.MatchId, nc.MatchData.MatchId, old.Role, old.Phase);
            }
            var s = new Session(nc.MatchData.MatchId, nc.MatchData.Key, nc.PlayerData.PlayerIndex, now) { GameEndPoint = game };
            _session = s;   // a mesh session of the old match goes with it: the new match gets its own
            _log.LogInformation("Match {Match}: the game at {Game} is player {Index}; fetching the match config", s.MatchId, game, s.MyIndex);
            s.ConfigFetch = FetchConfigAsync(s.MatchId, s.Key);
        }

        /// <summary>The match config from /ovs_register, taken only with the server's signature (NodeLockdown.Trusted).</summary>
        private async Task<ConfigAnswer> FetchConfigAsync(string matchId, string key)
        {
            var answer = await Singletons.SharedHTTPHelper.FetchSignedMatchConfigAsync(matchId, key);
            if (answer is not { } a || a.Body.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                // Nothing, or the empty answer of a server that does not know the match.
                return new ConfigAnswer(null, null);
            }
            if (!NodeLockdown.Trusted(a.Body, a.Signature, out string why))
            {
                return new ConfigAnswer(null, why);
            }
            try
            {
                return new ConfigAnswer(System.Text.Json.JsonSerializer.Deserialize(a.Body, OVSJsonContext.Default.OVSMatchConfig), null);
            }
            catch (System.Text.Json.JsonException e)
            {
                _log.LogError("Match {Match}: the match config could not be read: {Error}", matchId, e.Message);
                return new ConfigAnswer(null, null);
            }
        }

        private void Tick(TimeSpan now)
        {
            if (_stopReason is null && _parentToken is not null && now - _lastParent > ParentTimeout)
            {
                _stopReason = $"nothing from the parent process for {ParentTimeout.TotalSeconds:F0} s; the game is gone";
                return;
            }

            if (_kicked is { } kicked && MeshNodeRules.KickResendExpired(MicrosOf(now - kicked.FirstKick)))
                StopKickResend(kicked, $"{MeshNodeRules.KickResendWindowMicros / 1_000_000} s since the first Kick");

            var s = _session;
            DrainMeshEvents(s, now);
            if (s is null) return;

            if (now - s.LastGame > TimeSpan.FromSeconds(Math.Max(10, _settings.GameTimeoutSeconds)))
            {
                if (s.Role == Role.Mesh && s.Mesh is not null)
                {
                    // A mesh session outlives its game (it still carries, acks and forwards): MeshTick ends it.
                    LeaveMesh(s, now, $"nothing from the game for {_settings.GameTimeoutSeconds} s");
                }
                else
                {
                    _log.LogInformation("Match {Match}: nothing from the game for {Seconds} s; forgetting it", s.MatchId, _settings.GameTimeoutSeconds);
                    _session = null;
                    return;
                }
            }

            switch (s.Phase)
            {
                case Phase.Resolving:
                    if (s.ConfigFetch is { IsCompleted: true } fetch)
                    {
                        s.ConfigFetch = null;
                        Resolve(s, fetch.IsCompletedSuccessfully ? fetch.Result : new ConfigAnswer(null, null), now);
                    }
                    break;

                case Phase.Punching:
                case Phase.Serving:
                    var punchDeadline = TimeSpan.FromSeconds(Math.Max(5, _settings.PunchDeadlineSeconds));
                    bool spectator = s.GameIndex >= P2PProtocol.FirstSpectatorIndex;
                    if (s.Role == Role.Host && s.Phase == Phase.Serving && !s.PeersComplete && now - s.Started >= punchDeadline)
                    {
                        // Serving on its players' paths: a spectator that has not registered by now is left out.
                        s.PeersComplete = true;
                        _log.LogInformation("Match {Match}: the punch deadline passed; no longer registering for spectator(s) {Missing}",
                            s.MatchId, string.Join(", ", s.Expected.Where(i => !s.Peers[i].HasCandidates)));
                    }
                    if (_rendezvous is not null && !s.PeersComplete && now >= s.NextRegister)
                    {
                        s.NextRegister = now + TimeSpan.FromMilliseconds(Math.Max(100, _settings.RegisterIntervalMilliseconds));
                        bool isHost = s.Role == Role.Host || (s.Role == Role.Mesh && s.MyIndex == s.HostIndex);
                        var register = P2PProtocol.Encode(new RegisterMessage(s.MatchId, s.Key, s.MyIndex, isHost, _localCandidates));
                        Send(register, register.Length, _rendezvous);
                    }
                    foreach (var path in s.Peers.Values)
                    {
                        var before = path.State;
                        foreach (var (to, datagram) in path.Tick(now)) Send(datagram, datagram.Length, to);
                        if (path.State != before) OnPathChanged(s, path, now);
                    }
                    if (s.Mesh is not null)
                    {
                        // Before the deadline below: the coordinator's session reaches its verdict at the same deadline.
                        MeshTick(s, now);
                        if (_session != s) return;
                    }
                    bool meshDeciding = MeshDeciding(s);
                    if (s.Phase == Phase.Punching && now - s.Started >= punchDeadline && spectator)
                    {
                        // A spectator decides nothing for the players: its game times out (spec "Spectators"). An
                        // eligible one with an open path is still waiting for the verdict, not giving up.
                        if (!s.Eligible || !s.Peers.Values.Any(p => p.State == PeerPathState.Open))
                            LogSpectatorGaveUp(s, $"no usable path within {_settings.PunchDeadlineSeconds} s");
                    }
                    else if (s.Phase == Phase.Punching && now - s.Started >= punchDeadline
                        && (!meshDeciding || (s.Role == Role.Host && now - s.Started >= punchDeadline + TimeSpan.FromSeconds(1))))
                    {
                        // A peer that never registered (its game never connected) has no candidates and so no path
                        // timeout; the game that connected here has been waiting since s.Started, out of its 45 s.
                        // (A mesh coordinator's session decides at this deadline; this is its backstop a second later.)
                        FallBack(s, $"not every peer registered within {_settings.PunchDeadlineSeconds} s");
                    }
                    else if (meshDeciding && s.Role == Role.Forwarder && !spectator
                        && now - s.Started >= punchDeadline + TimeSpan.FromSeconds(Math.Max(0, _settings.ForwarderGraceSeconds)))
                    {
                        // A mesh player that is not the coordinator and has had no verdict: the coordinator fell back
                        // (and its notice was lost) or it died. The whole match has to be on one side.
                        FallBack(s, $"no mesh verdict from the coordinator in {_settings.PunchDeadlineSeconds + _settings.ForwarderGraceSeconds} s");
                    }
                    else if (s.Role == Role.Forwarder && !s.TargetIsRelay && s.Target is not null && !s.HeardFromTarget && !spectator
                        && now - s.Started >= TimeSpan.FromSeconds(Math.Max(5, _settings.PunchDeadlineSeconds) + Math.Max(0, _settings.ForwarderGraceSeconds)))
                    {
                        // The path to the host opened, but the host's node never answered the game: it fell back (and
                        // its notice was lost) or it died. The whole match has to be on one side.
                        FallBack(s, $"the host's node has not answered the game in {_settings.PunchDeadlineSeconds + _settings.ForwarderGraceSeconds} s");
                    }
                    if (s.NotifyFallback)
                    {
                        // A few notices over a second: a single datagram can be lost.
                        s.NotifyFallback = false;
                        s.NoticesUntil = now + TimeSpan.FromSeconds(1);
                        s.NextNotice = now;
                    }
                    if (now < s.NoticesUntil && now >= s.NextNotice)
                    {
                        s.NextNotice = now + TimeSpan.FromMilliseconds(250);
                        var notice = P2PProtocol.Encode(new FallbackMessage(s.Hash, s.MyIndex));
                        foreach (var path in s.Peers.Values)
                        {
                            if (path.Live is { } live) Send(notice, notice.Length, live);
                        }
                    }
                    break;

                case Phase.Stuck:
                    break;
            }

            if (s.RelayLookup is { IsCompleted: true } lookup && s.Target is null)
            {
                s.RelayLookup = null;
                var relay = lookup.IsCompletedSuccessfully ? lookup.Result : null;
                if (relay is null)
                {
                    _log.LogError("Match {Match}: the server named no relay; the game will time out", s.MatchId);
                    s.Phase = Phase.Stuck;
                }
                else
                {
                    s.Relay = relay;
                    AddressMask.AddInfra(relay);
                    UseTarget(s, relay, relay: true);
                }
            }
        }

        private void Resolve(Session s, ConfigAnswer answer, TimeSpan now)
        {
            if (answer.Rejected is { } why)
            {
                // Hosting on a config the server did not sign would let anyone between it and this node decide the match;
                // the relay fetches its own. The peers follow at their punch deadline (or the host's notice).
                _log.LogWarning("Match {Match}: the match config is not used: {Why}", s.MatchId, why);
                s.Role = Role.Forwarder;
                s.Phase = Phase.Punching;
                FallBack(s, "no trusted match config");
                return;
            }
            var config = answer.Config;
            if (config is null)
            {
                _log.LogError("Match {Match}: no match config from {Url}; the game will time out", s.MatchId, Singletons.SharedHTTPHelper.RegisterURL);
                s.Phase = Phase.Stuck;
                return;
            }
            s.Config = config;

            var humans = config.Players.Where(p => !p.IsBot).ToList();
            var host = humans.FirstOrDefault(p => p.IsHost && !p.IsSpectator && p.PlayerIndex < 8888)
                ?? humans.Where(p => !p.IsSpectator && p.PlayerIndex < 8888).OrderBy(p => p.PlayerIndex).FirstOrDefault();
            if (host is null)
            {
                _log.LogError("Match {Match}: the config names no human player to host", s.MatchId);
                s.Phase = Phase.Stuck;
                return;
            }
            s.HostIndex = host.PlayerIndex;
            s.Role = host.PlayerIndex == s.MyIndex ? Role.Host : Role.Forwarder;
            // The spectators by ordinal (8888, 8889, ...), as the rendezvous gives them out, whatever indexes the config has.
            s.Expected = s.Role == Role.Host
                ? config.NodeIndexes().Where(i => i != s.MyIndex).ToHashSet()
                : [s.HostIndex];
            _log.LogInformation("Match {Match}: {Players} human player(s), host is player {Host}; this node is the {Role}",
                s.MatchId, humans.Count, s.HostIndex, s.Role == Role.Host ? "host" : "forwarder");
            s.Eligible = MeshEligible(config, out string meshWhy);
            _log.LogInformation("Match {Match}: {Eligible}: {Why}", s.MatchId, s.Eligible ? "a mesh match if every node agrees" : "not a mesh match", meshWhy);

            if (s.Role == Role.Host)
            {
                _engine.PreloadMatchConfig(s.MatchId, config);
            }

            if (s.Role == Role.Host && s.Expected.Count == 0)
            {
                // The only human (one player against bots): no peer to punch to or wait for, so neither a rendezvous nor a
                // relay is needed, with or without one configured. Without this the host waits for a probe ack that never
                // comes and falls back at the punch deadline.
                s.PeersComplete = true;
                s.Phase = Phase.Serving;
                _log.LogInformation("Match {Match}: no other human player; the engine serves this match at once", s.MatchId);
                _ = Singletons.SharedHTTPHelper.PostMatchKeyedAsync(Constants.Endpoints.OVSP2PReady, s.MatchId, s.Key);
                return;
            }

            if (_rendezvous is null)
            {
                // No P2P with other players: everyone goes to the relay, host included (the relay is the engine for this match).
                s.Role = Role.Forwarder;
                s.Phase = Phase.Punching;
                FallBack(s, "no rendezvous configured");
                return;
            }

            foreach (var index in s.Expected)
            {
                s.Peers[index] = new PeerPath(s.MyIndex, index, s.Hash, _puncher, now);
            }
            s.Phase = Phase.Punching;
            s.NextRegister = now;

            if (s.Eligible)
            {
                // A path to every other node (Expected stays the host design's); a spectator's session waits for its index (OnPeers).
                foreach (var index in config.NodeIndexes())
                {
                    if (index != s.MyIndex && !s.Peers.ContainsKey(index)) s.Peers[index] = new PeerPath(s.MyIndex, index, s.Hash, _puncher, now);
                }
                if (s.GameIndex < P2PProtocol.FirstSpectatorIndex) CreateMeshSession(s, now);
            }
            else if (s.Role == Role.Host && !s.Expected.Any(IsPlayerNode))
            {
                // Spectators only (one human against bots, watched): nothing to wait for; their paths are still made.
                TryHostServe(s);
            }
        }

        private static bool IsPlayerNode(ushort index) => index < P2PProtocol.FirstSpectatorIndex;

        /// <summary>Microseconds since the game's last Input or MatchResult; -1 when it never sent one (never a quit).</summary>
        private static long MicrosSinceLastPlay(Session s) => s.GameLastPlayMicros < 0 ? -1 : NowMicros() - s.GameLastPlayMicros;

        /// <summary>
        /// The host serves once every player's path is open; a spectator's path neither delays it nor sends the match to
        /// the relay (spec "Spectators in the host design").
        /// </summary>
        private void TryHostServe(Session s)
        {
            if (s.Role != Role.Host || s.Phase != Phase.Punching) return;
            if (!s.Expected.Where(IsPlayerNode).All(i => s.Peers[i].State == PeerPathState.Open)) return;
            s.Phase = Phase.Serving;
            var missing = s.Expected.Where(i => !IsPlayerNode(i) && s.Peers[i].State != PeerPathState.Open).OrderBy(i => i).ToList();
            if (missing.Count == 0)
            {
                _log.LogInformation("Match {Match}: every path is open; the engine serves this match", s.MatchId);
            }
            else if (!s.ServedWithoutSpectatorLogged)
            {
                s.ServedWithoutSpectatorLogged = true;
                _log.LogInformation("Match {Match}: every player's path is open; the engine serves this match without spectator(s) {Missing}, who may still join",
                    s.MatchId, string.Join(", ", missing));
            }
            // The cloud holds the players' "your server is ready" until the host actually serves.
            _ = Singletons.SharedHTTPHelper.PostMatchKeyedAsync(Constants.Endpoints.OVSP2PReady, s.MatchId, s.Key);
        }

        private void LogSpectatorGaveUp(Session s, string why)
        {
            if (s.SpectatorGaveUpLogged) return;
            s.SpectatorGaveUpLogged = true;
            _log.LogInformation("Match {Match}: this spectator's node gives up: {Why}; it does not fall back, and its game will time out", s.MatchId, why);
        }

        private void OnPeers(Session s, PeersMessage peers, TimeSpan now)
        {
            if (!peers.Accepted)
            {
                _log.LogError("Match {Match}: the rendezvous rejected this node's registration (wrong key?)", s.MatchId);
                // A spectator never starts a fallback (no /ovs_p2p_failed because of it): its game times out.
                if (s.GameIndex >= P2PProtocol.FirstSpectatorIndex) LogSpectatorGaveUp(s, "the rendezvous rejected its registration");
                else if (s.Role == Role.Forwarder && s.Target is null) FallBack(s, "rendezvous rejected the registration");
                return;
            }
            if (peers.YourIndex is { } yours && yours != s.MyIndex
                && s.GameIndex >= P2PProtocol.FirstSpectatorIndex && yours >= P2PProtocol.FirstSpectatorIndex)
            {
                // A spectator's index among the nodes is the rendezvous's (every game spectates as 8888): it goes into the
                // registrations, probes and keepalives from now on. The game keeps its own; its datagrams pass untouched.
                // Only a spectator's: a player's index is the game's and the config's. An older rendezvous sends none.
                _log.LogInformation("Match {Match}: the rendezvous knows this node as spectator {Index} (the game connected as {Game})",
                    s.MatchId, yours, s.GameIndex);
                ushort old = s.MyIndex;
                s.MyIndex = yours;
                foreach (var path in s.Peers.Values) path.MyIndex = yours;
                if (s.Eligible && s.Config is not null)
                {
                    // Resolve made the mesh paths before this node knew its own index: no path to itself, one to the old index.
                    s.Peers.Remove(yours);
                    if (s.Config.NodeIndexes().Contains(old) && !s.Peers.ContainsKey(old))
                        s.Peers[old] = new PeerPath(yours, old, s.Hash, _puncher, now);
                }
            }
            if (s.Eligible && s.Mesh is null && !s.MeshActed && s.GameIndex >= P2PProtocol.FirstSpectatorIndex)
            {
                // A spectator's session, now that this node's index is known (an older rendezvous sends none: the game's).
                CreateMeshSession(s, now);
            }
            if (s.PublicEndPoint is null || !s.PublicEndPoint.Equals(peers.YourPublicEndPoint))
            {
                s.PublicEndPoint = peers.YourPublicEndPoint;
                _log.LogInformation("Match {Match}: this node's public address is {Public}", s.MatchId, s.PublicEndPoint);
            }
            if (peers.Relay is not null)
            {
                s.Relay = peers.Relay;
                AddressMask.AddInfra(peers.Relay);
            }

            foreach (var peer in peers.Peers)
            {
                if (!s.Peers.TryGetValue(peer.PlayerIndex, out var path)) continue;
                bool had = path.HasCandidates;
                path.AddCandidates([peer.PublicEndPoint, .. peer.LocalCandidates]);
                if (!had)
                {
                    _log.LogInformation("Match {Match}: player {Peer}{Host} is at {Public} (LAN: {Lan}); probing",
                        s.MatchId, peer.PlayerIndex, peer.IsHost ? " (host)" : "", peer.PublicEndPoint, string.Join(", ", peer.LocalCandidates));
                }
            }
            // An eligible node needs every node's address, not only the host's: behind a NAT a punch needs both sides probing.
            var needed = s.Eligible ? s.Peers.Keys : (IEnumerable<ushort>)s.Expected;
            if (!s.PeersComplete && needed.All(i => s.Peers.TryGetValue(i, out var p) && p.HasCandidates))
            {
                s.PeersComplete = true;
                _log.LogInformation("Match {Match}: every expected peer is known ({Count})", s.MatchId, needed.Count());
            }
        }

        private void OnPathChanged(Session s, PeerPath path, TimeSpan now)
        {
            s.Mesh?.PathChanged(path.PeerIndex, path.State switch
            {
                PeerPathState.Open => MeshPathStates.Open,
                PeerPathState.Failed => MeshPathStates.Failed,
                _ => (byte)0
            }, NowMicros());
            switch (path.State)
            {
                case PeerPathState.Failed:
                    _log.LogWarning("Match {Match}: no path to player {Peer} after {Seconds:F0} s ({Candidates} candidate(s) tried)",
                        s.MatchId, path.PeerIndex, _puncher.PunchTimeout.TotalSeconds, path.Candidates.Count);
                    // Before anything serves: the whole match goes to the relay, on every node, since each sees the
                    // same failure. A path lost mid-match is only logged; the game's own 45 s timeout decides.
                    // Not while a mesh verdict is pending (the coordinator's verdict weighs every pair), and never
                    // because of a spectator, on either end (spec "Spectators in the host design").
                    if (s.Phase != Phase.Punching) break;
                    if (s.GameIndex >= P2PProtocol.FirstSpectatorIndex)
                    {
                        if (!s.Eligible || s.Peers.Values.All(p => p.State == PeerPathState.Failed))
                            LogSpectatorGaveUp(s, s.Eligible ? "no path to any node" : $"no path to the host (player {path.PeerIndex})");
                    }
                    else if (MeshDeciding(s))
                    {
                        // The coordinator's verdict decides.
                    }
                    else if (!IsPlayerNode(path.PeerIndex))
                    {
                        _log.LogInformation("Match {Match}: spectator {Peer} is unreachable; the players do not wait for it", s.MatchId, path.PeerIndex);
                    }
                    else
                    {
                        FallBack(s, $"player {path.PeerIndex} unreachable");
                    }
                    break;
                case PeerPathState.Probing:
                    _log.LogWarning("Match {Match}: the path to player {Peer} went quiet; probing again", s.MatchId, path.PeerIndex);
                    break;
            }
        }

        // ── Mesh ──

        /// <summary>The session's clock: microseconds of Stopwatch.GetTimestamp() (the engine takes the ticks themselves).</summary>
        private static long NowMicros() => MeshTicks.ToMicros(Stopwatch.GetTimestamp(), Stopwatch.Frequency);

        /// <summary>An eligible match whose verdict has not been acted on: the host-design transitions wait for it.</summary>
        private static bool MeshDeciding(Session s) => s.Eligible && !s.MeshActed;

        private bool MeshEligible(OVSMatchConfig config, out string why)
        {
            int players = config.Players.Count(p => !p.IsBot && !OVSMatchConfig.IsSpectatorEntry(p));
            if (!_settings.Mesh) why = "Node.Mesh is off";
            else if (_rendezvous is null) why = "no rendezvous is configured";
            else if (!string.IsNullOrWhiteSpace(_settings.ForceRole)) why = "Node.ForceRole is set";
            else if (players < _settings.MeshMinPlayers) why = $"{players} human player(s), fewer than Node.MeshMinPlayers ({_settings.MeshMinPlayers})";
            else
            {
                why = $"{players} human players";
                return true;
            }
            return false;
        }

        /// <summary>
        /// The mesh session for this node's index (a spectator's once the rendezvous has given it). A config the session
        /// refuses (a slot past the team slots, say) makes the match a host-design one.
        /// </summary>
        private void CreateMeshSession(Session s, TimeSpan now)
        {
            var config = s.Config!;
            try
            {
                var rift = ServerConfiguration.Instance.RiftCalculation;
                // The tick interval the engine will use for this match (RollbackServer.HandleNewConnection's TickIntervalMs).
                float tickIntervalMs = config.FrameTimeMs(1000f / ServerConfiguration.Instance.Performance.TargetFrameRate);
                s.MeshFrameMicros = (long)Math.Round(tickIntervalMs * 1000.0);
                // The vanish limit is in frames of the match's clock; the session counts microseconds.
                long vanishMicros = (long)Math.Round(Math.Max(0, _settings.MeshVanishFrames) * (double)tickIntervalMs * 1000.0);
                uint grace = ServerConfiguration.Instance.GameLogic.PredictionGraceFrames;
                var players = config.Players.Where(p => !p.IsBot && !OVSMatchConfig.IsSpectatorEntry(p)).Select(p => p.PlayerIndex).Distinct().OrderBy(i => i).ToList();
                var spectators = config.NodeIndexes().Where(i => !IsPlayerNode(i)).OrderBy(i => i).ToList();
                // The session's punch deadline counts from its creation; the node's from s.Started: give it what is left.
                long deadlineLeft = Math.Max(0, Math.Max(5, _settings.PunchDeadlineSeconds) * 1_000_000L - (long)(now - s.Started).TotalMicroseconds);
                var options = new MeshOptions(
                    s.MyIndex, s.HostIndex, players, spectators, config.MaxPlayers - config.NumSpectators, s.Hash, _settings.MeshCarryUnpunched,
                    Math.Max(0, _settings.MeshNegotiationSeconds) * 1_000_000L, deadlineLeft, vanishMicros,
                    string.Equals(rift.PingParitySource, "Median", StringComparison.OrdinalIgnoreCase), rift.PingParityMedianWindowMs * 1_000L, rift.PingAlpha,
                    (slowest, sum, count) => PingParity.Told(slowest, sum, count, rift, tickIntervalMs),
                    (last, missed) => InputPredictor.Predict(last, missed, grace),
                    s.MeshFrameMicros,
                    MinPlayers: _settings.MeshMinPlayers);
                s.MeshVanishMicros = vanishMicros;
                s.Mesh = new MeshSession(options, NowMicros());
            }
            catch (ArgumentException e)
            {
                _log.LogWarning("Match {Match}: no mesh session ({Error}); the match runs the host design", s.MatchId, e.Message);
                s.Eligible = false;
                foreach (var index in s.Peers.Keys.Where(i => !s.Expected.Contains(i)).ToList()) s.Peers.Remove(index);
                if (s.Role == Role.Forwarder && s.Target is null && s.Peers.TryGetValue(s.HostIndex, out var host) && host.State == PeerPathState.Open)
                    UseTarget(s, host.Live!, relay: false);
                TryHostServe(s);
                return;
            }
            _log.LogInformation("Match {Match}: mesh session started as node {Index}; coordinator is player {Coordinator}", s.MatchId, s.MyIndex, s.HostIndex);
            // Paths that changed before the session existed (a spectator's).
            foreach (var path in s.Peers.Values)
            {
                if (path.State == PeerPathState.Open) s.Mesh.PathChanged(path.PeerIndex, MeshPathStates.Open, NowMicros());
                else if (path.State == PeerPathState.Failed) s.Mesh.PathChanged(path.PeerIndex, MeshPathStates.Failed, NowMicros());
            }
        }

        /// <summary>The engine's mesh events, on the loop thread. Those of another match (a set's previous game) are dropped.</summary>
        private void DrainMeshEvents(Session? s, TimeSpan now)
        {
            while (_meshEvents.TryDequeue(out var e))
            {
                if (s?.Mesh is not { } mesh || s.Role != Role.Mesh || e.MatchId != s.MatchId) continue;
                switch (e.Kind)
                {
                    case MeshEngineEventKind.Inputs:
                        mesh.LocalInputs(e.Start, e.Words, NowMicros());
                        break;
                    case MeshEngineEventKind.Ready:
                        s.MeshGameReady = e.Ready;
                        if (!s.MeshLeft) s.MeshGameConnected = true;
                        mesh.LocalGame(s.MeshGameConnected, s.MeshGameReady, s.MeshWinningTeam);
                        break;
                    case MeshEngineEventKind.Result:
                        s.MeshWinningTeam = e.Team;
                        mesh.LocalGame(s.MeshGameConnected, s.MeshGameReady, s.MeshWinningTeam);
                        _log.LogInformation("Match {Match}: the game reports team {Team} won", s.MatchId, e.Team);
                        break;
                    case MeshEngineEventKind.Gone:
                        LeaveMesh(s, now, "the engine has seen the game go");
                        s.MeshGameConnected = false;
                        mesh.LocalGame(false, s.MeshGameReady, s.MeshWinningTeam);
                        break;
                }
            }
        }

        /// <summary>One turn of the mesh, every loop iteration while the session lives.</summary>
        private void MeshTick(Session s, TimeSpan now)
        {
            var mesh = s.Mesh!;
            if (s.MeshLingerUntil is { } lingerUntil)
            {
                // Fallen back on a Relay verdict: sending only, nothing of the mesh acts.
                if (now >= lingerUntil)
                {
                    s.Mesh = null;
                    s.MeshLingerUntil = null;
                    _log.LogInformation("Match {Match}: the Relay beacon has been repeated; the mesh session ends", s.MatchId);
                    return;
                }
                mesh.Tick(NowMicros());
                FlushMesh(s, mesh);
                return;
            }
            if (s.Role == Role.Mesh && !s.MeshGameConnected && !s.MeshLeft && _engine.HasMatch(s.MatchId))
            {
                // The engine made the match on the game's NewConnection: the closest thing to "connected" it exposes.
                s.MeshGameConnected = true;
                mesh.LocalGame(true, s.MeshGameReady, s.MeshWinningTeam);
            }
            if (s.Role == Role.Mesh)
            {
                // How far the game is behind the frame clock: the coordinator moves the clock back when every live player
                // is behind. A game no longer served is no pace to follow.
                mesh.LocalLag(s.MeshLeft || s.MeshStopServing ? 0 : _engine.MeshLagFrames(s.MatchId));
            }
            mesh.Tick(NowMicros());
            FlushMesh(s, mesh);

            if (!s.MeshActed && mesh.Mode != MeshMode.Deciding)
            {
                MeshAct(s, mesh, now);
                if (_session != s || s.Mesh is null || s.MeshLingerUntil is not null) return;
            }
            if (s.Role != Role.Mesh)
            {
                // The coordinator's session under a Host verdict: beacons only, while a node could still be waiting for
                // the verdict. By the punch deadline plus the forwarder grace one without it has fallen back on its own.
                if (now - s.Started >= TimeSpan.FromSeconds(Math.Max(5, _settings.PunchDeadlineSeconds) + Math.Max(0, _settings.ForwarderGraceSeconds)))
                {
                    s.Mesh = null;
                    _log.LogInformation("Match {Match}: no node can still be waiting for the Host verdict; the mesh session ends", s.MatchId);
                }
                return;
            }

            string id = s.MatchId;
            bool coordinator = s.MyIndex == s.HostIndex;
            // Not before the engine has the match: it ignores frames for a match it does not have, and the session gives each once.
            if (_engine.HasMatch(id))
            {
                while (mesh.TryDequeueAccepted(out int slot, out uint start, out uint[] words)) _engine.DeliverMeshInputs(id, slot, start, words);
            }
            uint hold = mesh.HoldFrontier;
            if (hold != s.MeshHoldFrontier)
            {
                s.MeshHoldFrontier = hold;
                _engine.SetMeshHoldFrontier(id, hold);
            }
            short told = mesh.ToldPing;
            if (told != s.MeshToldPing)
            {
                s.MeshToldPing = told;
                _engine.SetMeshToldPing(id, told);
                // Under jitter the value moves by a millisecond or two several times a second: only a change of 5 ms or
                // more from the last value logged is logged.
                if (s.MeshToldPingLogged == short.MinValue || Math.Abs(told - s.MeshToldPingLogged) >= MeshToldPingLogStepMs)
                {
                    s.MeshToldPingLogged = told;
                    _log.LogInformation("Match {Match}: every game is told a ping of {Told} ms", id, told);
                }
            }
            // A change of the acting coordinator (a takeover), logged; the first look only notes it.
            ushort acting = mesh.ActingCoordinator;
            if (s.MeshCoordinatorSeen is { } seen && seen != acting)
            {
                if (acting == s.MyIndex)
                    _log.LogInformation("Match {Match}: this node takes over as coordinator (term {Term})", id, mesh.Term);
                else
                    _log.LogInformation("Match {Match}: player {K} is now the coordinator (term {Term})", id, acting, mesh.Term);
            }
            s.MeshCoordinatorSeen = acting;
            // Freezes and fixes, logged on change only. A fix "after a freeze" is one of a slot the session ever held frozen.
            byte freeze = mesh.FreezeMask;
            byte appeared = (byte)(freeze & ~s.MeshFreezeLast);
            s.MeshFreezeLast = freeze;
            for (int slot = 0; slot < 8; slot++)
            {
                byte bit = (byte)(1 << slot);
                if ((appeared & bit) != 0)
                    _log.LogInformation("Match {Match}: player {Slot} has gone quiet; waiting for the others to agree on its last frame", id, slot);
                if ((s.MeshFixedLogged & bit) == 0 && mesh.TryGetFixed(slot, out uint lastFrame))
                {
                    s.MeshFixedLogged |= bit;
                    _log.LogInformation("Match {Match}: player {Slot}'s last frame is fixed at {Frame} (after {Cause})", id, slot, lastFrame,
                        MeshNodeRules.FixCause((mesh.EverFrozenMask & bit) != 0));
                }
            }
            // A direct path silent for the vanish limit: the hold no longer waits on that player's ack. Logged on change
            // only; "heard again" only for a path still open (one dropped by PeerPath logs its own line).
            // "Carried" only where something is: the direct path is silent and the player is still reached through the
            // others. "Heard again" only when the direct path itself is heard again; a carried player lost altogether is
            // not heard again, and its "carried" line stands until it is.
            byte carried = mesh.CarriedPlayerMask;
            byte silentPaths = mesh.SilentDirectPathMask;
            byte carriedChanged = (byte)(carried ^ s.MeshCarriedLast);
            s.MeshCarriedLast = carried;
            for (int slot = 0; slot < 8; slot++)
            {
                byte bit = (byte)(1 << slot);
                if ((carriedChanged & bit) != 0 && (carried & bit) != 0 && (s.MeshCarriedLogged & bit) == 0)
                {
                    if (mesh.TryGetFixed(slot, out _)) continue;
                    s.MeshCarriedLogged |= bit;
                    _log.LogInformation("Match {Match}: the direct path to player {Slot} is silent; it is carried through the others", id, slot);
                }
                else if ((s.MeshCarriedLogged & bit) != 0 && (silentPaths & bit) == 0)
                {
                    s.MeshCarriedLogged &= (byte)~bit;
                    if (s.Peers.TryGetValue((ushort)slot, out var path) && path.State == PeerPathState.Open)
                        _log.LogInformation("Match {Match}: the direct path to player {Slot} is heard again", id, slot);
                }
            }

            // The hold's stretch, read once a turn: it decides giving up.
            double heldSeconds = _engine.MeshHeldSeconds(id);
            int heldFrames = _engine.MeshHeldFrames(id);
            // The hold as the notices see it: one unbroken stretch from the first turn it is on until MeshHeldSeconds is 0
            // again; the slots fixed when it began, so a fix since is seen, and each other player's frontier, so a player
            // whose frames have stopped since is seen.
            if (heldSeconds <= 0)
            {
                s.NoticeHoldOn = false;
                s.NoticeHoldAnnounced = false;
                s.NoticeHoldFrontierAtStart.Clear();
            }
            else if (!s.NoticeHoldOn)
            {
                s.NoticeHoldOn = true;
                s.NoticeHoldFixedAtStart = s.MeshFixedLogged;
                s.NoticeHoldFrontierAtStart.Clear();
                foreach (ushort p in OtherMeshPlayers(s)) s.NoticeHoldFrontierAtStart[p] = mesh.FrontierOf(p);
            }
            if (mesh.Started)
            {
                // A step of the epoch (the coordinator moved the frame clock back to the games), never the slew.
                long stepped = mesh.EpochSteppedMicros;
                if (stepped != s.MeshEpochStepped)
                {
                    double ms = (stepped - s.MeshEpochStepped) / 1000.0;
                    s.MeshEpochStepped = stepped;
                    if (mesh.IsActingCoordinator)
                        _log.LogInformation("Match {Match}: every player's game is behind the frame clock; frame 0 moves {Ms:F1} ms later for every node", id, ms);
                    else
                        _log.LogDebug("Match {Match}: the coordinator moved frame 0 {Ms:F1} ms later", id, ms);
                }
                long epoch = mesh.EpochLocalMicros;
                if (!s.MeshEngineStarted)
                {
                    s.MeshEngineStarted = true;
                    s.MeshEpochMicros = epoch;
                    _engine.StartMesh(id, MeshTicks.ToTicks(epoch, Stopwatch.Frequency));
                    _log.LogInformation("Match {Match}: the mesh starts; frame 0 is {Offset:F1} ms from now", id, (epoch - NowMicros()) / 1000.0);
                    // MatchStarted is never raised for a mesh match: the coordinator's node tells the cloud.
                    if (coordinator) _ = Singletons.SharedHTTPHelper.PostMatchKeyedAsync(Constants.Endpoints.OVSMatchStarted, id, s.Key);
                }
                else if (epoch != s.MeshEpochMicros)
                {
                    s.MeshEpochMicros = epoch;
                    _engine.SetMeshEpoch(id, MeshTicks.ToTicks(epoch, Stopwatch.Frequency));
                }
                // Not once the node has stopped serving its game or left the mesh: the hold is over by the node's doing
                // (a give-up closes it in its own line), not by itself.
                if (!s.MeshStopServing && !s.MeshLeft && now >= s.NextHoldSample)
                {
                    // MeshLargestGap resets on each read: once a second, not every tick.
                    s.NextHoldSample = now + TimeSpan.FromSeconds(1);
                    uint gap = _engine.MeshLargestGap(id);
                    bool held = gap > (uint)Math.Max(0, _settings.MeshHoldFrames);
                    if (held && !s.InHold)
                    {
                        s.InHold = true;
                        s.HoldSince = now;
                        s.HoldLargestGap = gap;
                        _log.LogInformation("Match {Match}: hold entered; the game is {Gap} frames past the slowest player", id, gap);
                    }
                    else if (held)
                    {
                        s.HoldLargestGap = Math.Max(s.HoldLargestGap, gap);
                    }
                    else if (s.InHold)
                    {
                        s.InHold = false;
                        _log.LogInformation("Match {Match}: hold left after {Seconds:F1} s; largest gap {Gap} frames", id, (now - s.HoldSince).TotalSeconds, s.HoldLargestGap);
                    }
                }
            }

            if (s.MeshFixedAt is null && mesh.AllPlayersFixed)
            {
                s.MeshFixedAt = now;
                _log.LogInformation("Match {Match}: every player's last frame is fixed", id);
            }
            // The end-of-match notice, once, read before the kicks below change anything: the acting coordinator when every
            // player is fixed or the match is called off, a cut-off node only when the match is over for everyone.
            if (MeshNodeRules.PostEndOfMatch(mesh.IsActingCoordinator, mesh.AllPlayersFixed, mesh.CalledOff, mesh.CutOff,
                    mesh.MatchOverAtCutOff, mesh.OutOfMatch, s.MeshEndPosted))
            {
                s.MeshEndPosted = true;
                // What the engine posts at the end of a match it hosts (RollbackServer's SendEndMatchAsync call); a match
                // called off (or over for everyone at this node's cut-off) says so, and the server voids it.
                bool calledOff = MeshNodeRules.EndIsCallOff(mesh.CalledOff, mesh.CutOff, mesh.MatchOverAtCutOff, mesh.EveryPlayerReportedTheEnd);
                _log.LogInformation("Match {Match}: telling the server the match ended{CalledOff}", id, calledOff ? " (called off)" : "");
                _ = Singletons.SharedHTTPHelper.SendEndMatchAsync(id, s.Key, calledOff);
            }

            // This player's own game froze while another gave up waiting on it: told before this turn's kick, so notice 10
            // (not a call-off's or a cut-off's notice) explains its end, whatever this node's role.
            OwnFreezeNotice(s, mesh);

            // Cut off, called off, out of the match: whether the game is kicked is decided once, at the first of them; each
            // is acted on once. A match that ended for everyone is left to its game (no Kick, still answered).
            if (s.MeshKick is null && (mesh.CutOff || mesh.CalledOff || mesh.OutOfMatch))
            {
                s.MeshKick = MeshNodeRules.KickGame(mesh.CutOff, mesh.CalledOff, mesh.OutOfMatch, mesh.EveryPlayerReportedTheEnd);
                if (s.MeshKick == false)
                    _log.LogInformation("Match {Match}: the match ended for every player; the game is left to finish", id);
            }
            // Why the game is about to be kicked, told to the player once, before the first Kick below (cut off first, then
            // its own slot, another cause, a call-off). Not after the player's own leave or a give-up already explained.
            if (s.MeshKick == true && IsPlayerNode(s.MyIndex) && !s.MeshLeft && !s.MeshStopServing && !s.NoticeOwnEndExplained
                && ((mesh.OutOfMatch && !s.MeshOutOfMatchActed) || (mesh.CutOff && !s.MeshCutOffActed) || (mesh.CalledOff && !s.MeshCalledOffActed)))
            {
                var kind = MeshNoticeRules.ForOwnEnd(kick: true, mesh.CutOff, mesh.OutOfMatchCause, mesh.CalledOff, gaveUp: false,
                    stalledPlayers: 0, s.NoticeOwnEndExplained);
                if (OwnEndNotice(s, mesh, kind, []) is { } notice)
                {
                    s.NoticeOwnEndExplained = true;
                    SendNotice(s, notice);
                }
            }
            if (mesh.OutOfMatch && !s.MeshOutOfMatchActed)
            {
                s.MeshOutOfMatchActed = true;
                if (s.MeshKick == true)
                {
                    _log.LogInformation("Match {Match}: this node is out of the match (its slot was fixed below what its game was told); no longer answering the game", id);
                    // The slot is already fixed: no leave to send.
                    KickMeshGame(s, now, leaveWhy: null);
                }
            }
            if (mesh.CutOff && !s.MeshCutOffActed)
            {
                s.MeshCutOffActed = true;
                if (s.MeshKick == true)
                {
                    _log.LogWarning("Match {Match}: this node has heard no other player for {Seconds:F1} s; it is the one cut off, and its game is sent a Kick",
                        id, s.MeshVanishMicros / 1_000_000.0);
                    KickMeshGame(s, now, "cut off");
                }
            }
            if (mesh.CalledOff && !s.MeshCalledOffActed)
            {
                s.MeshCalledOffActed = true;
                s.MeshCalledOffAt = now;
                if (s.MeshKick == true)
                {
                    _log.LogWarning("Match {Match}: the match is called off: fewer than {Min} players are accounted for; its game is sent a Kick",
                        id, mesh.MinimumPlayers);
                    KickMeshGame(s, now, "called off");
                }
            }

            // Held too long: give up, unless the match ended for everyone (its game is left to finish).
            if (!s.MeshStopServing)
            {
                if (MeshNodeRules.GiveUpGame(MeshHold.GiveUp(heldSeconds, heldFrames, Math.Max(1, _settings.MeshHoldAbandonSeconds), s.MeshFrameMicros),
                        mesh.EveryPlayerReportedTheEnd))
                {
                    s.MeshStopServing = true;
                    // This line closes the open hold: the hold sample logs nothing more.
                    uint largestGap = Math.Max(s.InHold ? s.HoldLargestGap : 0u, _engine.MeshLargestGap(id));
                    s.InHold = false;
                    _log.LogWarning("Match {Match}: no longer answering the game: it has been held for {Seconds:F1} s and advanced {Frames} frames; largest gap {Gap} frames", id, heldSeconds, heldFrames, largestGap);
                    // Why, told to the player before the game is told the match is over: the players stalled now (frames
                    // stopped since the hold began, still in contact), read before the game is abandoned.
                    if (IsPlayerNode(s.MyIndex) && !s.MeshLeft)
                    {
                        var stalled = StalledPlayers(s, mesh);
                        var kind = MeshNoticeRules.ForOwnEnd(kick: false, cutOff: false, MeshOutCause.None, calledOff: false, gaveUp: true, stalled.Count, s.NoticeOwnEndExplained);
                        if (OwnEndNotice(s, mesh, kind, stalled) is { } notice)
                        {
                            s.NoticeOwnEndExplained = true;
                            SendNotice(s, notice);
                        }
                    }
                    // The game is told the match is over, and the engine stops serving it (its cleanup follows).
                    KickSent(s, _engine.AbandonMesh(id), now);
                    // Leave, so the coordinator (if it is still there) can fix this slot.
                    LeaveMesh(s, now, "held too long", gaveUp: true);
                }
            }

            // The notices about other players and about a hold (each decided by MeshNoticeRules), after this turn's kicks.
            MeshNotices(s, mesh, heldSeconds);

            // A session whose game has left lives on to carry and forward, until every player is fixed or the match is
            // called off (and the beacon that says so has had two seconds of repeats), or the game timeout after the leave.
            var gameTimeout = TimeSpan.FromSeconds(Math.Max(10, _settings.GameTimeoutSeconds));
            bool fixedLongEnough = s.MeshFixedAt is { } fixedAt && now - fixedAt >= TimeSpan.FromSeconds(2);
            bool calledOffLongEnough = s.MeshCalledOffAt is { } calledOffAt && now - calledOffAt >= TimeSpan.FromSeconds(2);
            if (s.MeshLeft && (fixedLongEnough || calledOffLongEnough || now - s.MeshLeftAt >= gameTimeout))
            {
                string why = fixedLongEnough ? "every player is fixed" : calledOffLongEnough ? "the match is called off" : "the game timeout after the leave";
                _log.LogInformation("Match {Match}: the mesh session ends ({Why})", id, why);
                _session = null;
            }
        }

        /// <summary>
        /// Sends the local game the Kick (cut off, called off, out of the match): first no longer delivering its datagrams,
        /// as AbandonMesh requires, then the Kick, then (cut off, called off) the leave. Kicks once per session.
        /// </summary>
        private void KickMeshGame(Session s, TimeSpan now, string? leaveWhy)
        {
            if (!s.MeshStopServing)
            {
                s.MeshStopServing = true;
                KickSent(s, _engine.AbandonMesh(s.MatchId), now);
            }
            if (leaveWhy is not null) LeaveMesh(s, now, leaveWhy);
        }

        /// <summary>Keeps what is needed to send the game its Kick again (null: no Kick was sent, nothing to keep).</summary>
        private void KickSent(Session s, byte[]? kick, TimeSpan now)
        {
            if (kick is null || s.GameEndPoint is not { } game) return;
            _kicked = new KickedGame(s.MatchId, game, kick, now);
        }

        /// <summary>
        /// A datagram from the game: if it is the kicked game, a Disconnecting ends the re-sending (it read the Kick, or
        /// left), and play traffic is answered with the Kick again when MeshNodeRules.ResendKick says so.
        /// </summary>
        private void AnswerKickedGame(ClientMessageType type, IPEndPoint from, TimeSpan now)
        {
            if (_kicked is not { } k || !from.Equals(k.EndPoint)) return;
            if (type == ClientMessageType.Disconnecting)
            {
                StopKickResend(k, "the game left");
                return;
            }
            if (!MeshNodeRules.ResendKick((byte)type, MicrosOf(now - k.LastSend), MicrosOf(now - k.FirstKick), disconnectingSeen: false))
                return;
            Send(k.Kick, k.Kick.Length, k.EndPoint);
            k.LastSend = now;
            k.Resends++;
            if (k.Resends == 1)
                _log.LogInformation("Match {Match}: the game is still playing after its Kick; telling it again ({Seconds:F1} s after the Kick)",
                    k.MatchId, (now - k.FirstKick).TotalSeconds);
            else
                _log.LogDebug("Match {Match}: Kick sent again ({Count}, {Seconds:F1} s after the first)", k.MatchId, k.Resends, (now - k.FirstKick).TotalSeconds);
        }

        /// <summary>Ends the re-sending of a Kick; the stop is logged at Information only when a Kick was sent again.</summary>
        private void StopKickResend(KickedGame k, string why)
        {
            _kicked = null;
            if (k.Resends > 0)
                _log.LogInformation("Match {Match}: no longer telling the game its Kick ({Why}); sent again {Count} times, the last {Seconds:F1} s after the first",
                    k.MatchId, why, k.Resends, (k.LastSend - k.FirstKick).TotalSeconds);
            else
                _log.LogDebug("Match {Match}: no longer watching the kicked game ({Why}); its Kick was not sent again", k.MatchId, why);
        }

        private static long MicrosOf(TimeSpan span) => span.Ticks / (TimeSpan.TicksPerMillisecond / 1000);

        private void FlushMesh(Session s, MeshSession mesh)
        {
            while (mesh.TryDequeueOutgoing(out ushort to, out byte[] datagram))
            {
                if (s.Peers.TryGetValue(to, out var path) && path.State == PeerPathState.Open && path.Live is { } live)
                    Send(datagram, datagram.Length, live);
            }
        }

        /// <summary>Acts on the session's verdict, once.</summary>
        private void MeshAct(Session s, MeshSession mesh, TimeSpan now)
        {
            s.MeshActed = true;
            _log.LogInformation("Match {Match}: mesh verdict {Mode}: {Reason}", s.MatchId, mesh.Mode, mesh.ModeReason);
            switch (mesh.Mode)
            {
                case MeshMode.Mesh:
                    _engine.PreloadMatchConfig(s.MatchId, s.Config!);
                    _engine.ConfigureMesh(s.MatchId, new RollbackServer.MeshMatchOptions(
                        s.GameIndex, Math.Max(0, _settings.MeshHoldFrames), _settings.MeshHoldMaxRift));
                    s.Role = Role.Mesh;
                    s.Phase = Phase.Serving;
                    s.Target = null;
                    s.TargetIsRelay = false;
                    _log.LogInformation("Match {Match}: this node's engine serves its own game; the other slots come from the mesh", s.MatchId);
                    if (s.MyIndex == s.HostIndex)
                    {
                        _ = Singletons.SharedHTTPHelper.PostMatchKeyedAsync(Constants.Endpoints.OVSP2PReady, s.MatchId, s.Key);
                    }
                    break;

                case MeshMode.Host:
                case MeshMode.OlderHost:
                    if (s.Role == Role.Host)
                    {
                        // The coordinator keeps its session: its Host beacon is repeated for a node that missed it.
                        TryHostServe(s);
                        break;
                    }
                    // The host design, exactly: only the path to the host, which this node forwards to once it is open.
                    s.Mesh = null;
                    foreach (var index in s.Peers.Keys.Where(i => !s.Expected.Contains(i)).ToList()) s.Peers.Remove(index);
                    s.PeersComplete = s.Expected.All(i => s.Peers.TryGetValue(i, out var p) && p.HasCandidates);
                    if (s.Role == Role.Forwarder && s.Target is null && s.Peers.TryGetValue(s.HostIndex, out var host) && host.State == PeerPathState.Open)
                        UseTarget(s, host.Live!, relay: false);
                    break;

                case MeshMode.Relay:
                    // The coordinator's own verdict, or (any other player or a spectator) its Relay beacon, which also
                    // reaches a node with no direct path to the coordinator through the others' forwarding. The session
                    // stays a second for sending only, so that beacon repeats: a single copy is easily lost.
                    FallBack(s, s.MyIndex == s.HostIndex ? mesh.ModeReason : "the coordinator's verdict was the relay",
                        meshLingerUntil: now + TimeSpan.FromSeconds(1));
                    break;
            }
        }

        /// <summary>
        /// The local game has left the match (Disconnecting, gone from the engine, timed out, or the node is stopping): once.
        /// <paramref name="playerQuit"/>: the player chose to leave (Disconnecting or the mod's ParentQuit, MeshNoticeRules.IsPlayerQuit);
        /// the leave then carries the quit mark, read only by the other nodes' notices. <paramref name="gaveUp"/>: the node
        /// abandoned its game after a hold that went on too long; the leave then carries the give-up mark (the same).
        /// </summary>
        private void LeaveMesh(Session s, TimeSpan now, string why, bool playerQuit = false, bool gaveUp = false)
        {
            if (s.MeshLeft || s.Mesh is null) return;
            s.MeshLeft = true;
            s.MeshLeftAt = now;
            s.Mesh.LocalLeft(NowMicros(), playerQuit, gaveUp);
            if (playerQuit)
                _log.LogInformation("Match {Match}: the game leaves the mesh ({Why}); the player's own quit; the session stays to carry and forward", s.MatchId, why);
            else
                _log.LogInformation("Match {Match}: the game leaves the mesh ({Why}); the session stays to carry and forward", s.MatchId, why);
        }

        // ── In-match notices (MeshNoticeRules decides, MatchNotices words them) ──

        /// <summary>
        /// One notice for this node's player: always an Information line (the bench reads it); then, with a parent token
        /// and a keepalive heard, the Notice datagram to the endpoint that keepalive came from.
        /// </summary>
        private void SendNotice(Session s, MatchNotice n)
        {
            _log.LogInformation("Match {Match}: notice {Number} for the player: {Title} | {Caption}", s.MatchId, (byte)n.Kind, n.Title, n.Caption);
            if (_parentToken is { } token && _parentEndPoint is { } to)
            {
                var data = P2PProtocol.Encode(new NoticeMessage(token, ++_noticeId, MatchNotices.Seconds, n.Title, n.Caption));
                Send(data, data.Length, to);
            }
        }

        /// <summary>The other players of the match by the config (spectator entries left out), never this node's own.</summary>
        private static IEnumerable<ushort> OtherPlayers(Session s) =>
            s.Config?.Players.Where(e => !OVSMatchConfig.IsSpectatorEntry(e) && e.PlayerIndex != s.MyIndex).Select(e => e.PlayerIndex).Distinct()
            ?? Enumerable.Empty<ushort>();

        /// <summary>
        /// The other players of the mesh session, by the same rule as its options (CreateMeshSession: no bot, no
        /// spectator), so every index here is one the session knows. Ascending.
        /// </summary>
        private static IEnumerable<ushort> OtherMeshPlayers(Session s) =>
            s.Config?.Players.Where(e => !e.IsBot && !OVSMatchConfig.IsSpectatorEntry(e) && e.PlayerIndex != s.MyIndex)
                .Select(e => e.PlayerIndex).Distinct().OrderBy(i => i)
            ?? Enumerable.Empty<ushort>();

        /// <summary>
        /// The players the hold is stalled on now (MeshNoticeRules.IsStalled against the frontiers kept when this hold
        /// began), ascending. A player with no frontier kept (no hold on) is never stalled.
        /// </summary>
        private static IReadOnlyList<ushort> StalledPlayers(Session s, MeshSession mesh) =>
            OtherMeshPlayers(s)
                .Where(p => s.NoticeHoldFrontierAtStart.TryGetValue(p, out uint atStart)
                    && MeshNoticeRules.IsStalled(mesh.Facts(p), atStart, mesh.FrontierOf(p)))
                .ToList();

        /// <summary>The names a notice may carry (MeshNoticeRules.NamesOf over the config's non-spectator entries).</summary>
        private static IReadOnlyList<string?> NoticeNames(Session s, IEnumerable<ushort> players) =>
            MeshNoticeRules.NamesOf(players, s.MyIndex,
                p => s.Config?.Players.FirstOrDefault(e => e.PlayerIndex == p && !OVSMatchConfig.IsSpectatorEntry(e))?.PlayerName);

        /// <summary>The notice for this player's own abnormal end (MeshNoticeRules.ForOwnEnd's kind), its names filled.</summary>
        private static MatchNotice? OwnEndNotice(Session s, MeshSession mesh, MatchNoticeKind? kind, IReadOnlyList<ushort> stalled) => kind switch
        {
            MatchNoticeKind.YourConnection => MatchNotices.YourConnection(),
            MatchNoticeKind.Dropped => MatchNotices.Dropped(),
            // The players this node has lost, never one whose game reported the end of the match.
            MatchNoticeKind.CalledOff => MatchNotices.CalledOff(NoticeNames(s, mesh.LostPlayers().Where(p => !mesh.Facts(p).ReportedEnd))),
            MatchNoticeKind.Abandoned => MatchNotices.Abandoned(NoticeNames(s, stalled)),
            _ => null,
        };

        /// <summary>
        /// Notice 10, once per match: another player left having given up waiting (decided now or on an earlier turn) while
        /// this node's own game has sent nothing for the hold's 2 s, so the others waited on this game. Run before the kick
        /// block, with the game's state as it stands before this turn's kick, so it is the notice sent in either role; it
        /// explains this player's end, and a cut-off, call-off or give-up after it says nothing more.
        /// </summary>
        private void OwnFreezeNotice(Session s, MeshSession mesh)
        {
            if (!IsPlayerNode(s.MyIndex)) return;
            bool localGone = s.MeshLeft || s.MeshStopServing || s.MeshKick == true;
            bool sawGiveUpLeaver = false;
            foreach (ushort p in OtherPlayers(s))
            {
                var facts = mesh.Facts(p);
                sawGiveUpLeaver |= (facts.Fixed || facts.GameLeft || facts.SteppedDown) && MeshNoticeRules.IsGiveUpLeave(facts);
            }
            if (!MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver, MicrosSinceLastPlay(s), localGone, mesh.LocalReportedEnd, s.NoticeOwnFreezeTold))
                return;
            s.NoticeOwnFreezeTold = true;
            s.NoticeOwnEndExplained = true;
            SendNotice(s, MatchNotices.GameFroze());
        }

        /// <summary>
        /// The notices about other players and about a hold, once a turn (after the kicks and the give-up, so a game gone
        /// this turn hears nothing more): one per other player per match, one per hold.
        /// </summary>
        private void MeshNotices(Session s, MeshSession mesh, double heldSeconds)
        {
            if (!IsPlayerNode(s.MyIndex)) return;
            bool localGone = s.MeshLeft || s.MeshStopServing || s.MeshKick == true;
            long nowMicros = NowMicros();
            bool anyFrozen = false;
            foreach (ushort p in OtherPlayers(s))
            {
                var facts = mesh.Facts(p);
                anyFrozen |= facts.Frozen;
                bool outOfMatch = facts.Fixed || facts.GameLeft || facts.SteppedDown;
                if (s.NoticeAnnounced.Contains(p) || !outOfMatch) continue;
                if (!s.NoticeOutSince.TryGetValue(p, out long since)) s.NoticeOutSince[p] = since = nowMicros;
                var kind = MeshNoticeRules.ForOtherPlayer(facts, mesh.LocalReportedEnd, localGone, nowMicros - since);
                if (kind is null)
                {
                    // A player who gave up waiting is nobody's lost connection: decided now, without a notice.
                    if (MeshNoticeRules.IsGiveUpLeave(facts)) s.NoticeAnnounced.Add(p);
                    continue;
                }
                s.NoticeAnnounced.Add(p);
                string? name = NoticeNames(s, [p]) is { Count: > 0 } named ? named[0] : null;
                SendNotice(s, kind == MatchNoticeKind.Left ? MatchNotices.Left(name) : MatchNotices.LostConnection(name));
            }

            // A hold that keeps going; never once this game reported the end of the match (it lingers, and a hold then is
            // the others leaving, not a problem).
            if (!mesh.Started || s.NoticeHoldAnnounced || heldSeconds < MeshNoticeRules.HoldSeconds
                || mesh.LocalReportedEnd || mesh.EveryPlayerReportedTheEnd) return;
            var stalled = StalledPlayers(s, mesh);
            var hold = MeshNoticeRules.ForHold(heldSeconds, anyFrozen, (s.MeshFixedLogged & ~s.NoticeHoldFixedAtStart) != 0,
                gameStillServed: !s.MeshStopServing && !s.MeshLeft, stalled.Count, s.NoticeHoldAnnounced);
            if (hold is null) return;
            s.NoticeHoldAnnounced = true;
            SendNotice(s, MatchNotices.Waiting(NoticeNames(s, stalled)));
        }

        /// <summary>The node is stopping: a mesh player whose game is still in the match leaves first. True when there is a leave to send.</summary>
        private bool LeaveMeshOnStop(TimeSpan now)
        {
            var s = _session;
            if (s is null || s.Role != Role.Mesh || s.Mesh is null || s.MeshLeft || !IsPlayerNode(s.GameIndex)) return false;
            LeaveMesh(s, now, "the node is stopping");
            return true;
        }

        private void UseTarget(Session s, IPEndPoint target, bool relay)
        {
            s.Target = target;
            s.TargetIsRelay = relay;
            s.Phase = Phase.Serving;
            _log.LogInformation("Match {Match}: forwarding the game to {Target}{Kind}", s.MatchId, target, relay ? " (relay)" : " (host's node)");
        }

        private void FallBack(Session s, string reason, TimeSpan? meshLingerUntil = null)
        {
            if (s.RelayLookup is not null) return;      // already asked
            s.FellBack = true;
            if (s.Eligible)
            {
                // The match goes to the relay (never from a mesh-serving node): the session goes, and with it its traffic.
                // On a Relay verdict it goes a second later (MeshTick), sending only until then.
                if (meshLingerUntil is { } until && s.Mesh is not null) s.MeshLingerUntil = until;
                else s.Mesh = null;
                s.MeshActed = true;
            }
            if (s.Role == Role.Host)
            {
                // The peers that reached this node must follow it, or they wait on a host that no longer hosts.
                s.NotifyFallback = true;
                _log.LogWarning("Match {Match}: telling the peers on open paths that the match goes to the relay", s.MatchId);
            }
            var relay = s.Relay ?? _relay;
            if (relay is not null)
            {
                _log.LogWarning("Match {Match}: {Reason}; falling back to the configured relay at {Relay}{Was}", s.MatchId, reason, relay,
                    s.Role == Role.Host ? " (this node would have hosted)" : "");
                s.Role = Role.Forwarder;
                UseTarget(s, relay, relay: true);
                return;
            }
            // The server deploys the relay for this match on the first report and answers with its address.
            _log.LogWarning("Match {Match}: {Reason}; asking the server for a relay{Was}", s.MatchId, reason,
                s.Role == Role.Host ? " (this node would have hosted)" : "");
            s.Role = Role.Forwarder;
            // A forwarder leaving the host's node: no target until the answer comes (the lookup is applied only to a
            // session without one), so the game's datagrams wait as they do while punching.
            s.Target = null;
            s.TargetIsRelay = false;
            s.RelayLookup = LookUpRelayAsync(s.MatchId, s.Key);
        }

        private async Task<IPEndPoint?> LookUpRelayAsync(string matchId, string key)
        {
            string body = await Singletons.SharedHTTPHelper.PostMatchKeyedForBodyAsync(Constants.Endpoints.OVSP2PFailed, matchId, key);
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                var answer = System.Text.Json.JsonSerializer.Deserialize(body, OVSJsonContext.Default.P2PRelayResponse);
                if (answer is null || answer.Port <= 0 || string.IsNullOrWhiteSpace(answer.Host)) return null;
                return LocalCandidates.Parse($"{answer.Host}:{answer.Port}");
            }
            catch (System.Text.Json.JsonException e)
            {
                _log.LogError("Match {Match}: the relay answer could not be read: {Error}; body {Body}", matchId, e.Message, body);
                return null;
            }
        }

        private void Send(byte[] data, int length, IPEndPoint to)
        {
            try
            {
                _socket.SendTo(data, 0, length, SocketFlags.None, to);
            }
            catch (SocketException e)
            {
                _log.LogDebug("Send to {To} failed: {Error}", to, e.SocketErrorCode);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _engine.DisposeAsync();
            _socket.Dispose();
        }
    }
}
