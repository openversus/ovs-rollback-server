// MeshSimulation.cs
using OVS.Rollback.Core;
using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// A network of mesh sessions with no socket and no clock: per directed link a delay, a loss probability and an up/down
/// switch, a seeded Random (so a seed always replays the same run), and a fake game per player node that, once its
/// session has started, produces one input word per 16,667 us from frame 1. Time steps in 1,000 us. Every node has its
/// own clock (a fixed offset from the simulation's), as real nodes do.
/// </summary>
internal sealed class MeshSimulation
{
    public const long StepMicros = 1_000;
    public const long FrameMicros = 16_667;
    public const long PunchTimeoutMicros = 1_000_000;
    public const ulong MatchHash = 0x5EED_0F_ACE_0F_BEEFUL;
    /// <summary>A fake game that would produce more frames than this in one step has a wrong epoch: fail, never spin.</summary>
    public const long MaxFramesPerStep = 120;

    /// <summary>The word the fake game of a slot produces for a frame (what the tests expect every node to hold).</summary>
    public static uint InputPatternWord(int slot, uint frame) => unchecked((uint)(slot * 1000003L + frame * 7919L));

    /// <summary>The told ping the tests' options use: depends on all three figures, so a wrong sum or count shows.</summary>
    public static short TestToldPing(int slowest, int sum, int count) => (short)((slowest + sum / count) / 2);

    private static readonly long[] PlayerClockOffsets = [0, 7_000_000, 13_000_000, 1_000_003_000_000];

    public sealed class Link
    {
        public long MinDelay = 20_000, MaxDelay = 20_000;
        public double Loss;
        public bool Up = true;
    }

    private sealed class InFlight
    {
        public long At, Seq;
        public ushort From, To;
        public byte[] Data = [];
        public bool Delivered;
        /// <summary>Lost on the wire (its sender or receiver was killed while it was in flight).</summary>
        public bool Dropped;
    }

    public sealed class SimNode
    {
        public ushort Index;
        public bool IsPlayer;
        public long ClockOffset;
        /// <summary>Null for an older node: it speaks no mesh, sends nothing and takes nothing.</summary>
        public MeshSession? Session;
        public bool Ready = true;

        // The fake game.
        public uint NextFrame = 1;
        public uint LastRealWord, LastRealFrame;
        public long HitchUntil = long.MinValue;
        public uint StopAfterFrame = uint.MaxValue;

        /// <summary>Its session is no longer stepped (Exit, Kill): nothing it holds changes from then on.</summary>
        public bool Stopped;
        /// <summary>Killed: the machine is gone with its game, so what it held is not part of the agreement.</summary>
        public bool Killed;
        /// <summary>Exit: the session stops being stepped at this simulation time.</summary>
        public long StopAt = long.MaxValue;
        /// <summary>The frame its game left at (the session's own frontier then); 0 until it leaves.</summary>
        public uint LeftFrame;
        public bool Left;
        /// <summary>
        /// Its session reported CutOff, CalledOff or OutOfMatch: as the node does, its game is sent the Kick (it produces
        /// nothing more and is told nothing more) and the session is told LocalLeft. What it held before stays compared.
        /// </summary>
        public bool LeftMatch;

        /// <summary>Every (slot, frame) word this node told its game: its own words and every accepted one.</summary>
        public readonly Dictionary<(int Slot, uint Frame), uint> Held = [];
        public readonly Dictionary<int, uint> LastHeld = [];

        /// <summary>
        /// The lag the node reports (its game behind the frame clock; the simulated game has no rift and keeps no lag of
        /// its own). Following the clock, each step of the epoch since it was set takes its frames off, as a real game's
        /// lag drops when the clock moves back to it; not following, it stays as set (a stale report).
        /// </summary>
        public int Lag;
        public bool LagFollowsClock = true;
        public long LagStepBase;

        public int ReportedLag =>
            !LagFollowsClock || Session == null ? Lag
            : (int)Math.Max(0, Lag - (Session.EpochSteppedMicros - LagStepBase) / FrameMicros);
    }

    private readonly Random _rng;
    private readonly PriorityQueue<InFlight, (long, long)> _inFlight = new();
    private readonly Dictionary<(ushort, ushort), Link> _links = [];
    private readonly Dictionary<(ushort, ushort), InFlight> _lastOnLink = [];
    private readonly Dictionary<(ushort, ushort), byte> _paths = [];
    private readonly List<string> _violations = [];
    private long _seq;

    public int Seed { get; }
    public long Now { get; private set; }
    public IReadOnlyList<ushort> Players { get; }
    public IReadOnlyList<ushort> Spectators { get; }
    public int TeamSlots { get; }
    public ushort Coordinator { get; }
    public List<SimNode> Nodes { get; } = [];
    public Dictionary<ushort, SimNode> ByIndex { get; } = [];

    /// <summary>Every datagram is delivered twice (the copy with its own delay).</summary>
    public bool Duplicate { get; set; }
    /// <summary>Chance that a datagram swaps its payload with the one before it on the same link (still in flight).</summary>
    public double SwapProbability { get; set; }

    public MeshSimulation(int seed, IReadOnlyList<ushort>? players = null, IReadOnlyList<ushort>? spectators = null,
        int teamSlots = 4, ushort coordinator = 0, IEnumerable<ushort>? older = null,
        Func<MeshOptions, MeshOptions>? configure = null, Func<ushort, bool>? ready = null)
    {
        Seed = seed;
        _rng = new Random(seed);
        Players = players ?? [0, 1, 2, 3];
        Spectators = spectators ?? [];
        TeamSlots = teamSlots;
        Coordinator = coordinator;
        var olderSet = new HashSet<ushort>(older ?? []);

        var all = Players.Concat(Spectators).ToList();
        for (int i = 0; i < all.Count; i++)
        {
            ushort index = all[i];
            var node = new SimNode
            {
                Index = index,
                IsPlayer = i < Players.Count,
                ClockOffset = i < PlayerClockOffsets.Length ? PlayerClockOffsets[i] : 21_000_000L * i,
                Ready = ready?.Invoke(index) ?? true
            };
            Nodes.Add(node);
            ByIndex[index] = node;
        }
        foreach (var a in all)
            foreach (var b in all)
                if (a != b) _links[(a, b)] = new Link();

        foreach (var node in Nodes)
        {
            if (olderSet.Contains(node.Index)) continue;
            var options = new MeshOptions(node.Index, coordinator, Players, Spectators, teamSlots, MatchHash,
                CarryUnpunched: true, NegotiationMicros: 1_000_000, PunchDeadlineMicros: 2_000_000, VanishMicros: 2_000_000,
                ParityMedian: true, ParityWindowMicros: 1_000_000, PingAlpha: 0.1f,
                ToldPing: TestToldPing, Predict: (word, since) => InputPredictor.Predict(word, since), FrameMicros: FrameMicros);
            if (configure != null) options = configure(options);
            node.Session = new MeshSession(options, Local(node));
            node.Session.LocalGame(true, node.Ready, -1);
        }
    }

    public long Local(SimNode node) => Now + node.ClockOffset;
    public MeshSession Session(ushort index) => ByIndex[index].Session!;
    public Link LinkOf(ushort from, ushort to) => _links[(from, to)];

    /// <summary>
    /// Rewrites (or drops, by returning null) a datagram as it is handed to the network: (from, to, datagram). Lets a
    /// test lose one slot's frames on some routes while acks and reports still travel.
    /// </summary>
    public Func<ushort, ushort, byte[], byte[]?>? Tamper { get; set; }

    /// <summary>
    /// The node's game leaves: it produces nothing more and its session is told (LocalLeft); the session is still stepped.
    /// <paramref name="playerQuit"/>: the player's own quit, as the node marks it (LocalLeft with the mark, then
    /// SendStatusNow). <paramref name="gaveUp"/>: the node's give-up after a long hold, as the node marks it (LocalLeft
    /// with the give-up mark).
    /// </summary>
    public void Leave(ushort index, bool playerQuit = false, bool gaveUp = false)
    {
        var node = ByIndex[index];
        Assert.True(node.IsPlayer && node.Session != null && !node.Stopped, $"seed {Seed}: node {index} cannot leave");
        node.StopAfterFrame = node.NextFrame - 1;
        node.Session!.LocalLeft(Local(node), playerQuit, gaveUp);
        if (playerQuit) node.Session.SendStatusNow(Local(node));
        node.Left = true;
        node.LeftFrame = node.Session.Log.Frontier(index);
        Drain(node);
    }

    /// <summary>A leave, then the session stops being stepped one second later (the node exits).</summary>
    public void Exit(ushort index, bool playerQuit = false, bool gaveUp = false)
    {
        Leave(index, playerQuit, gaveUp);
        ByIndex[index].StopAt = Now + 1_000_000;
    }

    /// <summary>
    /// The node dies at once: every link touching it goes down, what is in flight to or from it is lost, and its
    /// session is no longer stepped. The survivors' sessions are not told (a real node learns a path is lost only
    /// after 30 s): the coordinator must notice from silence alone.
    /// </summary>
    public void Kill(ushort index)
    {
        var node = ByIndex[index];
        SetNodeLinks(index, false);
        foreach (var (item, _) in _inFlight.UnorderedItems)
            if (item.From == index || item.To == index) item.Dropped = true;
        node.Stopped = true;
        node.Killed = true;
    }

    /// <summary>Links from the node down (it still receives), or back up.</summary>
    public void SetOutbound(ushort index, bool up)
    {
        foreach (var ((a, _), link) in _links)
            if (a == index) link.Up = up;
    }

    /// <summary>Links to the node down (it still sends), or back up.</summary>
    public void SetInbound(ushort index, bool up)
    {
        foreach (var ((_, b), link) in _links)
            if (b == index) link.Up = up;
    }
    public IEnumerable<MeshSession> Sessions => Nodes.Where(n => n.Session != null).Select(n => n.Session!);

    /// <summary>Both directions of a pair.</summary>
    public void SetPair(ushort a, ushort b, bool up)
    {
        _links[(a, b)].Up = up;
        _links[(b, a)].Up = up;
    }

    /// <summary>One-way delay on both directions of a pair.</summary>
    public void SetPairDelay(ushort a, ushort b, long micros)
    {
        foreach (var link in new[] { _links[(a, b)], _links[(b, a)] })
            link.MinDelay = link.MaxDelay = micros;
    }

    public void ForEachLink(Action<Link> change)
    {
        foreach (var link in _links.Values) change(link);
    }

    /// <summary>Every link touching the node, both ways.</summary>
    public void SetNodeLinks(ushort index, bool up)
    {
        foreach (var ((a, b), link) in _links)
            if (a == index || b == index) link.Up = up;
    }

    public void SetReady(ushort index, bool ready)
    {
        var node = ByIndex[index];
        node.Ready = ready;
        node.Session?.LocalGame(true, ready, -1);
    }

    /// <summary>The node's game reports the end of the match with this winning team (its session is told, as the node does).</summary>
    public void ReportEnd(ushort index, int winningTeam) => ByIndex[index].Session!.LocalGame(true, true, winningTeam);

    /// <summary>Sets the lag the node reports from now on (see SimNode.Lag).</summary>
    public void SetLag(ushort index, int frames, bool followsClock = true)
    {
        var node = ByIndex[index];
        node.Lag = frames;
        node.LagFollowsClock = followsClock;
        node.LagStepBase = node.Session?.EpochSteppedMicros ?? 0;
    }

    /// <summary>The game stalls for a while; its engine predicts its own slot meanwhile and hands that to the session.</summary>
    public void Hitch(ushort index, long micros) => ByIndex[index].HitchUntil = Now + micros;

    /// <summary>The game produces nothing after this frame.</summary>
    public void StopAfter(ushort index, uint frame) => ByIndex[index].StopAfterFrame = frame;

    /// <summary>Hands a datagram straight to a session (as if it came on fromPeer's path) and routes what it sends.</summary>
    public void Inject(ushort to, ushort fromPeer, byte[] datagram)
    {
        var node = ByIndex[to];
        node.Session!.OnDatagram(fromPeer, datagram, Local(node));
        Drain(node);
        Collect(node);
    }

    public void Run(long micros, Action? eachStep = null)
    {
        long end = Now + micros;
        while (Now < end)
        {
            Step();
            eachStep?.Invoke();
        }
    }

    /// <summary>Runs until the condition holds (checked after every step); fails with the seed after maxMicros.</summary>
    public void RunUntil(Func<bool> condition, long maxMicros, string what)
    {
        long end = Now + maxMicros;
        while (!condition())
        {
            Assert.True(Now < end, $"seed {Seed}: {what} did not happen within {maxMicros / 1000} ms");
            Step();
        }
    }

    public bool AllStarted => Sessions.All(s => s.Started);

    private void Step()
    {
        Now += StepMicros;
        foreach (var node in Nodes)
            if (Now >= node.StopAt) node.Stopped = true;
        UpdatePaths();
        Deliver();
        foreach (var node in Nodes)
        {
            if (node.Session == null || node.Stopped) continue;
            ProduceGame(node);
            node.Session.LocalLag(node.ReportedLag);
            node.Session.Tick(Local(node));
            Drain(node);
            LeaveMatchIfOver(node);
        }
        foreach (var node in Nodes) Collect(node);
    }

    /// <summary>
    /// A path opens when both directions of its links are up, and stays open through later outages (a real path
    /// survives a short pause); one that has not opened by the punch timeout is reported failed until it opens.
    /// </summary>
    private void UpdatePaths()
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            for (int j = i + 1; j < Nodes.Count; j++)
            {
                var a = Nodes[i];
                var b = Nodes[j];
                var key = (a.Index, b.Index);
                _paths.TryGetValue(key, out var state);
                byte next = state;
                if (state != MeshPathStates.Open && _links[(a.Index, b.Index)].Up && _links[(b.Index, a.Index)].Up)
                    next = MeshPathStates.Open;
                else if (state == 0 && Now >= PunchTimeoutMicros)
                    next = MeshPathStates.Failed;
                if (next == state) continue;
                _paths[key] = next;
                if (!a.Stopped) a.Session?.PathChanged(b.Index, next, Local(a));
                if (!b.Stopped) b.Session?.PathChanged(a.Index, next, Local(b));
            }
        }
    }

    private void Deliver()
    {
        while (_inFlight.TryPeek(out var item, out _) && item.At <= Now)
        {
            _inFlight.Dequeue();
            item.Delivered = true;
            if (item.Dropped || !ByIndex.TryGetValue(item.To, out var node) || node.Session == null || node.Stopped) continue;
            node.Session.OnDatagram(item.From, item.Data, Local(node));
            Drain(node);
        }
    }

    private void LeaveMatchIfOver(SimNode node)
    {
        var session = node.Session!;
        if (node.LeftMatch || !(session.CutOff || session.CalledOff || session.OutOfMatch)) return;
        node.LeftMatch = true;
        node.StopAfterFrame = node.NextFrame - 1;
        if (!node.IsPlayer || node.Left) return;
        session.LocalLeft(Local(node));
        node.Left = true;
        node.LeftFrame = session.Log.Frontier(node.Index);
        Drain(node);
    }

    private void Drain(SimNode node)
    {
        while (node.Session!.TryDequeueOutgoing(out var to, out var datagram))
        {
            Assert.True(datagram.Length <= P2PProtocol.MaxDatagram, $"seed {Seed}: node {node.Index} sent {datagram.Length} bytes");
            Send(node.Index, to, datagram);
        }
    }

    /// <summary>Datagrams each node handed to the network, by kind (before loss).</summary>
    public Dictionary<(ushort From, P2PMessageKind Kind), int> SentCount { get; } = [];

    private void Send(ushort from, ushort to, byte[] datagram)
    {
        var key = (from, P2PProtocol.KindOf(datagram));
        SentCount[key] = SentCount.GetValueOrDefault(key) + 1;
        if (!_links.TryGetValue((from, to), out var link)) return;
        if (Tamper != null)
        {
            var tampered = Tamper(from, to, datagram);
            if (tampered == null) return;
            datagram = tampered;
        }
        Enqueue(from, to, datagram, link);
        if (Duplicate) Enqueue(from, to, datagram, link);
    }

    private void Enqueue(ushort from, ushort to, byte[] datagram, Link link)
    {
        if (!link.Up) return;
        if (link.Loss > 0 && _rng.NextDouble() < link.Loss) return;
        long delay = link.MinDelay == link.MaxDelay ? link.MinDelay : link.MinDelay + (long)(_rng.NextDouble() * (link.MaxDelay - link.MinDelay));
        var item = new InFlight { At = Now + delay, Seq = ++_seq, From = from, To = to, Data = datagram };
        if (SwapProbability > 0 && _lastOnLink.TryGetValue((from, to), out var previous) && !previous.Delivered
            && _rng.NextDouble() < SwapProbability)
        {
            (previous.Data, item.Data) = (item.Data, previous.Data);
        }
        _lastOnLink[(from, to)] = item;
        _inFlight.Enqueue(item, (item.At, item.Seq));
    }

    private void ProduceGame(SimNode node)
    {
        var session = node.Session!;
        if (!node.IsPlayer || !session.Started) return;
        long local = Local(node);
        long due = (local - session.EpochLocalMicros) / FrameMicros;   // the highest frame whose time has come
        long owed = Math.Min(due, node.StopAfterFrame) - node.NextFrame + 1;
        Assert.True(owed <= MaxFramesPerStep,
            $"seed {Seed}: node {node.Index}'s game would produce {owed} frames in one step (epoch {session.EpochLocalMicros}, local clock {local}): a wrong epoch");
        while (node.NextFrame <= node.StopAfterFrame && local >= session.EpochLocalMicros + node.NextFrame * FrameMicros)
        {
            uint frame = node.NextFrame++;
            uint word;
            if (Now < node.HitchUntil)
            {
                word = InputPredictor.Predict(node.LastRealWord, frame - node.LastRealFrame);
            }
            else
            {
                word = InputPatternWord(node.Index, frame);
                node.LastRealWord = word;
                node.LastRealFrame = frame;
            }
            Record(node, node.Index, frame, word);
            session.LocalInputs(frame, [word], local);
            Drain(node);
        }
    }

    private void Collect(SimNode node)
    {
        if (node.Session == null || node.Stopped) return;
        if (node.LeftMatch)
        {
            while (node.Session.TryDequeueAccepted(out _, out _, out _)) { }
            return;
        }
        while (node.Session.TryDequeueAccepted(out var slot, out var start, out var words))
        {
            if (node.IsPlayer && slot == node.Index)
                _violations.Add($"node {node.Index} was handed its own slot");
            for (int i = 0; i < words.Length; i++) Record(node, slot, start + (uint)i, words[i]);
        }
    }

    private void Record(SimNode node, int slot, uint frame, uint word)
    {
        node.LastHeld.TryGetValue(slot, out var last);
        if (frame != last + 1)
            _violations.Add($"node {node.Index} slot {slot}: frame {frame} after {last}");
        node.LastHeld[slot] = frame;
        if (!node.Held.TryAdd((slot, frame), word))
            _violations.Add($"node {node.Index} slot {slot} frame {frame} handed twice");
    }

    /// <summary>
    /// Over every node but the killed ones and those named out of the match (a node whose session left the match is
    /// compared on what it held up to that point, see SimNode.LeftMatch): every (slot, frame) two nodes hold has one word; every session's log saw no conflicting word; every frame was
    /// handed on once and in order; and at least 100 frames of every player slot are held by two nodes or more (a run
    /// that shares nothing proves nothing).
    /// </summary>
    public void AssertAgreement(params ushort[] outOfMatch)
    {
        Assert.True(_violations.Count == 0, $"seed {Seed}: {string.Join("; ", _violations.Take(5))}");
        foreach (var node in Nodes)
            if (node.Session != null)
                Assert.True(node.Session.Conflicts == 0, $"seed {Seed}: node {node.Index} saw {node.Session.Conflicts} conflicting words");

        var seen = new Dictionary<(int, uint), (uint Word, ushort Node, int Count)>();
        foreach (var node in Nodes)
        {
            // A killed node's game is gone with it, and a node the test names is out of the match (its game was told
            // its own frames past the fix): neither is part of the agreement.
            if (node.Killed || outOfMatch.Contains(node.Index)) continue;
            foreach (var (key, word) in node.Held)
            {
                if (seen.TryGetValue(key, out var first))
                {
                    Assert.True(first.Word == word,
                        $"seed {Seed}: slot {key.Item1} frame {key.Item2}: node {first.Node} holds {first.Word:X8}, node {node.Index} holds {word:X8}");
                    seen[key] = (first.Word, first.Node, first.Count + 1);
                }
                else
                {
                    seen[key] = (word, node.Index, 1);
                }
            }
        }
        foreach (var player in Players)
        {
            int shared = seen.Count(e => e.Key.Item1 == player && e.Value.Count >= 2);
            Assert.True(shared >= 100, $"seed {Seed}: only {shared} frames of slot {player} are held by two nodes or more");
        }
    }
}

/// <summary>Watches HoldFrontier values for the longest stretch each one stood still (uint.MaxValue: not yet holding).</summary>
internal sealed class HoldWatch(MeshSimulation sim, IEnumerable<ushort> nodes)
{
    private readonly Dictionary<ushort, (uint Value, long Since, long Longest)> _state =
        nodes.ToDictionary(n => n, _ => (uint.MaxValue, 0L, 0L));

    public void Sample()
    {
        foreach (var index in _state.Keys.ToList())
        {
            var (value, since, longest) = _state[index];
            uint now = sim.Session(index).HoldFrontier;
            if (now == uint.MaxValue) continue;
            if (now != value) _state[index] = (now, sim.Now, longest);
            else _state[index] = (value, since, Math.Max(longest, sim.Now - since));
        }
    }

    public long LongestStill(ushort index) => _state[index].Longest;
    public uint Value(ushort index) => _state[index].Value;

    public void AssertNeverStill(long maxMicros)
    {
        foreach (var (index, (value, _, longest)) in _state)
        {
            Assert.True(value != uint.MaxValue, $"seed {sim.Seed}: node {index} never held on anything");
            Assert.True(longest <= maxMicros, $"seed {sim.Seed}: node {index}'s hold frontier stood still for {longest / 1000} ms at {value}");
        }
    }
}
