using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// A direct link that dies mid-match is carried, not waited on: the hold stops
/// counting the ack of a peer whose direct path has been silent for the vanish limit, and counts it again once the path
/// is heard. Four players 0..3, coordinator 0, 20 ms links, VanishMicros 2 s. The simulated games do not obey the hold
/// (they make a frame whenever its time has come), so a hold that would stall a real game shows here as a
/// HoldFrontier that stands still while the node's own frontier runs on; that is what these tests read.
/// </summary>
public class MeshDeadLinkTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros
    /// <summary>How far a node's hold may trail its own frontier once nothing is waited on: a carried pair's frames come one hop later.</summary>
    private const uint CarryGapFrames = 10;
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation StartedAndPlaying(long playMicros, int seed = 1)
    {
        var sim = new MeshSimulation(seed);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(playMicros);
        return sim;
    }

    private static bool Silent(MeshSimulation sim, ushort node, ushort peer) => (sim.Session(node).SilentDirectPathMask & (1 << peer)) != 0;

    /// <summary>The widest gap between a node's own frontier and its hold over the run, per node.</summary>
    private static Dictionary<ushort, uint> WidestGaps(MeshSimulation sim, long micros, Action? eachStep = null)
    {
        var widest = Four.ToDictionary(n => n, _ => 0u);
        sim.Run(micros, () =>
        {
            foreach (var n in Four)
            {
                var s = sim.Session(n);
                uint own = s.Log.Frontier(n);
                widest[n] = Math.Max(widest[n], own - Math.Min(s.HoldFrontier, own));
            }
            eachStep?.Invoke();
        });
        return widest;
    }

    /// <summary>Every node counts the ack of every other player: its hold is at most that ack.</summary>
    private static void AssertEveryAckCounted(MeshSimulation sim)
    {
        foreach (var n in Four)
        {
            var s = sim.Session(n);
            Assert.Equal(0, s.SilentDirectPathMask);
            foreach (var p in Four.Where(p => p != n))
                Assert.True(s.HoldFrontier <= s.CompensatedAck(p), $"node {n} holds at {s.HoldFrontier}, past player {p}'s ack {s.CompensatedAck(p)}");
        }
    }

    private static void AssertNobodyLostOrFixed(MeshSimulation sim)
    {
        foreach (var n in Four)
        {
            var s = sim.Session(n);
            Assert.False(s.CutOff, $"node {n} is cut off");
            Assert.False(s.CalledOff, $"node {n} called the match off");
            Assert.False(s.OutOfMatch, $"node {n} is out of the match");
            Assert.Equal(0, s.EverFrozenMask);
            foreach (var slot in Four) Assert.False(s.Log.IsFixed(slot), $"node {n} fixed slot {slot}");
        }
    }

    /// <summary>Every game stops at a frame some seconds ahead; every node then holds every slot up to it, and the records agree.</summary>
    private static void AssertAllReachTheEnd(MeshSimulation sim)
    {
        uint end = Four.Max(n => sim.Session(n).Log.Frontier(n)) + 300;
        foreach (var n in Four) sim.StopAfter(n, end);
        sim.RunUntil(() => Four.All(n => Four.All(slot => sim.ByIndex[n].LastHeld.GetValueOrDefault(slot) == end)), 15 * S, "every game reaching the end");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_dead_link_holds_no_longer_than_the_vanish_limit()
    {
        var sim = StartedAndPlaying(30 * S);
        var watch = new HoldWatch(sim, Four);
        sim.Run(200 * Ms, watch.Sample);
        sim.SetPair(1, 2, false);

        sim.Run(Vanish + 300 * Ms, watch.Sample);
        var gaps = WidestGaps(sim, 8 * S, watch.Sample);

        foreach (var n in Four)
            Assert.True(gaps[n] <= CarryGapFrames, $"node {n}'s hold trailed its own frontier by {gaps[n]} frames after the vanish limit");
        // The two ends held for the vanish limit, as before, and no longer; the other two never held.
        foreach (ushort n in new ushort[] { 1, 2 })
        {
            long still = watch.LongestStill(n);
            Assert.True(still >= Vanish - 300 * Ms && still <= Vanish + 200 * Ms, $"node {n}'s hold stood still for {still / 1000} ms");
        }
        foreach (ushort n in new ushort[] { 0, 3 })
            Assert.True(watch.LongestStill(n) <= 200 * Ms, $"node {n}'s hold stood still for {watch.LongestStill(n) / 1000} ms");
        // Only the dead path is marked silent, on both its ends.
        foreach (var n in Four)
            Assert.Equal(n switch { 1 => 1 << 2, 2 => 1 << 1, _ => 0 }, sim.Session(n).SilentDirectPathMask);
        AssertNobodyLostOrFixed(sim);
        AssertAllReachTheEnd(sim);
        AssertNobodyLostOrFixed(sim);
    }

    [Fact]
    public void A_one_way_dead_link_holds_only_the_deaf_end_and_only_to_the_limit()
    {
        var sim = StartedAndPlaying(30 * S);
        var watch = new HoldWatch(sim, Four);
        sim.Run(200 * Ms, watch.Sample);
        sim.LinkOf(2, 1).Up = false;   // node 1 hears nothing from node 2 directly; node 2 still hears node 1

        sim.Run(Vanish + 300 * Ms, watch.Sample);
        Assert.True(Silent(sim, 1, 2), "node 1 does not mark node 2's path silent");
        foreach (var n in Four)
            Assert.Equal(n == 1 ? 1 << 2 : 0, sim.Session(n).SilentDirectPathMask);
        var gaps = WidestGaps(sim, 8 * S, watch.Sample);

        foreach (var n in Four)
            Assert.True(gaps[n] <= CarryGapFrames, $"node {n}'s hold trailed its own frontier by {gaps[n]} frames after the vanish limit");
        long deaf = watch.LongestStill(1);
        Assert.True(deaf >= Vanish - 300 * Ms && deaf <= Vanish + 200 * Ms, $"node 1's hold stood still for {deaf / 1000} ms");
        foreach (ushort n in new ushort[] { 0, 2, 3 })
            Assert.True(watch.LongestStill(n) <= 200 * Ms, $"node {n}'s hold stood still for {watch.LongestStill(n) / 1000} ms");
        AssertNobodyLostOrFixed(sim);
        AssertAllReachTheEnd(sim);
    }

    [Fact]
    public void A_link_heard_again_counts_again()
    {
        var sim = StartedAndPlaying(10 * S);
        sim.SetPair(1, 2, false);
        sim.Run(5 * S);
        Assert.True(Silent(sim, 1, 2) && Silent(sim, 2, 1));

        sim.SetPair(1, 2, true);
        sim.Run(500 * Ms);
        AssertEveryAckCounted(sim);
        // And it is waited on again: a second outage holds both ends again, for the vanish limit.
        var watch = new HoldWatch(sim, [1, 2]);
        sim.Run(200 * Ms, watch.Sample);
        sim.SetPair(1, 2, false);
        sim.Run(Vanish + 1 * S, watch.Sample);
        foreach (ushort n in new ushort[] { 1, 2 })
            Assert.True(watch.LongestStill(n) >= Vanish - 300 * Ms, $"node {n}'s hold stood still for only {watch.LongestStill(n) / 1000} ms");
        sim.SetPair(1, 2, true);
        sim.Run(500 * Ms);
        AssertEveryAckCounted(sim);
        AssertNobodyLostOrFixed(sim);
        AssertAllReachTheEnd(sim);
    }

    [Fact]
    public void An_outage_under_the_limit_changes_nothing()
    {
        var sim = StartedAndPlaying(10 * S);
        var watch = new HoldWatch(sim, Four);
        sim.Run(200 * Ms, watch.Sample);
        sim.SetPair(1, 2, false);
        // Each end keeps counting the other's ack all through the outage, so its hold stands still for all of it.
        sim.Run(Vanish - 500 * Ms, () =>
        {
            watch.Sample();
            foreach (var n in Four) Assert.Equal(0, sim.Session(n).SilentDirectPathMask);
            Assert.True(sim.Session(1).HoldFrontier <= sim.Session(1).CompensatedAck(2), "node 1 stopped counting node 2's ack");
            Assert.True(sim.Session(2).HoldFrontier <= sim.Session(2).CompensatedAck(1), "node 2 stopped counting node 1's ack");
        });
        sim.SetPair(1, 2, true);
        sim.Run(500 * Ms, watch.Sample);

        foreach (ushort n in new ushort[] { 1, 2 })
            Assert.True(watch.LongestStill(n) >= Vanish - 800 * Ms, $"node {n}'s hold stood still for only {watch.LongestStill(n) / 1000} ms");
        AssertEveryAckCounted(sim);
        AssertNobodyLostOrFixed(sim);
        AssertAllReachTheEnd(sim);
    }

    [Fact]
    public void Nothing_changes_in_the_first_seconds_of_a_match()
    {
        var sim = new MeshSimulation(1);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(5 * S, () => AssertEveryAckCounted(sim));
        AssertNobodyLostOrFixed(sim);

        // A path on which nothing has been heard counts from the later of when it opened (the first step here, about
        // 40 ms before the start) and the start: a pair whose datagrams to each other are all lost is waited on for the
        // vanish limit from the start, then carried.
        var lost = new MeshSimulation(1);
        lost.Tamper = (from, to, datagram) => (from, to) is (1, 2) or (2, 1) ? null : datagram;
        lost.RunUntil(() => lost.AllStarted, 4 * S, "the start");
        lost.Run(Vanish - 300 * Ms, () =>
        {
            foreach (var (n, p) in new (ushort, ushort)[] { (1, 2), (2, 1) })
            {
                var s = lost.Session(n);
                Assert.Equal(0, s.SilentDirectPathMask);
                Assert.True(s.HoldFrontier <= s.CompensatedAck(p), $"node {n} stopped counting player {p}'s ack in the first seconds");
            }
        });
        lost.Run(600 * Ms);
        Assert.Equal(1 << 2, lost.Session(1).SilentDirectPathMask);
        Assert.Equal(1 << 1, lost.Session(2).SilentDirectPathMask);
        foreach (ushort n in new ushort[] { 1, 2 })
        {
            var s = lost.Session(n);
            Assert.True(s.Log.Frontier(n) - s.HoldFrontier <= CarryGapFrames, $"node {n} holds at {s.HoldFrontier}, its own frontier is {s.Log.Frontier(n)}");
        }
    }

    /// <summary>
    /// The paths open seconds before the start (the games are not ready yet), and no MeshInputs datagram is sent before
    /// it: no path is silent or carried in the start's first seconds, and every ack is counted.
    /// </summary>
    [Fact]
    public void Nothing_is_silent_or_carried_at_the_start()
    {
        var sim = new MeshSimulation(1, ready: _ => false);
        void Check()
        {
            foreach (var n in Four)
            {
                var s = sim.Session(n);
                Assert.True(s.SilentDirectPathMask == 0, $"node {n} marks paths {s.SilentDirectPathMask:b4} silent at {sim.Now / Ms} ms (started: {s.Started})");
                Assert.True(s.CarriedPlayerMask == 0, $"node {n} marks players {s.CarriedPlayerMask:b4} carried at {sim.Now / Ms} ms (started: {s.Started})");
                if (!s.Started) continue;
                foreach (var p in Four.Where(p => p != n))
                    Assert.True(s.HoldFrontier <= s.CompensatedAck(p), $"node {n} holds at {s.HoldFrontier}, past player {p}'s ack {s.CompensatedAck(p)}, at {sim.Now / Ms} ms");
            }
        }
        sim.Run(5 * S, Check);
        foreach (var n in Four)
        {
            Assert.Equal(MeshMode.Mesh, sim.Session(n).Mode);
            Assert.False(sim.Session(n).Started);
        }

        foreach (var n in Four) sim.SetReady(n, true);
        sim.RunUntil(() => { Check(); return sim.AllStarted; }, 4 * S, "the start");
        sim.Run(2 * S, Check);
        AssertNobodyLostOrFixed(sim);
    }

    /// <summary>
    /// The paths open seconds before the start, and node 2's MeshInputs never reach node 1: node 1 marks that path
    /// silent only once the vanish limit has passed since its start, not since the path opened.
    /// </summary>
    [Fact]
    public void A_path_without_inputs_from_the_start_is_silent_only_after_the_limit_from_the_start()
    {
        var sim = new MeshSimulation(1, ready: _ => false);
        sim.Tamper = (from, to, datagram) => (from, to) == (2, 1) && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshInputs ? null : datagram;
        sim.Run(5 * S);
        Assert.Equal(MeshMode.Mesh, sim.Session(1).Mode);
        foreach (var n in Four) sim.SetReady(n, true);
        sim.RunUntil(() => sim.Session(1).Started, 4 * S, "node 1's start");
        long startedAt = sim.Now;

        sim.Run(Vanish - 100 * Ms, () => Assert.False(Silent(sim, 1, 2), $"node 1 marks node 2's path silent {(sim.Now - startedAt) / Ms} ms after its start"));
        sim.Run(200 * Ms);
        Assert.Equal(1 << 2, sim.Session(1).SilentDirectPathMask);
    }

    [Fact]
    public void A_stale_ack_is_not_counted_when_a_path_is_heard_again_by_another_datagram()
    {
        byte[]? status = null;
        var sim = new MeshSimulation(1);
        sim.Tamper = (from, to, datagram) =>
        {
            if ((from, to) == (2, 1) && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshStatus) status = datagram;
            return datagram;
        };
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(10 * S);
        Assert.NotNull(status);

        sim.SetPair(1, 2, false);
        sim.Run(Vanish + 1 * S);
        var one = sim.Session(1);
        Assert.True(Silent(sim, 1, 2), "node 1 does not mark node 2's path silent");
        uint stale = one.CompensatedAck(2);
        Assert.True(one.Log.Frontier(1) - stale > 100, $"node 2's ack of node 1 ({stale}) is not stale");

        // One status datagram on the dead path, and no MeshInputs: the path is heard, but the ack held is still the old one.
        sim.Inject(1, 2, status!);
        void AssertStaleAckNotCounted()
        {
            Assert.True(Silent(sim, 1, 2), "a status datagram ended the silence the hold reads");
            Assert.Equal(stale, one.CompensatedAck(2));
            Assert.True(one.HoldFrontier > stale, $"node 1 holds at {one.HoldFrontier}, on node 2's stale ack {stale}");
            Assert.True(one.Log.Frontier(1) - one.HoldFrontier <= CarryGapFrames,
                $"node 1 holds at {one.HoldFrontier}, its own frontier is {one.Log.Frontier(1)}");
        }
        AssertStaleAckNotCounted();
        sim.Run(500 * Ms, AssertStaleAckNotCounted);

        // MeshInputs again: the ack is fresh and counts again.
        sim.SetPair(1, 2, true);
        sim.Run(500 * Ms);
        AssertEveryAckCounted(sim);
        AssertNobodyLostOrFixed(sim);
    }

    [Fact]
    public void Only_a_peer_still_in_contact_is_reported_carried()
    {
        // Silent, and not carried, sampled on every step: a dead node, a node that hears nobody, a 2 + 2 split.
        foreach (var (what, cut) in new (string, Action<MeshSimulation>)[]
        {
            ("a dead node", s => s.Kill(3)),
            ("a deaf node", s => s.SetInbound(3, false)),
            ("a split", s => { foreach (ushort a in new ushort[] { 0, 1 }) foreach (ushort b in new ushort[] { 2, 3 }) s.SetPair(a, b, false); }),
            // Its last 200 ms of inputs to node 0 are lost, then it dies: node 0 still gets those frames (and records)
            // through the others after the last ones it read directly, but nothing after its silence passed the limit.
            ("a dead node whose direct inputs were lost first", s =>
            {
                bool lossy = true;
                s.Tamper = (from, to, datagram) =>
                    lossy && (from, to) == (3, 0) && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshInputs ? null : datagram;
                s.Run(200 * Ms);
                lossy = false;
                s.Kill(3);
            }),
        })
        {
            var sim = StartedAndPlaying(10 * S);
            cut(sim);
            byte everSilent = 0;
            sim.Run(Vanish + 3 * S, () =>
            {
                foreach (var n in Four.Where(n => !sim.ByIndex[n].Killed))
                {
                    var s = sim.Session(n);
                    everSilent |= s.SilentDirectPathMask;
                    Assert.True(s.CarriedPlayerMask == 0, $"{what}: node {n} reports players {s.CarriedPlayerMask:b4} carried");
                }
            });
            Assert.True(everSilent != 0, $"{what}: no direct path was ever silent, so the test shows nothing");
        }

        // One cut link: its two ends report each other carried, and nobody else reports anything.
        var cutLink = StartedAndPlaying(10 * S);
        cutLink.SetPair(1, 2, false);
        cutLink.Run(Vanish + 300 * Ms);
        foreach (var n in Four)
            Assert.Equal(n switch { 1 => 1 << 2, 2 => 1 << 1, _ => 0 }, cutLink.Session(n).CarriedPlayerMask);
    }

    [Fact]
    public void A_node_cut_from_the_coordinator_takes_its_offset_through_a_peer()
    {
        const long ClockStep = 5 * Ms;   // node 3's clock moves forward (forward only: a reply's t1 is never in its future)

        // A peer offers its own offset: after the limit node 3 follows its clock's move through that route.
        var sim = StartedAndPlaying(10 * S);
        var three = sim.Session(3);
        sim.SetPair(0, 3, false);
        sim.Run(Vanish + 500 * Ms);
        Assert.Equal(0, three.ActingCoordinator);
        Assert.True(Silent(sim, 3, 0), "node 3 does not mark the coordinator's path silent");
        Assert.True(three.TryCoordinatorOffset(out var atCut));
        long truth = sim.ByIndex[0].ClockOffset - sim.ByIndex[3].ClockOffset;
        Assert.True(Math.Abs(atCut - truth) < 500, $"node 3's offset {atCut} is not the coordinator's {truth}");
        long stepped = three.EpochSteppedMicros;

        sim.ByIndex[3].ClockOffset += ClockStep;
        sim.Run(1 * S);
        Assert.True(three.TryCoordinatorOffset(out var after));
        Assert.True(Math.Abs(after - (truth - ClockStep)) < 500,
            $"node 3's offset is {after}: the frozen direct one is {atCut}, the coordinator's now {truth - ClockStep}");
        Assert.Equal(stepped, three.EpochSteppedMicros);   // the epoch follows the new offset by the slew, never in a step

        // No peer offers one (each reports its offset as not valid to node 3): the direct offset as it stood at the cut.
        var alone = new MeshSimulation(1);
        alone.Tamper = (from, to, datagram) =>
            to == 3 && from != 0 && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshTime
                ? P2PProtocol.Encode(P2PProtocol.DecodeMeshTime(datagram)! with { OffsetValid = false })
                : datagram;
        alone.RunUntil(() => alone.AllStarted, 4 * S, "the start");
        alone.Run(10 * S);
        var lone = alone.Session(3);
        alone.SetPair(0, 3, false);
        alone.Run(Vanish + 500 * Ms);
        Assert.Equal(0, lone.ActingCoordinator);
        Assert.True(Silent(alone, 3, 0), "node 3 does not mark the coordinator's path silent");
        Assert.True(lone.TryCoordinatorOffset(out var frozen));
        alone.ByIndex[3].ClockOffset += ClockStep;
        alone.Run(1 * S);
        Assert.True(lone.TryCoordinatorOffset(out var still));
        Assert.Equal(frozen, still);
    }
}
