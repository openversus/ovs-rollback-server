using OVS.Rollback.Core;
using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The mesh protocol over the simulated network (MeshSimulation): four players 0..3, coordinator 0, 20 ms links unless
/// a test says otherwise. Every failing assertion names its seed; rerun it with that seed alone.
/// </summary>
public class MeshSessionTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation StartedFour(int seed = 1, Func<MeshOptions, MeshOptions>? configure = null)
    {
        var sim = new MeshSimulation(seed, configure: configure);
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        return sim;
    }

    [Fact]
    public void Four_nodes_decide_mesh_start_together_and_agree()
    {
        var sim = new MeshSimulation(1);
        sim.Run(3 * S);

        foreach (var node in sim.Nodes)
        {
            Assert.Equal(MeshMode.Mesh, node.Session!.Mode);
            Assert.True(node.Session.Started, $"node {node.Index} did not start");
        }
        var epochs = sim.Nodes.Select(n => n.Session!.EpochLocalMicros - n.ClockOffset).ToList();
        Assert.True(epochs.Max() - epochs.Min() < 2_000, $"epochs on a common clock: {string.Join(", ", epochs)}");

        sim.AssertAgreement();
        foreach (var node in sim.Nodes)
            foreach (var ((slot, frame), word) in node.Held)
                Assert.Equal(MeshSimulation.InputPatternWord(slot, frame), word);
    }

    [Fact]
    public void Loss_delay_and_reordering_do_not_break_agreement()
    {
        for (int seed = 1; seed <= 20; seed++)
        {
            var sim = new MeshSimulation(seed);
            sim.ForEachLink(link =>
            {
                link.Loss = 0.10;
                link.MinDelay = 5 * Ms;
                link.MaxDelay = 60 * Ms;
            });
            sim.Run(20 * S);
            foreach (var node in sim.Nodes)
                Assert.True(node.Session!.Mode == MeshMode.Mesh && node.Session.Started, $"seed {seed}: node {node.Index} is {node.Session.Mode}, started {node.Session.Started}");
            sim.AssertAgreement();
        }
    }

    [Fact]
    public void A_duplicated_and_reordered_stream_changes_nothing()
    {
        for (int seed = 1; seed <= 10; seed++)
        {
            var sim = new MeshSimulation(seed) { Duplicate = true, SwapProbability = 0.3 };
            sim.Run(6 * S);
            foreach (var node in sim.Nodes)
                Assert.True(node.Session!.Started, $"seed {seed}: node {node.Index} did not start");
            sim.AssertAgreement();
        }
    }

    [Fact]
    public void A_cut_pair_is_carried()
    {
        var sim = new MeshSimulation(1);
        sim.SetPair(1, 2, false);
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        foreach (var node in sim.Nodes) Assert.Equal(MeshMode.Mesh, node.Session!.Mode);

        var watch = new HoldWatch(sim, [1, 2]);
        sim.Run(6 * S, watch.Sample);

        watch.AssertNeverStill(200 * Ms);
        uint own = sim.Session(2).Log.Frontier(2);
        uint carried = sim.Session(1).Log.Frontier(2);
        Assert.True(carried + 30 >= own, $"node 1 holds slot 2 to {carried}, node 2 is at {own}");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_cut_pair_goes_to_the_relay_with_carry_off()
    {
        var sim = new MeshSimulation(1, configure: o => o with { CarryUnpunched = false });
        sim.SetPair(1, 2, false);
        sim.Run(3 * S);

        var coordinator = sim.Session(0);
        Assert.Equal(MeshMode.Relay, coordinator.Mode);
        Assert.Contains("1 and 2", coordinator.ModeReason);
        Assert.All(sim.Sessions, s => Assert.False(s.Started));
    }

    [Fact]
    public void A_relay_verdict_reaches_a_node_with_no_path_to_the_coordinator()
    {
        var sim = new MeshSimulation(1, configure: o => o with { CarryUnpunched = false });
        sim.SetPair(0, 3, false);
        var coordinator = sim.Session(0);
        sim.RunUntil(() => coordinator.Mode != MeshMode.Deciding, 10 * S, "the coordinator's verdict");
        Assert.Equal(MeshMode.Relay, coordinator.Mode);
        Assert.Contains("0 and 3", coordinator.ModeReason);

        // Node 3 has no direct path to the coordinator: the beacon reaches it forwarded by 1 or 2.
        sim.RunUntil(() => new ushort[] { 1, 2, 3 }.All(i => sim.Session(i).Mode != MeshMode.Deciding), 500 * Ms, "every node's verdict");
        foreach (ushort i in new ushort[] { 1, 2, 3 })
        {
            Assert.Equal(MeshMode.Relay, sim.Session(i).Mode);
            Assert.Contains("beacon says relay", sim.Session(i).ModeReason);
        }
        Assert.All(sim.Sessions, s => Assert.False(s.Started));
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    [InlineData(6), InlineData(7), InlineData(8), InlineData(9), InlineData(10)]
    public void A_relay_beacon_is_repeated(int seed)
    {
        var sim = new MeshSimulation(seed, configure: o => o with { CarryUnpunched = false });
        sim.ForEachLink(l => l.Loss = 0.1);
        sim.SetPair(0, 3, false);
        var coordinator = sim.Session(0);
        sim.RunUntil(() => coordinator.Mode != MeshMode.Deciding, 15 * S, "the coordinator's verdict");
        Assert.Equal(MeshMode.Relay, coordinator.Mode);
        long verdictAt = sim.Now;
        int coordinatorSent = sim.SentCount.GetValueOrDefault(((ushort)0, P2PMessageKind.MeshBeacon));

        // A lost copy is made up by the repeats: the coordinator's, and every other node's of the beacon it holds.
        sim.RunUntil(() => new ushort[] { 1, 2, 3 }.All(i => sim.Session(i).Mode != MeshMode.Deciding), 1 * S, "every node's verdict");
        foreach (ushort i in new ushort[] { 1, 2, 3 })
            Assert.Equal(MeshMode.Relay, sim.Session(i).Mode);

        // The repeats themselves: about four a second on each open path (two for the coordinator here), from every node.
        var sentBefore = new ushort[] { 1, 2, 3 }.ToDictionary(i => i, i => sim.SentCount.GetValueOrDefault((i, P2PMessageKind.MeshBeacon)));
        sim.Run(verdictAt + 1 * S - sim.Now);
        Assert.True(sim.SentCount[((ushort)0, P2PMessageKind.MeshBeacon)] - coordinatorSent >= 6, $"seed {seed}: the coordinator's Relay beacon was not repeated");
        sim.Run(1 * S);
        foreach (ushort i in new ushort[] { 1, 2, 3 })
            Assert.True(sim.SentCount[(i, P2PMessageKind.MeshBeacon)] - sentBefore[i] >= 6, $"seed {seed}: node {i} did not repeat the beacon it holds");
    }

    [Fact]
    public void An_older_node_means_the_host_design()
    {
        var sim = new MeshSimulation(1, older: [2]);
        sim.Run(2 * S);

        Assert.Equal(MeshMode.Host, sim.Session(0).Mode);
        Assert.Contains("2", sim.Session(0).ModeReason);
        Assert.Equal(MeshMode.Host, sim.Session(1).Mode);
        Assert.Equal(MeshMode.Host, sim.Session(3).Mode);
        Assert.All(sim.Sessions, s => Assert.False(s.Started));
    }

    [Fact]
    public void An_older_host_is_recognized()
    {
        var sim = new MeshSimulation(1, older: [0]);
        sim.Run(900 * Ms);
        foreach (ushort i in new ushort[] { 1, 2, 3 })
            Assert.Equal(MeshMode.Deciding, sim.Session(i).Mode);

        sim.Run(1100 * Ms);
        foreach (ushort i in new ushort[] { 1, 2, 3 })
            Assert.Equal(MeshMode.OlderHost, sim.Session(i).Mode);
    }

    [Fact]
    public void Nobody_starts_before_every_player_is_ready()
    {
        var sim = new MeshSimulation(1, ready: i => i != 3);
        sim.Run(2_500 * Ms, () => Assert.All(sim.Sessions, s => Assert.False(s.Started)));
        Assert.All(sim.Sessions, s => Assert.Equal(MeshMode.Mesh, s.Mode));

        sim.SetReady(3, true);
        sim.RunUntil(() => sim.AllStarted, 1 * S, "the start once node 3 is ready");
        sim.Run(3 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void The_told_ping_is_one_number()
    {
        long[] oneWay = [20 * Ms, 40 * Ms, 90 * Ms];
        var sim = new MeshSimulation(1);
        int k = 0, sum = 0;
        for (ushort a = 0; a < 4; a++)
        {
            for (ushort b = (ushort)(a + 1); b < 4; b++)
            {
                long delay = oneWay[k++ % oneWay.Length];
                sim.SetPairDelay(a, b, delay);
                sum += (int)(2 * delay / Ms);
            }
        }
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(2 * S);

        short expected = MeshSimulation.TestToldPing(180, sum, 6);
        Assert.All(sim.Sessions, s => Assert.Equal(expected, s.ToldPing));
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void The_hold_frontier_follows_the_slowest_slot()
    {
        var sim = StartedFour();
        sim.Run(2 * S);

        foreach (ushort to in new ushort[] { 0, 1, 2 }) sim.LinkOf(3, to).Up = false;
        sim.Run(100 * Ms);
        var stopped = Four.ToDictionary(i => i, i => sim.Session(i).HoldFrontier);
        sim.Run(400 * Ms, () =>
        {
            foreach (var i in Four)
                Assert.Equal(stopped[i], sim.Session(i).HoldFrontier);
        });
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            var session = sim.Session(i);
            Assert.True(session.HoldFrontier <= session.Log.Frontier(3),
                $"node {i} holds at {session.HoldFrontier}, slot 3 is at {session.Log.Frontier(3)}");
            Assert.True(session.Log.Frontier(0) > session.HoldFrontier + 20, $"node {i} was not held by slot 3");
        }

        foreach (ushort to in new ushort[] { 0, 1, 2 }) sim.LinkOf(3, to).Up = true;
        sim.Run(300 * Ms);
        foreach (var i in Four)
            Assert.True(sim.Session(i).HoldFrontier > stopped[i] + 20, $"node {i}'s hold frontier did not resume");
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_hitching_game_does_not_hold_the_others()
    {
        var sim = StartedFour();
        sim.Run(1 * S);

        var watch = new HoldWatch(sim, [0, 1, 3]);
        sim.Hitch(2, 300 * Ms);
        sim.Run(600 * Ms, watch.Sample);
        watch.AssertNeverStill(100 * Ms);

        sim.Run(1 * S);
        sim.AssertAgreement();
        // The hitch was real: slot 2 carries predicted words, the same on every node.
        var held = sim.ByIndex[0].Held;
        Assert.Contains(held, e => e.Key.Slot == 2 && e.Value != MeshSimulation.InputPatternWord(2, e.Key.Frame));
    }

    [Fact]
    public void A_bot_slot_is_ignored_by_the_hold()
    {
        var sim = new MeshSimulation(1, players: [0, 1, 2], teamSlots: 4);
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        var watch = new HoldWatch(sim, [0, 1, 2]);
        sim.Run(4 * S, watch.Sample);

        watch.AssertNeverStill(200 * Ms);
        Assert.All(sim.Sessions, s => Assert.True(s.HoldFrontier > 150));
        sim.AssertAgreement();
    }

    [Fact]
    public void A_spectator_gets_every_slot_through_one_path()
    {
        var sim = new MeshSimulation(1, spectators: [8888]);
        foreach (ushort p in new ushort[] { 0, 1, 3 }) sim.SetPair(8888, p, false);
        sim.Run(4 * S);

        var spectator = sim.Session(8888);
        Assert.Equal(MeshMode.Mesh, spectator.Mode);
        Assert.True(spectator.Started);
        Assert.Equal(uint.MaxValue, spectator.HoldFrontier);
        var held = sim.ByIndex[8888].Held;
        foreach (var slot in Four)
            Assert.True(held.ContainsKey((slot, 1)) && held.Keys.Count(k => k.Slot == slot) >= 100, $"the spectator lacks slot {slot}");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_spectator_that_never_connects_changes_nothing()
    {
        var sim = new MeshSimulation(1, spectators: [8888]);
        sim.SetNodeLinks(8888, false);
        sim.Run(3 * S);
        foreach (var p in Four)
        {
            Assert.Equal(MeshMode.Mesh, sim.Session(p).Mode);
            Assert.True(sim.Session(p).Started);
        }

        var watch = new HoldWatch(sim, Four);
        sim.Run(3 * S, watch.Sample);
        watch.AssertNeverStill(100 * Ms);
        Assert.False(sim.Session(8888).Started);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_spectator_that_attaches_late_catches_up()
    {
        var sim = new MeshSimulation(1, spectators: [8888]);
        sim.SetNodeLinks(8888, false);
        sim.RunUntil(() => Four.All(p => sim.Session(p).Started), 3 * S, "the start");
        sim.Run(5 * S);
        Assert.False(sim.Session(8888).Started);

        sim.SetNodeLinks(8888, true);
        // Nothing waits for the spectator while it catches up: the players' hold stays near their own frontier.
        uint widestGap = 0;
        sim.Run(3 * S, () =>
        {
            foreach (var p in Four)
            {
                var session = sim.Session(p);
                widestGap = Math.Max(widestGap, session.Log.Frontier(p) - Math.Min(session.HoldFrontier, session.Log.Frontier(p)));
            }
        });
        Assert.True(widestGap <= 30, $"a player's hold fell {widestGap} frames behind its own frontier");

        var spectator = sim.Session(8888);
        Assert.True(spectator.Started);
        var held = sim.ByIndex[8888].Held;
        foreach (var slot in Four)
        {
            Assert.True(held.ContainsKey((slot, 1)), $"the spectator lacks frame 1 of slot {slot}");
            uint owner = sim.Session(slot).Log.Frontier(slot);
            Assert.True(spectator.Log.Frontier(slot) + 30 >= owner, $"slot {slot}: spectator at {spectator.Log.Frontier(slot)}, owner at {owner}");
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void A_message_from_the_wrong_peer_is_ignored()
    {
        var sim = StartedFour();
        sim.Run(1 * S);

        var target = sim.Session(0);
        uint frontier = target.Log.Frontier(1);
        uint ackOfSlot0 = target.PeerAck(1, 0);
        // Slot 1's next frames, the words node 1 will produce, and an ack of slot 0 a little ahead: all new to node 0.
        var words = Enumerable.Range(1, 30).Select(i => MeshSimulation.InputPatternWord(1, frontier + (uint)i)).ToArray();
        uint[] acks = [ackOfSlot0 + 10, target.PeerAck(1, 1), target.PeerAck(1, 2), target.PeerAck(1, 3)];
        var forged = P2PProtocol.Encode(new MeshInputsMessage(MeshSimulation.MatchHash, 1, acks, 0,
            [new MeshRun(1, 0, frontier + 1, words)]));

        sim.Inject(0, 3, forged);
        Assert.Equal(frontier, target.Log.Frontier(1));
        Assert.Equal(ackOfSlot0, target.PeerAck(1, 0));
        Assert.Equal(0, target.Conflicts);

        // The same datagram on node 1's own path is taken: the one above was refused for its sender alone.
        sim.Inject(0, 1, forged);
        Assert.Equal(frontier + 30, target.Log.Frontier(1));

        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_leave_pins_the_slot_and_is_forwarded_once()
    {
        var sim = StartedFour();
        sim.Run(2 * S);

        var leaving = sim.ByIndex[2];
        uint last = leaving.Session!.Log.Frontier(2);
        sim.Leave(2);   // own frames offered after a leave: MeshFinalityTests.Own_frames_offered_after_a_leave_are_not_published
        sim.Run(2 * S);

        Assert.Equal(last, leaving.Session.Log.Frontier(2));
        foreach (ushort i in new ushort[] { 0, 1, 3 })
        {
            Assert.Equal(last, sim.Session(i).Log.Frontier(2));
            // Once, to the two other paths; the coordinator fixes the slot instead of passing the leave on.
            Assert.Equal(i == 0 ? 0 : 2, sim.SentCount.GetValueOrDefault((i, P2PMessageKind.MeshLeave)));
        }
        Assert.Equal(5 * 3, sim.SentCount[(2, P2PMessageKind.MeshLeave)]);
        sim.AssertAgreement();
    }

    [Fact]
    public void Runs_for_my_own_slot_or_a_bot_slot_are_ignored()
    {
        var sim = new MeshSimulation(1, players: [0, 1, 2], teamSlots: 4);
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(1 * S);

        var target = sim.Session(0);
        uint own = target.Log.Frontier(0);
        uint[] wrong = Enumerable.Repeat(0xDEADBEEFu, 30).ToArray();
        var datagram = P2PProtocol.Encode(new MeshInputsMessage(MeshSimulation.MatchHash, 1,
            [target.PeerAck(1, 0), target.PeerAck(1, 1), target.PeerAck(1, 2), 0], 0,
            [new MeshRun(0, 0, own + 1, wrong), new MeshRun(0, 0, 1, wrong), new MeshRun(3, 0, 1, wrong)]));
        sim.Inject(0, 1, datagram);

        Assert.Equal(own, target.Log.Frontier(0));
        Assert.Equal(0u, target.Log.Frontier(3));
        Assert.Equal(0, target.Conflicts);
        sim.Run(2 * S);
        Assert.DoesNotContain(sim.ByIndex[0].Held, e => e.Key.Slot == 3);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_received_fix_is_applied_the_same_everywhere()
    {
        var sim = StartedFour();
        sim.StopAfter(3, 600);
        sim.RunUntil(() => Four.All(p => sim.Session(p).Log.Frontier(3) == 600), 12 * S, "slot 3 reaching 600 everywhere");

        // What the coordinator does when it fixes a slot; the beacon it makes is then handed to every other session as well.
        sim.Session(0).FixSlot(3, 600);
        sim.Run(1 * Ms);
        var beacon = sim.Session(0).BeaconDatagram!;
        foreach (ushort i in new ushort[] { 1, 2, 3 }) sim.Inject(i, 0, beacon);
        sim.Run(2 * S);

        uint word600 = MeshSimulation.InputPatternWord(3, 600);
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            var held = sim.ByIndex[i].Held;
            Assert.True(sim.Session(i).Log.IsFixed(3));
            Assert.True(held.Keys.Count(k => k.Slot == 3 && k.Frame > 600) >= 100, $"node {i} was fed too few predicted frames");
            foreach (var ((slot, frame), word) in held)
                if (slot == 3 && frame > 600)
                    Assert.Equal(InputPredictor.Predict(word600, frame - 600), word);
        }
        Assert.True(sim.Session(3).Log.IsFixed(3));
        sim.AssertAgreement();
    }

    [Fact]
    public void A_fix_at_frame_0_predicts_from_a_word_of_0()
    {
        var sim = StartedFour();
        sim.StopAfter(3, 0);
        sim.Run(500 * Ms);
        sim.Session(0).FixSlot(3, 0);
        sim.Run(3 * S);

        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            var slot3 = sim.ByIndex[i].Held.Where(e => e.Key.Slot == 3).ToList();
            Assert.True(slot3.Count >= 100, $"node {i} was fed {slot3.Count} predicted frames");
            Assert.All(slot3, e => Assert.Equal(InputPredictor.Predict(0, e.Key.Frame), e.Value));
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void A_received_freeze_stops_the_slot()
    {
        var sim = StartedFour();
        sim.Run(2_500 * Ms);

        // The coordinator's freeze round then fixes the slot once everyone has reported it frozen (MeshFinalityTests);
        // until each node sees the fix, its frontier of slot 3 stays where it froze.
        sim.Session(0).FreezeSlot(3);
        var frozenAt = new Dictionary<ushort, uint>();
        sim.RunUntil(() =>
        {
            foreach (var i in Four)
            {
                var log = sim.Session(i).Log;
                if (!log.IsFrozen(3) || log.IsFixed(3)) continue;
                if (!frozenAt.TryAdd(i, log.Frontier(3))) Assert.Equal(frozenAt[i], log.Frontier(3));
            }
            return Four.All(i => sim.Session(i).Log.IsFixed(3));
        }, 1 * S, "the fix of slot 3");
        sim.Run(1 * S);

        foreach (var i in Four)
            Assert.True(frozenAt.ContainsKey(i), $"node {i} was fixed without freezing first");
        // The freeze is reported back in every node's MeshInputs.
        foreach (var i in Four)
            foreach (var peer in Four.Where(p => p != i))
                Assert.Equal(0x08, sim.Session(i).PeerFrozenMask(peer) & 0x08);
        // Node 3's game had played past the fix (it did not ask to leave): it is out of the match.
        Assert.True(sim.Session(3).OutOfMatch);
        sim.AssertAgreement(3);
    }

    /// <summary>Every node's frame 0 on one common clock (as the start test compares them).</summary>
    private static Dictionary<ushort, long> CommonEpochs(MeshSimulation sim) =>
        sim.Nodes.Where(n => n.Session is { Started: true }).ToDictionary(n => n.Index, n => n.Session!.EpochLocalMicros - n.ClockOffset);

    private static void Rebase(MeshSimulation sim, ushort index, long micros) =>
        sim.Session(index).RebaseEpoch(micros, sim.Local(sim.ByIndex[index]));

    private static void AssertMoved(MeshSimulation sim, Dictionary<ushort, long> before, long expected, long tolerance, string when)
    {
        var after = CommonEpochs(sim);
        foreach (var (index, epoch) in before)
        {
            long moved = after[index] - epoch;
            Assert.True(Math.Abs(moved - expected) <= tolerance,
                $"seed {sim.Seed}: {when}: node {index}'s frame 0 moved {moved} us, expected {expected} us (within {tolerance})");
        }
    }

    [Fact]
    public void A_rebase_moves_every_node_by_the_same_amount()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);
        Assert.Equal(4, before.Count);

        Rebase(sim, 0, 3 * S);
        sim.Run(500 * Ms);
        AssertMoved(sim, before, 3 * S, 2_000, "500 ms after the re-base");

        // Every game paused while the clock caught up with it, then played on.
        sim.Run(5 * S);
        AssertMoved(sim, before, 3 * S, 2_000, "5.5 s after the re-base");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_rebase_from_a_node_that_is_not_the_coordinator_is_ignored()
    {
        // Before the start, even the coordinator's is ignored.
        var early = new MeshSimulation(1);
        early.Session(0).RebaseEpoch(3 * S, early.Local(early.ByIndex[0]));
        early.RunUntil(() => early.AllStarted, 3 * S, "the start");
        var startEpochs = CommonEpochs(early);
        Assert.True(startEpochs.Values.Max() - startEpochs.Values.Min() < 2_000, "the start epochs differ");

        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        Rebase(sim, 1, 3 * S);
        Rebase(sim, 0, 0);
        Rebase(sim, 0, -3 * S);
        // The caller's own epoch did not move either.
        AssertMoved(sim, before, 0, 0, "at once");
        sim.Run(2 * S);
        AssertMoved(sim, before, 0, 2_000, "2 s later");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_lost_rebase_beacon_is_caught_up_by_the_next()
    {
        for (int seed = 1; seed <= 10; seed++)
        {
            var sim = StartedFour(seed);
            sim.ForEachLink(link => link.Loss = 0.10);
            sim.Run(1 * S);
            var before = CommonEpochs(sim);

            // Every beacon to node 2, by any route, is lost for 1.5 s from the re-base.
            long dropUntil = sim.Now + 1_500 * Ms;
            int dropped = 0;
            sim.Tamper = (from, to, datagram) =>
            {
                if (to == 2 && sim.Now < dropUntil && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon)
                {
                    dropped++;
                    return null;
                }
                return datagram;
            };
            Rebase(sim, 0, 3 * S);
            sim.Run(1 * S);
            Assert.True(dropped > 0, $"seed {seed}: no beacon to node 2 was dropped");
            long node2Moved = CommonEpochs(sim)[2] - before[2];
            Assert.True(Math.Abs(node2Moved) < 10_000, $"seed {seed}: node 2 moved {node2Moved} us without a beacon");

            // Moved once, by the next beacon: not twice, not by a slew.
            sim.Run(4 * S);
            AssertMoved(sim, before, 3 * S, 5_000, "4 s after the lost beacon");
            sim.Run(2 * S);
            AssertMoved(sim, before, 3 * S, 5_000, "6 s after the lost beacon");
            sim.AssertAgreement();
        }
    }

    [Fact]
    public void A_node_that_starts_after_a_rebase_uses_the_new_epoch()
    {
        var sim = new MeshSimulation(1, spectators: [8888]);
        sim.SetNodeLinks(8888, false);
        sim.RunUntil(() => Four.All(p => sim.Session(p).Started), 3 * S, "the start");
        sim.Run(1 * S);
        var before = CommonEpochs(sim);
        Assert.False(before.ContainsKey(8888));

        Rebase(sim, 0, 3 * S);
        sim.Run(1 * S);
        AssertMoved(sim, before, 3 * S, 2_000, "1 s after the re-base");

        sim.SetNodeLinks(8888, true);
        sim.RunUntil(() => sim.Session(8888).Started, 5 * S, "the spectator's start");
        // Long enough for the games to play past the paused 3 s.
        sim.Run(4 * S);
        var epochs = CommonEpochs(sim);
        long coordinator = epochs[0];
        Assert.True(Math.Abs(epochs[8888] - coordinator) <= 2_000,
            $"the spectator's frame 0 is {epochs[8888] - coordinator} us from the coordinator's");
        sim.AssertAgreement();
    }

    // ── The ack compensation ──

    private const long Frame = MeshSimulation.FrameMicros;

    [Fact]
    public void A_peers_ack_is_advanced_by_half_the_round_trip()
    {
        var sim = new MeshSimulation(1);
        sim.ForEachLink(link => link.MinDelay = link.MaxDelay = 80 * Ms);
        sim.RunUntil(() => sim.AllStarted, 5 * S, "the start");
        sim.Run(1 * S);

        // One way is 80 ms = 4.8 frames: the other slots' frontiers read about my frontier - 4.8; a raw ack of my slot
        // about my frontier - 9.6 (a round trip), compensated by floor(80 ms / 16,667 us) = 4 to about - 5.6. Uncompensated
        // the hold frontier would sit 9 to 11 below my frontier; within 3 of - 4.8 it sits 2 to 7 below.
        long least = long.MaxValue, most = long.MinValue;
        sim.Run(2 * S, () =>
        {
            foreach (var i in Four)
            {
                var session = sim.Session(i);
                long below = (long)session.Log.Frontier(i) - session.HoldFrontier;
                least = Math.Min(least, below);
                most = Math.Max(most, below);
            }
        });
        Assert.True(least >= 2 && most <= 7, $"the hold frontier sat {least} to {most} frames below the node's own frontier, expected 2 to 7");

        // The term itself: each peer's ack of my slot is advanced by exactly 4 frames (or up to my own frontier).
        foreach (var i in Four)
        {
            var session = sim.Session(i);
            foreach (var peer in Four.Where(p => p != i))
            {
                uint ack = session.PeerAck(peer, i);
                uint expected = Math.Min(ack + 4, session.Log.Frontier(i));
                Assert.Equal(expected, session.CompensatedAck(peer));
            }
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void The_ack_compensation_never_passes_my_own_frontier()
    {
        var sim = new MeshSimulation(1);
        sim.ForEachLink(link => link.MinDelay = link.MaxDelay = 80 * Ms);
        sim.RunUntil(() => sim.AllStarted, 5 * S, "the start");
        sim.Run(1 * S);

        void Check()
        {
            foreach (var i in Four)
            {
                var session = sim.Session(i);
                foreach (var peer in Four.Where(p => p != i))
                    Assert.True(session.CompensatedAck(peer) <= session.Log.Frontier(i),
                        $"node {i}: peer {peer}'s ack compensated to {session.CompensatedAck(peer)}, past my frontier {session.Log.Frontier(i)}");
            }
        }

        // Node 1's game stops: every peer's ack of slot 1 catches up with its frontier, and the trip's frames are not added on top.
        sim.StopAfter(1, sim.Session(1).Log.Frontier(1) + 2);
        sim.Run(1 * S, Check);
        var stopped = sim.Session(1);
        foreach (var peer in new ushort[] { 0, 2, 3 })
        {
            Assert.Equal(stopped.Log.Frontier(1), stopped.PeerAck(peer, 1));
            Assert.Equal(stopped.Log.Frontier(1), stopped.CompensatedAck(peer));
        }
    }

    // ── The clock follows the slowest pace ──

    private static void SetLags(MeshSimulation sim, ushort[] nodes, int[] lags, bool followsClock = true)
    {
        for (int i = 0; i < nodes.Length; i++) sim.SetLag(nodes[i], lags[i], followsClock);
    }

    private static Dictionary<ushort, long> Without(Dictionary<ushort, long> epochs, ushort index) =>
        epochs.Where(e => e.Key != index).ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void The_clock_moves_back_when_every_player_is_behind()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        SetLags(sim, Four, [40, 55, 60, 48]);
        sim.Run(600 * Ms);
        AssertMoved(sim, before, 39 * Frame, 2_000, "600 ms after the lags");

        // Once: the lags dropped with the move (1, 16, 21, 9), and the smallest is not above 12.
        sim.Run(3 * S);
        AssertMoved(sim, before, 39 * Frame, 2_000, "3.6 s after the lags");
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        sim.AssertAgreement();
    }

    [Fact]
    public void One_player_level_with_the_clock_blocks_the_move()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        SetLags(sim, Four, [40, 0, 60, 48]);
        sim.Run(3 * S);
        AssertMoved(sim, before, 0, 2_000, "3 s after the lags");
        Assert.All(sim.Sessions, s => Assert.Equal(0, s.EpochSteppedMicros));
        sim.AssertAgreement();
    }

    [Fact]
    public void A_silent_or_fixed_player_does_not_count()
    {
        // Silent: node 3 is killed with its last record saying 0. For a second that record blocks; after it, node 3 is
        // not live, and the move comes before the vanish (2 s here) begins its freeze.
        var silent = StartedFour();
        silent.Run(1 * S);
        var before = Without(CommonEpochs(silent), 3);
        silent.Kill(3);
        SetLags(silent, [0, 1, 2], [40, 55, 60]);
        // Node 3's last record arrived at most 270 ms before the kill (a table every 250 ms, 20 ms links): live for 700 ms more.
        silent.Run(700 * Ms);
        Assert.Equal(0, silent.Session(0).EpochSteppedMicros);
        silent.RunUntil(() => silent.Session(0).EpochSteppedMicros != 0, 1 * S, "the move with node 3 silent");
        Assert.Equal(0, silent.Session(0).FreezeMask & 0x08);
        silent.Run(600 * Ms);
        AssertMoved(silent, before, 39 * Frame, 2_000, "silent: 600 ms after the move");

        // Fixed after a kill: lags only once slot 3 is fixed.
        var killed = StartedFour();
        killed.Run(1 * S);
        killed.Kill(3);
        killed.RunUntil(() => killed.Session(0).Log.IsFixed(3), 4 * S, "slot 3's fix");
        before = Without(CommonEpochs(killed), 3);
        SetLags(killed, [0, 1, 2], [40, 55, 60]);
        killed.Run(600 * Ms);
        AssertMoved(killed, before, 39 * Frame, 2_000, "killed and fixed: 600 ms after the lags");
        killed.Run(2 * S);   // the games paused for the move; enough shared frames for the agreement check
        killed.AssertAgreement();

        // Fixed after a leave: node 3's session still sends fresh records, saying 0, and they do not count.
        var left = StartedFour();
        left.Run(1 * S);
        left.Leave(3);
        left.RunUntil(() => left.Session(0).Log.IsFixed(3), 2 * S, "slot 3's fix after the leave");
        before = Without(CommonEpochs(left), 3);
        SetLags(left, [0, 1, 2], [40, 55, 60]);
        left.Run(600 * Ms);
        AssertMoved(left, before, 39 * Frame, 2_000, "left and fixed: 600 ms after the lags");
        left.Run(2 * S);
        left.AssertAgreement();
    }

    [Fact]
    public void Stale_lags_do_not_move_the_clock_twice()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        // The lags do not drop with the move for 300 ms (as a game's would not before it hears of it), then read 0.
        SetLags(sim, Four, [40, 55, 60, 48], followsClock: false);
        sim.RunUntil(() => sim.Session(0).EpochSteppedMicros != 0, 1 * S, "the move");
        sim.Run(300 * Ms);
        SetLags(sim, Four, [0, 0, 0, 0]);
        sim.Run(3 * S);
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        AssertMoved(sim, before, 39 * Frame, 2_000, "3.3 s after the move");
        sim.AssertAgreement();
    }

    [Fact]
    public void Reports_stale_for_800_ms_after_a_move_give_one_move()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        // Fresh records (new seqs) that still carry the lags from before the move, for 800 ms: only the guard between
        // moves (1 s) keeps them from moving the clock again.
        SetLags(sim, Four, [40, 55, 60, 48], followsClock: false);
        sim.RunUntil(() => sim.Session(0).EpochSteppedMicros != 0, 1 * S, "the move");
        sim.Run(800 * Ms);
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        SetLags(sim, Four, [0, 0, 0, 0]);
        sim.Run(3 * S);
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        AssertMoved(sim, before, 39 * Frame, 2_000, "3.8 s after the move");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_record_from_before_the_move_does_not_count()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        var before = CommonEpochs(sim);

        // Nodes 0, 1 and 3 keep reporting their lags after the move; node 2's status tables are lost for 600 ms from the
        // move, so for that while the coordinator holds only node 2's record from before it (lag 40). Node 2 then says 0.
        // (With the 1 s guard between moves, a record from before the move is a second old by the first decision; the
        // seq check covers only that boundary.)
        SetLags(sim, Four, [55, 60, 40, 48], followsClock: false);
        sim.RunUntil(() => sim.Session(0).EpochSteppedMicros != 0, 1 * S, "the move");
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        long dropUntil = sim.Now + 600 * Ms;
        sim.SetLag(2, 0);
        sim.Tamper = (from, _, datagram) =>
            from == 2 && sim.Now < dropUntil && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshStatus ? null : datagram;
        sim.Run(3 * S);
        Assert.Equal(39 * Frame, sim.Session(0).EpochSteppedMicros);
        AssertMoved(sim, before, 39 * Frame, 2_000, "3 s after the move");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_lone_player_never_moves_the_clock()
    {
        var sim = StartedFour();
        sim.Run(1 * S);
        foreach (ushort i in new ushort[] { 1, 2, 3 }) sim.Leave(i);
        sim.RunUntil(() => new[] { 1, 2, 3 }.All(i => sim.Session(0).Log.IsFixed(i)), 2 * S, "the three fixes");
        var before = CommonEpochs(sim);

        // The leavers' sessions still report (fresh records), and say they are far behind too: fixed, they do not count.
        SetLags(sim, Four, [60, 60, 60, 60]);
        sim.Run(3 * S);
        Assert.Equal(0, sim.Session(0).EpochSteppedMicros);
        AssertMoved(sim, before, 0, 2_000, "3 s after the lags");
    }
}
