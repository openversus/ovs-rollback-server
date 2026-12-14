using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// Succession (stage 2 spec, "Taking over", "The handshake before a fix", "A match called off"): the order of
/// coordinators, terms in the beacon, taking over from an earlier node that stepped down or has been silent for the
/// limit, what the new coordinator carries forward, and the clock hand-over. Four players 0..3, coordinator 0 (place 0),
/// 20 ms links, VanishMicros 2 s, unless a test says otherwise. Every test with survivors ends in AssertAgreement, nodes
/// that left the match passed as out of it.
/// </summary>
public class MeshSuccessionTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros
    private const long Frame = MeshSimulation.FrameMicros;
    private static readonly ushort[] Four = [0, 1, 2, 3];
    private static readonly ushort[] Three = [1, 2, 3];

    private static MeshSimulation Started(int seed = 1, IReadOnlyList<ushort>? players = null, IReadOnlyList<ushort>? spectators = null,
        Action<MeshSimulation>? before = null)
    {
        var sim = players == null
            ? new MeshSimulation(seed, spectators: spectators)
            : new MeshSimulation(seed, players: players, spectators: spectators, teamSlots: players.Count);
        before?.Invoke(sim);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        return sim;
    }

    private static void RunUntilFrame(MeshSimulation sim, ushort node, uint frame) =>
        sim.RunUntil(() => sim.ByIndex[node].NextFrame > frame, 20 * S, $"node {node} reaching frame {frame}");

    private static bool FixedOn(MeshSimulation sim, IEnumerable<ushort> nodes, int slot) =>
        nodes.All(n => sim.Session(n).Log.IsFixed(slot));

    private static void AssertPlaying(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var n in nodes)
        {
            Assert.False(sim.Session(n).CutOff, $"node {n} is cut off");
            Assert.False(sim.Session(n).CalledOff, $"node {n} called the match off");
            Assert.False(sim.Session(n).OutOfMatch, $"node {n} is out of the match");
        }
    }

    private static void AssertNothingFixed(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var n in nodes)
            foreach (var slot in sim.Players)
                Assert.False(sim.Session(n).Log.IsFixed(slot), $"node {n} fixed slot {slot}");
    }

    /// <summary>Every slot fixed on two of the nodes is fixed at one frame.</summary>
    private static void AssertSameFixes(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var slot in sim.Players)
        {
            var frames = nodes.Where(n => sim.Session(n).Log.IsFixed(slot)).Select(n => sim.Session(n).Log.FixedAt(slot)).Distinct().ToList();
            Assert.True(frames.Count <= 1, $"slot {slot} is fixed at {string.Join(", ", frames)}");
        }
    }

    private static void AssertFollow(MeshSimulation sim, IEnumerable<ushort> nodes, ushort coordinator, byte term)
    {
        foreach (var n in nodes)
        {
            Assert.Equal(term, sim.Session(n).Term);
            Assert.Equal(coordinator, sim.Session(n).ActingCoordinator);
        }
    }

    /// <summary>Every node's frame 0 on one common clock.</summary>
    private static Dictionary<ushort, long> CommonEpochs(MeshSimulation sim, IEnumerable<ushort> nodes) =>
        nodes.ToDictionary(n => n, n => sim.Session(n).EpochLocalMicros - sim.ByIndex[n].ClockOffset);

    private static long Spread(Dictionary<ushort, long> epochs) => epochs.Values.Max() - epochs.Values.Min();

    private static MeshBeaconMessage? BeaconIn(byte[] datagram) =>
        P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon ? P2PProtocol.DecodeMeshBeacon(datagram) : null;

    [Fact]
    public void The_order_is_the_host_then_ascending()
    {
        Assert.Equal(new ushort[] { 2, 0, 1, 3 }, MeshDecision.SuccessionOrder(2, [0, 1, 2, 3]));
        Assert.Equal(new ushort[] { 0, 1, 2, 3 }, MeshDecision.SuccessionOrder(0, [3, 1, 0, 2]));
        Assert.Equal(new ushort[] { 5, 1, 4 }, MeshDecision.SuccessionOrder(5, [4, 5, 1]));
    }

    [Fact]
    public void A_dead_coordinator_is_replaced_and_three_play_on()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator && sim.Session(1).Term == 1, Vanish + 1 * S, "node 1 acting at term 1");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 2 * S, "slot 0 fixed on 1, 2 and 3");
        uint fix = sim.Session(1).Log.FixedAt(0);
        foreach (var n in Three) Assert.Equal(fix, sim.Session(n).Log.FixedAt(0));
        AssertPlaying(sim, Three);

        sim.RunUntil(() => Three.All(n => sim.ByIndex[n].NextFrame > fix + 300), 20 * S, "300 frames past the fix");
        AssertPlaying(sim, Three);
        AssertFollow(sim, Three, 1, 1);
        AssertSameFixes(sim, Three);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_deaf_coordinator_is_replaced_at_once()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.SetInbound(0, false);
        sim.RunUntil(() => sim.Session(0).CutOff, Vanish + 1 * S, "node 0 cut off");
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, 500 * Ms, "node 1 acting");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 1 * S, "slot 0 fixed on 1, 2 and 3");

        foreach (var n in Three)
        {
            Assert.Equal(sim.ByIndex[0].LeftFrame, sim.Session(n).Log.FixedAt(0));
            Assert.Equal(0, sim.Session(n).EverFrozenMask);
        }
        Assert.Equal(0, sim.Session(0).EverFrozenMask);
        AssertNothingFixed(sim, [0]);
        sim.Run(2 * S);
        AssertPlaying(sim, Three);
        AssertFollow(sim, Three, 1, 1);
        sim.AssertAgreement(0);
    }

    [Fact]
    public void A_mute_coordinator_is_replaced_and_learns_it()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.SetOutbound(0, false);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, Vanish + 1 * S, "node 1 acting");
        sim.RunUntil(() => sim.Session(0).OutOfMatch, 3 * S, "node 0 out of the match");
        Assert.False(sim.Session(0).IsActingCoordinator, "node 0 still acts");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 1 * S, "slot 0 fixed on 1, 2 and 3");

        var fixes = Three.ToDictionary(n => n, n => Four.Where(s => sim.Session(n).Log.IsFixed(s)).ToDictionary(s => s, s => sim.Session(n).Log.FixedAt(s)));
        sim.SetOutbound(0, true);
        sim.Run(3 * S);
        foreach (var n in Three)
            Assert.Equal(fixes[n], Four.Where(s => sim.Session(n).Log.IsFixed(s)).ToDictionary(s => s, s => sim.Session(n).Log.FixedAt(s)));
        AssertFollow(sim, Three, 1, 1);
        AssertPlaying(sim, Three);
        AssertSameFixes(sim, Three);
        sim.AssertAgreement(0);
    }

    [Fact]
    public void The_old_coordinator_heard_again_changes_nothing()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.SetNodeLinks(0, false);
        sim.Run(Vanish + 1 * S);
        Assert.True(sim.Session(0).CutOff, "node 0 is not cut off");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 2 * S, "slot 0 fixed on 1, 2 and 3");
        uint fix = sim.Session(1).Log.FixedAt(0);
        var stale = sim.Session(0).Beacon!;
        Assert.Equal(0, stale.Term);

        sim.SetNodeLinks(0, true);
        sim.Run(1 * S);
        // The old coordinator's term again, with a generation far above anything held and content that would show:
        // the match called off and slot 2 fixed.
        var forged = stale with
        {
            Generation = stale.Generation + 1_000,
            Mode = MeshModes.CalledOff,
            Final = [.. stale.Final, new MeshFinal(2, 5)]
        };
        foreach (var n in Three) sim.Inject(n, 0, P2PProtocol.Encode(forged));
        sim.Run(2 * S);

        AssertFollow(sim, Three, 1, 1);
        AssertPlaying(sim, Three);
        foreach (var n in Three)
        {
            Assert.Equal(fix, sim.Session(n).Log.FixedAt(0));
            foreach (ushort slot in new ushort[] { 1, 2, 3 }) Assert.False(sim.Session(n).Log.IsFixed(slot), $"node {n} fixed slot {slot}");
        }
        sim.AssertAgreement(0);
    }

    [Fact]
    public void A_coordinator_that_exits_is_replaced_without_the_minimum()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 200);
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed");
        sim.Exit(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, 1 * S + Vanish + 1 * S, "node 1 acting");
        Assert.Equal(1, sim.Session(1).Term);
        Assert.Equal(0, sim.Session(1).EverFrozenMask);

        uint from = sim.ByIndex[1].NextFrame;
        sim.RunUntil(() => sim.ByIndex[1].NextFrame > from + 200 && sim.ByIndex[2].NextFrame > from + 200, 20 * S, "200 more frames");
        AssertPlaying(sim, [1, 2]);

        sim.Leave(2);
        uint last2 = sim.ByIndex[2].LeftFrame;
        sim.RunUntil(() => sim.Session(1).Log.IsFixed(2), 1 * S, "slot 2 fixed on node 1");
        Assert.Equal(last2, sim.Session(1).Log.FixedAt(2));
        sim.RunUntil(() => sim.Session(2).Log.IsFixed(2), 1 * S, "slot 2 fixed on node 2");
        Assert.Equal(last2, sim.Session(2).Log.FixedAt(2));
        AssertPlaying(sim, [1, 2]);
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_lost_coordinator_after_a_clean_leave_is_replaced_and_two_play_on()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 200);
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed");
        sim.Run(500 * Ms);
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, Vanish + 1 * S, "node 1 acting");
        sim.RunUntil(() => FixedOn(sim, [1, 2], 0), 2 * S, "slot 0 fixed on 1 and 2");
        uint fix = sim.Session(1).Log.FixedAt(0);
        Assert.Equal(fix, sim.Session(2).Log.FixedAt(0));
        foreach (ushort n in new ushort[] { 1, 2 }) Assert.NotEqual(0, sim.Session(n).EverFrozenMask & 1);

        sim.RunUntil(() => sim.ByIndex[1].NextFrame > fix + 200 && sim.ByIndex[2].NextFrame > fix + 200, 20 * S, "200 frames past the fix");
        AssertPlaying(sim, [1, 2]);
        AssertSameFixes(sim, [1, 2]);
        sim.AssertAgreement(3);
    }

    [Fact]
    public void A_two_and_two_split_is_called_off_on_both_sides()
    {
        var sim = Started();
        foreach (ushort a in new ushort[] { 0, 2 })
            foreach (ushort b in new ushort[] { 1, 3 })
                sim.SetPair(a, b, false);
        sim.RunUntil(() => Four.All(n => sim.Session(n).CalledOff), Vanish + 1 * S, "all four called off");
        Assert.True(sim.Session(1).IsActingCoordinator, "node 1 did not take over");
        AssertFollow(sim, [1, 3], 1, 1);
        AssertFollow(sim, [0, 2], 0, 0);
        AssertNothingFixed(sim, Four);
        sim.AssertAgreement();
    }

    [Fact]
    public void The_coordinator_and_the_next_both_dead_is_called_off_after_one_wait()
    {
        var sim = Started();
        sim.Kill(0);
        sim.Kill(1);
        sim.RunUntil(() => sim.Session(2).CalledOff && sim.Session(3).CalledOff, Vanish + 1 * S, "nodes 2 and 3 called off");
        Assert.True(sim.Session(2).IsActingCoordinator, "node 2 did not take over");
        AssertFollow(sim, [2, 3], 2, 2);
        AssertNothingFixed(sim, [2, 3]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_successor_first_gets_the_newest_beacon_its_group_holds()
    {
        var sim = Started();
        bool hold = true;
        uint generation = uint.MaxValue;
        sim.Tamper = (_, to, datagram) => hold && to == 1 && BeaconIn(datagram) is { } b && b.Generation >= generation ? null : datagram;
        sim.Session(0).RebaseEpoch(5 * Frame, sim.Local(sim.ByIndex[0]));
        generation = sim.Session(0).Beacon!.Generation;
        sim.Run(1 * S);
        Assert.True(sim.Session(1).Beacon!.Generation < generation, "node 1 got the re-base");
        foreach (ushort n in new ushort[] { 2, 3 }) Assert.Equal(generation, sim.Session(n).Beacon!.Generation);

        sim.Kill(0);
        sim.Run(Vanish + 500 * Ms, () => Assert.False(sim.Session(1).IsActingCoordinator, "node 1 acted without the newest beacon"));
        foreach (ushort n in new ushort[] { 2, 3 }) Assert.False(sim.Session(n).IsActingCoordinator, $"node {n} acted");
        hold = false;
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, 1 * S, "node 1 acting");
        Assert.True(sim.Session(1).Beacon!.Generation > generation);

        sim.Run(3 * S);
        long spread = Spread(CommonEpochs(sim, Three));
        Assert.True(spread <= Frame, $"the survivors' frame clocks are {spread} us apart");
        AssertPlaying(sim, Three);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_fix_the_successor_missed_is_the_one_it_keeps()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 200);
        bool hold = true;
        sim.Tamper = (_, to, datagram) => hold && to == 1 && BeaconIn(datagram) is { } b && b.Final.Any(f => f.Slot == 3) ? null : datagram;
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, [0, 2], 3), 1 * S, "slot 3 fixed on 0 and 2");
        Assert.False(sim.Session(1).Log.IsFixed(3), "node 1 got the fix");

        sim.Exit(0);
        sim.Run(1 * S + Vanish + 500 * Ms, () => Assert.False(sim.Session(1).IsActingCoordinator, "node 1 acted without the fix"));
        hold = false;
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, 1 * S, "node 1 acting");
        Assert.True(sim.Session(1).Log.IsFixed(3), "node 1 acted without slot 3's fix");
        Assert.Equal(sim.Session(2).Log.FixedAt(3), sim.Session(1).Log.FixedAt(3));

        sim.Run(2 * S);
        AssertPlaying(sim, [1, 2]);
        AssertSameFixes(sim, Three);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_freeze_in_progress_is_carried_into_the_next_term()
    {
        var sim = Started();
        var fromOne = new List<MeshBeaconMessage>();
        sim.Tamper = (from, _, datagram) =>
        {
            if (from == 1 && BeaconIn(datagram) is { Term: 1 } b) fromOne.Add(b);
            return datagram;
        };
        sim.Kill(3);
        sim.RunUntil(() => sim.Session(1).Log.IsFrozen(3), Vanish + 1 * S, "slot 3 frozen on node 1");
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, Vanish + 1 * S, "node 1 acting");
        sim.RunUntil(() => sim.Session(1).CalledOff && sim.Session(2).CalledOff, 1 * S, "nodes 1 and 2 called off");

        Assert.NotEmpty(fromOne);
        Assert.NotEqual(0, fromOne[0].FreezeMask & (1 << 3));
        AssertNothingFixed(sim, [1, 2]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_node_whose_own_slot_is_frozen_does_not_take_over()
    {
        var sim = Started();
        sim.SetOutbound(1, false);
        sim.RunUntil(() => sim.Session(1).Log.IsFrozen(1), Vanish + 1 * S, "slot 1 frozen on node 1");
        sim.Kill(0);
        sim.Run(Vanish + 1 * S, () => Assert.False(sim.Session(1).IsActingCoordinator, "node 1 acted"));
        Assert.True(sim.Session(2).IsActingCoordinator, "node 2 did not take over");
        Assert.Equal(2, sim.Session(2).Term);
        Assert.True(sim.Session(2).CalledOff && sim.Session(3).CalledOff, "nodes 2 and 3 are not called off");
        AssertNothingFixed(sim, [2, 3]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_takeover_does_not_step_the_clock()
    {
        var sim = Started();
        var stepped = Three.ToDictionary(n => n, n => sim.Session(n).EpochSteppedMicros);
        sim.Kill(0);
        sim.Run(Vanish + 3 * S, () =>
        {
            foreach (var n in Three)
                Assert.True(stepped[n] == sim.Session(n).EpochSteppedMicros, $"node {n}'s frame 0 stepped");
            long spread = Spread(CommonEpochs(sim, Three));
            Assert.True(spread <= Frame, $"the survivors' frame clocks are {spread} us apart");
        });
        Assert.True(sim.Session(1).IsActingCoordinator, "node 1 did not take over");
        AssertPlaying(sim, Three);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_relayed_offset_for_another_term_is_not_used()
    {
        var sim = Started(before: s => s.SetPair(0, 3, false));
        var three = sim.ByIndex[3];
        Assert.True(sim.Session(3).TryCoordinatorOffset(out var before), "node 3 has no offset to the coordinator");

        var other = new MeshTimeMessage(MeshSimulation.MatchHash, 1, false, sim.Local(three), 0, 0, true, before + 1_000_000_000, Term: 3);
        sim.Inject(3, 1, P2PProtocol.Encode(other));
        Assert.True(sim.Session(3).TryCoordinatorOffset(out var after));
        Assert.True(Math.Abs(after - before) < 1_000, $"node 3's offset moved from {before} to {after}");

        // The same offset for the term followed is used: the test can tell.
        sim.Inject(3, 1, P2PProtocol.Encode(other with { Term = 0 }));
        Assert.True(sim.Session(3).TryCoordinatorOffset(out var used));
        Assert.True(Math.Abs(used - before) > 100_000_000, "a relayed offset for the term followed was not used");
    }

    [Fact]
    public void The_new_coordinator_moves_the_clock_and_tells_the_ping()
    {
        var sim = Started();
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, Vanish + 1 * S, "node 1 acting");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 2 * S, "slot 0 fixed on 1, 2 and 3");
        sim.Run(2 * S);
        var before = CommonEpochs(sim, Three);

        foreach (var (n, lag) in new (ushort, int)[] { (1, 40), (2, 55), (3, 60) }) sim.SetLag(n, lag);
        sim.Run(600 * Ms);
        var after = CommonEpochs(sim, Three);
        foreach (var n in Three)
        {
            long moved = after[n] - before[n];
            Assert.True(Math.Abs(moved - 39 * Frame) <= 2_000, $"node {n}'s frame 0 moved {moved} us, expected {39 * Frame}");
        }
        Assert.True(sim.Session(1).ToldPing >= 0, "no told ping");
        foreach (var n in Three) Assert.Equal(sim.Session(1).ToldPing, sim.Session(n).ToldPing);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_report_that_holds_another_term_does_not_count()
    {
        ushort[] five = [0, 1, 2, 3, 4];
        var sim = Started(players: five);
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, Vanish + 1 * S, "node 1 acting");
        sim.RunUntil(() => FixedOn(sim, [1, 2, 3, 4], 0), 2 * S, "slot 0 fixed");
        sim.Run(500 * Ms);

        // Every record but node 1's own says it holds term 0.
        bool tamper = true;
        sim.Tamper = (_, _, datagram) =>
        {
            if (!tamper || P2PProtocol.KindOf(datagram) != P2PMessageKind.MeshStatus) return datagram;
            var m = P2PProtocol.DecodeMeshStatus(datagram)!;
            return P2PProtocol.Encode(m with { Nodes = m.Nodes.Select(r => r.Node == 1 ? r : r with { BeaconTerm = 0 }).ToList() });
        };
        sim.Kill(4);
        sim.RunUntil(() => (sim.Session(1).FreezeMask & (1 << 4)) != 0, Vanish + 1 * S, "slot 4 frozen on node 1");
        sim.Run(1 * S);
        Assert.False(sim.Session(1).Log.IsFixed(4), "reports holding term 0 completed node 1's round");

        tamper = false;
        sim.RunUntil(() => FixedOn(sim, [1, 2, 3], 4), 1 * S, "slot 4 fixed on 1, 2 and 3");
        AssertPlaying(sim, [1, 2, 3]);
        AssertSameFixes(sim, [1, 2, 3]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_record_that_holds_a_higher_term_ends_a_coordinator()
    {
        var sim = Started();
        Assert.True(sim.Session(0).IsActingCoordinator);
        var held = sim.Session(0).RecordOf(2)!;
        var record = held with { Seq = held.Seq + 1_000, BeaconTerm = 1, BeaconGeneration = 1 };
        sim.Inject(0, 1, P2PProtocol.Encode(new MeshStatusMessage(MeshSimulation.MatchHash, 1, [record])));
        Assert.False(sim.Session(0).IsActingCoordinator, "node 0 still acts");
        sim.Run(1 * S);
        Assert.False(sim.Session(0).IsActingCoordinator, "node 0 acts again");
        sim.AssertAgreement();
    }

    [Fact]
    public void Loss_and_jitter_never_cause_a_takeover()
    {
        var sim = Started();
        sim.ForEachLink(link =>
        {
            link.Loss = 0.03;
            link.MinDelay = 20 * Ms;
            link.MaxDelay = 110 * Ms;
        });
        sim.Run(60 * S, () =>
        {
            foreach (var n in Four)
            {
                var s = sim.Session(n);
                Assert.True(s.Term == 0 && !s.CutOff && !s.CalledOff, $"node {n}: term {s.Term}, cut off {s.CutOff}, called off {s.CalledOff}");
            }
        });
        Assert.True(sim.Session(0).IsActingCoordinator);
        AssertPlaying(sim, Four);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_deaf_node_whose_game_left_never_takes_over()
    {
        var sim = Started();
        sim.Leave(1);
        sim.Run(1 * S);
        sim.SetInbound(1, false);
        sim.Run(Vanish + 1 * S, () => Assert.False(sim.Session(1).IsActingCoordinator, "node 1 acted"));
        Assert.True(sim.Session(1).CutOff, "node 1 is not cut off");
        AssertFollow(sim, [0, 2, 3], 0, 0);
        Assert.True(sim.Session(0).IsActingCoordinator);
        AssertPlaying(sim, [0, 2, 3]);
        sim.AssertAgreement(1);
    }

    [Fact]
    public void A_spectator_follows_the_new_coordinator()
    {
        const ushort spectator = P2PProtocol.FirstSpectatorIndex;
        var sim = Started(spectators: [spectator]);
        // From the kill on the spectator's status never arrives anywhere: a round that counted it would never complete.
        sim.Tamper = (from, _, datagram) => from == spectator && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshStatus ? null : datagram;
        sim.Kill(0);
        sim.Run(Vanish + 2 * S, () => Assert.False(sim.Session(spectator).IsActingCoordinator, "the spectator acted"));
        sim.RunUntil(() => FixedOn(sim, [1, 2, 3, spectator], 0), 2 * S, "slot 0 fixed on 1, 2, 3 and the spectator");
        AssertFollow(sim, [1, 2, 3, spectator], 1, 1);
        uint fix = sim.Session(1).Log.FixedAt(0);
        Assert.Equal(fix, sim.Session(spectator).Log.FixedAt(0));
        sim.Run(1 * S);
        Assert.True(sim.ByIndex[spectator].LastHeld[0] > fix, "the spectator was not fed past slot 0's fix");
        Assert.False(sim.Session(spectator).OutOfMatch, "the spectator is out of the match");
        AssertPlaying(sim, Three);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_successor_that_dies_is_replaced_by_the_next_while_the_first_plays_on()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.SetOutbound(0, false);
        // Node 1's freeze of slot 0 never arrives anywhere: nodes 2 and 3 never freeze or fix node 0, which plays on.
        sim.Tamper = (from, _, datagram) => from == 1 && BeaconIn(datagram) is { } b && b.FreezeMask != 0 ? null : datagram;
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator && sim.Session(1).Term == 1, Vanish + 1 * S, "node 1 acting at term 1");
        sim.RunUntil(() => new ushort[] { 0, 2, 3 }.All(n => sim.Session(n).Term == 1), 2 * S, "nodes 0, 2 and 3 holding term 1");

        sim.Kill(1);
        sim.SetOutbound(0, true);
        sim.RunUntil(() => sim.Session(2).IsActingCoordinator && sim.Session(2).Term == 2, Vanish + 1 * S, "node 2 acting at term 2");
        ushort[] rest = [0, 2, 3];
        sim.RunUntil(() => FixedOn(sim, rest, 1), 2 * S, "slot 1 fixed on 0, 2 and 3");
        uint fix = sim.Session(2).Log.FixedAt(1);
        sim.RunUntil(() => rest.All(n => sim.ByIndex[n].NextFrame > fix + 200), 20 * S, "200 frames past the fix");
        Assert.False(sim.Session(0).IsActingCoordinator, "node 0 acts");
        AssertPlaying(sim, rest);
        AssertFollow(sim, rest, 2, 2);
        AssertSameFixes(sim, rest);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_leave_is_settled_by_the_acting_coordinator()
    {
        var sim = Started();
        RunUntilFrame(sim, 0, 300);
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator && sim.Session(1).Term == 1, Vanish + 1 * S, "node 1 acting at term 1");
        sim.RunUntil(() => FixedOn(sim, Three, 0), 2 * S, "slot 0 fixed on 1, 2 and 3");

        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, [1, 2], 3), 2 * S, "slot 3 fixed on 1 and 2");
        foreach (ushort n in new ushort[] { 1, 2 }) Assert.Equal(sim.ByIndex[3].LeftFrame, sim.Session(n).Log.FixedAt(3));
        sim.Run(1 * S);
        AssertPlaying(sim, [1, 2]);
        AssertSameFixes(sim, Three);
        sim.AssertAgreement();
    }
}
