using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The read-only facts the in-match notices read from a session (design "What the session must expose"): the quit mark,
/// a player's record and slot as a node holds them, why a node is out of the match, whose frames have stopped during a
/// hold, and whom a node has lost. Four players 0..3, coordinator 0, 20 ms links, VanishMicros 2 s, unless a test says otherwise. A
/// notice naming the wrong player is the worst failure, so every list is checked for who is not in it as well.
/// </summary>
public class MeshNoticeFactsTests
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

    private static ushort[] Others(ushort node, IEnumerable<ushort> nodes) => nodes.Where(n => n != node).ToArray();

    private static bool FixedOn(MeshSimulation sim, IEnumerable<ushort> nodes, int slot) =>
        nodes.All(n => sim.Session(n).Log.IsFixed(slot));

    /// <summary>
    /// Hands the node a beacon from the coordinator, newer than the one it holds, with its finals changed. The node's
    /// own beacon sends are dropped from here on, so the forged beacon reaches nobody else. (As in MeshLeaveTests.)
    /// </summary>
    private static void InjectFinals(MeshSimulation sim, ushort node, Func<IReadOnlyList<MeshFinal>, IReadOnlyList<MeshFinal>> finals)
    {
        sim.Tamper = (from, _, datagram) => from == node && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon ? null : datagram;
        var held = P2PProtocol.DecodeMeshBeacon(sim.Session(node).BeaconDatagram!)!;
        var forged = held with { Generation = held.Generation + 1, Final = finals(held.Final) };
        sim.Inject(node, sim.Coordinator, P2PProtocol.Encode(forged));
    }

    /// <summary>Input datagrams lose every frame of the slot past <paramref name="upTo"/>; everything else passes. (As in MeshLeaveTests.)</summary>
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

    /// <summary>What every node holds of every other player's frontier now, as the node keeps it when a hold begins.</summary>
    private static Dictionary<ushort, Dictionary<ushort, uint>> Snapshot(MeshSimulation sim, IEnumerable<ushort> nodes) =>
        nodes.ToDictionary(n => n, n => Others(n, Four).ToDictionary(p => p, p => sim.Session(n).FrontierOf(p)));

    /// <summary>The players stalled on the node since the snapshot (MeshNoticeRules.IsStalled), ascending, as Node reads them.</summary>
    private static ushort[] Stalled(MeshSimulation sim, ushort node, Dictionary<ushort, Dictionary<ushort, uint>> atStart) =>
        Others(node, Four).Where(p => MeshNoticeRules.IsStalled(sim.Session(node).Facts(p), atStart[node][p], sim.Session(node).FrontierOf(p))).ToArray();

    private static void AssertStalled(MeshSimulation sim, ushort node, Dictionary<ushort, Dictionary<ushort, uint>> atStart, params ushort[] expected)
    {
        var stalled = Stalled(sim, node, atStart);
        Assert.True(expected.SequenceEqual(stalled),
            $"seed {sim.Seed}: node {node} stalled on [{string.Join(", ", stalled)}], expected [{string.Join(", ", expected)}]");
    }

    private static void AssertLost(MeshSimulation sim, ushort node, params ushort[] expected)
    {
        var lost = sim.Session(node).LostPlayers();
        Assert.True(expected.SequenceEqual(lost),
            $"seed {sim.Seed}: node {node} lost [{string.Join(", ", lost)}], expected [{string.Join(", ", expected)}]");
    }

    [Fact]
    public void Only_the_players_own_leave_carries_the_mark()
    {
        // The player's own quit: the mark reaches every node with the leave, at once (SendStatusNow), and stays.
        var sim = Started();
        foreach (var n in Four) AssertLost(sim, n);
        sim.Leave(3, playerQuit: true);
        ushort[] rest = [0, 1, 2];
        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(3).PlayerQuit), 100 * Ms, "the quit mark on 0, 1 and 2");
        sim.RunUntil(() => FixedOn(sim, rest, 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Run(1 * S);
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.HasRecord && f.GameLeft && f.PlayerQuit && f.Fixed, $"node {n}: {f}");
            Assert.False(f.SteppedDown, $"node {n}: {f}");
            Assert.False(f.EverFrozen, $"node {n}: {f}");
            foreach (var p in Others(n, rest))
                Assert.Equal(default(MeshPlayerFacts) with { HasRecord = true, SilenceMicros = sim.Session(n).Facts(p).SilenceMicros },
                    sim.Session(n).Facts(p));
            AssertLost(sim, n);   // a quitter is never lost
        }
        Assert.Equal(default, sim.Session(0).Facts(0));   // myself
        sim.AssertAgreement();

        // Any other leave (the give-up, a crash or hang seen by the node, a stopped node): left, no mark, lost.
        // A mark asked for after that leave (the player closes a game the node already gave up) is not added: the
        // first leave decides.
        sim = Started(2);
        sim.Leave(3);
        sim.Session(3).LocalLeft(sim.Local(sim.ByIndex[3]), playerQuit: true);
        sim.Session(3).SendStatusNow(sim.Local(sim.ByIndex[3]));
        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(3).GameLeft), 1 * S, "the leave on 0, 1 and 2");
        sim.RunUntil(() => FixedOn(sim, rest, 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Run(1 * S);
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.GameLeft && f.Fixed, $"node {n}: {f}");
            Assert.False(f.PlayerQuit || f.SteppedDown, $"node {n}: {f}");
            AssertLost(sim, n, 3);
        }
        Assert.Equal(0, sim.Session(3).RecordOf(3)!.State & MeshState.PlayerQuit);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_give_up_carries_its_own_mark_and_is_nobodys_loss()
    {
        // The node's give-up after a long hold: the give-up mark reaches every node, never the quit mark, and the giver is
        // not lost (as a quitter is not).
        var sim = Started();
        sim.Leave(3, gaveUp: true);
        ushort[] rest = [0, 1, 2];
        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(3).GaveUp), 1 * S, "the give-up mark on 0, 1 and 2");
        sim.RunUntil(() => FixedOn(sim, rest, 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Run(1 * S);
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.HasRecord && f.GameLeft && f.GaveUp && f.Fixed, $"node {n}: {f}");
            Assert.False(f.PlayerQuit || f.SteppedDown, $"node {n}: {f}");
            Assert.Null(MeshNoticeRules.ForOtherPlayer(f, false, false, 10_000_000));
            AssertLost(sim, n);   // a give-up is never lost
        }
        Assert.Equal(MeshState.GameLeft | MeshState.GaveUp, sim.Session(3).RecordOf(3)!.State & (MeshState.GameLeft | MeshState.GaveUp | MeshState.PlayerQuit));
        sim.AssertAgreement();

        // A give-up asked for after an unmarked leave is not added: the first leave decides.
        sim = Started(2);
        sim.Leave(3);
        sim.Session(3).LocalLeft(sim.Local(sim.ByIndex[3]), gaveUp: true);
        sim.Session(3).SendStatusNow(sim.Local(sim.ByIndex[3]));
        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(3).GameLeft), 1 * S, "the leave on 0, 1 and 2");
        sim.RunUntil(() => FixedOn(sim, rest, 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Run(1 * S);
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.GameLeft && f.Fixed, $"node {n}: {f}");
            Assert.False(f.GaveUp || f.PlayerQuit, $"node {n}: {f}");
            AssertLost(sim, n, 3);
        }
        Assert.Equal(0, sim.Session(3).RecordOf(3)!.State & MeshState.GaveUp);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_cut_off_node_shows_stepped_down_and_no_mark()
    {
        var sim = Started();
        sim.SetInbound(2, false);   // node 2 hears nobody
        sim.RunUntil(() => sim.Session(2).CutOff, Vanish + 1 * S, "node 2 cut off");
        ushort[] rest = [0, 1, 3];
        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(2) is { SteppedDown: true, GameLeft: true }), 1 * S,
            "node 2 stepped down and left on 0, 1 and 3");
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(2);
            Assert.True(f.GameLeft && f.SteppedDown, $"node {n}: {f}");
            Assert.False(f.PlayerQuit, $"node {n}: {f}");
            AssertLost(sim, n, 2);
        }
        Assert.Equal(MeshOutCause.None, sim.Session(2).OutOfMatchCause);
        sim.AssertAgreement(2);
    }

    [Fact]
    public void A_killed_node_shows_frozen_then_fixed_and_no_record_of_leaving()
    {
        var sim = Started();
        sim.Kill(3);
        ushort[] rest = [0, 1, 2];

        // Silent past the vanish limit less the settling time: lost before it is frozen.
        sim.Run(Vanish - 500 * Ms + 100 * Ms);
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.SilenceMicros > Vanish - 500 * Ms, $"node {n}: {f}");
            AssertLost(sim, n, 3);
            foreach (var p in Others(n, rest)) Assert.True(sim.Session(n).Facts(p).SilenceMicros < 500 * Ms, $"node {n} on {p}");
        }

        sim.RunUntil(() => rest.All(n => sim.Session(n).Facts(3).Frozen || sim.Session(n).Facts(3).Fixed), 2 * S, "slot 3 frozen");
        sim.RunUntil(() => FixedOn(sim, rest, 3), 3 * S, "slot 3 fixed on 0, 1 and 2");
        foreach (var n in rest)
        {
            var f = sim.Session(n).Facts(3);
            Assert.True(f.HasRecord && f.Fixed && f.EverFrozen, $"node {n}: {f}");
            Assert.False(f.Frozen || f.GameLeft || f.SteppedDown || f.PlayerQuit || f.ReportedEnd, $"node {n}: {f}");
            AssertLost(sim, n, 3);
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void Reported_end_is_seen_per_player()
    {
        var sim = Started();
        sim.ReportEnd(0, 1);
        sim.ReportEnd(1, 1);
        sim.Run(1 * S);
        foreach (var n in Four)
        {
            var s = sim.Session(n);
            Assert.Equal(n is 0 or 1, s.LocalReportedEnd);
            foreach (var p in Others(n, Four))
                Assert.True(s.Facts(p).ReportedEnd == p is 0 or 1, $"node {n} on {p}: {s.Facts(p)}");
            AssertLost(sim, n);
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void Out_of_match_names_its_cause()
    {
        // Own slot: node 2's slot fixed while its game plays (MeshSession.ApplyFix, own slot).
        var sim = Started();
        foreach (var n in Four) Assert.Equal(MeshOutCause.None, sim.Session(n).OutOfMatchCause);
        uint frontier = sim.Session(2).Log.Frontier(2);
        InjectFinals(sim, 2, finals => [.. finals, new MeshFinal(2, frontier)]);
        Assert.True(sim.Session(2).OutOfMatch);
        Assert.Equal(MeshOutCause.OwnSlot, sim.Session(2).OutOfMatchCause);
        sim.Run(2 * S);
        Assert.Equal(MeshOutCause.OwnSlot, sim.Session(2).OutOfMatchCause);   // latched
        foreach (ushort n in new ushort[] { 0, 1, 3 })
        {
            Assert.False(sim.Session(n).OutOfMatch, $"node {n} is out");
            Assert.Equal(MeshOutCause.None, sim.Session(n).OutOfMatchCause);
        }
        sim.AssertAgreement(2);

        // Another cause: a beacon naming another frame for a fix node 1 already holds.
        sim = Started(2);
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, Four, 3), 1 * S, "slot 3 fixed on every node");
        uint fixedAt = sim.Session(1).Log.FixedAt(3);
        InjectFinals(sim, 1, finals => finals.Select(f => f.Slot == 3 ? new MeshFinal(3, fixedAt + 5) : f).ToList());
        Assert.True(sim.Session(1).OutOfMatch);
        Assert.Equal(MeshOutCause.Other, sim.Session(1).OutOfMatchCause);
        sim.Run(1 * S);
        foreach (ushort n in new ushort[] { 0, 2 }) Assert.Equal(MeshOutCause.None, sim.Session(n).OutOfMatchCause);
        sim.AssertAgreement(1);

        // Another cause: another slot fixed below a frame node 1 already handed its engine.
        sim = Started(3);
        uint below = sim.Session(1).Log.Frontier(3) - 30;
        InjectFinals(sim, 1, finals => [.. finals, new MeshFinal(3, below)]);
        Assert.True(sim.Session(1).OutOfMatch);
        Assert.Equal(MeshOutCause.Other, sim.Session(1).OutOfMatchCause);
        foreach (ushort n in new ushort[] { 0, 2, 3 }) Assert.Equal(MeshOutCause.None, sim.Session(n).OutOfMatchCause);
    }

    [Fact]
    public void FrontierOf_is_another_players_frontier_only()
    {
        var sim = Started();
        var s = sim.Session(1);
        Assert.Equal(s.Log.Frontier(2), s.FrontierOf(2));
        Assert.True(s.FrontierOf(2) > 0);
        Assert.Equal(0u, s.FrontierOf(1));    // myself
        Assert.Equal(0u, s.FrontierOf(9));    // no player
    }

    [Fact]
    public void A_hung_game_is_the_only_stalled_player_on_every_other_node()
    {
        foreach (int seed in new[] { 1, 2, 3 })
        {
            var sim = Started(seed);
            var before = Snapshot(sim, Four);
            sim.Run(300 * Ms);
            foreach (var n in Four) AssertStalled(sim, n, before);   // every game producing: nobody

            // Node 2's game stops producing frames; its node keeps running (sending, acking, records).
            sim.StopAfter(2, sim.ByIndex[2].NextFrame - 1);
            sim.Run(100 * Ms);   // what was in flight lands
            var atStart = Snapshot(sim, Four);
            for (int i = 0; i < 4; i++)
            {
                sim.Run(400 * Ms);
                foreach (ushort n in new ushort[] { 0, 1, 3 })
                {
                    Assert.True(sim.Session(n).Facts(2).SilenceMicros < MeshNoticeRules.ContactMicros, $"seed {seed}: node {n} on 2: {sim.Session(n).Facts(2)}");
                    AssertStalled(sim, n, atStart, 2);
                }
                AssertStalled(sim, 2, atStart);   // its own node sees every other game still producing
            }
            foreach (var n in Four) AssertLost(sim, n);
        }
    }

    [Fact]
    public void A_split_stalls_nobody_a_node_is_still_in_contact_with()
    {
        // 2 + 2: 0 and 2 on one side, 1 and 3 on the other.
        var sim = Started();
        foreach (ushort a in new ushort[] { 0, 2 })
            foreach (ushort b in new ushort[] { 1, 3 })
                sim.SetPair(a, b, false);
        sim.Run(100 * Ms);   // what was in flight lands; the hold begins
        var atStart = Snapshot(sim, Four);
        var partner = new Dictionary<ushort, ushort> { [0] = 2, [2] = 0, [1] = 3, [3] = 1 };

        // From a frame after the start of the hold until the call-off, a node's own partner is never stalled (its frames
        // keep coming).
        sim.Run(100 * Ms);
        sim.RunUntil(() =>
        {
            foreach (var n in Four) Assert.DoesNotContain(partner[n], Stalled(sim, n, atStart));
            return Four.All(n => sim.Session(n).CalledOff);
        }, Vanish + 1 * S, "all four called off");

        // Past the contact limit and before any freeze, nobody is stalled: the partner moved, the other half is silent.
        sim = Started();
        foreach (ushort a in new ushort[] { 0, 2 })
            foreach (ushort b in new ushort[] { 1, 3 })
                sim.SetPair(a, b, false);
        sim.Run(100 * Ms);
        atStart = Snapshot(sim, Four);
        sim.Run(MeshNoticeRules.ContactMicros + 200 * Ms);
        foreach (var n in Four)
        {
            AssertStalled(sim, n, atStart);
            Assert.True(sim.Session(n).FrontierOf(partner[n]) > atStart[n][partner[n]], $"node {n}: partner {partner[n]}'s frontier did not move");
            foreach (var p in Others(n, Four).Where(p => p != partner[n]))
            {
                var f = sim.Session(n).Facts(p);
                Assert.Equal(atStart[n][p], sim.Session(n).FrontierOf(p));
                Assert.True(f.SilenceMicros >= MeshNoticeRules.ContactMicros && !f.Frozen && !f.Fixed, $"node {n} on {p}: {f}");
            }
        }
    }

    [Fact]
    public void Lost_players_for_a_split()
    {
        // 2 + 2: both halves call it off, each lists the other half.
        var sim = Started();
        foreach (ushort a in new ushort[] { 0, 2 })
            foreach (ushort b in new ushort[] { 1, 3 })
                sim.SetPair(a, b, false);
        sim.RunUntil(() => Four.All(n => sim.Session(n).CalledOff), Vanish + 1 * S, "all four called off");
        AssertLost(sim, 0, 1, 3);
        AssertLost(sim, 2, 1, 3);
        AssertLost(sim, 1, 0, 2);
        AssertLost(sim, 3, 0, 2);

        // A quitter is never listed: 3 quits, then 1 is cut away from 0 and 2.
        sim = Started(2);
        sim.Exit(3, playerQuit: true);   // its node stops a second later, so it carries nothing between the halves
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3) && new ushort[] { 0, 1, 2 }.All(n => sim.Session(n).Facts(3).PlayerQuit),
            1 * S, "slot 3 fixed with the mark on 0, 1 and 2");
        sim.Run(1500 * Ms);
        sim.SetPair(0, 1, false);
        sim.SetPair(2, 1, false);
        sim.RunUntil(() => sim.Session(1).CutOff && FixedOn(sim, [0, 2], 1), 3 * Vanish, "node 1 cut off and fixed on 0 and 2");
        AssertLost(sim, 0, 1);
        AssertLost(sim, 2, 1);
        AssertLost(sim, 1, 0, 2);
        Assert.False(sim.Session(0).CalledOff || sim.Session(2).CalledOff, "0 and 2 called it off with a clean leaver");
    }
}
