// P2PProtocol.cs
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace OVS.Rollback.P2P
{
    /// <summary>
    /// The messages nodes exchange with the rendezvous and with each other. They share the game's socket, so
    /// every one starts with <see cref="Magic"/>: a game datagram can never begin with it, because the game's
    /// second byte is a message type (1..12 after the bitmask compression, where the first byte is the mask and
    /// the second the type), and the magic's second byte is 'V' (86).
    /// </summary>
    public enum P2PMessageKind : byte
    {
        Register = 1,
        Peers = 2,
        Probe = 3,
        ProbeAck = 4,
        KeepAlive = 5,
        /// <summary>From the process that started the node (the OpenVersus mod, over loopback): "I am still here".</summary>
        Parent = 6,
        /// <summary>
        /// From the host's node to its peers: "this match is going to the relay". It names no relay: each node falls back
        /// the way it would by itself (its configured relay, or the server's), so no peer can be sent anywhere by it.
        /// </summary>
        Fallback = 7,
        // 8, 9 and 11 are retired: node 2026.12.13.04 sent its status, beacon and time in the older layouts under them.
        // They are neither sent nor accepted, so that node and this one do not see each other as mesh speakers.
        /// <summary>Mesh: a node's acks of every slot and runs of inputs it holds.</summary>
        MeshInputs = 10,
        /// <summary>Mesh: "my game has left, its last frame was this one".</summary>
        MeshLeave = 12,
        /// <summary>Mesh: a node's table of what it knows of every node of the match (its own record included).</summary>
        MeshStatus = 13,
        /// <summary>Mesh: the coordinator's decisions (mode, start, told ping, freezes, final frames), by term and generation.</summary>
        MeshBeacon = 14,
        /// <summary>Mesh: a clock exchange (request or reply) with the coordinator.</summary>
        MeshTime = 15,
        /// <summary>
        /// From the node to the process that started it (over loopback): a notice for the player, as finished text, to
        /// show for a number of seconds.
        /// </summary>
        Notice = 16,
        /// <summary>From the process that started the node (over loopback): "the player quit the game".</summary>
        ParentQuit = 17,
        /// <summary>From the node to the process that started it: "your quit is received".</summary>
        ParentQuitAck = 18
    }

    /// <summary>The state bits of a <see cref="MeshNodeStatus"/>.</summary>
    public static class MeshState
    {
        public const byte GameConnected = 1, GameReady = 2, ModeSeen = 4, Started = 8, GameLeft = 16, SteppedDown = 32;
        /// <summary>The quit mark: this node's game left because its player quit (not a lost connection).</summary>
        public const byte PlayerQuit = 64;
        /// <summary>
        /// The give-up mark: this node's game was abandoned after a hold that went on too long (it gave up waiting; not a
        /// lost connection). Never set together with <see cref="PlayerQuit"/>. With it the state byte is full.
        /// </summary>
        public const byte GaveUp = 128;
    }

    /// <summary>The mode a <see cref="MeshBeaconMessage"/> announces.</summary>
    public static class MeshModes
    {
        public const byte Deciding = 0, Mesh = 1, Host = 2, Relay = 3, CalledOff = 4;
    }

    /// <summary>The state of one path in a <see cref="MeshPathReport"/>.</summary>
    public static class MeshPathStates
    {
        public const byte Open = 1, Failed = 2;
    }

    /// <summary>One node's path to <paramref name="Peer"/>, as that node sees it.</summary>
    public sealed record MeshPathReport(ushort Peer, byte PathState, ushort RttMs);

    /// <summary>
    /// What is known of one node: its record's sequence (higher wins), its <see cref="MeshState"/> bits, the winning
    /// team its game reported (-1 until it does), its paths, its frozen report: a bit per slot it holds frozen (not
    /// yet fixed) and, for each bit set, lowest slot first, the frontier it froze that slot at; and how many frames its
    /// game is behind the mesh frame clock (0 when level or ahead, before the start, and on a spectator); the frame its
    /// game left at (0 while it has not); and the term and generation of the beacon it holds (0 and 0 before any).
    /// </summary>
    public sealed record MeshNodeStatus(ushort Node, uint Seq, byte State, sbyte WinningTeam, IReadOnlyList<MeshPathReport> Paths,
        byte FrozenMask, IReadOnlyList<uint> FrozenFrontiers, ushort LagFrames = 0,
        uint LeftFrame = 0, byte BeaconTerm = 0, uint BeaconGeneration = 0)
    {
        /// <summary>A record with no slot frozen.</summary>
        public MeshNodeStatus(ushort node, uint seq, byte state, sbyte winningTeam, IReadOnlyList<MeshPathReport> paths)
            : this(node, seq, state, winningTeam, paths, 0, []) { }

        /// <summary>The frontier this node froze the slot at; false when it does not report the slot frozen.</summary>
        public bool TryGetFrozenFrontier(int slot, out uint frontier)
        {
            frontier = 0;
            if (slot is < 0 or > 7 || (FrozenMask & (1 << slot)) == 0) return false;
            int index = System.Numerics.BitOperations.PopCount((uint)(FrozenMask & ((1 << slot) - 1)));
            if (index >= FrozenFrontiers.Count) return false;
            frontier = FrozenFrontiers[index];
            return true;
        }
    }

    public sealed record MeshStatusMessage(ulong MatchHash, ushort FromIndex, IReadOnlyList<MeshNodeStatus> Nodes);

    /// <summary>The last frame of a slot whose game has left.</summary>
    public sealed record MeshFinal(byte Slot, uint LastFrame);

    /// <summary>
    /// The coordinator's decisions. <paramref name="Coordinator"/> is the speaker's index, <paramref name="Term"/> the
    /// term it coordinates in (0 to 7). <paramref name="EpochMicros"/> is in the coordinator's clock.
    /// </summary>
    public sealed record MeshBeaconMessage(ulong MatchHash, ushort Coordinator, uint Generation, byte Mode, bool Started,
        long EpochMicros, ushort ToldPing, byte FreezeMask, IReadOnlyList<MeshFinal> Final, byte Term = 0)
    {
        public const ushort NoPing = 0xFFFF;
    }

    /// <summary>Consecutive inputs of one slot from frame <paramref name="Start"/>. <paramref name="Flags"/> is reserved (0) and carried unchanged.</summary>
    public sealed record MeshRun(byte Slot, byte Flags, uint Start, uint[] Values);

    /// <summary>A node's acks (per slot; 0 = nothing held) and the runs of inputs it sends.</summary>
    public sealed record MeshInputsMessage(ulong MatchHash, ushort FromIndex, uint[] Acks, byte FrozenMask, IReadOnlyList<MeshRun> Runs);

    /// <summary>
    /// A clock exchange; times are microseconds of the sender's monotonic clock. <paramref name="Term"/> is the term of the
    /// coordinator <paramref name="OffsetToCoordinator"/> refers to (0 to 7).
    /// </summary>
    public sealed record MeshTimeMessage(ulong MatchHash, ushort FromIndex, bool Reply, long T1, long T2, long T3, bool OffsetValid, long OffsetToCoordinator,
        byte Term = 0);

    public sealed record MeshLeaveMessage(ulong MatchHash, ushort FromIndex, uint LastFrame);

    /// <summary>One address a peer may be reached at: its public mapping as the rendezvous saw it, or a LAN address.</summary>
    public readonly record struct Candidate(IPEndPoint EndPoint)
    {
        public override string ToString() => EndPoint.ToString();
    }

    /// <summary>A node telling the rendezvous where it is, for one match.</summary>
    public sealed record RegisterMessage(string MatchId, string MatchKey, ushort PlayerIndex, bool IsHost, IReadOnlyList<IPEndPoint> LocalCandidates);

    /// <summary>What the rendezvous knows about one node of a match.</summary>
    public sealed record PeerInfo(ushort PlayerIndex, bool IsHost, IPEndPoint PublicEndPoint, IReadOnlyList<IPEndPoint> LocalCandidates);

    /// <summary>
    /// The rendezvous's answer to a registration: the registrant's own public mapping and every other node it knows.
    /// <paramref name="YourIndex"/> is the index the rendezvous knows the registrant by: its own for a player, the one it
    /// was given for a spectator (see <see cref="RendezvousRegistry.Register"/>). Null from a rendezvous older than it.
    /// </summary>
    public sealed record PeersMessage(bool Accepted, IPEndPoint YourPublicEndPoint, ushort HostIndex, IPEndPoint? Relay, IReadOnlyList<PeerInfo> Peers, ushort? YourIndex = null)
    {
        public const ushort NoHost = ushort.MaxValue;
    }

    /// <summary>A probe between two nodes (and its acknowledgement): which match, from whom, to whom.</summary>
    public sealed record ProbeMessage(ulong MatchHash, ushort FromIndex, ushort ToIndex, uint Sequence);

    public sealed record KeepAliveMessage(ulong MatchHash, ushort FromIndex);

    /// <summary>The host's node has fallen back to the relay (see <see cref="P2PMessageKind.Fallback"/>).</summary>
    public sealed record FallbackMessage(ulong MatchHash, ushort FromIndex);

    /// <summary>
    /// The parent process's keepalive. The token is the one the node was started with (Node.ParentToken), so a
    /// stray datagram cannot keep a node alive after the game it belonged to is gone.
    /// </summary>
    public sealed record ParentMessage(ulong Token);

    /// <summary>
    /// A notice for the player (see <see cref="P2PMessageKind.Notice"/>). <paramref name="Id"/> counts up for the node's
    /// lifetime, so the receiver shows an id once. The title is cut to <see cref="P2PProtocol.MaxNoticeTitleBytes"/> and
    /// the caption to <see cref="P2PProtocol.MaxNoticeCaptionBytes"/> UTF-8 bytes, at a character boundary, when encoded.
    /// </summary>
    public sealed record NoticeMessage(ulong Token, uint Id, byte Seconds, string Title, string Caption);

    /// <summary>The parent's word that the player quit the game (see <see cref="P2PMessageKind.ParentQuit"/>).</summary>
    public sealed record ParentQuitMessage(ulong Token);

    /// <summary>The node's answer to a <see cref="ParentQuitMessage"/>.</summary>
    public sealed record ParentQuitAckMessage(ulong Token);

    public static class P2PProtocol
    {
        /// <summary>'O' 'V' 'S' 'P' '2' 'P', then the version, then the kind.</summary>
        public static ReadOnlySpan<byte> Magic => "OVSP2P"u8;
        public const byte Version = 1;
        public const int HeaderLength = 8;
        public const int MaxDatagram = 1024;
        public const int MaxNoticeTitleBytes = 128;
        public const int MaxNoticeCaptionBytes = 512;
        private const int MaxCandidates = 16;
        private const int MaxPeers = 16;
        private const int MaxMeshNodes = 16;
        private const int MaxMeshPaths = 16;
        private const int MaxMeshSlots = 8;
        private const byte AllMeshStateBits = MeshState.GameConnected | MeshState.GameReady | MeshState.ModeSeen | MeshState.Started | MeshState.GameLeft
            | MeshState.SteppedDown | MeshState.PlayerQuit | MeshState.GaveUp;
        private const byte MaxMeshTerm = 7;
        private const int MaxMeshRuns = 8;
        private const int MaxMeshRunValues = 30;
        private const int MaxMeshFinals = 8;

        /// <summary>
        /// The first spectator index. Every game client connects as a spectator with this one, whatever its slot, so
        /// among the nodes spectators are told apart by the rendezvous: 8888, 8889, ... (as the engine's sentinel).
        /// </summary>
        public const ushort FirstSpectatorIndex = 8888;

        /// <summary>True when the datagram is one of ours (so not the game's).</summary>
        public static bool IsP2P(ReadOnlySpan<byte> datagram) =>
            datagram.Length >= HeaderLength && datagram[..Magic.Length].SequenceEqual(Magic) && datagram[Magic.Length] == Version;

        public static P2PMessageKind KindOf(ReadOnlySpan<byte> datagram) => (P2PMessageKind)datagram[HeaderLength - 1];

        /// <summary>
        /// FNV-1a of the match id and key: what probes and keepalives carry instead of either. A probe for the match
        /// can only be built by a node that knows both, which is what the game's NewConnection carries.
        /// </summary>
        public static ulong HashMatch(string matchId, string matchKey)
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte b in Encoding.UTF8.GetBytes(matchId + "\0" + matchKey))
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
            return hash;
        }

        // ── Encoding ──

        public static byte[] Encode(RegisterMessage m)
        {
            var w = new Writer(P2PMessageKind.Register);
            w.String(m.MatchId);
            w.String(m.MatchKey);
            w.U16(m.PlayerIndex);
            w.U8((byte)(m.IsHost ? 1 : 0));
            w.EndPoints(m.LocalCandidates);
            return w.ToArray();
        }

        public static byte[] Encode(PeersMessage m)
        {
            var w = new Writer(P2PMessageKind.Peers);
            w.U8((byte)(m.Accepted ? 0 : 1));
            w.EndPoint(m.YourPublicEndPoint);
            w.U16(m.HostIndex);
            w.EndPoint(m.Relay ?? new IPEndPoint(IPAddress.Any, 0));
            if (m.Peers.Count > MaxPeers) throw new ArgumentException($"{m.Peers.Count} peers; at most {MaxPeers}");
            w.U8((byte)m.Peers.Count);
            foreach (var p in m.Peers)
            {
                w.U16(p.PlayerIndex);
                w.U8((byte)(p.IsHost ? 1 : 0));
                w.EndPoint(p.PublicEndPoint);
                w.EndPoints(p.LocalCandidates);
            }
            // Appended after the peers, so a node older than it reads the same message and ignores the two bytes.
            if (m.YourIndex is { } yours) w.U16(yours);
            return w.ToArray();
        }

        public static byte[] Encode(ProbeMessage m, bool ack)
        {
            var w = new Writer(ack ? P2PMessageKind.ProbeAck : P2PMessageKind.Probe);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            w.U16(m.ToIndex);
            w.U32(m.Sequence);
            return w.ToArray();
        }

        public static byte[] Encode(KeepAliveMessage m)
        {
            var w = new Writer(P2PMessageKind.KeepAlive);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            return w.ToArray();
        }

        public static byte[] Encode(FallbackMessage m)
        {
            var w = new Writer(P2PMessageKind.Fallback);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            return w.ToArray();
        }

        public static byte[] Encode(ParentMessage m)
        {
            var w = new Writer(P2PMessageKind.Parent);
            w.U64(m.Token);
            return w.ToArray();
        }

        public static byte[] Encode(NoticeMessage m)
        {
            var w = new Writer(P2PMessageKind.Notice);
            w.U64(m.Token);
            w.U32(m.Id);
            w.U8(m.Seconds);
            w.Utf8(CutUtf8(m.Title, MaxNoticeTitleBytes));
            w.Utf8(CutUtf8(m.Caption, MaxNoticeCaptionBytes));
            return w.ToArray();
        }

        public static byte[] Encode(ParentQuitMessage m)
        {
            var w = new Writer(P2PMessageKind.ParentQuit);
            w.U64(m.Token);
            return w.ToArray();
        }

        public static byte[] Encode(ParentQuitAckMessage m)
        {
            var w = new Writer(P2PMessageKind.ParentQuitAck);
            w.U64(m.Token);
            return w.ToArray();
        }

        /// <summary>
        /// The UTF-8 bytes of <paramref name="text"/>, at most <paramref name="maxBytes"/> of them, cut before the lead
        /// byte of the first character that does not fit, so the result is always valid UTF-8.
        /// </summary>
        private static byte[] CutUtf8(string text, int maxBytes)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= maxBytes) return bytes;
            int end = maxBytes;
            while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
            return bytes[..end];
        }

        private static void Limit(int count, int max, string what)
        {
            if (count > max) throw new ArgumentException($"{count} {what}; at most {max}");
        }

        public static byte[] Encode(MeshStatusMessage m)
        {
            Limit(m.Nodes.Count, MaxMeshNodes, "node records");
            var w = new Writer(P2PMessageKind.MeshStatus);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            w.U8((byte)m.Nodes.Count);
            foreach (var n in m.Nodes)
            {
                Limit(n.Paths.Count, MaxMeshPaths, "paths");
                w.U16(n.Node);
                w.U32(n.Seq);
                w.U8(n.State);
                w.I8(n.WinningTeam);
                w.U8((byte)n.Paths.Count);
                foreach (var p in n.Paths)
                {
                    w.U16(p.Peer);
                    w.U8(p.PathState);
                    w.U16(p.RttMs);
                }
                int frozen = System.Numerics.BitOperations.PopCount(n.FrozenMask);
                if (n.FrozenFrontiers.Count != frozen)
                    throw new ArgumentException($"{n.FrozenFrontiers.Count} frozen frontiers for a mask of {frozen} slots");
                w.U8(n.FrozenMask);
                foreach (var f in n.FrozenFrontiers) w.U32(f);
                w.U16(n.LagFrames);
                w.U32(n.LeftFrame);
                w.U8(n.BeaconTerm);
                w.U32(n.BeaconGeneration);
            }
            return w.ToArray();
        }

        public static byte[] Encode(MeshBeaconMessage m)
        {
            Limit(m.Final.Count, MaxMeshFinals, "final entries");
            var w = new Writer(P2PMessageKind.MeshBeacon);
            w.U64(m.MatchHash);
            w.U16(m.Coordinator);
            w.U32(m.Generation);
            w.U8(m.Mode);
            w.U8((byte)(m.Started ? 1 : 0));
            w.I64(m.EpochMicros);
            w.U16(m.ToldPing);
            w.U8(m.FreezeMask);
            w.U8(m.Term);
            w.U8((byte)m.Final.Count);
            foreach (var f in m.Final)
            {
                w.U8(f.Slot);
                w.U32(f.LastFrame);
            }
            return w.ToArray();
        }

        public static byte[] Encode(MeshInputsMessage m)
        {
            Limit(m.Acks.Length, MaxMeshSlots, "slots");
            Limit(m.Runs.Count, MaxMeshRuns, "runs");
            var w = new Writer(P2PMessageKind.MeshInputs);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            w.U8((byte)m.Acks.Length);
            foreach (var ack in m.Acks) w.U32(ack);
            w.U8(m.FrozenMask);
            w.U8((byte)m.Runs.Count);
            foreach (var run in m.Runs)
            {
                if (run.Values.Length is < 1 or > MaxMeshRunValues)
                    throw new ArgumentException($"a run of {run.Values.Length} values; 1 to {MaxMeshRunValues}");
                w.U8(run.Slot);
                w.U8(run.Flags);
                w.U32(run.Start);
                w.U8((byte)run.Values.Length);
                foreach (var v in run.Values) w.U32(v);
            }
            return w.ToArray();
        }

        public static byte[] Encode(MeshTimeMessage m)
        {
            var w = new Writer(P2PMessageKind.MeshTime);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            w.U8((byte)(m.Reply ? 1 : 0));
            w.I64(m.T1);
            w.I64(m.T2);
            w.I64(m.T3);
            w.U8((byte)(m.OffsetValid ? 1 : 0));
            w.I64(m.OffsetToCoordinator);
            w.U8(m.Term);
            return w.ToArray();
        }

        public static byte[] Encode(MeshLeaveMessage m)
        {
            var w = new Writer(P2PMessageKind.MeshLeave);
            w.U64(m.MatchHash);
            w.U16(m.FromIndex);
            w.U32(m.LastFrame);
            return w.ToArray();
        }

        // ── Decoding: null for anything short or malformed ──

        public static RegisterMessage? DecodeRegister(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.Register) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.String(out var matchId) || !r.String(out var key) || !r.U16(out var index) || !r.U8(out var flags) || !r.EndPoints(out var locals)) return null;
            return new RegisterMessage(matchId, key, index, (flags & 1) != 0, locals);
        }

        public static PeersMessage? DecodePeers(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.Peers) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U8(out var status) || !r.EndPoint(out var mine) || !r.U16(out var host) || !r.EndPoint(out var relay) || !r.U8(out var count)) return null;
            if (count > MaxPeers) return null;
            var peers = new List<PeerInfo>(count);
            for (int i = 0; i < count; i++)
            {
                if (!r.U16(out var index) || !r.U8(out var flags) || !r.EndPoint(out var pub) || !r.EndPoints(out var locals)) return null;
                peers.Add(new PeerInfo(index, (flags & 1) != 0, pub, locals));
            }
            // The registrant's own index, when the rendezvous sent it (an older one does not); anything after it is ignored.
            ushort? yours = null;
            if (!r.AtEnd)
            {
                if (!r.U16(out var assigned)) return null;
                yours = assigned;
            }
            return new PeersMessage(status == 0, mine, host, relay.Port == 0 ? null : relay, peers, yours);
        }

        public static ProbeMessage? DecodeProbe(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) is not (P2PMessageKind.Probe or P2PMessageKind.ProbeAck)) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from) || !r.U16(out var to) || !r.U32(out var seq)) return null;
            return new ProbeMessage(hash, from, to, seq);
        }

        public static FallbackMessage? DecodeFallback(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.Fallback) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from)) return null;
            return new FallbackMessage(hash, from);
        }

        public static KeepAliveMessage? DecodeKeepAlive(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.KeepAlive) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from)) return null;
            return new KeepAliveMessage(hash, from);
        }

        public static ParentMessage? DecodeParent(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.Parent) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var token)) return null;
            return new ParentMessage(token);
        }

        public static NoticeMessage? DecodeNotice(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.Notice) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var token) || !r.U32(out var id) || !r.U8(out var seconds)
                || !r.Utf8(MaxNoticeTitleBytes, out var title) || !r.Utf8(MaxNoticeCaptionBytes, out var caption) || !r.AtEnd) return null;
            return new NoticeMessage(token, id, seconds, title, caption);
        }

        public static ParentQuitMessage? DecodeParentQuit(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.ParentQuit) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var token) || !r.AtEnd) return null;
            return new ParentQuitMessage(token);
        }

        public static ParentQuitAckMessage? DecodeParentQuitAck(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.ParentQuitAck) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var token) || !r.AtEnd) return null;
            return new ParentQuitAckMessage(token);
        }

        public static MeshStatusMessage? DecodeMeshStatus(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.MeshStatus) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from) || !r.U8(out var count) || count > MaxMeshNodes) return null;
            var nodes = new List<MeshNodeStatus>(count);
            for (int i = 0; i < count; i++)
            {
                if (!r.U16(out var node) || !r.U32(out var seq) || !r.U8(out var state) || !r.I8(out var team) || !r.U8(out var pathCount) || pathCount > MaxMeshPaths) return null;
                // A record read out of step (a table of another layout) shows as a node that is neither a slot nor a
                // spectator, an unknown state bit, a state no node sends, or an unknown path state. (Every state bit is in
                // use since GaveUp, so the unknown-bit test refuses nothing now; it stays for a narrower layout.) A node
                // sets the quit or give-up mark only together with GameLeft, and never both: a mark without GameLeft, or
                // both marks, cannot be.
                if ((node >= MaxMeshSlots && node < FirstSpectatorIndex) || (state & ~AllMeshStateBits) != 0) return null;
                const byte Marks = MeshState.PlayerQuit | MeshState.GaveUp;
                if ((state & Marks) == Marks || ((state & Marks) != 0 && (state & MeshState.GameLeft) == 0)) return null;
                var paths = new List<MeshPathReport>(pathCount);
                for (int p = 0; p < pathCount; p++)
                {
                    if (!r.U16(out var peer) || !r.U8(out var pathState) || !r.U16(out var rtt)) return null;
                    if (pathState is not (MeshPathStates.Open or MeshPathStates.Failed)) return null;
                    paths.Add(new MeshPathReport(peer, pathState, rtt));
                }
                if (!r.U8(out var frozenMask)) return null;
                var frontiers = new uint[System.Numerics.BitOperations.PopCount(frozenMask)];
                for (int f = 0; f < frontiers.Length; f++)
                    if (!r.U32(out frontiers[f])) return null;
                if (!r.U16(out var lag) || !r.U32(out var leftFrame) || !r.U8(out var beaconTerm) || !r.U32(out var beaconGeneration)) return null;
                nodes.Add(new MeshNodeStatus(node, seq, state, team, paths, frozenMask, frontiers, lag, leftFrame, beaconTerm, beaconGeneration));
            }
            // Nothing may follow the last record: a record of another layout (an older one without the frozen report, the
            // lag, or the left frame and beacon held, or one whose frontiers disagree with its mask) must not decode to a guess.
            if (!r.AtEnd) return null;
            return new MeshStatusMessage(hash, from, nodes);
        }

        public static MeshBeaconMessage? DecodeMeshBeacon(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.MeshBeacon) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var coordinator) || !r.U32(out var generation) || !r.U8(out var mode) || !r.U8(out var started)
                || !r.I64(out var epoch) || !r.U16(out var toldPing) || !r.U8(out var freezeMask) || !r.U8(out var term)
                || !r.U8(out var count) || count > MaxMeshFinals) return null;
            if (mode > MeshModes.CalledOff || term > MaxMeshTerm) return null;
            var finals = new List<MeshFinal>(count);
            for (int i = 0; i < count; i++)
            {
                if (!r.U8(out var slot) || !r.U32(out var lastFrame)) return null;
                finals.Add(new MeshFinal(slot, lastFrame));
            }
            // Nothing may follow the last final.
            if (!r.AtEnd) return null;
            return new MeshBeaconMessage(hash, coordinator, generation, mode, started != 0, epoch, toldPing, freezeMask, finals, term);
        }

        public static MeshInputsMessage? DecodeMeshInputs(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.MeshInputs) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from) || !r.U8(out var slots) || slots > MaxMeshSlots) return null;
            var acks = new uint[slots];
            for (int i = 0; i < slots; i++)
                if (!r.U32(out acks[i])) return null;
            if (!r.U8(out var frozenMask) || !r.U8(out var runCount) || runCount > MaxMeshRuns) return null;
            var runs = new List<MeshRun>(runCount);
            for (int i = 0; i < runCount; i++)
            {
                if (!r.U8(out var slot) || !r.U8(out var flags) || !r.U32(out var start) || !r.U8(out var count) || count is < 1 or > MaxMeshRunValues) return null;
                var values = new uint[count];
                for (int v = 0; v < count; v++)
                    if (!r.U32(out values[v])) return null;
                runs.Add(new MeshRun(slot, flags, start, values));
            }
            return new MeshInputsMessage(hash, from, acks, frozenMask, runs);
        }

        public static MeshTimeMessage? DecodeMeshTime(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.MeshTime) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from) || !r.U8(out var reply) || !r.I64(out var t1) || !r.I64(out var t2) || !r.I64(out var t3)
                || !r.U8(out var offsetValid) || !r.I64(out var offset) || !r.U8(out var term)) return null;
            if (term > MaxMeshTerm || !r.AtEnd) return null;
            return new MeshTimeMessage(hash, from, reply != 0, t1, t2, t3, offsetValid != 0, offset, term);
        }

        public static MeshLeaveMessage? DecodeMeshLeave(ReadOnlySpan<byte> d)
        {
            if (!IsP2P(d) || KindOf(d) != P2PMessageKind.MeshLeave) return null;
            var r = new Reader(d[HeaderLength..]);
            if (!r.U64(out var hash) || !r.U16(out var from) || !r.U32(out var lastFrame)) return null;
            return new MeshLeaveMessage(hash, from, lastFrame);
        }

        // ── Primitives (little-endian; strings u16-length UTF-8; endpoints IPv4 + u16 port) ──

        private sealed class Writer
        {
            private readonly MemoryStream _s = new();

            public Writer(P2PMessageKind kind)
            {
                _s.Write(Magic);
                _s.WriteByte(Version);
                _s.WriteByte((byte)kind);
            }

            public void U8(byte v) => _s.WriteByte(v);
            public void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); _s.Write(b); }
            public void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); _s.Write(b); }
            public void U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); _s.Write(b); }
            public void I8(sbyte v) => _s.WriteByte(unchecked((byte)v));
            public void I64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); _s.Write(b); }

            public void String(string v)
            {
                var bytes = Encoding.UTF8.GetBytes(v);
                if (bytes.Length > ushort.MaxValue) throw new ArgumentException("string too long");
                U16((ushort)bytes.Length);
                _s.Write(bytes);
            }

            /// <summary>Bytes already UTF-8, written as <see cref="String"/> writes a string.</summary>
            public void Utf8(byte[] bytes)
            {
                if (bytes.Length > ushort.MaxValue) throw new ArgumentException("string too long");
                U16((ushort)bytes.Length);
                _s.Write(bytes);
            }

            public void EndPoint(IPEndPoint ep)
            {
                var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
                if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) throw new ArgumentException($"IPv4 only: {ep}");
                _s.Write(ip.GetAddressBytes());
                U16((ushort)ep.Port);
            }

            public void EndPoints(IReadOnlyList<IPEndPoint> eps)
            {
                if (eps.Count > MaxCandidates) throw new ArgumentException($"{eps.Count} candidates; at most {MaxCandidates}");
                U8((byte)eps.Count);
                foreach (var ep in eps) EndPoint(ep);
            }

            public byte[] ToArray()
            {
                if (_s.Length > MaxDatagram) throw new InvalidOperationException($"{_s.Length} bytes; a datagram holds {MaxDatagram}");
                return _s.ToArray();
            }
        }

        private ref struct Reader(ReadOnlySpan<byte> data)
        {
            private readonly ReadOnlySpan<byte> _d = data;
            private int _o = 0;

            private bool Has(int n) => _d.Length - _o >= n;

            public bool AtEnd => _o >= _d.Length;

            public bool U8(out byte v) { v = 0; if (!Has(1)) return false; v = _d[_o++]; return true; }
            public bool U16(out ushort v) { v = 0; if (!Has(2)) return false; v = BinaryPrimitives.ReadUInt16LittleEndian(_d[_o..]); _o += 2; return true; }
            public bool U32(out uint v) { v = 0; if (!Has(4)) return false; v = BinaryPrimitives.ReadUInt32LittleEndian(_d[_o..]); _o += 4; return true; }
            public bool U64(out ulong v) { v = 0; if (!Has(8)) return false; v = BinaryPrimitives.ReadUInt64LittleEndian(_d[_o..]); _o += 8; return true; }
            public bool I8(out sbyte v) { v = 0; if (!Has(1)) return false; v = unchecked((sbyte)_d[_o++]); return true; }
            public bool I64(out long v) { v = 0; if (!Has(8)) return false; v = BinaryPrimitives.ReadInt64LittleEndian(_d[_o..]); _o += 8; return true; }

            public bool String(out string v)
            {
                v = "";
                if (!U16(out var len) || !Has(len)) return false;
                v = Encoding.UTF8.GetString(_d.Slice(_o, len));
                _o += len;
                return true;
            }

            /// <summary>A string as <see cref="String"/> reads it, refused when longer than <paramref name="maxBytes"/> or not valid UTF-8.</summary>
            public bool Utf8(int maxBytes, out string v)
            {
                v = "";
                if (!U16(out var len) || len > maxBytes || !Has(len)) return false;
                var bytes = _d.Slice(_o, len);
                if (!System.Text.Unicode.Utf8.IsValid(bytes)) return false;
                v = Encoding.UTF8.GetString(bytes);
                _o += len;
                return true;
            }

            public bool EndPoint(out IPEndPoint ep)
            {
                ep = null!;
                if (!Has(6)) return false;
                var ip = new IPAddress(_d.Slice(_o, 4));
                _o += 4;
                if (!U16(out var port)) return false;
                ep = new IPEndPoint(ip, port);
                return true;
            }

            public bool EndPoints(out IReadOnlyList<IPEndPoint> eps)
            {
                eps = [];
                if (!U8(out var count) || count > MaxCandidates) return false;
                var list = new List<IPEndPoint>(count);
                for (int i = 0; i < count; i++)
                {
                    if (!EndPoint(out var ep)) return false;
                    list.Add(ep);
                }
                eps = list;
                return true;
            }
        }
    }
}
