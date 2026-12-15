using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// Leaves, out of the match, and a match that really ended (stage 2 spec, "Leaves", "Out of the match", "Deciding a
/// vanish", "The Kick and a match that really ended"). Four players 0..3, coordinator 0, 20 ms links, VanishMicros 2 s,
/// unless a test says otherwise. Every test with survivors ends in AssertAgreement, nodes that left the match passed
/// as out of it.
/// </summary>
public class MeshLeaveTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation Started(int seed = 1)
    {
        var sim = new MeshSimulation(seed);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        return sim;
    }

    private static bool FixedOn(MeshSimulation sim, IEnumerable<ushort> nodes, int slot) =>
        nodes.All(n => sim.Session(n).Log.IsFixed(slot));

    /// <summary>Input datagrams lose every frame of the slot past <paramref name="upTo"/>; everything else passes.</summary>
    private static byte[] TrimSlot(byte[] datagram, int slot, uint upTo)
    {
        if (P2PProtocol.KindOf(datagram) != P2PMessageKind.MeshInputs) return datagram;
        var m = P2PProtocol.DecodeMeshInputs(datagram)!;
        var runs = new List<MeshRun>();
        foreach (var run in m.Runs)
        {
            if (run.Slot != slot || run.Start + (uint)run.Values.Length - 1 <= upTo) runs.Add(run);
            else if (run.Start <= upTo) runs.Add(run with { Values = run.Values[..(int)(upTo - run.Start + 1)] });
        }
        return P2PProtocol.Encode(m with { Runs = runs });
    }

    /// <summary>
    /// Hands the node a beacon from the coordinator, newer than the one it holds, with its finals changed. The node's
    /// own beacon sends are dropped from here on, so the forged beacon reaches nobody else.
    /// </summary>
    private static void InjectFinals(MeshSimulation sim, ushort node, Func<IReadOnlyList<MeshFinal>, IReadOnlyList<MeshFinal>> finals)
    {
        sim.Tamper = (from, _, datagram) => from == node && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon ? null : datagram;
        var held = P2PProtocol.DecodeMeshBeacon(sim.Session(node).BeaconDatagram!)!;
        var forged = held with { Generation = held.Generation + 1, Final = finals(held.Final) };
        sim.Inject(node, sim.Coordinator, P2PProtocol.Encode(forged));
    }

    [Fact]
    public void A_leave_seen_only_in_a_record_is_settled()
    {
        var sim = Started();
        sim.Tamper = (_, _, datagram) => P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshLeave ? null : datagram;
        sim.Leave(3);
        uint last = sim.ByIndex[3].LeftFrame;

        // Well under the vanish limit: the record settles it, not a round.
        sim.RunUntil(() => FixedOn(sim, Four, 3), 1 * S, "slot 3 fixed on every node");
        Assert.Equal(last, sim.Session(0).RecordOf(3)?.LeftFrame);
        foreach (var i in Four)
        {
            Assert.Equal(last, sim.Session(i).Log.FixedAt(3));
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");
        }
        sim.Run(2 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_leave_whose_frames_never_arrive_is_settled_by_a_round_while_its_node_still_sends()
    {
        var sim = Started();
        uint cut = sim.Session(3).Log.Frontier(3);
        // From here every frame of slot 3 past the cut is lost on every route; everything else still arrives.
        sim.Tamper = (_, _, datagram) => TrimSlot(datagram, 3, cut);
        sim.RunUntil(() => sim.ByIndex[3].NextFrame > cut + 10, 1 * S, "node 3 ten frames past the cut");
        sim.Leave(3);
        uint last = sim.ByIndex[3].LeftFrame;
        Assert.True(last > cut, $"left at {last}, cut at {cut}");

        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 2 * Vanish, "slot 3 fixed on 0, 1 and 2");
        Assert.True(sim.Session(0).InContact(3), "node 3 had gone silent: this is not the case under test");
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            Assert.Equal(cut, sim.Session(i).Log.FixedAt(3));
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");
            Assert.False(sim.Session(i).CalledOff, $"node {i} called the match off");
        }

        // They play on.
        var before = new ushort[] { 0, 1, 2 }.ToDictionary(i => i, i => sim.Session(i).Log.Frontier(i));
        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 1, 2 })
            Assert.True(sim.Session(i).Log.Frontier(i) > before[i] + 100, $"node {i} stopped playing");
        // Node 3's game was told its frames up to the leave, past the fix.
        sim.AssertAgreement(3);
    }

    /// <summary>
    /// Five players 0..4 (minimum 3). Node 4 dies; while its freeze round runs, node 3 leaves cleanly, but its last frames
    /// never arrive and it never sees a beacon, so it never reports slot 4 frozen: the round freezes slot 3 in turn before
    /// its leave settles. It is still a clean leaver: when node 2 then gives up, the two left plus node 3 make the minimum.
    /// </summary>
    [Fact]
    public void A_clean_leaver_frozen_in_a_vanish_round_still_counts_as_a_clean_leaver()
    {
        ushort[] five = [0, 1, 2, 3, 4];
        var sim = new MeshSimulation(1, players: five, teamSlots: 5);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        uint cut = sim.Session(3).Log.Frontier(3);
        // From here every frame of slot 3 past the cut is lost on every route, and node 3 hears no beacon.
        sim.Tamper = (_, to, datagram) =>
            to == 3 && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon ? null : TrimSlot(datagram, 3, cut);
        sim.Kill(4);
        sim.RunUntil(() => (sim.Session(0).FreezeMask & (1 << 4)) != 0, 2 * Vanish, "slot 4 frozen by node 0");
        sim.Run(100 * Ms);
        sim.Leave(3);
        Assert.True(sim.ByIndex[3].LeftFrame > cut, $"left at {sim.ByIndex[3].LeftFrame}, cut at {cut}");

        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3) && FixedOn(sim, [0, 1, 2], 4), 2 * Vanish, "slots 3 and 4 fixed on 0, 1 and 2");
        Assert.True((sim.Session(0).EverFrozenMask & (1 << 3)) != 0, "slot 3 was settled by its leave, not frozen: this is not the case under test");
        Assert.True(sim.Session(0).InContact(3), "node 3 had gone silent: this is not the case under test");
        foreach (ushort i in new ushort[] { 0, 1, 2 })
            Assert.False(sim.Session(i).CalledOff, $"node {i} called the match off");

        sim.Leave(2, gaveUp: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 2), 2 * Vanish, "slot 2 fixed on 0 and 1");
        sim.Run(Vanish + 1 * S);
        foreach (ushort i in new ushort[] { 0, 1 })
        {
            Assert.False(sim.Session(i).CalledOff, $"node {i} called the match off");
            Assert.False(sim.Session(i).CutOff, $"node {i} is cut off");
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");
        }
        sim.AssertAgreement(3);
    }

    [Fact]
    public void A_vanish_fix_is_marked_frozen_on_every_node()
    {
        var sim = Started();
        sim.Kill(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), Vanish + 2 * S, "slot 3 fixed on 0, 1 and 2");
        foreach (ushort i in new ushort[] { 0, 1, 2 })
            Assert.True((sim.Session(i).EverFrozenMask & (1 << 3)) != 0, $"node {i} does not mark slot 3 ever frozen");

        sim.Leave(2);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 2), 1 * S, "slot 2 fixed on 0, 1 and 2");
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            Assert.True((sim.Session(i).EverFrozenMask & (1 << 2)) == 0, $"node {i} marks the leaver's slot ever frozen");
            Assert.True((sim.Session(i).EverFrozenMask & (1 << 3)) != 0, $"node {i} lost the mark of slot 3");
        }
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_slot_fixed_without_a_leave_is_out_at_any_frame()
    {
        var sim = Started();
        uint frontier = sim.Session(2).Log.Frontier(2);
        InjectFinals(sim, 2, finals => [.. finals, new MeshFinal(2, frontier)]);
        Assert.False(sim.ByIndex[2].Left);
        Assert.Equal(frontier, sim.Session(2).Log.FixedAt(2));
        Assert.True(sim.Session(2).OutOfMatch, "node 2's slot was fixed at its frontier while its game played, and it is still in");

        sim.Run(2 * S);
        foreach (ushort i in new ushort[] { 0, 1, 3 }) Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");
        sim.AssertAgreement(2);
    }

    [Fact]
    public void A_fix_named_at_another_frame_puts_the_holder_out()
    {
        var sim = Started();
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, Four, 3), 1 * S, "slot 3 fixed on every node");
        uint fixedAt = sim.Session(1).Log.FixedAt(3);

        InjectFinals(sim, 1, finals => finals.Select(f => f.Slot == 3 ? new MeshFinal(3, fixedAt + 5) : f).ToList());
        Assert.True(sim.Session(1).OutOfMatch, "node 1 followed a beacon naming another frame for slot 3 and is still in");
        Assert.Equal(fixedAt, sim.Session(1).Log.FixedAt(3));

        sim.Run(2 * S);
        foreach (ushort i in new ushort[] { 0, 2 })
        {
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");
            Assert.Equal(fixedAt, sim.Session(i).Log.FixedAt(3));
        }
        sim.AssertAgreement(1);
    }

    [Fact]
    public void An_out_of_match_node_says_it_stepped_down()
    {
        var sim = Started();
        InjectFinals(sim, 2, finals => [.. finals, new MeshFinal(2, sim.Session(2).Log.Frontier(2))]);
        Assert.True(sim.Session(2).OutOfMatch);

        sim.RunUntil(() => new ushort[] { 0, 1, 3 }.All(i => (sim.Session(i).RecordOf(2)?.State & MeshState.SteppedDown) != 0),
            1 * S, "node 2's record saying SteppedDown on 0, 1 and 3");
        sim.Run(1 * S);
        sim.AssertAgreement(2);
    }

    [Fact]
    public void A_coordinator_whose_game_left_and_then_hears_nobody_steps_down()
    {
        var sim = Started();
        sim.Leave(0);
        sim.Run(1 * S);
        sim.SetInbound(0, false);
        sim.Run(3 * S);

        Assert.True(sim.Session(0).CutOff, "node 0 is not cut off");
        Assert.False(sim.Session(0).CalledOff, "node 0 called the match off");
        foreach (ushort i in new ushort[] { 1, 2, 3 })
        {
            Assert.False(sim.Session(i).CalledOff, $"node {i} holds the match called off");
            Assert.Equal(0, sim.Session(i).FreezeMask);
            Assert.Equal(0, sim.Session(i).EverFrozenMask);
            foreach (var slot in Four) Assert.False(sim.Session(i).Log.IsFrozen(slot), $"node {i} froze slot {slot}");
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void The_end_counts_only_when_every_player_reported_it()
    {
        // Every player still in the match.
        var sim = Started();
        foreach (ushort i in new ushort[] { 0, 1, 2 }) sim.ReportEnd(i, 1);
        sim.Run(1 * S);
        foreach (var i in Four) Assert.False(sim.Session(i).EveryPlayerReportedTheEnd, $"node {i} counts the end while node 3 has not reported it");
        sim.ReportEnd(3, 1);
        sim.RunUntil(() => Four.All(i => sim.Session(i).EveryPlayerReportedTheEnd), 1 * S, "the end counted on every node");
        sim.AssertAgreement();

        // A player who left cleanly earlier is not waited for.
        sim = Started(2);
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, Four, 3), 1 * S, "slot 3 fixed on every node");
        sim.Run(500 * Ms);
        sim.ReportEnd(0, 0);
        sim.ReportEnd(1, 0);
        sim.Run(1 * S);
        Assert.False(sim.Session(0).EveryPlayerReportedTheEnd, "node 0 counts the end while node 2 has not reported it");
        sim.ReportEnd(2, 0);
        sim.RunUntil(() => new ushort[] { 0, 1, 2 }.All(i => sim.Session(i).EveryPlayerReportedTheEnd), 1 * S, "the end counted on 0, 1 and 2");
        sim.AssertAgreement();

        // An end reached alone, by a node that hears nobody.
        sim = Started(3);
        sim.SetInbound(0, false);
        sim.Run(500 * Ms);
        sim.ReportEnd(0, 1);
        sim.Run(500 * Ms);
        Assert.False(sim.Session(0).EveryPlayerReportedTheEnd, "node 0 counts an end it reached alone");
        sim.Run(3 * S);
        Assert.False(sim.Session(0).EveryPlayerReportedTheEnd, "node 0 counts an end it reached alone");
        sim.AssertAgreement();
    }
}
