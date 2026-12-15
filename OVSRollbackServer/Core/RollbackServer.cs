// RollbackServer.cs
using Microsoft.Extensions.Logging;
using OVS.Rollback.Common;
using OVS.Rollback.Configuration;
using OVS.Rollback.Core;
using OVS.Rollback.Core.Rift;
using OVS.Rollback.Models;
using OVS.Rollback.Utils;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using static OVS.Rollback.Core.Constants;
using static OVS.Rollback.Core.LoggerTemplates;

namespace OVS.Rollback.Core
{
    public sealed partial class RollbackServer : IAsyncDisposable
    {
        // Configuration-driven constants (updated from config at runtime)
        private float TargetFrameTime => 1000f / ServerConfiguration.Instance.Performance.TargetFrameRate;
        private float PingAlpha => ServerConfiguration.Instance.RiftCalculation.PingAlpha;
        private float RiftAlpha => ServerConfiguration.Instance.RiftCalculation.RiftAlpha;
        // Capped at the client's per-slot limit whatever the configuration says; Start() warns
        // when the configured value is higher.
        private byte MaxInputsPerFrame => (byte)Math.Min(
            (int)ServerConfiguration.Instance.GameLogic.MaxInputsPerFrame, Constants.ClientLimits.MaxFramesPerSlot);
        private int DisconnectTimeout => ServerConfiguration.Instance.GameLogic.DisconnectTimeoutSeconds;
        /// <summary>At most this many prediction lines per player within PredictionLogWindowSeconds (PlayerInfo.PredictionLog).</summary>
        internal const int PredictionLogLimit = 3;
        /// <summary>The window of PredictionLogLimit; the predictions beyond the limit are reported in one line when it ends.</summary>
        internal const int PredictionLogWindowSeconds = 10;

        private readonly ushort _port;
        private readonly int _maxPlayers;
        private readonly Socket _socket;
        private readonly object _sendLock = new();
        private readonly HttpClient _httpClient;
        private readonly HTTPHelper _httpHelper;
        private readonly ILogger<RollbackServer> _logger;

        private readonly ConcurrentDictionary<string, MatchState> _matches = new();
        private readonly ConcurrentDictionary<string, PlayerInfo> _players = new();
        private readonly SemaphoreSlim _matchCreationLock = new(1, 1);
        private OVSMatchConfig? matchConfig = default;
        private ConcurrentBag<string> connections = new();

        // ── Lifecycle ──
        private volatile bool _running;
        private Task? _udpTask;
        // False when a host (the P2P node) owns the socket and hands datagrams in through Deliver.
        private readonly bool _ownsReceiveLoop = true;
        // Match configs a host fetched before the first NewConnection (the P2P node fetches its own to
        // learn its role); consulted before the HTTP fetch so a match is registered once.
        private readonly ConcurrentDictionary<string, OVSMatchConfig> _preloadedConfigs = new();

        // ── Configuration ──
        public string BaseUrl { get; private set; } = "";

        /// <summary>
        /// A match's tick loop just started (every player ready). Raised whether or not match status events are on;
        /// the P2P node uses it to post /ovs_match_started, which it may do with the match key alone.
        /// </summary>
        public event Action<string, string>? MatchStarted;
        public bool IsOVS { get; private set; }
        public bool IsMVSI { get; private set; }

        // ═══════════════════════════════════════════
        //  Constructor / Lifecycle
        // ═══════════════════════════════════════════

        public RollbackServer(
            ILogger<RollbackServer> logger,
            ushort port = Constants.GameServerPort,
            int maxPlayers = Constants.MaxPlayers)
        {
            _logger = logger;
            //_httpHelper = new HTTPHelper(_logger);
            _httpHelper = Singletons.SharedHTTPHelper;
            _port = port;
            _maxPlayers = maxPlayers;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            // Initialize HttpClient with configured timeout
            var config = ServerConfiguration.Instance;
            _httpClient = new HttpClient {
                Timeout = TimeSpan.FromSeconds(config.Networking.HttpTimeoutSeconds)
            };

            BaseUrl = Utilities.GetBaseUrlFromEnv(_logger) ?? string.Empty;
            IsOVS = Utilities.IsOVS;
            IsMVSI = Utilities.IsMVSI;

            if (BaseUrl.StringIsNullOrEmpty)
            {
                string errorMsg = "No base URL configured. Set Server__BaseUrl or OVS_SERVER in the environment, or Server.BaseUrl in the config file.";
                _ = Events.SendTerminatingErrorEvent(this, StatusEventArgs.CreateNew(
                        description: "ConfigurationError",
                        matchEvent: "TerminatingError",
                        matchDescription: errorMsg,
                        exception: new InvalidOperationException(errorMsg)
                        )
                    );
            }

            string serverType = IsOVS ? "OVS" : (IsMVSI ? "MVSI" : "Unknown");
            Log.ServerStarted(_logger, serverType, _port);
        }

        /// <summary>
        /// The engine on a socket its host owns: the host binds it, runs the receive loop, and hands every
        /// game datagram to <see cref="Deliver"/>. Sends go out on the same socket. Used by the P2P node, which
        /// shares one socket between the game and its own peer protocol.
        /// </summary>
        public RollbackServer(ILogger<RollbackServer> logger, Socket socket, int maxPlayers = Constants.MaxPlayers)
            : this(logger, (ushort)((socket.LocalEndPoint as IPEndPoint)?.Port ?? 0), maxPlayers, socket)
        {
            _ownsReceiveLoop = false;
        }

        private RollbackServer(ILogger<RollbackServer> logger, ushort port, int maxPlayers, Socket socket)
            : this(logger, port, maxPlayers)
        {
            _socket.Dispose();
            _socket = socket;
        }

        /// <summary>
        /// A match config already fetched for <paramref name="matchId"/>; the first NewConnection for it uses
        /// this instead of fetching one.
        /// </summary>
        public void PreloadMatchConfig(string matchId, OVSMatchConfig config) => _preloadedConfigs[matchId] = config;

        /// <summary>
        /// Whether a match nobody preloaded fetches its own config from /ovs_register (the relay: always). The P2P node
        /// turns it off: it checks the server's signature on every config and preloads the ones it trusts, so a match
        /// it did not preload has no config here.
        /// </summary>
        public bool FetchUnloadedConfigs { get; set; } = true;

        /// <summary>
        /// Where each recipient's InputRecord is written (every slot, frame and input word it was sent, first time only);
        /// null or empty: off. The P2P node sets it from Node.InputRecordDirectory.
        /// </summary>
        public string? InputRecordDirectory
        {
            get => _inputRecordDirectory;
            set => _inputRecordDirectory = string.IsNullOrEmpty(value) ? null : value;
        }
        private string? _inputRecordDirectory;

        // ═══════════════════════════════════════════
        //  Mesh mode: the engine serves one local game; the other slots are fed from outside
        // ═══════════════════════════════════════════

        /// <summary>A mesh match's options: the local game's slot (8888 or above: a spectator) and its hold.</summary>
        public sealed record MeshMatchOptions(ushort LocalIndex, int HoldFrames, float HoldMaxRift);

        // Mesh states of matches not created yet, by match id: ConfigureMesh fills it, match creation takes from it. The
        // same object then hangs on the match, so StartMesh and the Set* calls made before the game connects carry over.
        private readonly ConcurrentDictionary<string, MeshMatchState> _meshPending = new();

        /// <summary>Own-slot inputs as stored (matchId, slot, first frame, words); from the receive thread or the tick thread.</summary>
        public event Action<string, int, uint, uint[]>? MeshLocalInputs;
        /// <summary>The local game's ReadyToStartMatch (a spectator: on its connection).</summary>
        public event Action<string, bool>? MeshLocalReady;
        /// <summary>The local game's first MatchResult: its winning team.</summary>
        public event Action<string, int>? MeshLocalResult;
        /// <summary>The local game is gone (the all-disconnected cleanup, which in mesh mode posts nothing).</summary>
        public event Action<string>? MeshLocalGone;

        /// <summary>
        /// Puts <paramref name="matchId"/> in mesh mode. Called before the game's NewConnection, it is applied when the
        /// match is created; on a match that exists it applies at once (its options replaced if it already is one).
        /// </summary>
        public void ConfigureMesh(string matchId, MeshMatchOptions options)
        {
            if (_matches.TryGetValue(matchId, out var existing))
            {
                var attached = existing.AttachMesh(new MeshMatchState(options));
                attached.Options = options;
                MeshAttachedLate(existing, attached);
                return;
            }
            _ = _meshPending.AddOrUpdate(matchId,
                _ => new MeshMatchState(options),
                (_, s) => { s.Options = options; return s; });
            // The match may have been published between the first look and the store: creation takes from the pending
            // map only after it publishes, so one of the two sides sees the other.
            if (_matches.TryGetValue(matchId, out var created) && _meshPending.TryRemove(matchId, out var taken))
            {
                var attached = created.AttachMesh(taken);
                attached.Options = taken.Options;
                MeshAttachedLate(created, attached);
            }
        }

        public bool HasMatch(string matchId) => _matches.ContainsKey(matchId);

        /// <summary>The mesh state of <paramref name="matchId"/>, pending or on its match; null for anything else.</summary>
        private MeshMatchState? MeshStateFor(string matchId)
        {
            // Pending first: creation publishes the match before it takes the pending state, so a miss here means the
            // match (if any) is already published.
            if (_meshPending.TryGetValue(matchId, out var pending)) return pending;
            return _matches.TryGetValue(matchId, out var match) ? match.Mesh : null;
        }

        /// <summary>
        /// Starts a mesh match's tick loop on <paramref name="epochTimestamp"/> (Stopwatch ticks of frame 0): before it the
        /// loop sends nothing, StartGame included. On a match whose game has not connected yet, the loop starts when it does.
        /// </summary>
        public void StartMesh(string matchId, long epochTimestamp)
        {
            var mesh = MeshStateFor(matchId);
            if (mesh is null) return;
            mesh.Epoch = epochTimestamp;
            mesh.MarkStarted();
            TryStartMeshTick(mesh);
        }

        /// <summary>Moves a mesh match's epoch (the tick loop re-reads it every iteration).</summary>
        public void SetMeshEpoch(string matchId, long epochTimestamp)
        {
            if (MeshStateFor(matchId) is { } mesh) mesh.Epoch = epochTimestamp;
        }

        /// <summary>Hands the engine another player's frames; TryAdd per frame. The local slot and a slot out of range are ignored.</summary>
        public void DeliverMeshInputs(string matchId, int slot, uint start, ReadOnlySpan<uint> words)
        {
            if (!_matches.TryGetValue(matchId, out var match) || match.Mesh is not { } mesh) return;
            if (slot < 0 || slot >= match.Inputs.Count || slot == mesh.Options.LocalIndex) return;
            var inputMap = match.Inputs[slot];
            for (int i = 0; i < words.Length; i++)
            {
                inputMap.TryAdd(start + (uint)i, words[i]);
            }
        }

        /// <summary>The frame the local game is held near; uint.MaxValue: none.</summary>
        public void SetMeshHoldFrontier(string matchId, uint frame)
        {
            if (MeshStateFor(matchId) is { } mesh) mesh.HoldFrontier = frame;
        }

        /// <summary>The ping the local game is told under RiftCalculation.HostPingParity; -1: none (its own measured ping).</summary>
        public void SetMeshToldPing(string matchId, short ping)
        {
            if (MeshStateFor(matchId) is { } mesh) mesh.ToldPing = ping;
        }

        /// <summary>
        /// How long the hold has been engaged for the local game without a break (its own term, gap - HoldFrames, 1 or
        /// more on every tick since), in seconds; 0 when it is not engaged.
        /// </summary>
        public double MeshHeldSeconds(string matchId)
            => MeshStateFor(matchId) is { } mesh ? mesh.HeldSeconds(Stopwatch.GetTimestamp()) : 0.0;

        /// <summary>
        /// How many frames the local game's reported frame has advanced since the hold became engaged (the stretch
        /// MeshHeldSeconds counts); 0 when it is not engaged.
        /// </summary>
        public int MeshHeldFrames(string matchId)
            => MeshStateFor(matchId) is { } mesh ? mesh.HeldFrames() : 0;

        /// <summary>
        /// How many frames the local game is behind the mesh frame clock: the clock's current frame minus the game's last
        /// reported frame, never negative; 0 before the start and for a spectator.
        /// </summary>
        public int MeshLagFrames(string matchId)
        {
            if (!_matches.TryGetValue(matchId, out var match) || match.Mesh is not { } mesh) return 0;
            if (mesh.LocalIsSpectator || !mesh.Started || !match.IsTickRunning) return 0;
            if (FindMeshLocal(match, mesh) is not { } local) return 0;
            uint clientFrame;
            lock (local.Lock) clientFrame = local.LastClientFrame;
            uint clock = match.CurrentFrame;
            return clock > clientFrame ? (int)Math.Min(clock - clientFrame, int.MaxValue) : 0;
        }

        // The Kick reason sent when a mesh match is given up. The game knows two values: 2 (desync, with a frame) and
        // 1, NotAllPlayersConnectedInTime; a player that can no longer be heard from is the closer of the two.
        private const ushort MeshAbandonKickReason = 1;

        /// <summary>
        /// Gives up a mesh match: the local game is sent a Kick (the match is over for it) and marked disconnected, so
        /// the tick sends it nothing more and the all-disconnected cleanup ends the match (MeshLocalGone). The caller
        /// must stop delivering the game's datagrams first: an Input marks the player connected again.
        /// Returns the Kick datagram as it was sent (rebuilt from the sequence it was sent with), so the caller can send it
        /// again to a game that did not read it; null when no Kick was sent.
        /// </summary>
        public byte[]? AbandonMesh(string matchId)
        {
            if (!_matches.TryGetValue(matchId, out var match) || match.Mesh is not { } mesh) return null;
            if (FindMeshLocal(match, mesh) is not { } local) return null;
            uint clientFrame;
            lock (local.Lock) clientFrame = local.LastClientFrame;
            // Sent before the player is marked: SendServerMessage sends nothing to a disconnected player.
            var kick = new KickPayload { Reason = MeshAbandonKickReason, Param1 = clientFrame };
            uint sequence = SendServerMessage(match, local, ServerMessageType.Kick, kick);
            lock (local.Lock) local.Disconnected = true;
            _logger.LogWarning("Mesh match {MatchId}: given up; the local game was sent a Kick at its frame {Frame}", matchId, clientFrame);
            if (sequence == 0) return null;
            // The same bytes SendServerMessage built: the Kick payload's size does not depend on the slot count.
            var header = new ServerHeader { Type = ServerMessageType.Kick, Sequence = sequence };
            return CompressionHelper.Compress(MessageSerializer.SerializeServerMessage(header, kick, match.TeamSlotCount));
        }

        private static PlayerInfo? FindMeshLocal(MatchState match, MeshMatchState mesh)
        {
            foreach (var kvp in match.Players)
                if (IsMeshLocal(mesh, kvp.Value)) return kvp.Value;
            return null;
        }

        /// <summary>The largest gap (game frame minus frontier) since the last call; 0: none.</summary>
        public uint MeshLargestGap(string matchId)
            => MeshStateFor(matchId) is { } mesh ? mesh.TakeLargestGap() : 0u;

        /// <summary>
        /// Starts the tick loop of a mesh match once both StartMesh was called and the local game has connected. Each side
        /// writes its flag with a full fence before reading the other's, so whichever comes second starts it.
        /// </summary>
        private void TryStartMeshTick(MeshMatchState mesh)
        {
            if (mesh.Started && mesh.LocalConnected && mesh.Match is { } match && !match.IsTickRunning)
            {
                _logger.LogInformation("Mesh match {MatchId}: starting the tick loop on its epoch", match.MatchId);
                StartTickLoop(match);
            }
        }

        /// <summary>
        /// The local game of a mesh match has connected: its ping phase starts, a spectator is reported ready (it is
        /// ready from its connection), and the tick loop starts if StartMesh came first. Every step is idempotent.
        /// </summary>
        private void MeshLocalConnected(MatchState match, MeshMatchState mesh, PlayerInfo local)
        {
            StartPingPhase(match);
            if (local.IsSpectator) RaiseMeshLocalReady(match.MatchId, true);
            mesh.MarkLocalConnected();
            TryStartMeshTick(mesh);
        }

        /// <summary>
        /// ConfigureMesh attached <paramref name="mesh"/> to a match that already exists: if its local game is already
        /// registered, it is treated as connecting now.
        /// </summary>
        private void MeshAttachedLate(MatchState match, MeshMatchState mesh)
        {
            foreach (var kvp in match.Players)
            {
                if (IsMeshLocal(mesh, kvp.Value))
                {
                    MeshLocalConnected(match, mesh, kvp.Value);
                    return;
                }
            }
        }

        /// <summary>Whether <paramref name="player"/> is the mesh match's local game.</summary>
        private static bool IsMeshLocal(MeshMatchState mesh, PlayerInfo player)
            => mesh.LocalIsSpectator ? player.IsSpectator : !player.IsSpectator && player.PlayerIndex == mesh.Options.LocalIndex;

        private void RaiseMeshLocalInputs(string matchId, int slot, uint start, uint[] words)
        {
            try { MeshLocalInputs?.Invoke(matchId, slot, start, words); }
            catch (Exception ex) { _logger.LogError(ex, "MeshLocalInputs handler failed for match {MatchId}", matchId); }
        }

        private void RaiseMeshLocalReady(string matchId, bool ready)
        {
            try { MeshLocalReady?.Invoke(matchId, ready); }
            catch (Exception ex) { _logger.LogError(ex, "MeshLocalReady handler failed for match {MatchId}", matchId); }
        }

        /// <summary>
        /// Raises MeshLocalInputs for the own-slot frames the tick's prediction stored, one call per run of consecutive
        /// frames, with the words read back from the map.
        /// </summary>
        private void RaiseMeshPredictions(MatchState match, MeshMatchState mesh)
        {
            var frames = mesh.PredictedFrames;
            if (frames.Count == 0) return;
            int slot = mesh.Options.LocalIndex;
            var inputMap = match.Inputs[slot];
            int i = 0;
            while (i < frames.Count)
            {
                int j = i + 1;
                while (j < frames.Count && frames[j] == frames[j - 1] + 1) j++;
                var words = new uint[j - i];
                for (int k = 0; k < words.Length; k++)
                    inputMap.TryGetValue(frames[i + k], out words[k]);
                RaiseMeshLocalInputs(match.MatchId, slot, frames[i], words);
                i = j;
            }
            frames.Clear();
        }

        public void Start()
        {
            if (_running)
            {
                return;
            }

            _running = true;
            TickTiming.Calibrate(_logger);

            byte configuredMaxInputs = ServerConfiguration.Instance.GameLogic.MaxInputsPerFrame;
            if (configuredMaxInputs > Constants.ClientLimits.MaxFramesPerSlot)
            {
                _logger.LogWarning(
                    "GameLogic.MaxInputsPerFrame is {Configured}, but the game client holds at most {Limit} " +
                    "inputs per player slot and overwrites its own memory past that. Using the limit instead.",
                    configuredMaxInputs, Constants.ClientLimits.MaxFramesPerSlot);
            }

            string configuredRift = ServerConfiguration.Instance.RiftCalculation.Algorithm;
            if (RiftAlgorithms.TryGet(configuredRift, out var riftAlgorithm))
            {
                _logger.LogInformation("Rift algorithm: {Algorithm}", riftAlgorithm.Name);
            }
            else
            {
                _logger.LogWarning(
                    "RiftCalculation.Algorithm is '{Configured}', which is not {Legacy} or {ClientMatched}. Using {Fallback}.",
                    configuredRift, RiftAlgorithms.Legacy.Name, RiftAlgorithms.ClientMatched.Name, riftAlgorithm.Name);
            }

            string reportedPing = ServerConfiguration.Instance.RiftCalculation.ReportedPing;
            if (reportedPing is not null
                && (reportedPing.Equals("Raw", StringComparison.OrdinalIgnoreCase)
                    || reportedPing.Equals("Smoothed", StringComparison.OrdinalIgnoreCase)
                    || reportedPing.Equals("Peak", StringComparison.OrdinalIgnoreCase)))
                _logger.LogInformation("Reported ping: {Mode}", reportedPing);
            else
                _logger.LogWarning("RiftCalculation.ReportedPing is '{Configured}', which is not Raw, Smoothed or Peak. Using Raw.", reportedPing);

            var parity = ServerConfiguration.Instance.RiftCalculation;
            if (parity.HostPingParity)
            {
                if (!PingParity.TryGetAggregate(parity.PingParityAggregate, out string aggregate))
                    _logger.LogWarning("RiftCalculation.PingParityAggregate is '{Configured}', which is not {Slowest} or {Mean}. Using {Slowest}.",
                        parity.PingParityAggregate, PingParity.Slowest, PingParity.Mean, PingParity.Slowest);
                float scale = PingParity.Scale(parity.PingParityScale);
                if (scale != parity.PingParityScale)
                    _logger.LogWarning("RiftCalculation.PingParityScale is {Configured}, which is not a positive number. Using 1.", parity.PingParityScale);
                if (scale < 1f && !parity.PingParityEveryone)
                    _logger.LogWarning("RiftCalculation.PingParityScale is {Scale} with PingParityEveryone off: the host's game is told less than the guests measure, so it gets less input delay than they do.", scale);
                if (parity.PingParityTickRateCompensation && !parity.PingParityEveryone)
                    _logger.LogWarning("RiftCalculation.PingParityTickRateCompensation is on with PingParityEveryone off: in a match faster than 60 Hz the host's game is told more than the guests measure, so it gets more input delay than they do.");
                if (!PingParity.TryGetSource(parity.PingParitySource, out string source))
                    _logger.LogWarning("RiftCalculation.PingParitySource is '{Configured}', which is not {Smoothed} or {Median}. Using {Smoothed}.",
                        parity.PingParitySource, PingParity.Smoothed, PingParity.Median, PingParity.Smoothed);
                _logger.LogInformation("Ping parity: {Aggregate} remote round trip ({Source}{Window}) x {Scale}{Compensation}, told to {Who}",
                    aggregate, source, source == PingParity.Median ? $" over {parity.PingParityMedianWindowMs} ms" : "", scale,
                    parity.PingParityTickRateCompensation ? ", tick rate compensated" : "",
                    parity.PingParityEveryone ? "every active player" : "the host's game");
            }

            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

            if (_ownsReceiveLoop)
            {
                // Apply low-latency socket options (DSCP EF, buffers, DontFragment), then bind and receive.
                SocketConfigurator.ConfigureForLowLatency(_socket, _logger, ServerConfiguration.Instance.Networking);
                _socket.Bind(new IPEndPoint(IPAddress.Any, _port));
                _udpTask = Task.Run(RunUdpServerAsync);
            }

            _ = Events.SendServerListeningEvent(this, StatusEventArgs.CreateNew(
                     description: "ServerListening",
                     matchEvent: "ServerListening",
                     matchDescription: $"OVS rollback server has started listening on {_port}"
                     )
                );
            Log.Listening(_logger, _port);
            Log.MatchEndpoint(_logger, BaseUrl);
        }

        public async Task StopAsync()
        {
            if (!_running) return;
            _running = false;

            if (_ownsReceiveLoop)
            {
                try
                {
                    _socket.Shutdown(SocketShutdown.Both);
                }
                catch { }

                _socket.Close();
            }

            _ = Events.SendServerStopEvent(this, StatusEventArgs.CreateNew(
                description: "ServerStopping",
                matchEvent: "ServerStopping",
                matchDescription: "ServerStopping"
                )
            );

            if (_udpTask is not null)
            {
                try
                {
                    await _udpTask;
                }
                catch (OperationCanceledException) { }
            }

            Log.ServerStopped(_logger);
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            if (_ownsReceiveLoop) _socket.Dispose();
            _httpClient.Dispose();
            _matchCreationLock.Dispose();
        }

        // ═══════════════════════════════════════════
        //  UDP Receive Loop
        // ═══════════════════════════════════════════

        private async Task RunUdpServerAsync()
        {
            var config = ServerConfiguration.Instance;
            var buffer = new byte[1024];
            var anyEp = new IPEndPoint(IPAddress.Any, 0);

            while (_running)
            {
                try
                {

                    var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, anyEp);
                    Deliver(buffer, result.ReceivedBytes, (IPEndPoint)result.RemoteEndPoint);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.OperationAborted) { break; }
                catch (Exception ex)
                {
                    Log.ReceiveError(_logger, ex);
                    if (!_running) break;
                }
            }
        }

        /// <summary>
        /// One datagram from a game client, as the receive loop (or the host of the socket) got it. The
        /// buffer is read, never kept: the decompressed copy is what the handlers own.
        /// </summary>
        public void Deliver(byte[] buffer, int receivedBytes, IPEndPoint remote)
        {
            if (!connections.Contains(remote.Address.ToString()))
            {
                connections.Add(remote.Address.ToString());
                Log.ConnectionReceived(_logger, remote.Address.ToString());
            }

            ServerMetrics.PacketsReceived.Add(1);

            // Decompress into a fresh byte[] that is independent of the shared
            // receive buffer, so it is safe to hand off to an async path.
            // C++ catch-all equivalent: on failure, treat as uncompressed.
            byte[] decompressed;
            try { decompressed = CompressionHelper.Decompress(buffer[..receivedBytes]); }
            catch (Exception ex)
            {
                Log.DecompressionFailed(_logger, ex, receivedBytes, remote.ToString());
                decompressed = buffer[..receivedBytes];
            }

            if (decompressed.Length > 0 &&
                (ClientMessageType)decompressed[0] == ClientMessageType.NewConnection)
            {
                // Offload onto the thread pool — the HTTP fetch inside
                // HandleNewConnection can take hundreds of milliseconds and
                // must not block the receive loop.
                _ = HandleNewConnectionMessage(decompressed, remote);
            }
            else
            {
                // Fast path: all other message types complete in microseconds,
                // handled synchronously before the next receive.
                HandleMessage(decompressed, remote);
            }
        }

        // ═══════════════════════════════════════════
        //  Message Dispatch
        // ═══════════════════════════════════════════

        /// <summary>
        /// Handles a NewConnection packet. Runs as a fire-and-forget task so the
        /// HTTP fetch inside <see cref="HandleNewConnection"/> does not block the
        /// UDP receive loop. The caller must pass an already-decompressed,
        /// independently owned byte array (not the shared receive buffer).
        /// </summary>
        private async Task HandleNewConnectionMessage(byte[] decompressed, IPEndPoint remote)
        {
            try
            {
                var clientMsg = MessageSerializer.ParseClientMessage(decompressed);
                if (clientMsg is null)
                {
                    _logger.LogWarning(
                        "ParseClientMessage returned null for NewConnection from {Remote}",
                        remote);
                    return;
                }

                var payload = (NewConnectionPayload)clientMsg.Value.Payload;
                await HandleNewConnection(payload, remote);
            }
            catch (Exception ex)
            {
                Log.HandleError(_logger, ex);
            }
        }

        /// <summary>
        /// Handles all non-NewConnection messages. Called synchronously on the UDP
        /// receive loop. <paramref name="decompressed"/> is already decompressed and
        /// owned by the caller.
        /// </summary>
        private void HandleMessage(byte[] decompressed, IPEndPoint remote)
        {
            try
            {
                var clientMsg = MessageSerializer.ParseClientMessage(decompressed);
                if (clientMsg is null)
                {
                    _logger.LogWarning(
                        "ParseClientMessage returned null for {Len} bytes from {Remote} " +
                        "firstByte=0x{FirstByte:X2}",
                        decompressed.Length, remote,
                        decompressed.Length > 0 ? decompressed[0] : 0);

                    return;
                }

                var header = clientMsg.Value.Header;
                var type = header.Type;

                string key = $"{remote.Address}:{remote.Port}";
                if (!_players.TryGetValue(key, out var player) || player is null)
                {
                    return;
                }
                if (!_matches.TryGetValue(player.MatchId, out var match) || match is null)
                {
                    return;
                }

                // Input packets carry frame-keyed data and must never be dropped
                // by the sequence gate. UDP reordering during a lag spike can
                // cause a higher-sequence packet (e.g. an ack) to arrive before
                // an Input from the burst, which would otherwise permanently
                // discard the dropped Input's frames and cause desync. Dedup
                // for Input is handled by TryAdd on the per-frame dictionary in
                // HandleClientInput. All other message types are idempotent or
                // time-sensitive, so out-of-order delivery is still discarded.
                if (type != ClientMessageType.Input)
                {
                    if (header.Sequence <= player.LastSeqRecv)
                    {
                        // An acknowledgement overtaken by a later one goes no further, but the PlayerInput it names
                        // did arrive: it is settled as acknowledged, not left to time out as lost (Core/PacketLoss).
                        // No ping is taken from it: it is late by a detour of unknown length.
                        if (type == ClientMessageType.PlayerInputAck && !player.IsSpectator
                            && clientMsg.Value.Payload is PlayerInputAckPayload overtaken
                            && player.PendingPings.TryRemove(overtaken.ServerMessageSequenceNumber, out _))
                        {
                            lock (player.Lock)
                            {
                                player.PacketLoss.Acked();
                            }
                        }

                        return;
                    }
                    player.LastSeqRecv = header.Sequence;
                }

                // An eliminated stock/FFA player can stop producing gameplay
                // input while continuing to acknowledge the match. Any valid
                // parsed packet is connection activity; LastInputTimestamp is
                // kept exclusively for input/prediction diagnostics.
                lock (player.Lock)
                {
                    player.LastPacketTimestamp = Stopwatch.GetTimestamp();
                }

                if (type == ClientMessageType.QualityData)
                {
                    var qPayload = (QualityDataPayload)clientMsg.Value.Payload;
                    // Pre-match ping phase. Capped like the PlayerInputAck path. Each sample joins the ring of recent
                    // round trips, and what reaches the client (in RequestQualityData and the first PlayerInput
                    // messages) and seeds the smoothed ping is the median of the samples so far, not the last one: the
                    // client's input delay rises on any single value it is told and never falls.
                    if (player.PendingPings.TryRemove(qPayload.ServerMessageSequenceNumber, out long ts))
                    {
                        short sample = (short)Math.Min(Stopwatch.GetElapsedTime(ts).TotalMilliseconds, 255);
                        lock (player.Lock)
                        {
                            // A ping-phase request is a message sent and answered like any other (Core/PacketLoss).
                            player.PacketLoss.Acked();
                            PushRecentPing(player, sample);
                            short median = PingParity.MedianOf(player.RecentPings, player.RecentPingCount, player.RecentPingNext, player.RecentPings.Length);
                            player.Ping = median;
                            player.SmoothedPing = median;
                            player.PingInitialized = true;
                        }
                    }
                }

                switch (type)
                {
                    case ClientMessageType.PlayerInputAck:
                        HandlePlayerInputAck(match, player, (PlayerInputAckPayload)clientMsg.Value.Payload);
                        break;
                    case ClientMessageType.ReadyToStartMatch:
                        HandleReady(match, player, ((ReadyToStartMatchPayload)clientMsg.Value.Payload).Ready == 1);
                        _ = Events.SendPlayerReadyEvent(this, StatusEventArgs.CreateNew(
                                description: "PlayerReady",
                                matchEvent: "PlayerReady",
                                matchDescription: $"Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} readied-up in match {player.MatchId}",
                                matchKey: match.Key,
                                matchId: match.MatchId,
                                matchNumPlayers: match.Players.Count,
                                matchPlayerId: player.PlayerId,
                                matchPlayerIds: [.. match.Players.Select(p => p.Value.PlayerId)]
                                )
                            );
                        break;
                    case ClientMessageType.Input:
                        HandleClientInput(match, player, (InputPayload)clientMsg.Value.Payload);
                        break;
                    case ClientMessageType.MatchResult:
                        HandleMatchResult(match, player, (MatchResultPayload)clientMsg.Value.Payload);
                        break;
                    case ClientMessageType.Disconnecting:
                        player.Disconnected = true;
                        ServerMetrics.PlayersDisconnected.Add(1);
                        _ = Events.SendPlayerDisconnectEvent(this, StatusEventArgs.CreateNew(
                                description: "PlayerDisconnect",
                                matchEvent: "PlayerDisconnect",
                                matchDescription: $"Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} disconnected from match {player.MatchId}",
                                matchKey: match.Key,
                                matchId: match.MatchId,
                                matchNumPlayers: match.Players.Count,
                                matchPlayerId: player.PlayerId,
                                matchPlayerIds: [.. match.Players.Select(p => p.Value.PlayerId)]
                                )
                            );
                        Log.PlayerDisconnecting(_logger, player.PlayerIndex, player.MatchId ?? "Unknown");
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.HandleError(_logger, ex);
            }


        }

        // ═══════════════════════════════════════════
        //  Connection & Setup
        // ═══════════════════════════════════════════

        private async Task<PlayerInfo?> HandleNewConnection(
            NewConnectionPayload payload, IPEndPoint remote)
        {
            string key = $"{remote.Address}:{remote.Port}";
            var matchData = payload.MatchData;

            MatchState? match;
            await _matchCreationLock.WaitAsync();
            OVSMatchConfig? config = null;

            try
            {
                if (!_matches.TryGetValue(matchData.MatchId, out match))
                {
                    Log.NewMatch(_logger, matchData.MatchId);

                    if (!_preloadedConfigs.TryRemove(matchData.MatchId, out config) && FetchUnloadedConfigs)
                    {
                        config = await _httpHelper.FetchMatchConfigAsync(matchData.MatchId, matchData.Key);
                    }
                    if (config is null)
                    {
                        Log.FetchConfigFailed(_logger, matchData.MatchId, new InvalidDataException("Match config is null."));
                        _ = Events.SendTerminatingErrorEvent(this, StatusEventArgs.CreateNew(
                                description: "ConfigurationError",
                                matchEvent: "TerminatingError",
                                matchDescription: $"Failed to fetch match configuration for MatchId {matchData.MatchId}.",
                                matchKey: matchData.Key
                                )
                            );
                        return null;
                    }

                    // Every PlayerInput carries TeamSlotCount slots, and the client has room for
                    // four (Constants.ClientLimits). A fifth slot is written past the end of the
                    // client's message struct, so a match like that cannot run safely at all.
                    int teamSlots = config.MaxPlayers - config.NumSpectators;
                    if (teamSlots > Constants.ClientLimits.MaxSlots)
                    {
                        string slotError =
                            $"Match {matchData.MatchId} has {teamSlots} team-side slots (MaxPlayers {config.MaxPlayers} " +
                            $"- NumSpectators {config.NumSpectators}); the game client supports at most " +
                            $"{Constants.ClientLimits.MaxSlots}. Refusing the match.";
                        _logger.LogError("{Error}", slotError);
                        _ = Events.SendTerminatingErrorEvent(this, StatusEventArgs.CreateNew(
                                description: "ConfigurationError",
                                matchEvent: "TerminatingError",
                                matchDescription: slotError,
                                matchKey: matchData.Key
                                )
                            );
                        return null;
                    }

                    match = new MatchState {
                        MatchId = matchData.MatchId,
                        Key = matchData.Key,
                        DurationInFrames = config.MatchDuration,
                        //TickIntervalMs = 1000f / 60f,
                        TickIntervalMs = config.FrameTimeMs(TargetFrameTime),
                        CurrentFrame = 0,
                        MaxPlayers = config.MaxPlayers,
                        PingPhaseCount = 0,
                        PingPhaseTotal = 20,
                        //SequenceCounter = uint.MaxValue,
                        SequenceCounter = 0,

                        // Size Inputs by team-side slot count (MaxPlayers - NumSpectators).
                        // Why not MaxPlayers: when spectators are included in MaxPlayers,
                        // sizing Inputs by MaxPlayers leaves empty trailing slots that the
                        // needMore loop checks forever, blocking the match.
                        // Why not ActualPlayers (humans only): when bots occupy PlayerIndex
                        // slots between humans, a human at PlayerIndex 2 in a 2-human match
                        // would crash with IndexOutOfRange on Inputs[2].
                        // Team-side count is right: every PlayerIndex 0..(team-side-1) is a
                        // real participant (human or bot); spectators have PlayerIndex 8888
                        // and are filtered separately.
                        Inputs = new(config.MaxPlayers - config.NumSpectators),
                        // Wire-protocol slot count excludes spectators: they
                        // are recipients but never occupy a team-side slot.
                        // Workspace.MaxPlayers sizes PlayerSnapshot (recipients,
                        // incl. spectators); WireSlotCount sizes the payload
                        // arrays that get serialized to the client.
                        TeamSlotCount = config.MaxPlayers - config.NumSpectators,
                        Workspace = new TickWorkspace(config.MaxPlayers, config.MaxPlayers - config.NumSpectators),
                        NumBots = config.NumBots,
                        BotIndices = new HashSet<int>(
                            config.Players.Where(p => p.IsBot).Select(p => (int)p.PlayerIndex)
                        ),
                        SpectatorEntries = config.Players.Where(OVSMatchConfig.IsSpectatorEntry).ToArray()
                    };

                    if (Statics.FinalLogFile.StringIsNullOrWhiteSpace)
                    {
                        //Utilities.FinalLogFile = Path.Combine(Utilities.LogDir, $"{match.MatchId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.log");
                        var safeMatchID = match.MatchId.StringIsNullOrWhiteSpace ? $"UnknownMatchID_{Guid.NewGuid()}" : match.MatchId;
                        Statics.FinalLogFileName = $"{safeMatchID}_{_port}_{DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")}.log";

                        if (Statics.LogArchivePath.NotNullOrWhiteSpace)
                        {
                            Statics.FinalLogFile = Path.Combine(Statics.LogArchivePath, Statics.FinalLogFileName);
                        }
                        if (_logger?.IsEnabled(LogLevel.Information) == true)
                        {
                            _logger.LogInformation("Set final log file path to: {FinalLogFile}", Statics.FinalLogFile);
                        }
                    }

                    for (int i = 0; i < config.MaxPlayers - config.NumSpectators; i++)
                    {
                        match.Inputs.Add(new ConcurrentDictionary<uint, uint>());
                    }
                    // Mesh mode: hung on the match before it is published, so nothing finds the match without it; taken
                    // from the pending map only after, so a ConfigureMesh racing the creation (it stores first and looks
                    // for the match second) is not lost.
                    if (_meshPending.TryGetValue(matchData.MatchId, out var earlyMesh))
                    {
                        match.AttachMesh(earlyMesh);
                    }
                    _matches[matchData.MatchId] = match;
                    if (_meshPending.TryRemove(matchData.MatchId, out var pendingMesh))
                    {
                        match.AttachMesh(pendingMesh).Options = pendingMesh.Options;
                    }
                    if (match.Mesh is { } createdMesh)
                    {
                        _logger?.LogInformation("Match {MatchId} is a mesh match; local game at index {LocalIndex}",
                            matchData.MatchId, createdMesh.Options.LocalIndex);
                    }
                    ServerMetrics.MatchesStarted.Add(1);

                    _ = Events.SendConfigReceivedEvent(this, StatusEventArgs.CreateNew(
                            description: "MatchConfigReceived",
                            matchEvent: "MatchConfigReceived",
                            matchDescription: $"Successfully fetched match configuration for MatchId {matchData.MatchId}.",
                            matchKey: matchData.Key,
                            matchId: matchData.MatchId,
                            matchNumPlayers: config.ActualPlayers,
                            matchPlayerIds: config.Players.Select(p => p.PlayerId).ToArray()
                        )
                    );

                    matchConfig = config; // Store in server-level cache for quick access during player joins
                }
            }
            finally { _matchCreationLock.Release(); }

            // Fast path: player already fully registered (retransmit / reconnect).
            if (_players.TryGetValue(key, out var existing))
            {
                if (existing.MatchId == matchData.MatchId)
                {
                    return existing;
                }
                // The same address with a new match: a P2P node, whose address is the same every match, after a
                // match of its that never reached the tick loop's cleanup. Registering it afresh is the only way
                // it ever gets a reply; the stale match goes once nobody is left in it.
                _logger.LogWarning("Endpoint {Key} registered for match {Old} connects for match {New}; dropping the stale registration",
                    key, existing.MatchId, matchData.MatchId);
                _players.TryRemove(key, out _);
                if (_matches.TryGetValue(existing.MatchId, out var stale))
                {
                    stale.Players.TryRemove(key, out _);
                    if (stale.Players.IsEmpty && !stale.IsTickRunning)
                    {
                        _matches.TryRemove(existing.MatchId, out _);
                        Log.MatchCleanedUp(_logger, existing.MatchId);
                    }
                }
            }

            string playerID = "Unknown";
            string playerName = "Unknown";
            string playerCharacter = "Unknown";
            ushort payloadIndex = payload.PlayerData.PlayerIndex;

            if (ConfigEntryFor(match, matchConfig, payloadIndex, key) is { } entry)
            {
                playerID = entry.PlayerId ?? "Unknown";
                playerName = entry.PlayerName ?? "Unknown";
                playerCharacter = entry.PlayerCharacter ?? "Unknown";
            }

            if (playerID == "Unknown" || playerName == "Unknown" || playerCharacter == "Unknown")
            {
                string errorMsg = $"Player data mismatch for PlayerIndex {payloadIndex} in MatchId {matchData.MatchId}. Received PlayerIndex does not match any player in the match configuration.";
                _logger.LogWarning(
                    "Player data mismatch for PlayerIndex {PlayerIndex} in MatchId {MatchId}. " +
                    "Received PlayerIndex does not match any player in the match configuration. " +
                    "This may indicate a client error. MatchData is: {matchdata}",
                    payloadIndex, matchData.MatchId, JsonSerializer.Serialize(payload, OVSJsonContext.Default.NewConnectionPayload));
                _ = Events.SendErrorEvent(this, StatusEventArgs.CreateNew(
                        description: "DataError",
                        matchEvent: "DataError",
                        matchDescription: errorMsg,
                        matchKey: matchData.Key,
                        matchId: matchData.MatchId,
                        matchPlayerId: playerID,
                        exception: new InvalidDataException(errorMsg)
                        )
                    );
            }

            var newPlayer = new PlayerInfo {
                EndPoint = remote,
                MatchId = matchData.MatchId,
                PlayerIndex = payloadIndex,
                PlayerId = playerID,
                PlayerName = playerName,
                PlayerCharacter = playerCharacter,
                // Spectators get a unique sentinel PlayerIndex starting at 8888
                // (8888, 8889, 8890, ...) so multiple specs in one match don't
                // collide on the OvsPlayer lookup.
                IsSpectator = payload.PlayerData.PlayerIndex >= 8888 ? true : false,
                IsLocal = IPAddress.IsLoopback(remote.Address),
                LastSeqRecv = 0,
                LastSeqSent = 0,
                // Sized to wire-protocol slot count, not MaxPlayers — spectator
                // slots are not in the PlayerInputAck wire format either.
                AckedFrames = new List<uint>(new uint[match.TeamSlotCount]),
                Ping = 0,
                Ready = payload.PlayerData.PlayerIndex >= 8888 ? true : false,
                LastClientFrame = 0,
                LastInputTimestamp = Stopwatch.GetTimestamp(),
                Rift = 0
            };

            // Atomically claim the player slot. If a duplicate connection packet
            // raced us here, GetOrAdd returns the winner's PlayerInfo — skip all
            // side-effects (join logs, events, ping-phase start) for the loser.
            var registered = match.Players.GetOrAdd(key, newPlayer);
            if (!ReferenceEquals(registered, newPlayer))
            {
                _players.TryAdd(key, registered);
                return registered;
            }

            _players[key] = newPlayer;
            ServerMetrics.PlayersConnected.Add(1);
            Log.PlayerJoined(_logger, payload.PlayerData.PlayerIndex, newPlayer.PlayerId, newPlayer.PlayerName, newPlayer.PlayerCharacter, matchData.MatchId);
            _ = Events.SendPlayerConnectEvent(this, StatusEventArgs.CreateNew(
                    description: "PlayerConnect",
                    matchEvent: "PlayerConnect",
                    matchDescription: $"Player {newPlayer.PlayerId} (name: {newPlayer.PlayerName}, character: {newPlayer.PlayerCharacter}) joined match {newPlayer.MatchId} at PlayerIndex {newPlayer.PlayerIndex}. Spectator: {newPlayer.IsSpectator}",
                    matchKey: match.Key,
                    matchId: match.MatchId,
                    matchNumPlayers: match.Players.Count,
                    matchPlayerId: newPlayer.PlayerId,
                    matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                    )
                );

            var reply = new NewConnectionReplyPayload {
                Success = 0,
                // ActualPlayers = connected non-spectator count. Pre-spectator
                // behavior was Players.Count, which equals this when no specs
                // are connected — a spectator joining early must not inflate
                // the value sent to later-joining players.
                MatchNumPlayers = (byte)match.ActualPlayers,
                PlayerIndex = (byte)newPlayer.PlayerIndex,
                MatchDurationInFrames = match.DurationInFrames,
                IsValidationServerDebugMode = 0
            };
            SendServerMessage(match, newPlayer, ServerMessageType.NewConnectionReply, reply);

            // Bots occupy slots in MaxPlayers but never UDP-connect, so they
            // never increment match.ActualPlayers (which is derived from
            // match.Players runtime dict). Subtract them out of the expected
            // count, otherwise the ready check waits forever.
            // >= instead of == so a late retransmit can't silently miss the
            // threshold; TryStartPingPhase guarantees exactly one start.
            // Mesh mode: the local game is the only connection there will ever be, so its arrival starts the ping
            // phase; a spectator is ready from its connection, so the caller learns that here; and the tick loop starts
            // if StartMesh came first (a spectator whose game connects after the start).
            if (match.Mesh is { } mesh)
            {
                if (IsMeshLocal(mesh, newPlayer))
                {
                    MeshLocalConnected(match, mesh, newPlayer);
                }
                else
                {
                    _logger.LogWarning("Mesh match {MatchId}: a connection at index {Index} is not the local game ({LocalIndex})",
                        match.MatchId, newPlayer.PlayerIndex, mesh.Options.LocalIndex);
                }
            }
            else
            {
                // An engine hosted by a node does not wait for spectators (its node serves without one it cannot reach);
                // the relay waits for every configured one, as it always has (MatchStart.PlayersToWaitFor).
                bool hostedByNode = !_ownsReceiveLoop;
                if (match.ActualPlayers >= MatchStart.PlayersToWaitFor(hostedByNode, match.MaxPlayers, match.TeamSlotCount, match.NumSpectators, match.NumBots))
                {
                    StartPingPhase(match);
                }
                // A spectator that connects after the players' configuration went out gets it now; its ReadyToStartMatch
                // is then answered with StartGame as anyone's.
                if (hostedByNode && newPlayer.IsSpectator && match.PlayersConfigurationBroadcast)
                {
                    _logger.LogInformation("Match {MatchId}: a spectator connected after the players' configuration was sent; sending it to the spectator",
                        match.MatchId);
                    SendServerMessage(match, newPlayer, ServerMessageType.PlayersConfigurationData, PlayersConfigurationPayload(match));
                }
            }

            return newPlayer;
        }

        /// <summary>
        /// The config entry of the client connecting from <paramref name="endPointKey"/> with <paramref name="index"/>. A player
        /// is found by its index. A spectator (8888 or above) claims the first spectator entry no other endpoint holds, and keeps
        /// it when it connects again from the same address: every game client spectates as 8888 whatever its slot, so the
        /// index names no one, and a lookup by it gave every spectator the first one's entry. Null when nothing matches.
        /// </summary>
        internal static OvsPlayer? ConfigEntryFor(MatchState match, OVSMatchConfig? config, ushort index, string endPointKey)
        {
            if (index >= OVSMatchConfig.FirstSpectatorIndex)
            {
                return match.ClaimSpectatorEntry(endPointKey);
            }
            if (config is null)
            {
                return null;
            }
            foreach (OvsPlayer? player in config.Players)
            {
                if (player?.PlayerIndex == index)
                {
                    return player;
                }
            }
            return null;
        }

        // ═══════════════════════════════════════════
        //  Ping Phase (optimized with Timer)
        // ═══════════════════════════════════════════

        private void StartPingPhase(MatchState match)
        {
            if (!match.TryStartPingPhase())
            {
                return;
            }

            var config = ServerConfiguration.Instance;

            Log.PingPhaseStarted(_logger, match.MatchId);
            _ = Events.SendPingPhaseEvent(this, StatusEventArgs.CreateNew(
                    description: "PingPhaseStarted",
                    matchEvent: "PingPhaseStarted",
                    matchDescription: $"Ping phase started for match {match.MatchId} with {match.Players.Count} players.",
                    matchKey: match.Key,
                    matchId: match.MatchId,
                    matchNumPlayers: match.Players.Count,
                    matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                    )
                );

            uint count = 0;
            Timer? timer = null;
            timer = new Timer(_ => {
                if (count >= config.PingPhase.TotalPings || !_running)
                {
                    // Stop the timer before broadcasting so no further callbacks are
                    // queued. Change() prevents new ticks without blocking on an
                    // already-running callback the way Dispose(WaitHandle) would.
                    timer?.Change(Timeout.Infinite, Timeout.Infinite);
                    timer?.Dispose();
                    BroadcastPlayersConfiguration(match);
                    return;
                }

                BroadcastRequestQuality(match);
                match.PingPhaseCount = ++count;
            }, null, 0, config.PingPhase.PingIntervalMilliseconds);

            // Store timer to prevent GC
            match.PingPhaseTimer = timer;

        }
        private void BroadcastRequestQuality(MatchState match)
        {
            long ts = Stopwatch.GetTimestamp();
            foreach (var kvp in match.Players)
            {
                var player = kvp.Value;
                if (player.Disconnected) continue;
                var payload = new RequestQualityDataPayload { Ping = player.Ping };
                uint seq = SendServerMessage(match, player, ServerMessageType.RequestQualityData, payload);
                player.PendingPings[seq] = ts;
            }
        }
        private void BroadcastPlayersConfiguration(MatchState match)
        {
            // Exactly one broadcast per match lifetime — guards against the timer
            // disposal race where a queued callback fires after the terminal tick
            // already broadcast.
            if (!match.TryBroadcastPlayersConfiguration())
            {
                return;
            }

            foreach (var kvp in match.Players)
            {
                var player = kvp.Value;
                if (player.Disconnected)
                {
                    continue;
                }

                SendServerMessage(match, player, ServerMessageType.PlayersConfigurationData, PlayersConfigurationPayload(match));
            }
        }

        /// <summary>The PlayersConfigurationData payload of a match: the same for every recipient.</summary>
        private static PlayersConfigurationDataPayload PlayersConfigurationPayload(MatchState match)
        {
            //ReadOnlySpan<ushort> mapping = [0, 256, 513, 769];
            ReadOnlySpan<ushort> mapping = [0, 255, 512, 768, 1024, 1280, 1536, 1792];

            // Note: the serializer ignores ConfigValues and writes its own
            // PlayerConfigValues table for TeamSlotCount slots — this list
            // only documents intent.
            var configValues = new List<ushort>(match.TeamSlotCount);
            for (int i = 0; i < match.TeamSlotCount; i++)
            {
                configValues.Add(mapping[i % mapping.Length]);
            }

            return new PlayersConfigurationDataPayload {
                // Team-side participant count (humans + bots, no spectators).
                // match.Players.Count is the live connection count: +1 per
                // spectator, -1 per bot — both wrong for the wire.
                NumPlayers = (byte)match.TeamSlotCount,
                ConfigValues = configValues
            };
        }

        // ═══════════════════════════════════════════
        //  Input & Acknowledgement Handlers (unchanged logic)
        // ═══════════════════════════════════════════

        private void HandlePlayerInputAck(MatchState match, PlayerInfo player, PlayerInputAckPayload payload
        )
        {
            var config = ServerConfiguration.Instance;

            lock (player.Lock)
            {
                player.LastAckTimestamp = Stopwatch.GetTimestamp();
                for (int i = 0; i < payload.AckFrame.Count && i < player.AckedFrames.Count; i++)
                {
                    uint acked = payload.AckFrame[i];
                    if (acked != 0 && player.AckedFrames[i] < acked)
                        player.AckedFrames[i] = acked;
                }

                // A spectator's acknowledgements carry on its acked frames above and nothing else (see SendPlayerInput).
                if (!player.IsSpectator && player.PendingPings.TryRemove(payload.ServerMessageSequenceNumber, out long ts))
                {
                    player.PacketLoss.Acked();
                    short newPing = (short)Math.Min(
                        Stopwatch.GetElapsedTime(ts).TotalMilliseconds, 255);

                    if (newPing > -1)
                    {
                        if (!player.PingInitialized)
                        {
                            // A player that had no ping phase (the median of it seeds the smoothed ping otherwise).
                            player.SmoothedPing = newPing;
                            player.PingInitialized = true;
                        }
                        else
                        {
                            player.SmoothedPing = PlayerInfo.ClampFloat(
                                PingAlpha * newPing + (1f - PingAlpha) * player.SmoothedPing, 255f);
                        }

                        player.Ping = PingToReport(player, newPing, config.RiftCalculation);
                        player.HasNewPing = true;
                    }
                }
            }


        }

        /// <summary>
        /// A client sends MatchResult every tick once its match has ended locally. The first one is
        /// recorded; once every connected player has reported, their winning teams are compared.
        /// LastFrameChecksum is not compared: it is the checksum of whatever frame the client was on
        /// when it sent the message, which the message does not say, and half of those are the
        /// off-interval placeholder.
        /// </summary>
        private void HandleMatchResult(MatchState match, PlayerInfo player, MatchResultPayload payload)
        {
            if (player.IsSpectator) return;

            lock (player.Lock)
            {
                if (player.ReportedWinningTeam >= 0) return;
                player.ReportedWinningTeam = payload.WinningTeamIndex;
            }

            if (match.Mesh is not null)
            {
                try { MeshLocalResult?.Invoke(match.MatchId, payload.WinningTeamIndex); }
                catch (Exception ex) { _logger.LogError(ex, "MeshLocalResult handler failed for match {MatchId}", match.MatchId); }
            }

            _logger.LogInformation(
                "MatchResult: player {PlayerIndex} (name: {PlayerName}) reports winning team {Team} in match {MatchId}",
                player.PlayerIndex, player.PlayerName, payload.WinningTeamIndex, match.MatchId);

            var reporters = match.Players.Values.Where(p => !p.IsSpectator && !p.Disconnected).ToList();
            if (reporters.Count == 0 || reporters.Any(p => p.ReportedWinningTeam < 0)) return;
            if (!match.TryMarkMatchResultsCompared()) return;

            if (reporters.Select(p => p.ReportedWinningTeam).Distinct().Count() == 1)
            {
                _logger.LogInformation(
                    "MatchResult: all {Count} players agree on winning team {Team} in match {MatchId}",
                    reporters.Count, reporters[0].ReportedWinningTeam, match.MatchId);
            }
            else
            {
                ServerMetrics.MatchResultDisagreements.Add(1);
                _logger.LogWarning(
                    "MatchResult: players disagree on the winner in match {MatchId}: {Reports}",
                    match.MatchId,
                    string.Join(", ", reporters.Select(p => $"player {p.PlayerIndex} (name: {p.PlayerName}) = team {p.ReportedWinningTeam}")));
            }
        }

        /// <summary>
        /// Closes a second of a player's packet loss (Core/PacketLoss): every PlayerInput sent to them more than
        /// PacketLossWindow.TimeoutMs ago and still unacknowledged counts as lost and is no longer waited for (which
        /// also keeps PendingPings from growing with every lost packet), and the figure told to them is the window's,
        /// or 0 when <paramref name="report"/> is off. Under the player's lock.
        /// </summary>
        private static void ClosePacketLossSecond(PlayerInfo player, bool report)
        {
            long cutoff = Stopwatch.GetTimestamp() - Stopwatch.Frequency * PacketLossWindow.TimeoutMs / 1000;
            int lost = 0;
            foreach (var pending in player.PendingPings)
            {
                if (pending.Value < cutoff && player.PendingPings.TryRemove(pending.Key, out _))
                {
                    lost++;
                }
            }

            player.PacketLoss.Lost(lost);
            float percent = player.PacketLoss.Roll();
            player.PacketLossWire = report ? PacketLossWindow.Wire(percent) : (short)0;
        }

        private static bool IsReportedPing(RiftCalculationSettings s, string mode)
            => string.Equals(s.ReportedPing, mode, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The ping to send a client after a new round-trip sample. The client raises its input delay
        /// from each value it is sent (about one frame per 24 ms above 60 ms, up to 10) and never
        /// lowers it during a match, so this choice sets how much input delay players end up with.
        /// </summary>
        /// <summary>Adds a round trip to the player's ring of recent ones (under the player's lock).</summary>
        private static void PushRecentPing(PlayerInfo player, short ping)
        {
            player.RecentPings[player.RecentPingNext] = ping;
            player.RecentPingNext = (player.RecentPingNext + 1) % player.RecentPings.Length;
            player.RecentPingCount = Math.Min(player.RecentPingCount + 1, player.RecentPings.Length);
        }

        private static short PingToReport(PlayerInfo player, short newPing, RiftCalculationSettings s)
        {
            PushRecentPing(player, newPing);

            if (IsReportedPing(s, "Smoothed"))
                return (short)player.SmoothedPing;

            if (IsReportedPing(s, "Peak"))
            {
                int window = (int)Math.Clamp(s.PeakPingWindow, 1u, (uint)player.RecentPings.Length);
                int n = Math.Min(window, player.RecentPingCount);
                short peak = 0;
                for (int i = 1; i <= n; i++)
                {
                    short p = player.RecentPings[(player.RecentPingNext - i + player.RecentPings.Length) % player.RecentPings.Length];
                    if (p > peak) peak = p;
                }
                return peak;
            }

            return newPing;   // Raw
        }

        private void HandleReady(MatchState match, PlayerInfo player, bool isReady)
        {
            player.Ready = isReady;

            if (player.IsSpectator)
            {
                player.Ready = true; // Spectators are always ready
            }

            // Mesh mode: the start is the mesh's (StartMesh on the coordinator's epoch), so this tells the caller and starts
            // nothing. A game that is ready after the match has started (a late spectator) is sent StartGame here, as the
            // relay's broadcast does; before the epoch the tick's own StartGame loop is the only sender.
            if (match.Mesh is { } readyMesh)
            {
                RaiseMeshLocalReady(match.MatchId, player.Ready);
                if (MeshHold.StartGameOnReady(readyMesh.Started, match.IsTickRunning, Stopwatch.GetTimestamp(), readyMesh.Epoch))
                {
                    SendServerMessage(match, player, ServerMessageType.StartGame, null);
                }
                return;
            }

            // ← CHANGED: loop instead of .All() LINQ
            bool allReady = true;
            foreach (var kvp in match.Players)
            {
                if (!kvp.Value.Ready) { allReady = false; break; }
            }

            if (allReady)
            {
                // A node-hosted engine whose match is already running: the Ready is a late one (a spectator that joined
                // after the start), and only that game is started; the others are already playing.
                if (!MatchStart.StartGameToEveryone(!_ownsReceiveLoop, match.IsTickRunning))
                {
                    SendServerMessage(match, player, ServerMessageType.StartGame, null);
                    return;
                }

                foreach (var kvp in match.Players)
                {
                    SendServerMessage(match, kvp.Value, ServerMessageType.StartGame, null);
                }

                _ = Events.SendAllPlayersReadyEvent(this, StatusEventArgs.CreateNew(
                        description: "AllPlayersReady",
                        matchEvent: "AllPlayersReady",
                        matchDescription: $"All players are ready in match {match.MatchId}. Starting game.",
                        matchKey: match.Key,
                        matchId: match.MatchId,
                        matchNumPlayers: match.Players.Count,
                        matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                        )
                    );

                if (!match.IsTickRunning)
                {
                    StartTickLoop(match);
                    try { MatchStarted?.Invoke(match.MatchId, match.Key); }
                    catch (Exception ex) { _logger.LogError(ex, "MatchStarted handler failed for match {MatchId}", match.MatchId); }
                }

                _ = Events.SendMatchStartEvent(this, StatusEventArgs.CreateNew(
                        description: "MatchStarted",
                        matchEvent: "MatchStarted",
                        matchDescription: $"Match {match.MatchId} started with {match.Players.Count} players.",
                        matchKey: match.Key,
                        matchId: match.MatchId,
                        matchNumPlayers: match.Players.Count,
                        matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                        )
                    );
            }
        }

        private void HandleClientInput(MatchState match, PlayerInfo player, InputPayload payload)
        {
            if (player.IsSpectator)
            {
                return; // Spectators don't send inputs
            }

            lock (player.Lock)
            {
                player.LastClientFrame = payload.ClientFrame;
                player.HasNewFrame = true;
                player.LastInputTimestamp = Stopwatch.GetTimestamp();
                player.InputSilenceLogged = false;
                player.Disconnected = false;
            }

            int playerIdx = player.PlayerIndex;
            if (playerIdx < 0 || playerIdx >= match.Inputs.Count)
            {
                // PlayerIndex sits outside the team-side slot range. The
                // match-creation comment assumes PlayerIndex is contiguous
                // 0..(TeamSlotCount-1) for non-spec players, but a matchmaker
                // can violate that (sparse indices, off-by-one MaxPlayers,
                // misclassified spec/bot). Drop the input rather than crash
                // and bring down the whole match.
                _logger.LogWarning(
                    "Input from PlayerIndex {Idx} but match.Inputs has {Size} slots " +
                    "(MatchId {MatchId}, IsSpectator {Spec}); dropping input.",
                    playerIdx, match.Inputs.Count, match.MatchId, player.IsSpectator);
                return;
            }
            var histMap = match.Inputs[playerIdx];
            // Mesh mode, the local game's slot: the same TryAdd loop, and the frames it newly stored, from the first to
            // the payload's last, go out through MeshLocalInputs as stored (read back: a prediction may hold one).
            if (match.Mesh is { } mesh && !mesh.LocalIsSpectator && playerIdx == mesh.Options.LocalIndex)
            {
                uint? firstNew = null;
                uint lastFrame = 0;
                for (byte i = 0; i < payload.NumFrames && i < payload.InputPerFrame.Count; i++)
                {
                    uint f = payload.StartFrame + i;
                    if (histMap.TryAdd(f, payload.InputPerFrame[i]) && firstNew is null) firstNew = f;
                    lastFrame = f;
                }
                // Mesh frames start at 1: the game's frame 0 never goes out.
                uint from = firstNew is { } first ? Math.Max(first, 1u) : 0u;
                if (firstNew is not null && from <= lastFrame)
                {
                    var words = new uint[lastFrame - from + 1];
                    int n = 0;
                    while (n < words.Length && histMap.TryGetValue(from + (uint)n, out words[n])) n++;
                    if (n > 0)
                    {
                        RaiseMeshLocalInputs(match.MatchId, playerIdx, from, n == words.Length ? words : words[..n]);
                    }
                }
            }
            else
            for (byte i = 0; i < payload.NumFrames && i < payload.InputPerFrame.Count; i++)
            {
                uint f = payload.StartFrame + i;
                histMap.TryAdd(f, payload.InputPerFrame[i]);
            }

            // ── Buffer per-frame checksums sent by this client ──
            if (ServerConfiguration.Instance.DesyncDetection.EnableDesyncDetection)
            {
                bool buffered = false;
                for (byte i = 0; i < payload.NumChecksums && i < payload.ChecksumPerFrame.Count; i++)
                {
                    uint f = payload.StartFrame + i;

                    // Skip frames already evaluated — retransmits must not
                    // resurrect a frame that was removed after evaluation.
                    if (f <= match.LastHandledChecksumFrame) continue;

                    // Neither value is a checksum. Letting them vote produced false DESYNCs
                    // (0 against a real value, 0 against the placeholder).
                    uint checksum = payload.ChecksumPerFrame[i];
                    if (checksum == ClientChecksums.NotHeld || checksum == ClientChecksums.OffInterval) continue;

                    var frameMap = match.FrameChecksums.GetOrAdd(
                        f, _ => new ConcurrentDictionary<int, uint>());
                    frameMap.TryAdd(playerIdx, checksum);
                    buffered = true;
                }

                if (buffered)
                {
                    ProcessChecksums(match);
                }
            }
        }

        /// <summary>
        /// Evaluates every frame in <see cref="MatchState.FrameChecksums"/> that now
        /// has a checksum from every active (non-spectator, non-bot, connected)
        /// player. Agreement advances <see cref="MatchState.LastVerifiedFrame"/> (echoed
        /// to clients as ChecksumAckFrame); disagreement logs the desync, increments the
        /// outlier's <see cref="PlayerInfo.DesyncCount"/>, and optionally kicks them.
        /// Evaluated frames are removed immediately, so each frame is judged exactly once.
        /// Runs on the UDP receive path — never on the hot tick loop.
        /// </summary>
        private void ProcessChecksums(MatchState match)
        {
            var config = ServerConfiguration.Instance.DesyncDetection;

            // Disconnected players never send further checksums; excluding them
            // prevents the watermarks from stalling when a player drops mid-match.
            int expectedPlayers = 0;
            foreach (var kvp in match.Players)
            {
                if (!kvp.Value.IsSpectator && !kvp.Value.Disconnected &&
                    !match.BotIndices.Contains(kvp.Value.PlayerIndex))
                {
                    expectedPlayers++;
                }
            }
            if (expectedPlayers < 2) return; // Nothing to compare.

            // Collect fully-reported frames and evaluate them in ascending order so
            // the watermarks advance monotonically. A frame whose straggler report
            // arrives after a later frame was already evaluated is skipped — benign,
            // since checksum divergence persists into subsequent frames.
            List<uint>? ready = null;
            foreach (var frameEntry in match.FrameChecksums)
            {
                if (frameEntry.Key > match.LastHandledChecksumFrame &&
                    frameEntry.Value.Count >= expectedPlayers)
                {
                    (ready ??= []).Add(frameEntry.Key);
                }
            }
            if (ready is null) return;
            ready.Sort();

            foreach (uint frame in ready)
            {
                // Claim the frame; if another thread evaluated it first, skip.
                if (!match.FrameChecksums.TryRemove(frame, out var frameMap)) continue;

                // ── Majority vote: checksum value → count of players reporting it ──
                // Heap allocation is fine here; this is off the hot tick path.
                var freq = new Dictionary<uint, int>(frameMap.Count);
                foreach (var entry in frameMap)
                {
                    freq.TryGetValue(entry.Value, out int c);
                    freq[entry.Value] = c + 1;
                }

                int maxCount = 0;
                foreach (var kv in freq)
                    if (kv.Value > maxCount) maxCount = kv.Value;

                int tiedGroupCount = 0;
                foreach (var kv in freq)
                    if (kv.Value == maxCount) tiedGroupCount++;

                uint trustedChecksum;
                if (tiedGroupCount == 1)
                {
                    trustedChecksum = 0;
                    foreach (var kv in freq)
                    {
                        if (kv.Value == maxCount) { trustedChecksum = kv.Key; break; }
                    }
                }
                else
                {
                    // Tie: always 1-1 in a 2-player match, or an even split (2-2)
                    // in larger lobbies. Trust the checksum reported by the player
                    // with the most stable connection over the whole match.
                    trustedChecksum = ResolveChecksumTie(match, frameMap, freq, maxCount);
                }

                if (maxCount >= expectedPlayers)
                {
                    // All players agreed — advance the verified watermark.
                    match.TryAdvanceVerifiedFrame(frame);
                    match.TryAdvanceHandledChecksumFrame(frame);
                    ServerMetrics.ChecksumsProcessed.Add(1);
                    continue;
                }

                ServerMetrics.DesyncsDetected.Add(1);

                PlayerInfo? trustedPlayer = FindBestQualityPlayerForChecksum(
                    match, frameMap, trustedChecksum);

                // Flag every player whose checksum disagrees with the trusted one.
                foreach (var entry in frameMap)
                {
                    if (entry.Value == trustedChecksum) continue;

                    PlayerInfo? outlier = null;
                    foreach (var kvp in match.Players)
                    {
                        if (kvp.Value.PlayerIndex == entry.Key)
                        {
                            outlier = kvp.Value;
                            break;
                        }
                    }

                    if (outlier is null)
                    {
                        continue;
                    }

                    if (!Statics.ServerIsShuttingDown && !Statics.MatchEndDesyncWarningShown)
                    {
                        Log.DesyncDetected(_logger, frame,
                            (ushort)(trustedPlayer?.PlayerIndex ?? 0), trustedPlayer?.PlayerName,
                            trustedChecksum.ToString("X8"),
                            (ushort)entry.Key, outlier.PlayerName, entry.Value.ToString("X8"));
                    }

                    if (outlier.FirstDesyncFrame == 0)
                    {
                        outlier.FirstDesyncFrame = frame;
                    }

                    outlier.DesyncCount++;

                    if (config.MaxDesyncCount > 0 &&
                        outlier.DesyncCount >= config.MaxDesyncCount)
                    {
                        if (Statics.ServerIsShuttingDown)
                        {
                            if (!Statics.MatchEndDesyncWarningShown)
                            {
                                _logger.LogWarning(
                                    "Server is shutting down; skipping kick for player {Index} (name: {PlayerName}) in match {MatchId} after {Count} desyncs (first at frame {First})",
                                    outlier.PlayerIndex, outlier.PlayerName, match.MatchId,
                                    outlier.DesyncCount, outlier.FirstDesyncFrame);
                                Statics.MatchEndDesyncWarningShown = true;
                            }
                            continue;
                        }
                        if (config.KickDesyncingPlayer)
                        {
                            var kickPayload = new KickPayload { Reason = 2 /* desync */, Param1 = frame };
                            SendServerMessage(match, outlier, ServerMessageType.Kick, kickPayload);
                            outlier.Disconnected = true;

                            _logger.LogWarning(
                                "Kicked player {Index} (name: {PlayerName}) from match {MatchId} " +
                                "after {Count} desyncs (first at frame {First})",
                                outlier.PlayerIndex, outlier.PlayerName, match.MatchId,
                                outlier.DesyncCount, outlier.FirstDesyncFrame);
                        }
                        else
                        {
                            _logger.LogWarning(
                                "Would kick player {Index} (name: {PlayerName}) from match {MatchId} " +
                                "after {Count} desyncs (first at frame {First})",
                                outlier.PlayerIndex, outlier.PlayerName, match.MatchId,
                                outlier.DesyncCount, outlier.FirstDesyncFrame);
                        }
                    }
                }

                match.TryAdvanceHandledChecksumFrame(frame);
            }
        }

        /// <summary>
        /// Resolves a checksum tie by returning the checksum reported by the player
        /// with the best connection-stability score among the tied groups.
        /// </summary>
        private uint ResolveChecksumTie(
            MatchState match,
            ConcurrentDictionary<int, uint> frameMap,
            Dictionary<uint, int> freq,
            int maxCount)
        {
            double bestScore = double.MaxValue;
            uint bestChecksum = 0;
            bool found = false;

            foreach (var kvp in match.Players)
            {
                var player = kvp.Value;
                if (player.IsSpectator) continue;
                if (!frameMap.TryGetValue(player.PlayerIndex, out uint playerChecksum)) continue;
                if (!freq.TryGetValue(playerChecksum, out int groupCount)) continue;
                if (groupCount != maxCount) continue;

                double score = ConnectionStabilityScore(player, match.TickIntervalMs);
                if (!found || score < bestScore)
                {
                    bestScore = score;
                    bestChecksum = playerChecksum;
                    found = true;
                }
            }

            return bestChecksum;
        }

        /// <summary>
        /// Returns the player on the trusted side with the best connection quality,
        /// used as the reference player in desync log messages.
        /// </summary>
        private PlayerInfo? FindBestQualityPlayerForChecksum(
            MatchState match,
            ConcurrentDictionary<int, uint> frameMap,
            uint targetChecksum)
        {
            double bestScore = double.MaxValue;
            PlayerInfo? best = null;

            foreach (var kvp in match.Players)
            {
                var player = kvp.Value;
                if (player.IsSpectator) continue;
                if (!frameMap.TryGetValue(player.PlayerIndex, out uint playerChecksum)) continue;
                if (playerChecksum != targetChecksum) continue;

                double score = ConnectionStabilityScore(player, match.TickIntervalMs);
                if (best is null || score < bestScore)
                {
                    bestScore = score;
                    best = player;
                }
            }

            return best;
        }

        /// <summary>
        /// Scalar connection/simulation stability score; lower = more trusted.
        /// Primary: Welford ping variance (ms²) + rift variance scaled to ms² via
        /// the match's frame time², so both terms share a scale. Fallback (too few samples):
        /// instantaneous ping/rift offset high enough that it never beats a player
        /// with real match-long variance data.
        /// </summary>
        private static double ConnectionStabilityScore(PlayerInfo player, float frameTimeMs)
        {
            bool hasPingVariance = player.PingVarianceSampleCount >= PlayerInfo.VarianceMinSamples;
            bool hasRiftVariance = player.RiftVarianceSampleCount >= PlayerInfo.VarianceMinSamples;

            if (hasPingVariance && hasRiftVariance)
            {
                double riftVarianceMs2 = player.RiftVariance * frameTimeMs * frameTimeMs;
                return player.PingVariance + riftVarianceMs2;
            }

            const double FallbackOffset = 1_000_000.0;
            return FallbackOffset + player.SmoothedPing + MathF.Abs(player.SmoothRift) * frameTimeMs;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void CalcRiftVariableTick(PlayerInfo player, uint serverFrame, float frameTimeMs)
        {
            var config = ServerConfiguration.Instance;
            IRiftAlgorithm algorithm = RiftAlgorithms.Get(config.RiftCalculation.Algorithm);

            if (!algorithm.ShouldUpdate(serverFrame, config))
            {
                return;
            }
            if (!player.HasNewPing || !player.HasNewFrame)
            {

                return;
            }

            float halfPingFrames = (player.SmoothedPing * 0.5f) / frameTimeMs;
            float predictedClientFrame = player.LastClientFrame + halfPingFrames;

            // Raw rift: how far ahead client is RIGHT NOW
            float rawRift = predictedClientFrame - serverFrame;

            if (!player.RiftInit)
            {
                player.RiftInit = true;
                // NEW: Initialize with bias toward target rift
                float initialError = rawRift - config.RiftCalculation.TargetRift;
                // Clamped like every later value: an unclamped first measurement of a client that
                // joined far behind could exceed 50, which the client treats as unrecoverable.
                player.SmoothRift = RiftClamp.Apply(initialError, initialError, config.RiftCalculation);
                player.ReportedRift = algorithm.Report(player, config);
                player.Rift = rawRift;
                player.HasNewPing = false;
                player.HasNewFrame = false;

                return;
            }

            player.Rift = rawRift;

            //bool noGCActive = false;
            //try
            //{
            //    // Try to enter NoGCRegion for this single tick
            //    noGCActive = GC.TryStartNoGCRegion(
            //        config.Performance.GarbageCollectionFreeRAMThreshold * 1024L * 1024L,
            //        disallowFullBlockingGC: true);
            //}
            //catch (InvalidOperationException)
            //{
            //    // Already in NoGCRegion from previous iteration - this is fine
            //    noGCActive = false;
            //}
            //catch (ArgumentOutOfRangeException)
            //{
            //    // User provided invalid threshold, but don't de because of it - log once and continue without NoGCRegion
            //    _logger.LogWarning(
            //        "Invalid NoGCRegion threshold configured: {Threshold} bytes. " +
            //        "NoGCRegion will be disabled. Please appsettings.json and ensure " +
            //        "the threshold is less than the total available memory on the server, and " +
            //        "that the value provided is a positive integer measured in Megabytes (e.g. 512 for ~512MB).",
            //        config.Performance.GarbageCollectionFreeRAMThreshold);   // megabytes
            //    noGCActive = false;
            //}

            // NEW: Calculate error from TARGET rift (not zero)
            // Positive error = client too far ahead, negative = client behind
            float riftError = rawRift - config.RiftCalculation.TargetRift;

            algorithm.UpdateSmoothRift(player, riftError, config);

            player.SmoothRift = RiftClamp.Apply(player.SmoothRift, riftError, config.RiftCalculation);
            player.ReportedRift = algorithm.Report(player, config);
            // The original code also reset the reported ping to the smoothed value here, once per
            // rift update; kept for Raw (and harmless for Smoothed), skipped for Peak.
            if (!IsReportedPing(config.RiftCalculation, "Peak"))
                player.Ping = (short)player.SmoothedPing;
            player.HasNewPing = false;
            player.HasNewFrame = false;

            // Variance, metrics and the RiftInfo log keep the original cadence whichever algorithm is
            // selected, so their sample rate and the log's shape don't change with it.
            bool onReportingCadence = serverFrame % config.RiftCalculation.RiftUpdateInterval == 0
                || serverFrame <= config.RiftCalculation.RiftUpdateThreshold;
            if (!onReportingCadence)
            {
                return;
            }

            // ── Welford online variance: ping ──
            // One sample per committed ping update, under player.Lock (held by caller).
            {
                player.PingVarianceSampleCount++;
                double delta = player.SmoothedPing - player.PingVarianceMean;
                player.PingVarianceMean += delta / player.PingVarianceSampleCount;
                double delta2 = player.SmoothedPing - player.PingVarianceMean;
                player.PingVarianceM2 += delta * delta2;
            }

            // ── Welford online variance: rift ──
            // Absolute rift so the variance reflects deviation magnitude
            // regardless of direction (ahead vs. behind).
            {
                double sample = MathF.Abs(player.SmoothRift);
                player.RiftVarianceSampleCount++;
                double delta = sample - player.RiftVarianceMean;
                player.RiftVarianceMean += delta / player.RiftVarianceSampleCount;
                double delta2 = sample - player.RiftVarianceMean;
                player.RiftVarianceM2 += delta * delta2;
            }

            // Metrics — read-only, after all state mutations
            ServerMetrics.RiftValue.Record(player.SmoothRift);
            ServerMetrics.RiftError.Record(riftError);
            ServerMetrics.PingValue.Record(player.SmoothedPing);

            // Track when we're making significant corrections
            if (MathF.Abs(riftError) > 1.0f)
            {
                ServerMetrics.RiftCorrections.Add(1);
            }

            if (player.SmoothRift > 1 || player.SmoothRift < -1 || player.SmoothedPing > 254)
            {
                Log.RiftInfo(_logger,
                    player.MatchId, player.PlayerIndex, player.PlayerName, player.Ping, player.SmoothRift,
                    player.Rift, predictedClientFrame, serverFrame);
            }

            uint reportEvery = config.Logging.RiftReportEveryFrames;
            if (reportEvery > 0 && serverFrame % reportEvery == 0)
            {
                _logger.LogInformation(
                    "RiftReport match {MatchId} player {Index}{Local}: server frame {ServerFrame}, client frame {ClientFrame} (predicted now {Predicted:F1}), " +
                    "raw rift {Raw:F2}, smooth {Smooth:F2}, reported {Reported:F2}, ping {Ping} ms (smoothed {Smoothed:F0}, told {Told})",
                    player.MatchId, player.PlayerIndex, player.IsLocal ? " (local)" : "", serverFrame, player.LastClientFrame, predictedClientFrame,
                    rawRift, player.SmoothRift, player.ReportedRift, player.Ping, player.SmoothedPing,
                    player.PingOverride >= 0 ? player.PingOverride : player.Ping);
            }

            //if (noGCActive && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            //{
            //    try
            //    {
            //        GC.EndNoGCRegion();
            //    }
            //    catch
            //    {
            //    }
            //}

        }

        // ═══════════════════════════════════════════
        //  Tick Loop
        // ═══════════════════════════════════════════

        private void StartTickLoop(MatchState match)
        {
            if (!match.TryStartTick()) return;

            // LongRunning → dedicated OS thread, never starves ThreadPool
            Task.Factory.StartNew(
                () => RunTickLoop(match),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        private void RunTickLoop(MatchState match)
        {
            var config = ServerConfiguration.Instance;

            long targetIntervalTicks =
                (long)(match.TickIntervalMs / 1000.0 * Stopwatch.Frequency);
            long startTime = Stopwatch.GetTimestamp();
            long nextTickTime = startTime + targetIntervalTicks;

            _logger.LogInformation("Stopwatch raw frequency resolution is: {Frequency}", Stopwatch.Frequency);

            // Get spin threshold from configuration
            long spinThreshold;
            if (config.Performance.UseAdaptiveSpinThreshold)
            {
                // Adaptive: reduce spin time when CPU is constrained
                spinThreshold = Environment.ProcessorCount <= 2
                    ? Stopwatch.Frequency / 2000   // 500μs for 2-core systems
                    : Stopwatch.Frequency / 500;    // 2ms for systems with spare cores
            }
            else
            {
                // Fixed threshold from config (microseconds → ticks)
                spinThreshold = (long)(config.Performance.SpinThresholdMicroseconds *
                    Stopwatch.Frequency / 1_000_000.0);
            }

            // Never less than this machine's measured sleep overshoot (TickTiming): a sleep that ends later than the
            // deadline cannot be undone, a yield a little early costs a little CPU.
            long configuredSpinThreshold = spinThreshold;
            spinThreshold = TickTiming.SpinThresholdFor(spinThreshold);

            _logger.LogInformation(
                "Starting tick loop for match {MatchId} with target interval {Interval}ms, " +
                "spin threshold {SpinThreshold}μs (spinThreshold: {spinThreshold}, configured {Configured}μs), adaptive spin: {AdaptiveSpin}",
                match.MatchId, match.TickIntervalMs, spinThreshold * 1_000_000.0 / Stopwatch.Frequency, spinThreshold,
                configuredSpinThreshold * 1_000_000.0 / Stopwatch.Frequency, config.Performance.UseAdaptiveSpinThreshold);

            int perfCount = 0;
            long perfStart = Stopwatch.GetTimestamp();

            while (match.IsTickRunning && _running)
            {
                // ── Tick (fully synchronous — zero async overhead) ──

                long tickStart = Stopwatch.GetTimestamp();
                // Mesh mode: the frame counts from the mesh's epoch (re-read every iteration: it is moved while the match
                // runs), 0 before it, and before it the tick sends nothing at all, StartGame included.
                if (match.Mesh is { } tickMesh)
                {
                    long epoch = tickMesh.Epoch;
                    match.CurrentFrame = tickStart < epoch ? 0u : (uint)((tickStart - epoch) / targetIntervalTicks);
                    if (tickStart >= epoch) Tick(match);
                }
                else
                Tick(match);

                // Sample histogram based on config
                if (match.CurrentFrame % config.Performance.MetricsSamplingInterval == 0)
                {
                    ServerMetrics.TickDurationUs.Record(
                        Stopwatch.GetElapsedTime(tickStart).TotalMicroseconds);
                }
                ServerMetrics.TicksProcessed.Add(1);

                // ── Check all-disconnected ──
                bool allDisconnected = true;
                foreach (var kvp in match.Players)
                {
                    if (!kvp.Value.Disconnected) { allDisconnected = false; break; }
                }

                if (allDisconnected && match.Players.Count > 0)
                {
                    // The last ticks' predictions that were only counted: no later tick will report them.
                    foreach (var kvp in match.Players)
                    {
                        var player = kvp.Value;
                        if (!player.IsSpectator && player.PredictionLog.TryTakeAll(out int predictionEvents, out long predictionFrames))
                            LogPredictionSummary(match, player, predictionEvents, predictionFrames);
                    }

                    // Mesh mode: the coordinator posts the end of the match, not this engine; the caller learns its
                    // game is gone, and the cleanup is the same.
                    if (match.Mesh is not null)
                    {
                        try { MeshLocalGone?.Invoke(match.MatchId); }
                        catch (Exception ex) { _logger.LogError(ex, "MeshLocalGone handler failed for match {MatchId}", match.MatchId); }
                    }
                    else
                    _ = _httpHelper.SendEndMatchAsync(match.MatchId, match.Key);
                    match.StopTick();

                    _ = Events.SendAllPlayersDisconnectedEvent(this, StatusEventArgs.CreateNew(
                            description: "AllPlayersDisconnected",
                            matchEvent: "AllPlayersDisconnected",
                            matchDescription: $"All players disconnected in match {match.MatchId}. Ending match.",
                            matchKey: match.Key,
                            matchId: match.MatchId,
                            matchNumPlayers: match.Players.Count,
                            matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                            )
                        );

                    foreach (var kvp in match.Players)
                        _players.TryRemove(kvp.Key, out _);
                    match.Players.Clear();
                    foreach (var inputMap in match.Inputs) inputMap.Clear();
                    _matches.TryRemove(match.MatchId, out _);
                    ServerMetrics.MatchesEnded.Add(1);
                    Log.MatchCleanedUp(_logger, match.MatchId);
                    _ = Events.SendMatchEndEvent(this, StatusEventArgs.CreateNew(
                            description: "MatchEnded",
                            matchEvent: "MatchEnded",
                            matchDescription: $"Match {match.MatchId} ended and cleaned up after all players disconnected.",
                            matchKey: match.Key,
                            matchId: match.MatchId,
                            matchNumPlayers: match.Players.Count,
                            matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                            )
                        );

                    break;
                }

                // ── Wall-clock frame counter (UNCHANGED — identical to known-good) ──

                long now = Stopwatch.GetTimestamp();
                long elapsed = now - startTime;
                // Mesh mode sets the frame from its epoch before each tick instead.
                if (match.Mesh is null)
                match.CurrentFrame = (uint)(elapsed / targetIntervalTicks);

                // ── Schedule ──
                // An absolute schedule: a tick that ends late is caught up by the next deadline being nearer, by itself.
                // A "drift compensation" used to subtract the measured lateness from the schedule as well, which double
                // counted it: with a wait that ends late by the same amount every tick (Windows's coarse Thread.Sleep,
                // about 3 ms at the default timer resolution) the period shrank to interval minus that amount, and both
                // Windows P2P hosts ticked at 13.5 ms instead of 16.67 (2026-10-03; the frame counter above is wall-clock,
                // so frames were right and only the tick cadence and the CPU were off). Linux's precise sleep never
                // showed it.
                nextTickTime += targetIntervalTicks;
                long waitTicks = nextTickTime - now;
                if (waitTicks < 0)
                {
                    // Fallen behind by more than a tick (a stall): restart the schedule from now rather than racing to
                    // catch up a backlog.
                    nextTickTime = now;
                    continue;
                }

                // ── Optimized hybrid sleep/yield/spin wait ──
                long remaining = nextTickTime - Stopwatch.GetTimestamp();
                if (remaining > spinThreshold)
                {
                    int sleepMs = (int)((remaining - spinThreshold) * 1000
                                         / Stopwatch.Frequency);
                    if (sleepMs > 0)
                        Thread.Sleep(sleepMs);
                }

                // NEW: Yield to other threads instead of pure spinning
                // This saves ~8% CPU while adding only ~30μs jitter
                while (Stopwatch.GetTimestamp() < nextTickTime)
                {
                    long remainingTicks = nextTickTime - Stopwatch.GetTimestamp();

                    // Only spin for final 50μs (was ~2000μs)
                    if (remainingTicks < Stopwatch.Frequency / 20000)  // 50μs
                        Thread.SpinWait(10);  // Reduced from 20 iterations
                    else
                        Thread.Yield();  // Let other threads/instances run
                }

                // ── Measure timing error ──

                // ── Perf reporting ──
                perfCount++;
                if (config.Logging.LogTickPerformance &&
                    perfCount >= config.Logging.TickPerformanceInterval)
                {
                    double avgUs = Stopwatch.GetElapsedTime(perfStart).TotalMicroseconds / perfCount;
                    Log.TickPerformance(_logger, avgUs);
                    perfCount = 0;
                    perfStart = Stopwatch.GetTimestamp();

                    _ = Events.SendTickPerformanceEvent(this, StatusEventArgs.CreateNew(
                            description: "TickPerformance",
                            matchEvent: "TickPerformance",
                            matchDescription: $"Average tick interval for matchID {match.MatchId}: {avgUs:F0} μs.",
                            matchKey: match.Key,
                            matchId: match.MatchId,
                            matchNumPlayers: match.Players.Count,
                            matchPlayerIds: match.Players.Select(p => p.Value.PlayerId).ToArray()
                            )
                        );
                }
            }

            // However the loop ended (every player gone, or the server stopping): close the input records.
            match.CloseInputRecords();
        }

        // ═══════════════════════════════════════════
        //  Tick Processing (sync, zero-alloc hot path)
        // ═══════════════════════════════════════════

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        /// <summary>
        /// One Information line for a prediction burst that stored new frames for the owner's slot, throttled per player
        /// (PlayerInfo.PredictionLog). The caller has checked, under the owner's lock, that the owner is neither
        /// disconnected nor known input-silent (both have their own lines); no lock is held here.
        /// </summary>
        private void LogPrediction(MatchState match, PlayerInfo owner, long now, uint missedCount, uint firstFrame,
            uint newFrames, uint serverFrame, bool ownerHeardRecently)
        {
            if (!owner.PredictionLog.Record(now, newFrames)) return;
            _logger.LogInformation(
                "Match {MatchId}: no new input from player {Index} ({Name}) for {Missed} ticks; predicted {Count} frame(s) from frame {From} at server frame {ServerFrame}; {State}",
                match.MatchId, owner.PlayerIndex, owner.PlayerName, missedCount, newFrames, firstFrame, serverFrame,
                ownerHeardRecently
                    ? "the player is still sending, so its inputs rejoin"
                    : "the player has gone quiet");
        }

        /// <summary>The one line for the predictions of a player that PlayerInfo.PredictionLog did not log one by one.</summary>
        private void LogPredictionSummary(MatchState match, PlayerInfo owner, int events, long frames)
        {
            _logger.LogInformation(
                "Match {MatchId}: player {Index} ({Name}): {Events} more prediction(s) covering {Frames} frame(s) in the past {Seconds} s, not logged one by one",
                match.MatchId, owner.PlayerIndex, owner.PlayerName, events, frames, PredictionLogWindowSeconds);
        }

        private void Tick(MatchState match)
        {
            var ws = match.Workspace!;
            var gameConfig = ServerConfiguration.Instance.GameLogic;

            // FIX #4: Add lock when snapshotting players (prevents race conditions)
            lock (match.Lock)
            {
                ws.RefreshPlayerSnapshot(match.Players);    // ← zero-alloc snapshot
            }
            uint serverFrame = match.CurrentFrame;

            // ── Ping parity: one number for the match from the remote active players' round trips (Core/PingParity).
            //    The local game is told it, and every active player when PingParityEveryone. Spectators (the game pins
            //    their delay) and bots (slots, not connections, so never in the snapshot) count for nothing. ──
            var riftSettings = ServerConfiguration.Instance.RiftCalculation;
            short parityPing = -1;
            if (riftSettings.HostPingParity)
            {
                float slowest = 0f, sum = 0f;
                int count = 0;
                int windowSamples = PingParity.WindowSamples(riftSettings.PingParityMedianWindowMs, match.TickIntervalMs);
                for (int p = 0; p < ws.PlayerCount; p++)
                {
                    var remote = ws.PlayerSnapshot[p].Value;
                    if (remote.IsSpectator || remote.IsLocal || remote.Disconnected) continue;
                    lock (remote.Lock)
                    {
                        if (!remote.PingInitialized) continue;
                        float roundTrip = PingParity.Sample(remote, riftSettings, windowSamples);
                        if (roundTrip > slowest) slowest = roundTrip;
                        sum += roundTrip;
                        count++;
                    }
                }
                parityPing = PingParity.Told(slowest, sum, count, riftSettings, match.TickIntervalMs);
            }
            bool parityForEveryone = riftSettings.HostPingParity && riftSettings.PingParityEveryone;
            // Mesh mode: no remote player is connected here (the sum above is empty); the local game is told the mesh's
            // one ping (SetMeshToldPing) under HostPingParity when one is set, else its own measured ping.
            var mesh = match.Mesh;
            if (mesh is not null)
            {
                short told = mesh.ToldPing;
                parityPing = riftSettings.HostPingParity && told >= 0 ? told : (short)-1;
                parityForEveryone = true;
            }
            // Once a second of match time: the PlayerInputs each player never acknowledged become their packet loss.
            bool closeLossSecond = serverFrame % Math.Max(1u, (uint)MathF.Round(1000f / match.TickIntervalMs)) == 0;
            if (closeLossSecond) match.FlushInputRecords();

            // One time for the prediction log's throttle this tick (PlayerInfo.PredictionLog).
            long predictionLogNow = Stopwatch.GetTimestamp();

            // ── Rift + disconnect check ──
            for (int p = 0; p < ws.PlayerCount; p++)
            {
                var player = ws.PlayerSnapshot[p].Value;
                if (player.IsSpectator)
                {
                    continue; // Spectators don't have rift or disconnect logic
                }
                // Before the lock (no line is logged under a lock), and before the lock block's continues, so the
                // predictions of a player who has since disconnected are still summed up.
                if (player.PredictionLog.TryTakeSummary(predictionLogNow, out int predictionEvents, out long predictionFrames))
                {
                    LogPredictionSummary(match, player, predictionEvents, predictionFrames);
                }
                lock (player.Lock)
                {
                    // Written every tick, so a remote player's override does not outlive the setting (the configuration
                    // can be reloaded mid-process): -1 means told its own measured ping.
                    player.PingOverride = (player.IsLocal || parityForEveryone) ? parityPing : (short)-1;
                    CalcRiftVariableTick(player, serverFrame, match.TickIntervalMs);
                    if (closeLossSecond && !player.Disconnected)
                    {
                        ClosePacketLossSecond(player, riftSettings.ReportPacketLoss);
                    }

                    double inputSilenceSeconds = Stopwatch.GetElapsedTime(
                        player.LastInputTimestamp).TotalSeconds;
                    double packetSilenceSeconds = Stopwatch.GetElapsedTime(
                        player.LastPacketTimestamp).TotalSeconds;
                    double ackSilenceSeconds = player.LastAckTimestamp == 0
                        ? double.PositiveInfinity
                        : Stopwatch.GetElapsedTime(player.LastAckTimestamp).TotalSeconds;

                    // Expected after local elimination: the game stops sending
                    // input but continues acknowledging rollback traffic.
                    if (!player.InputSilenceLogged && inputSilenceSeconds >= 1.0 &&
                        ackSilenceSeconds < 2.0)
                    {
                        player.InputSilenceLogged = true;
                        _logger.LogInformation(
                            "Player index {Index} for matchID {MatchId} is ACK-active but input-silent; keeping the connection and synthesizing neutral input",
                            player.PlayerIndex, player.MatchId);
                    }

                    if (!player.Disconnected &&
                        packetSilenceSeconds > DisconnectTimeout && !player.IsSpectator)
                    {
                        player.Disconnected = true;
                        ServerMetrics.PlayersDisconnected.Add(1);
                        Log.PlayerTimedOut(_logger, player.PlayerIndex, player.MatchId, DisconnectTimeout);
                        _ = Events.SendPlayerDisconnectEvent(this, StatusEventArgs.CreateNew(
                                description: "PlayerTimeout",
                                matchEvent: "PlayerDisconnect",
                                matchDescription: $"Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} timed out and was disconnected from match {player.MatchId} after {DisconnectTimeout} seconds without a valid packet.",
                                matchKey: match.Key,
                                matchId: match.MatchId,
                                matchNumPlayers: match.Players.Count,
                                matchPlayerId: player.PlayerId,
                                matchPlayerIds: [.. match.Players.Select(p => p.Value.PlayerId)]
                                )
                            );
                        continue;
                    }
                    if (player.Disconnected) continue;
                }
            }

            // ── Wait for minimum inputs (loop instead of LINQ .Any()) ──
            // Skip bot slots — bots don't send inputs, their input dict stays
            // empty, so iterating them would block the match forever.
            bool needMore = false;
            for (int i = 0; i < match.Inputs.Count; i++)
            {
                if (match.BotIndices.Contains(i)) continue;
                if (match.Inputs[i].Count < gameConfig.MinimumInputFrames) { needMore = true; break; }
            }
            // Mesh mode: a start gate only (MeshMatchState.SendStartGameOnly). Another player's slot is never predicted,
            // so the cleanup below can prune a dead player's slot under the minimum mid-match.
            if (mesh is not null ? mesh.SendStartGameOnly(!needMore) : needMore)
            {
                for (int p = 0; p < ws.PlayerCount; p++)
                    SendServerMessage(match, ws.PlayerSnapshot[p].Value,
                        ServerMessageType.StartGame, null);
                return;
            }

            // ── Build + send per-recipient ──
            // Pre-allocate sequence numbers to reduce lock contention
            uint sequenceBase;
            lock (match.Lock)
            {
                sequenceBase = match.SequenceCounter;
                match.SequenceCounter += (uint)ws.PlayerCount;
            }

            // Advance every recipient toward one deterministic horizon. An
            // eliminated player's LastClientFrame freezes when input stops, so
            // using it as that player's horizon strands their view in the past.
            // Bound peer claims to the configured lookahead for safety.
            uint simulationHorizon = serverFrame;
            uint maxTrustedHorizon = serverFrame +
                ServerConfiguration.Instance.InputValidation.InputLookaheadFrames;
            for (int p = 0; p < ws.PlayerCount; p++)
            {
                var peer = ws.PlayerSnapshot[p].Value;
                if (peer.IsSpectator || peer.Disconnected) continue;
                uint peerFrame;
                lock (peer.Lock)
                {
                    peerFrame = peer.LastClientFrame;
                }
                simulationHorizon = Math.Max(simulationHorizon,
                    Math.Min(peerFrame, maxTrustedHorizon));
            }

            for (int r = 0; r < ws.PlayerCount; r++)
            {
                var recipient = ws.PlayerSnapshot[r].Value;
                if (recipient.Disconnected) continue;

                ws.ResetForRecipient();

                uint lastClientFrame;
                short ping;
                short packetLoss;
                float reportedRift;
                lock (recipient.Lock)
                {
                    for (int i = 0; i < match.TeamSlotCount && i < recipient.AckedFrames.Count; i++)
                        ws.AckedFrames[i] = recipient.AckedFrames[i];
                    lastClientFrame = recipient.LastClientFrame;
                    ping = recipient.PingOverride >= 0 ? recipient.PingOverride : recipient.Ping;
                    packetLoss = recipient.PacketLossWire;  // 0 for a spectator: never measured
                    reportedRift = recipient.ReportedRift;  // clamped, and after the algorithm's report step
                }

                // Mesh mode: the hold. A player's game more than HoldFrames past the frontier is told at least a rift that
                // ramps from 16 with the excess, up to HoldMaxRift (never above 49). Only the value sent changes; the rift algorithm's own state does not. A spectator's
                // game is not held (it paces itself). While the hold is engaged its own slot is not predicted (MeshHold.For).
                bool meshHeld = false;
                if (mesh is not null && !recipient.IsSpectator && !mesh.LocalIsSpectator)
                {
                    var options = mesh.Options;
                    uint frontier = mesh.HoldFrontier;
                    reportedRift = MeshHold.Apply(reportedRift, lastClientFrame, frontier, options.HoldFrames, options.HoldMaxRift);
                    mesh.ObserveGap(MeshHold.Gap(lastClientFrame, frontier));
                    meshHeld = MeshHold.Engaged(lastClientFrame, frontier, options.HoldFrames);
                    mesh.ObserveHeld(meshHeld, Stopwatch.GetTimestamp(), lastClientFrame);
                }

                ushort numPredictedOverrides = 0;

                // Mesh mode: every team slot but the bots', not every connected player (the local game is the only one).
                // The local game's own slot keeps the three branches below; another player's slot is sent when its next
                // frame is held and otherwise resends the last acked frame, never predicted (MeshHold.For).
                if (mesh is not null)
                {
                    int ownSlot = mesh.LocalIsSpectator ? -1 : mesh.Options.LocalIndex;
                    for (int idx = 0; idx < match.TeamSlotCount; idx++)
                    {
                        if (match.BotIndices.Contains(idx)) continue;
                        if (idx >= match.Inputs.Count || idx >= ws.AckedFrames.Length) continue;
                        var inputMap = match.Inputs[idx];

                        uint lastAck = ws.AckedFrames[idx];
                        uint nextFrame = lastAck + 1;
                        recipient.MissedInputs.TryGetValue((uint)idx, out uint missedCount);
                        bool hasNext = inputMap.TryGetValue(nextFrame, out uint firstInput);

                        bool isOwn = idx == ownSlot;
                        switch (MeshHold.For(isOwn, hasNext, missedCount, gameConfig.MissToleranceFrames, meshHeld))
                        {
                            case MeshHold.SlotAction.Send:
                            {
                                ws.Payload.StartFrame[idx] = nextFrame;
                                ws.Payload.InputPerFrame[idx].Add(firstInput);
                                ws.Payload.NumFrames[idx] = 1;
                                byte sentCount = 1;
                                uint f = nextFrame + 1;
                                while (sentCount < MaxInputsPerFrame
                                    && inputMap.TryGetValue(f, out uint val))
                                {
                                    ws.Payload.InputPerFrame[idx].Add(val);
                                    ws.Payload.NumFrames[idx]++;
                                    f++;
                                    sentCount++;
                                }
                                recipient.MissedInputs[(uint)idx] = 0;
                                break;
                            }
                            case MeshHold.SlotAction.Resend:
                            {
                                ws.Payload.StartFrame[idx] = lastAck;
                                // Saturating: another player's slot can wait here for the whole match. The own slot's
                                // misses are not counted while its game is held.
                                if (missedCount < uint.MaxValue && MeshHold.CountsMiss(isOwn, meshHeld))
                                    recipient.MissedInputs[(uint)idx] = missedCount + 1;
                                inputMap.TryGetValue(lastAck, out uint lastVal);
                                ws.Payload.InputPerFrame[idx].Add(lastVal);
                                ws.Payload.NumFrames[idx] = 1;
                                ServerMetrics.InputMisses.Add(1);
                                break;
                            }
                            default:   // Predict: the own slot only, as in the relay (see the TryAdd note below)
                            {
                                ws.Payload.StartFrame[idx] = nextFrame;
                                uint predictedCount = 0;
                                uint newFrames = 0;
                                uint firstNewFrame = 0;
                                uint f = nextFrame;
                                inputMap.TryGetValue(lastAck, out uint lastKnownInput);

                                while (f < simulationHorizon && predictedCount < MaxInputsPerFrame)
                                {
                                    uint framesMissed = f - lastAck;
                                    uint predicted = InputPredictor.Predict(lastKnownInput, framesMissed, gameConfig.PredictionGraceFrames);

                                    uint emitted;
                                    if (inputMap.TryAdd(f, predicted))
                                    {
                                        emitted = predicted;
                                        mesh.PredictedFrames.Add(f);   // stored: the mesh hears it after the loop
                                        if (newFrames++ == 0) firstNewFrame = f;
                                    }
                                    else
                                    {
                                        inputMap.TryGetValue(f, out emitted);
                                    }

                                    ws.Payload.InputPerFrame[idx].Add(emitted);
                                    predictedCount++;
                                    f++;
                                }
                                ws.Payload.NumFrames[idx] = (byte)predictedCount;
                                numPredictedOverrides += (ushort)predictedCount;
                                ServerMetrics.InputPredictions.Add(predictedCount);

                                // The own slot belongs to the local game, the recipient here. HeardRecently is computed for
                                // the log's text only; this branch's miss count is not changed by it.
                                if (newFrames > 0 && recipient.PlayerIndex == idx)
                                {
                                    long ownerLastInput;
                                    bool ownerGone;
                                    lock (recipient.Lock)
                                    {
                                        ownerLastInput = recipient.LastInputTimestamp;
                                        ownerGone = recipient.Disconnected || recipient.InputSilenceLogged;
                                    }
                                    bool ownerHeardRecently = MissTolerance.HeardRecently(
                                        Stopwatch.GetElapsedTime(ownerLastInput).TotalMilliseconds,
                                        gameConfig.MissToleranceFrames, match.TickIntervalMs);
                                    if (!ownerGone)
                                        LogPrediction(match, recipient, predictionLogNow, missedCount, firstNewFrame, newFrames,
                                            serverFrame, ownerHeardRecently);
                                }
                                break;
                            }
                        }
                    }
                }
                else
                for (int p = 0; p < ws.PlayerCount; p++)
                {
                    var peer = ws.PlayerSnapshot[p].Value;
                    if (peer.IsSpectator)
                    {
                        continue; // Spectators don't send inputs
                    }
                    int idx = peer.PlayerIndex;
                    // Defensive: same matchmaker sparsity concern as in
                    // HandleClientInput. Skip rather than crashing the tick.
                    if (idx < 0 || idx >= match.Inputs.Count || idx >= ws.AckedFrames.Length)
                    {
                        continue;
                    }
                    var inputMap = match.Inputs[idx];

                    uint lastAck = ws.AckedFrames[idx];
                    uint nextFrame = lastAck + 1;
                    recipient.MissedInputs.TryGetValue((uint)idx, out uint missedCount);

                    if (inputMap.TryGetValue(nextFrame, out uint firstInput))
                    {
                        ws.Payload.StartFrame[idx] = nextFrame;
                        ws.Payload.InputPerFrame[idx].Add(firstInput);
                        ws.Payload.NumFrames[idx] = 1;
                        byte sentCount = 1;
                        uint f = nextFrame + 1;
                        while (sentCount < MaxInputsPerFrame
                            && inputMap.TryGetValue(f, out uint val))
                        {
                            ws.Payload.InputPerFrame[idx].Add(val);
                            ws.Payload.NumFrames[idx]++;
                            f++;
                            sentCount++;
                        }
                        recipient.MissedInputs[(uint)idx] = 0;
                    }
                    else if (missedCount < gameConfig.MissToleranceFrames)
                    {
                        ws.Payload.StartFrame[idx] = lastAck;
                        recipient.MissedInputs[(uint)idx] = missedCount + 1;
                        inputMap.TryGetValue(lastAck, out uint lastVal);
                        ws.Payload.InputPerFrame[idx].Add(lastVal);
                        ws.Payload.NumFrames[idx] = 1;
                        ServerMetrics.InputMisses.Add(1);
                    }
                    else
                    {
                        ws.Payload.StartFrame[idx] = nextFrame;
                        uint predictedCount = 0;
                        uint newFrames = 0;
                        uint firstNewFrame = 0;
                        uint f = nextFrame;
                        inputMap.TryGetValue(lastAck, out uint lastKnownInput);

                        while (f < simulationHorizon && predictedCount < MaxInputsPerFrame)
                        {
                            uint framesMissed = f - lastAck;
                            uint predicted = InputPredictor.Predict(lastKnownInput, framesMissed, gameConfig.PredictionGraceFrames);

                            // TryAdd, NOT inputMap[f] = predicted. The shared input
                            // map is per-PlayerIndex across all recipients; if real
                            // input or an earlier prediction already lives at frame f,
                            // a blind overwrite would replace real data with a stale
                            // neutral guess — and HandleClientInput uses TryAdd, so
                            // late-arriving real inputs would silently fail to fix it.
                            // Result: every other recipient reads the wrong value for
                            // that frame, manifesting as teleporting/rollback. Reading
                            // back what's in the map preserves the cbb8f7f desync fix
                            // (all recipients see the same value for a given frame)
                            // without trampling real inputs.
                            uint emitted;
                            if (inputMap.TryAdd(f, predicted))
                            {
                                emitted = predicted;
                                if (newFrames++ == 0) firstNewFrame = f;
                            }
                            else
                            {
                                inputMap.TryGetValue(f, out emitted);
                            }

                            ws.Payload.InputPerFrame[idx].Add(emitted);
                            predictedCount++;
                            f++;
                        }
                        ws.Payload.NumFrames[idx] = (byte)predictedCount;
                        numPredictedOverrides += (ushort)predictedCount;
                        ServerMetrics.InputPredictions.Add(predictedCount);

                        // A predicted frame is never replaced by a late real one (both use TryAdd), so a count left at
                        // the tolerance would predict this slot up to the horizon on every tick, and a player whose
                        // inputs trail the horizon would stay predicted for good. While the owner is still sending,
                        // restart the count so its real frames can pass the predicted ones within the tolerance window;
                        // a silent owner keeps the count and is predicted on every tick.
                        long ownerLastInput;
                        bool ownerGone;
                        lock (peer.Lock)
                        {
                            ownerLastInput = peer.LastInputTimestamp;
                            ownerGone = peer.Disconnected || peer.InputSilenceLogged;
                        }
                        bool ownerHeardRecently = MissTolerance.HeardRecently(
                            Stopwatch.GetElapsedTime(ownerLastInput).TotalMilliseconds,
                            gameConfig.MissToleranceFrames, match.TickIntervalMs);
                        recipient.MissedInputs[(uint)idx] = MissTolerance.AfterPrediction(missedCount, ownerHeardRecently);

                        // Only the pass that stored the frames reports them (the next recipient finds them in the map).
                        if (newFrames > 0 && !ownerGone)
                            LogPrediction(match, peer, predictionLogNow, missedCount, firstNewFrame, newFrames,
                                serverFrame, ownerHeardRecently);
                    }
                }

                // NumPlayers is the first payload byte and the client parses the
                // packet with it — it MUST equal the number of slots actually
                // serialized (TeamSlotCount). ws.PlayerCount is the live
                // connection count: it includes spectators (5 in a 2v2+1spec)
                // and excludes bots (2 in a 2-human/2-bot match), both of which
                // desync the byte from the real slot layout and make the client
                // misparse everything after the StartFrame array.
                ws.Payload.NumPlayers = (byte)match.TeamSlotCount;
                ws.Payload.NumPredictedOverrides = numPredictedOverrides;
                ws.Payload.Ping = ping;
                ws.Payload.PacketLossPercent = packetLoss;
                ws.Payload.Rift = reportedRift;
                // Highest frame on which all active players' checksums agreed. The client
                // only records this (+1) as a statistic; it frees nothing and changes nothing
                // it sends.
                ws.Payload.ChecksumAckFrame = match.LastVerifiedFrame;

                // ── Zero-alloc serialize → compress → send (with pre-allocated sequence) ──
                uint playerSequence = sequenceBase + (uint)r;
                SendPlayerInput(match, recipient, ws, playerSequence);
            }

            if (mesh is not null) RaiseMeshPredictions(match, mesh);

            // ── Input cleanup every N frames (no LINQ, no sort) ──
            if (match.CurrentFrame % gameConfig.InputCleanupInterval == 0)
            {
                uint minKeep = match.CurrentFrame > gameConfig.InputHistoryFrames
                    ? match.CurrentFrame - gameConfig.InputHistoryFrames
                    : 0;

                for (int i = 0; i < match.Inputs.Count; i++)
                {
                    var histMap = match.Inputs[i];
                    if (histMap.Count <= gameConfig.InputHistoryFrames) continue;

                    // Never prune frames a connected recipient has not acked yet. A client
                    // that hitches stops acking; if its unacked frames are pruned, Tick finds
                    // them missing and sends it *predicted* (neutral) inputs for frames every
                    // other client already received for real, and its simulation diverges.
                    // The acked frame itself is kept because Tick reads inputMap[lastAck].
                    // Disconnected recipients are excluded, so history resumes pruning once
                    // DisconnectTimeoutSeconds marks a silent player disconnected.
                    uint slotKeep = minKeep;
                    PlayerInfo? laggard = null;
                    for (int p = 0; p < ws.PlayerCount; p++)
                    {
                        var recipient = ws.PlayerSnapshot[p].Value;
                        if (recipient.Disconnected) continue;
                        uint acked;
                        lock (recipient.Lock)
                        {
                            acked = i < recipient.AckedFrames.Count ? recipient.AckedFrames[i] : 0;
                        }
                        if (acked < slotKeep)
                        {
                            slotKeep = acked;
                            laggard = recipient;
                        }
                    }

                    if (laggard is not null && slotKeep > 0)
                    {
                        _logger.LogInformation(
                            "Retaining input history for slot {Slot} from frame {KeepFrame} (age limit {AgeFrame}): " +
                            "player {PlayerIndex} (name: {PlayerName}) has acked only up to it at server frame {ServerFrame}, " +
                            "{AckLag} frames behind, in match {MatchId}",
                            i, slotKeep, minKeep, laggard.PlayerIndex, laggard.PlayerName, match.CurrentFrame,
                            match.CurrentFrame - slotKeep, match.MatchId);
                    }

                    // ConcurrentDictionary enumeration is lock-free, no array allocated
                    foreach (var kvp in histMap)
                    {
                        if (kvp.Key < slotKeep)
                            histMap.TryRemove(kvp.Key, out _);
                    }
                }
            }

            // ── Checksum straggler cleanup every N frames ──
            // Evaluated frames are removed by ProcessChecksums immediately; this
            // only sweeps frames that never completed (player dropped mid-report,
            // late retransmit after evaluation) so the map stays bounded.
            var desyncConfig = ServerConfiguration.Instance.DesyncDetection;
            if (desyncConfig.EnableDesyncDetection &&
                desyncConfig.ChecksumCleanupInterval > 0 &&
                match.CurrentFrame % desyncConfig.ChecksumCleanupInterval == 0)
            {
                // Frames at or below the handled watermark can never be evaluated again
                // (HandleClientInput skips them), so they are dead. Frames above it are still
                // waiting for a report: pruning them by age alone discarded the other players'
                // checksums before a hitching client caught up, so its divergence was never
                // compared. Keep them until the silent player would have hit
                // DisconnectTimeoutSeconds, after which it no longer counts toward completion.
                uint handled = match.LastHandledChecksumFrame;
                uint abandonAge = Math.Max(
                    desyncConfig.ChecksumRetentionFrames,
                    (uint)(DisconnectTimeout * 1000f / match.TickIntervalMs));
                uint abandonBefore = match.CurrentFrame > abandonAge
                    ? match.CurrentFrame - abandonAge
                    : 0;

                foreach (var kvp in match.FrameChecksums)
                {
                    if (kvp.Key <= handled || kvp.Key < abandonBefore)
                        match.FrameChecksums.TryRemove(kvp.Key, out _);
                }
            }
        }

        // ═══════════════════════════════════════════
        //  Sending
        // ═══════════════════════════════════════════

        /// <summary>
        /// Hot-path send: serialize into workspace buffer → compress into workspace
        /// buffer → synchronous SendTo. ZERO heap allocation for data buffers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void SendPlayerInput(MatchState match, PlayerInfo player, TickWorkspace ws, uint sequence)
        {
            var config = ServerConfiguration.Instance;

            if (player.Disconnected) return;

            var header = new ServerHeader {
                Type = ServerMessageType.PlayerInput,
                Sequence = sequence  // Use pre-allocated sequence (no lock needed)
            };

            // ── Serialize directly into workspace buffer (SpanWriter, zero-alloc) ──
            // Use TeamSlotCount (not MaxPlayers): spectators are recipients but
            // do not occupy a wire slot. Inflating the slot count breaks clients
            // that expect the team-side count fixed by the original protocol.
            int serializedLen = MessageSerializer.SerializePlayerInputTo(
                header, ws.Payload, match.TeamSlotCount, ws.SerializeBuffer);
            if (_inputRecordDirectory != null)
                (player.InputRecord ?? match.InputRecordFor(player, _inputRecordDirectory, _logger)).Sent(ws.Payload);

            // ── Compress into workspace buffer (output byte[] is pre-allocated) ──
            int compressedLen = CompressionHelper.CompressTo(
                ws.SerializeBuffer.AsSpan(0, serializedLen), ws.CompressBuffer);

            // ── Synchronous UDP send (non-blocking for small datagrams) ──
            long ts = Stopwatch.GetTimestamp();
            lock (_sendLock)
            {
                try
                {
                    _socket.SendTo(ws.CompressBuffer, 0, compressedLen,
                        SocketFlags.None, player.EndPoint);
                    ServerMetrics.PacketsSent.Add(1);
                }
                catch (SocketException ex)
                {
                    Log.SendFailed(_logger, player.PlayerIndex, player.MatchId, ex);
                    _ = Events.SendErrorEvent(this, StatusEventArgs.CreateNew(
                            description: "SendFailed",
                            matchEvent: "ErrorInputSendFailed",
                            matchDescription: $"Failed to send input message to Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} in match {player.MatchId}: {ex.Message}",
                            matchKey: match.Key,
                            matchPlayerId: player.PlayerId,
                            exception: ex
                            )
                        );
                    player.Disconnected = true;
                    _ = Events.SendPlayerDisconnectEvent(this, StatusEventArgs.CreateNew(
                            description: "PlayerDisconnect",
                            matchEvent: "ErrorPlayerDisconnect",
                            matchDescription: $"Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} was disconnected from match {player.MatchId} due to send failure: {ex.Message}",
                            matchKey: match.Key,
                            matchId: match.MatchId,
                            matchNumPlayers: match.Players.Count,
                            matchPlayerId: player.PlayerId,
                            matchPlayerIds: [.. match.Players.Select(p => p.Value.PlayerId)],
                            exception: ex
                            )
                        );
                    return;
                }
            }

            player.LastSentTimestamp = ts;
            // The acknowledgement of this message is what the player's ping and packet loss are measured from. Not a
            // spectator's: its game skips the ping, the loss and the rift of every PlayerInput (it follows the
            // confirmed frames at a fixed delay), so nothing is measured for one.
            if (!player.IsSpectator)
            {
                player.PendingPings[sequence] = ts;
            }

        }

        /// <summary>
        /// Cold-path send: used for non-tick messages (connection replies, ping requests,
        /// start game, player config). Allocates normally — called infrequently.
        /// </summary>
        private uint SendServerMessage(
            MatchState match, PlayerInfo player, ServerMessageType type, object? payload)
        {
            var config = ServerConfiguration.Instance;

            if (player.Disconnected) return 0;

            var header = new ServerHeader { Type = type };
            lock (match.Lock)
            {
                header.Sequence = ++match.SequenceCounter;
            }

            // TeamSlotCount, not MaxPlayers: slot-count-driven payloads
            // (PlayersConfigurationData, PlayersStatus) must carry exactly the
            // team-side slots. With MaxPlayers (5 in a 2v2+1spec) the config
            // packet gained a phantom 5th entry whose identity value wraps
            // around (PlayerConfigValues[4 % 4]) and DUPLICATES slot 0 —
            // aliasing one real player's identity on every client.
            var buf = MessageSerializer.SerializeServerMessage(header, payload, match.TeamSlotCount);
            var compressed = CompressionHelper.Compress(buf);

            // ── Diagnostic: log outbound message details ──
            //_logger.LogDebug(
            //    "OUT → P{Index} type={Type} seq={Seq} raw={RawLen}b compressed={CompLen}b " +
            //    "first4=[{Hex}]",
            //    player.PlayerIndex, type, header.Sequence,
            //    buf.Length, compressed.Length,
            //    Convert.ToHexString(compressed, 0, Math.Min(compressed.Length, 4)));

            lock (_sendLock)
            {
                try
                {
                    _socket.SendTo(compressed, SocketFlags.None, player.EndPoint);
                    ServerMetrics.PacketsSent.Add(1);
                }
                catch (SocketException ex)
                {
                    _ = Events.SendErrorEvent(this, StatusEventArgs.CreateNew(
                            description: "SendFailed",
                            matchEvent: "ErrorServerSendFailed",
                            matchDescription: $"Failed to send server message to Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} in match {player.MatchId}: {ex.Message}",
                            matchKey: match.Key,
                            matchPlayerId: player.PlayerId,
                            exception: ex
                            )
                        );
                    _logger.LogError("Send failed to player {Index}: {Err}",
                        player.PlayerIndex, ex.Message);
                    player.Disconnected = true;
                    _ = Events.SendPlayerDisconnectEvent(this, StatusEventArgs.CreateNew(
                            description: "PlayerDisconnect",
                            matchEvent: "ErrorPlayerDisconnect",
                            matchDescription: $"Player {player.PlayerId} (name: {player.PlayerName}, character: {player.PlayerCharacter}) at PlayerIndex {player.PlayerIndex} was disconnected from match {player.MatchId} due to send failure: {ex.Message}",
                            matchKey: match.Key,
                            matchId: match.MatchId,
                            matchNumPlayers: match.Players.Count,
                            matchPlayerId: player.PlayerId,
                            matchPlayerIds: [.. match.Players.Select(p => p.Value.PlayerId)],
                            exception: ex
                            )
                        );
                    return 0;
                }
            }

            return header.Sequence;
        }
    }
}
