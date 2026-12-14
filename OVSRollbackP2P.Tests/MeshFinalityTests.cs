using System.Diagnostics;
using OVS.Rollback.Core;
using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// Leaving and vanishing (spec "Leaving and vanishing"): only the coordinator fixes a slot's last real frame, every node
/// then predicts the same words from it, and no node ever tells its game a frame past the fix. Four players 0..3,
/// coordinator 0, 20 ms links, VanishMicros 2 s, unless a test says otherwise. Every test ends in AssertAgreement over
/// the whole run, the predicted frames after a fix included.
/// </summary>
public class MeshFinalityTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation StartedFour(int seed = 1, IReadOnlyList<ushort>? spectators = null)
    {
        var sim = new MeshSimulation(seed, spectators: spectators);
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        return sim;
    }

    private static readonly ushort[] Five = [0, 1, 2, 3, 4];

    private static MeshSimulation NewFive(int seed = 1) => new(seed, players: Five, teamSlots: 5);

    private static void RunUntilFrame(MeshSimulation sim, ushort node, uint frame) =>
        sim.RunUntil(() => sim.ByIndex[node].NextFrame > frame, 20 * S, $"node {node} reaching frame {frame}");

    private static bool FixedEverywhere(MeshSimulation sim, IEnumerable<ushort> nodes, int slot) =>
        nodes.All(n => sim.Session(n).Log.IsFixed(slot));

    [Fact]
    public void A_leaving_player_is_fixed_at_its_last_frame()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 2, 300);
        sim.Leave(2);
        uint last = sim.ByIndex[2].LeftFrame;
        Assert.InRange(last, 300u, 310u);

        sim.RunUntil(() => FixedEverywhere(sim, Four, 2), 500 * Ms, "slot 2 fixed on every node");
        foreach (var i in Four) Assert.Equal(last, sim.Session(i).Log.FixedAt(2));
        foreach (var i in Four) Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out of the match");

        sim.Run(3 * S);
        // The others were fed the shared rule's words past the fix.
        foreach (ushort i in new ushort[] { 0, 1, 3 })
            Assert.True(sim.ByIndex[i].Held.Keys.Count(k => k.Slot == 2 && k.Frame > last) >= 100, $"node {i} was fed too few predicted frames");
        sim.AssertAgreement();
    }

    /// <summary>
    /// Node 3 dies while its links deliver at different speeds: 3->1 in 20 ms, 3->2 in 45 ms, 3->0 in 70 ms (what is
    /// in flight at the kill is lost). Frames of slot 3 relayed by anyone else are lost until the receiver has frozen the
    /// slot, so no survivor heals another before the round (the coordinator, frozen first, then fetches what the reports
    /// name). So at the kill node 1 holds about three frames of slot 3 more than the coordinator and node 2 sits between
    /// them; and link 1->0 is slow (80 ms), so node 1's frozen report is the last to reach the coordinator. Only waiting
    /// for every report and taking the highest gets node 1's frames.
    /// </summary>
    /// <param name="heldAtFix">
    /// The frontier of slot 3 that counts for the fix, by node 0, 1, 2: the coordinator's as it froze the slot, the
    /// others' on the last step before the fix (they are frozen by then).
    /// </param>
    private static MeshSimulation KillScenario(int seed, double loss, out long killedAt, out uint fixedAt, out uint[] heldAtFix)
    {
        var sim = new MeshSimulation(seed);
        if (loss > 0) sim.ForEachLink(l => l.Loss = loss);
        sim.LinkOf(3, 2).MinDelay = sim.LinkOf(3, 2).MaxDelay = 45 * Ms;
        sim.LinkOf(3, 0).MinDelay = sim.LinkOf(3, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(1, 0).MinDelay = sim.LinkOf(1, 0).MaxDelay = 80 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 3 && to != 3 && !sim.Session(to).Log.IsFrozen(3) ? WithoutSlot(datagram, 3) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(3 * S);

        sim.Kill(3);
        killedAt = sim.Now;
        var held = new uint[3];
        bool coordinatorFroze = false;
        sim.RunUntil(() =>
        {
            if (sim.Session(0).Log.IsFixed(3)) return true;
            // The coordinator's own as it froze (it then fetches what the reports name); the others' as they stand frozen.
            if (!coordinatorFroze) held[0] = sim.Session(0).Log.Frontier(3);
            coordinatorFroze = sim.Session(0).Log.IsFrozen(3);
            for (ushort i = 1; i < 3; i++) held[i] = sim.Session(i).Log.Frontier(3);
            return false;
        }, Vanish + 2 * S, "the fix of slot 3");
        fixedAt = sim.Session(0).Log.FixedAt(3);
        heldAtFix = held;
        return sim;
    }

    private static byte[] WithoutSlot(byte[] datagram, int slot)
    {
        if (P2PProtocol.KindOf(datagram) != P2PMessageKind.MeshInputs) return datagram;
        var m = P2PProtocol.DecodeMeshInputs(datagram)!;
        return P2PProtocol.Encode(m with { Runs = m.Runs.Where(r => r.Slot != slot).ToList() });
    }

    [Fact]
    public void A_killed_node_is_frozen_then_fixed_at_the_highest_frame_anyone_holds()
    {
        var sim = KillScenario(1, 0, out var killedAt, out var fixedAt, out var held);
        long took = sim.Now - killedAt;

        // The scenario itself: node 1 holds the most, node 2 less, the coordinator least.
        Assert.True(held[1] > held[2] && held[2] > held[0], $"the frontiers at the fix were not distinct: {string.Join(", ", held)}");
        Assert.Equal(held[1], fixedAt);
        Assert.InRange(took, Vanish, Vanish + 1 * S);

        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 2], 3), 500 * Ms, "slot 3 fixed on the survivors");
        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            Assert.Equal(fixedAt, sim.Session(i).Log.FixedAt(3));
            Assert.False(sim.Session(i).OutOfMatch);
            Assert.True(sim.ByIndex[i].Held.Keys.Count(k => k.Slot == 3 && k.Frame > fixedAt) >= 100, $"node {i} was fed too few predicted frames");
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void Loss_does_not_break_a_vanish()
    {
        for (int seed = 1; seed <= 20; seed++)
        {
            var sim = KillScenario(seed, 0.10, out var killedAt, out var fixedAt, out var held);
            uint highest = held.Max();
            Assert.True(fixedAt == highest, $"seed {seed}: fixed at {fixedAt}, the highest frame held was {highest}");
            Assert.True(sim.Now - killedAt <= Vanish + 1 * S, $"seed {seed}: the fix took {(sim.Now - killedAt) / 1000} ms");
            sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on the survivors");
            sim.Run(3 * S);
            sim.AssertAgreement();
        }
    }

    [Fact]
    public void A_frame_that_arrives_after_the_freeze_is_not_taken()
    {
        var sim = StartedFour();
        sim.Run(3 * S);
        sim.Kill(3);
        sim.RunUntil(() => sim.Session(0).ReportsFrozen(2, 3, out _), Vanish + 1 * S, "node 2 reporting slot 3 frozen");
        Assert.False(sim.Session(2).Log.IsFixed(3), "node 2 had the fix before the late frame could be released");

        uint held = sim.Session(2).Log.Frontier(3);
        uint highest = new ushort[] { 0, 1, 2 }.Max(i => sim.Session(i).Log.Frontier(3));
        // A datagram node 3 sent before it died, delayed on the way: the next five frames of slot 3.
        var late = new uint[5];
        for (int i = 0; i < late.Length; i++) late[i] = MeshSimulation.InputPatternWord(3, held + 1 + (uint)i);
        var datagram = P2PProtocol.Encode(new MeshInputsMessage(MeshSimulation.MatchHash, 3, new uint[4], 0,
            [new MeshRun(3, 0, held + 1, late)]));
        sim.Inject(2, 3, datagram);
        Assert.Equal(held, sim.Session(2).Log.Frontier(3));

        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on the survivors");
        Assert.Equal(highest, sim.Session(0).Log.FixedAt(3));
        sim.Run(3 * S);
        sim.AssertAgreement();
    }

    /// <summary>
    /// Five players: node 3 never gets a beacon (every one sent to it is lost), so it never freezes slot 4 and never
    /// reports it, while it is heard as before. VanishMicros into the round it is frozen in turn (three players are left
    /// in contact without it) and both slots are fixed.
    /// </summary>
    [Fact]
    public void A_node_that_never_reports_frozen_is_frozen_too()
    {
        var sim = NewFive();
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        sim.Tamper = (_, to, datagram) => to == 3 && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshBeacon ? null : datagram;
        sim.Kill(4);

        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 2], 4) && FixedEverywhere(sim, [0, 1, 2], 3), 3 * Vanish, "slots 3 and 4 fixed on nodes 0 to 2");
        foreach (int slot in new[] { 3, 4 })
            foreach (ushort i in new ushort[] { 1, 2 })
                Assert.Equal(sim.Session(0).Log.FixedAt(slot), sim.Session(i).Log.FixedAt(slot));
        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 1, 2 })
        {
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out");
            Assert.False(sim.Session(i).CalledOff, $"node {i} called the match off");
        }
        // Node 3 never hears the fixes: its game was told its own frames past the fix of slot 3.
        sim.AssertAgreement(3);
    }

    /// <param name="sendsOnly">
    /// True: node 2 stops receiving but still sends: it finds itself cut off and steps down, so it is not a clean leaver.
    /// False: all its links go down (it vanishes as well). Either way two are left in contact: called off.
    /// </param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_node_that_never_reports_frozen_with_four_is_called_off(bool sendsOnly)
    {
        var sim = StartedFour();
        sim.Run(3 * S);
        sim.Kill(3);
        sim.Run(5 * Ms);
        if (sendsOnly) sim.SetInbound(2, false);
        else sim.SetNodeLinks(2, false);

        sim.RunUntil(() => sim.Session(0).CalledOff && sim.Session(1).CalledOff && sim.Session(2).CutOff, 3 * Vanish,
            "the match called off on nodes 0 and 1, node 2 cut off");
        sim.Run(1 * S);
        foreach (ushort i in new ushort[] { 0, 1 })
            foreach (int slot in new[] { 2, 3 })
                Assert.False(sim.Session(i).Log.IsFixed(slot), $"node {i} fixed slot {slot}");
        // Nothing was fixed: what each held before leaving the match is compared.
        sim.AssertAgreement();
    }

    [Fact]
    public void A_node_fixed_without_asking_is_out()
    {
        var sim = StartedFour();
        sim.Run(2 * S);
        sim.SetOutbound(1, false);   // node 1 still receives
        long cut = sim.Now;

        sim.RunUntil(() => sim.Session(1).OutOfMatch, Vanish + 1 * S, "node 1 out of the match");
        Assert.True(sim.Now - cut >= Vanish, "node 1 was out before the vanish time");
        var log = sim.Session(1).Log;
        Assert.True(log.IsFixed(1));
        Assert.True(log.FixedAt(1) < log.Frontier(1), $"fixed at {log.FixedAt(1)}, frontier {log.Frontier(1)}");

        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 2, 3 })
        {
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out");
            Assert.Equal(log.FixedAt(1), sim.Session(i).Log.FixedAt(1));
        }
        sim.AssertAgreement(1);
    }

    [Fact]
    public void Own_frames_offered_after_a_leave_are_not_published()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 2, 300);
        sim.Leave(2);
        uint last = sim.ByIndex[2].LeftFrame;
        var node2 = sim.ByIndex[2];

        // What its engine would go on producing for a silent local game: one predicted word per frame, for 60 frames.
        uint next = last + 1;
        long nextAt = sim.Now;
        uint passed = 0;
        sim.Run(2 * S, () =>
        {
            if (next <= last + 60 && sim.Now >= nextAt)
            {
                sim.Session(2).LocalInputs(next, [InputPredictor.Predict(MeshSimulation.InputPatternWord(2, last), next - last)], sim.Local(node2));
                next++;
                nextAt += MeshSimulation.FrameMicros;
            }
            foreach (var i in Four) passed = Math.Max(passed, sim.Session(i).Log.Frontier(2));
        });

        Assert.True(next > last + 60);
        Assert.True(passed == last, $"a frontier of slot 2 reached {passed}, past the leave at {last}");
        foreach (var i in Four) Assert.Equal(last, sim.Session(i).Log.FixedAt(2));
        Assert.False(sim.Session(2).OutOfMatch);
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_coordinator_whose_game_left_keeps_coordinating()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 0, 200);
        sim.Leave(0);
        uint last0 = sim.ByIndex[0].LeftFrame;
        sim.RunUntil(() => FixedEverywhere(sim, Four, 0), 500 * Ms, "slot 0 fixed from the coordinator's beacons");
        foreach (var i in Four) Assert.Equal(last0, sim.Session(i).Log.FixedAt(0));
        Assert.False(sim.Session(0).OutOfMatch);

        sim.Run(3 * S);
        sim.Leave(2);
        uint last2 = sim.ByIndex[2].LeftFrame;
        sim.RunUntil(() => FixedEverywhere(sim, Four, 2), 500 * Ms, "slot 2 fixed by the coordinator");
        foreach (var i in Four) Assert.Equal(last2, sim.Session(i).Log.FixedAt(2));
        Assert.False(sim.Session(0).AllPlayersFixed);

        sim.Run(1 * S);
        sim.Leave(1);
        sim.Run(300 * Ms);
        Assert.False(sim.Session(0).AllPlayersFixed);
        sim.Leave(3);
        sim.RunUntil(() => sim.Session(0).AllPlayersFixed, 500 * Ms, "the coordinator reporting every player fixed");
        sim.Run(1 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void The_coordinator_exiting_fixes_its_own_slot()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 0, 200);
        sim.Exit(0);
        uint last0 = sim.ByIndex[0].LeftFrame;
        sim.Run(1_100 * Ms);
        Assert.True(sim.ByIndex[0].Stopped);
        foreach (ushort i in new ushort[] { 1, 2, 3 })
            Assert.Equal(last0, sim.Session(i).Log.FixedAt(0));

        var before = new ushort[] { 1, 2, 3 }.ToDictionary(i => i, i => sim.ByIndex[i].Held.Count);
        sim.Run(5 * S);
        foreach (ushort i in new ushort[] { 1, 2, 3 })
        {
            Assert.True(sim.ByIndex[i].Held.Count > before[i] + 4 * 250, $"node {i} stopped being fed");
            Assert.False(sim.Session(i).OutOfMatch);
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void Everything_fixed_is_reported()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 0, 200);
        foreach (ushort i in new ushort[] { 3, 1, 2, 0 })
        {
            Assert.False(sim.Session(0).AllPlayersFixed);
            sim.Leave(i);
            sim.Run(700 * Ms);
        }
        sim.RunUntil(() => sim.Sessions.All(s => s.AllPlayersFixed), 500 * Ms, "every session reporting every player fixed");
        foreach (var i in Four)
        {
            Assert.Equal(sim.ByIndex[i].LeftFrame, sim.Session(0).Log.FixedAt(i));
            Assert.False(sim.Session(i).OutOfMatch);
        }
        sim.AssertAgreement();
    }

    [Fact]
    public void A_leave_for_a_frozen_slot_changes_nothing()
    {
        // The coordinator gets slot 3 only directly, and that link goes down 60 ms before node 3's others: it holds
        // less of slot 3 than nodes 1 and 2 when the round starts.
        var sim = new MeshSimulation(1);
        sim.Tamper = (from, to, datagram) =>
            from != 3 && to != 3 && !sim.Session(to).Log.IsFrozen(3) ? WithoutSlot(datagram, 3) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(2_500 * Ms);
        sim.LinkOf(3, 0).Up = false;
        sim.Run(60 * Ms);
        sim.SetOutbound(3, false);   // node 3 still receives: the coordinator freezes its slot from silence
        sim.RunUntil(() => sim.Session(0).Log.IsFrozen(3), Vanish + 1 * S, "the freeze of slot 3");
        Assert.False(sim.Session(0).Log.IsFixed(3));

        // Leaves of slot 3, forwarded by node 1, arrive while the round runs: one naming an earlier frame, one naming
        // exactly what the coordinator holds (which it could fix at once if it took leaves for a frozen slot).
        uint own = sim.Session(0).Log.Frontier(3);
        uint early = own - 10;
        sim.Inject(0, 1, P2PProtocol.Encode(new MeshLeaveMessage(MeshSimulation.MatchHash, 3, early)));
        sim.Inject(0, 1, P2PProtocol.Encode(new MeshLeaveMessage(MeshSimulation.MatchHash, 3, own)));
        Assert.False(sim.Session(0).Log.IsFixed(3), "a leave fixed a frozen slot");
        Assert.False(sim.Session(0).LeavePending(3), "a leave for a frozen slot is pending");

        uint highest = 0;
        sim.RunUntil(() =>
        {
            if (sim.Session(0).Log.IsFixed(3)) return true;
            highest = new ushort[] { 0, 1, 2 }.Max(i => sim.Session(i).Log.Frontier(3));
            return false;
        }, 1 * S, "the fix of slot 3");
        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 2], 3), 500 * Ms, "slot 3 fixed on nodes 0 to 2");
        uint fixedAt = sim.Session(0).Log.FixedAt(3);
        Assert.True(fixedAt > own, $"fixed at {fixedAt}, the coordinator held {own} at the freeze");
        Assert.Equal(highest, fixedAt);

        // And a leave for a slot already fixed changes nothing either.
        sim.Inject(0, 2, P2PProtocol.Encode(new MeshLeaveMessage(MeshSimulation.MatchHash, 3, fixedAt + 20)));
        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 1, 2 }) Assert.Equal(fixedAt, sim.Session(i).Log.FixedAt(3));
        Assert.True(sim.Session(3).OutOfMatch);
        sim.AssertAgreement(3);
    }

    [Fact]
    public void A_spectator_that_is_silent_does_not_delay_a_fix()
    {
        const ushort spectator = 8888;
        var sim = StartedFour(spectators: [spectator]);
        sim.RunUntil(() => sim.Session(spectator).Started, 3 * S, "the spectator's start");
        sim.Run(2 * S);
        sim.SetOutbound(spectator, false);   // it still receives, but nobody hears from it again
        sim.Run(1 * S);

        sim.Kill(3);
        long killedAt = sim.Now;
        sim.RunUntil(() => sim.Session(0).Log.IsFixed(3), Vanish + 1 * S, "the fix of slot 3");
        Assert.True(sim.Now - killedAt >= Vanish);
        sim.Run(3 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void The_freeze_mask_shows_on_every_node_and_clears_at_the_fix()
    {
        ushort[] survivors = [0, 1, 2];
        var sim = StartedFour();
        sim.Run(3 * S);
        foreach (var i in survivors) Assert.Equal(0, sim.Session(i).FreezeMask);
        sim.Kill(3);

        var seen = new HashSet<ushort>();
        sim.RunUntil(() =>
        {
            foreach (var i in survivors)
                if ((sim.Session(i).FreezeMask & 0x08) != 0 && !sim.Session(i).Log.IsFixed(3)) seen.Add(i);
            return FixedEverywhere(sim, survivors, 3);
        }, Vanish + 2 * S, "slot 3 fixed on the survivors");
        Assert.Equal(survivors, seen.Order());

        sim.Run(300 * Ms);
        foreach (var i in survivors) Assert.Equal(0, sim.Session(i).FreezeMask);
        sim.Run(2 * S);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_fixed_slot_is_reported_with_its_frame()
    {
        var sim = StartedFour();
        RunUntilFrame(sim, 2, 300);
        foreach (var i in Four) Assert.False(sim.Session(i).TryGetFixed(2, out _));
        sim.Leave(2);
        uint last = sim.ByIndex[2].LeftFrame;

        sim.RunUntil(() => Four.All(i => sim.Session(i).TryGetFixed(2, out _)), 500 * Ms, "slot 2 reported fixed on every node");
        foreach (var i in Four)
        {
            var session = sim.Session(i);
            Assert.True(session.TryGetFixed(2, out var frame));
            Assert.Equal(last, frame);
            foreach (int slot in new[] { 0, 1, 3, -1, 4, 9 })
            {
                Assert.False(session.TryGetFixed(slot, out var none), $"node {i}: slot {slot} reported fixed");
                Assert.Equal(0u, none);
            }
        }
        sim.Run(2 * S);
        sim.AssertAgreement();
    }

    /// <summary>
    /// Node 3 dies while a spectator (8888) gets its frames 50 ms sooner than every player: the spectator holds more of
    /// slot 3 than any player. Returns the time from the kill to the coordinator's fix.
    /// </summary>
    private static MeshSimulation SpectatorAheadScenario(bool withSpectator, out long tookMicros)
    {
        var sim = withSpectator ? StartedFour(spectators: [8888]) : StartedFour();
        foreach (ushort to in new ushort[] { 0, 1, 2 }) sim.LinkOf(3, to).MinDelay = sim.LinkOf(3, to).MaxDelay = 70 * Ms;
        if (withSpectator) sim.RunUntil(() => sim.Session(8888).Started, 3 * S, "the spectator's start");
        sim.Run(3 * S);
        sim.Kill(3);
        long killedAt = sim.Now;
        sim.RunUntil(() => sim.Session(0).Log.IsFixed(3), Vanish + 2 * S, "the fix of slot 3");
        tookMicros = sim.Now - killedAt;
        return sim;
    }

    private static void AssertFedPastTheFix(MeshSimulation sim, IEnumerable<ushort> nodes, int slot)
    {
        uint fixedAt = sim.Session(0).Log.FixedAt(slot);
        foreach (var i in nodes)
        {
            Assert.Equal(fixedAt, sim.Session(i).Log.FixedAt(slot));
            Assert.True(sim.Session(i).Log.Frontier(slot) == fixedAt, $"node {i} holds slot {slot} to {sim.Session(i).Log.Frontier(slot)}, fixed at {fixedAt}");
            Assert.True(sim.ByIndex[i].Held.Keys.Count(k => k.Slot == slot && k.Frame > fixedAt) >= 100, $"node {i} was not fed slot {slot} past the fix");
        }
    }

    /// <param name="aheadIsPlayer">
    /// False: a spectator holds the most of slot 3. True: node 1 does, reports it, and dies right after, before the
    /// coordinator could fetch those frames from it.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fix_never_names_a_frame_the_coordinator_lacks(bool aheadIsPlayer)
    {
        if (!aheadIsPlayer)
        {
            var spectated = SpectatorAheadScenario(true, out _);
            Assert.True(spectated.Session(8888).Log.Frontier(3) > spectated.Session(0).Log.FixedAt(3),
                "the scenario did not put the spectator ahead of the fix");
            spectated.Run(3 * S);
            AssertFedPastTheFix(spectated, [0, 1, 2], 3);
            spectated.AssertAgreement(8888);
            return;
        }

        // Five players, so the match goes on without nodes 3 and 1. Node 1 gets slot 3 in 20 ms, node 2 in 45 ms, the
        // coordinator (and node 4) in 70 ms: each holds less than the one before.
        var sim = NewFive();
        sim.LinkOf(3, 0).MinDelay = sim.LinkOf(3, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(3, 4).MinDelay = sim.LinkOf(3, 4).MaxDelay = 70 * Ms;
        sim.LinkOf(3, 2).MinDelay = sim.LinkOf(3, 2).MaxDelay = 45 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 3 && to != 3 && !sim.Session(to).Log.IsFrozen(3) ? WithoutSlot(datagram, 3) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(3 * S);
        sim.Kill(3);
        uint coordinatorAtKill = sim.Session(0).Log.Frontier(3);
        uint reported = 0;
        sim.RunUntil(() => sim.Session(0).ReportsFrozen(1, 3, out reported), Vanish + 1 * S, "node 1 reporting slot 3 frozen");
        sim.Kill(1);
        Assert.True(reported > sim.Session(0).Log.Frontier(3), "the coordinator already held what node 1 reported");

        sim.RunUntil(() => FixedEverywhere(sim, [0, 2, 4], 3), 3 * Vanish, "slot 3 fixed on nodes 0, 2 and 4");
        Assert.True(sim.Session(0).Log.FixedAt(3) < reported);
        // Node 2's frames past what the coordinator had are part of the fix: it fetched them before fixing.
        Assert.True(sim.Session(0).Log.FixedAt(3) > coordinatorAtKill, $"fixed at {sim.Session(0).Log.FixedAt(3)}, the coordinator held {coordinatorAtKill}");
        sim.Run(3 * S);
        AssertFedPastTheFix(sim, [0, 2, 4], 3);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_spectator_ahead_at_a_vanish_is_out()
    {
        var sim = SpectatorAheadScenario(true, out var took);
        SpectatorAheadScenario(false, out var tookWithout);
        // The spectator does not count in the round; it only relays: node 3's last record, lost in flight on node 3's slow
        // direct links, reaches the coordinator in the spectator's table up to a status interval (250 ms) and a trip later,
        // and a newer record by any route is contact.
        Assert.True(took <= tookWithout + 300 * Ms, $"the fix took {took / 1000} ms with the spectator, {tookWithout / 1000} ms without");

        sim.Run(1 * S);
        Assert.True(sim.Session(8888).OutOfMatch, "the spectator that was ahead is still in");
        foreach (ushort i in new ushort[] { 0, 1, 2 }) Assert.False(sim.Session(i).OutOfMatch);
        sim.Run(2 * S);
        sim.AssertAgreement(8888);
    }

    [Fact]
    public void A_carried_player_reports_frozen_and_stays_in()
    {
        var sim = new MeshSimulation(1);
        sim.SetPair(0, 3, false);   // carried: node 3's report reaches the coordinator only in another node's table
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        sim.Kill(2);

        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 3], 2), Vanish + 2 * S, "slot 2 fixed on the survivors");
        sim.Run(3 * S);
        foreach (ushort i in new ushort[] { 0, 1, 3 })
        {
            Assert.False(sim.Session(i).OutOfMatch, $"node {i} is out");
            Assert.False(sim.Session(i).Log.IsFrozen(3) || sim.Session(i).Log.IsFixed(3), $"node {i} froze or fixed slot 3");
        }
        AssertFedPastTheFix(sim, [0, 1, 3], 2);
        sim.AssertAgreement();
    }

    /// <summary>
    /// Node 2 gets slot 3 50 ms sooner than the others, its game has been paused for a second, and it goes silent (it
    /// still receives) as node 3 dies: both vanish, node 2 does not count in slot 3's round, and slot 3 is fixed below
    /// what node 2 handed its engine. Its own slot is fixed at exactly its frontier, so only the new rule finds it.
    /// </summary>
    [Fact]
    public void A_node_that_handed_on_a_frame_past_a_fix_with_four_is_called_off()
    {
        var sim = new MeshSimulation(1);
        sim.LinkOf(3, 0).MinDelay = sim.LinkOf(3, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(3, 1).MinDelay = sim.LinkOf(3, 1).MaxDelay = 70 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 3 && to != 3 && !sim.Session(to).Log.IsFrozen(3) ? WithoutSlot(datagram, 3) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(2 * S);
        sim.StopAfter(2, sim.ByIndex[2].NextFrame - 1);
        sim.Run(1 * S);
        sim.Kill(3);
        sim.SetOutbound(2, false);

        // Two players lost together leave two in contact: called off, nothing fixed. Node 2 still receives the beacon.
        sim.RunUntil(() => new ushort[] { 0, 1, 2 }.All(i => sim.Session(i).CalledOff), Vanish + 1 * S, "the match called off on nodes 0 to 2");
        sim.Run(1 * S);
        foreach (ushort i in new ushort[] { 0, 1, 2 })
            foreach (int slot in new[] { 2, 3 })
                Assert.False(sim.Session(i).Log.IsFixed(slot), $"node {i} fixed slot {slot}");
        sim.AssertAgreement();
    }

    /// <summary>The same with five players (node 4 gets slot 3 as late as the coordinator): three are left, so both are fixed.</summary>
    [Fact]
    public void A_node_that_handed_on_a_frame_past_a_fix_is_out()
    {
        var sim = NewFive();
        sim.LinkOf(3, 0).MinDelay = sim.LinkOf(3, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(3, 1).MinDelay = sim.LinkOf(3, 1).MaxDelay = 70 * Ms;
        sim.LinkOf(3, 4).MinDelay = sim.LinkOf(3, 4).MaxDelay = 70 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 3 && to != 3 && !sim.Session(to).Log.IsFrozen(3) ? WithoutSlot(datagram, 3) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(2 * S);
        sim.StopAfter(2, sim.ByIndex[2].NextFrame - 1);
        sim.Run(1 * S);
        sim.Kill(3);
        sim.SetOutbound(2, false);

        sim.RunUntil(() => sim.Session(2).Log.IsFixed(3) && sim.Session(2).Log.IsFixed(2), 3 * Vanish, "slots 2 and 3 fixed on node 2");
        var log2 = sim.Session(2).Log;
        Assert.Equal(log2.Frontier(2), log2.FixedAt(2));   // its own slot: not below its frontier
        // The scenario: node 2 holds (and handed on) slot 3 past its fix; a contiguous run is kept as it was.
        Assert.True(log2.Frontier(3) > log2.FixedAt(3), $"node 2 holds slot 3 to {log2.Frontier(3)}, fixed at {log2.FixedAt(3)}");
        Assert.True(sim.Session(2).OutOfMatch, "node 2 handed on frames of slot 3 past the fix and is still in");
        sim.Run(2 * S);
        foreach (ushort i in new ushort[] { 0, 1, 4 }) Assert.False(sim.Session(i).OutOfMatch);
        sim.AssertAgreement(2);
    }

    /// <summary>
    /// Node 2 exits (its node stops 1 s after the leave) while its frames never arrive. The leave stays pending until
    /// the vanish limit has passed since it was first seen, then a freeze round for slot 2 settles it below its frame:
    /// about 1 s before node 2's silence would reach the limit.
    /// </summary>
    [Fact]
    public void A_leave_whose_frames_never_arrive_is_settled_by_its_own_round()
    {
        var sim = StartedFour();
        sim.Run(3 * S);
        // From here every input datagram node 2 sends is lost; its other datagrams (status, leave) still arrive.
        sim.Tamper = (from, _, datagram) => from == 2 && P2PProtocol.KindOf(datagram) == P2PMessageKind.MeshInputs ? null : datagram;
        sim.Run(300 * Ms);
        sim.Exit(2);
        long left = sim.Now;
        uint last = sim.ByIndex[2].LeftFrame;
        sim.Run(500 * Ms);
        Assert.True(sim.Session(0).LeavePending(2), "the coordinator does not hold the leave as pending");
        Assert.False(sim.Session(0).Log.IsFixed(2));
        Assert.True(sim.Session(0).Log.Frontier(2) < last);

        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 3], 2), 2 * Vanish, "slot 2 fixed on the survivors");
        Assert.True(sim.Now - left < Vanish + 500 * Ms, $"fixed {(sim.Now - left) / 1000} ms after the leave: not by the leave's own round");
        Assert.True(sim.Session(0).Log.FixedAt(2) < last);
        sim.Run(3 * S);
        AssertFedPastTheFix(sim, [0, 1, 3], 2);
        // Node 2's game was told its frames up to the leave, past the fix: it is out (it exited anyway).
        sim.AssertAgreement(2);
    }

    [Fact]
    public void A_leave_waits_for_its_frames()
    {
        var sim = new MeshSimulation(1);
        // Node 2's frames reach the coordinator only on the direct link, 300 ms late; its leave arrives forwarded in 40 ms.
        sim.LinkOf(2, 0).MinDelay = sim.LinkOf(2, 0).MaxDelay = 300 * Ms;
        sim.Tamper = (from, to, datagram) =>
            to == 0 && from != 2 && !sim.Session(0).Log.IsFixed(2) ? WithoutSlot(datagram, 2) : datagram;
        sim.RunUntil(() => sim.AllStarted, 3 * S, "the start");
        sim.Run(3 * S);
        sim.Leave(2);
        uint last = sim.ByIndex[2].LeftFrame;

        sim.RunUntil(() => sim.Session(0).LeavePending(2), 200 * Ms, "the leave reaching the coordinator");
        Assert.False(sim.Session(0).Log.IsFixed(2));
        Assert.True(sim.Session(0).Log.Frontier(2) < last, "the coordinator already held the leaver's frames");

        sim.RunUntil(() => sim.Session(0).Log.IsFixed(2), 1 * S, "the fix of slot 2");
        Assert.Equal(last, sim.Session(0).Log.FixedAt(2));
        sim.RunUntil(() => FixedEverywhere(sim, Four, 2), 500 * Ms, "slot 2 fixed everywhere");
        sim.Run(3 * S);
        AssertFedPastTheFix(sim, [0, 1, 3], 2);
        sim.AssertAgreement();
    }

    /// <summary>
    /// Beyond R1 to R6: a liveness backstop. Node 3 is carried to the coordinator (link 0-3 down) and is the only node
    /// that got node 2's last frames (2->3 in 20 ms, 2->0 and 2->1 in 70 ms, relays lost until frozen). Node 2 dies:
    /// node 3 reports more of slot 2 than anyone else holds, and the coordinator cannot fetch it (no path to node 3,
    /// node 1 is frozen below it). Without the backstop the round waits forever and slot 2 is never fed again; with it,
    /// after VanishMicros node 3 is frozen and stops counting, slot 2 is fixed at what the coordinator holds, and node 3
    /// (which handed its engine frames past that) is out.
    /// </summary>
    [Fact]
    public void A_report_the_coordinator_cannot_fetch_with_four_is_called_off()
    {
        var sim = new MeshSimulation(1);
        sim.SetPair(0, 3, false);
        sim.LinkOf(2, 0).MinDelay = sim.LinkOf(2, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(2, 1).MinDelay = sim.LinkOf(2, 1).MaxDelay = 70 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 2 && to != 2 && !sim.Session(to).Log.IsFrozen(2) ? WithoutSlot(datagram, 2) : datagram;
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        sim.Kill(2);

        sim.RunUntil(() => sim.Session(0).ReportsFrozen(3, 2, out _), Vanish + 1 * S, "node 3 reporting slot 2 frozen");
        // Dropping node 3 as well would leave two: the backstop calls the match off instead, and nothing is fixed.
        sim.RunUntil(() => new ushort[] { 0, 1, 3 }.All(i => sim.Session(i).CalledOff), 3 * Vanish, "the match called off on nodes 0, 1 and 3");
        sim.Run(1 * S);
        foreach (ushort i in new ushort[] { 0, 1, 3 }) Assert.False(sim.Session(i).Log.IsFixed(2), $"node {i} fixed slot 2");
        sim.AssertAgreement();
    }

    /// <summary>The same with five players (node 4 gets slot 2 as late as the coordinator): three are left without node 3, so it is dropped.</summary>
    [Fact]
    public void A_report_the_coordinator_cannot_fetch_drops_its_node()
    {
        var sim = NewFive();
        sim.SetPair(0, 3, false);
        sim.LinkOf(2, 0).MinDelay = sim.LinkOf(2, 0).MaxDelay = 70 * Ms;
        sim.LinkOf(2, 1).MinDelay = sim.LinkOf(2, 1).MaxDelay = 70 * Ms;
        sim.LinkOf(2, 4).MinDelay = sim.LinkOf(2, 4).MaxDelay = 70 * Ms;
        sim.Tamper = (from, to, datagram) =>
            from != 2 && to != 2 && !sim.Session(to).Log.IsFrozen(2) ? WithoutSlot(datagram, 2) : datagram;
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        sim.Kill(2);

        uint reported = 0;
        sim.RunUntil(() => sim.Session(0).ReportsFrozen(3, 2, out reported), Vanish + 1 * S, "node 3 reporting slot 2 frozen");
        sim.RunUntil(() => FixedEverywhere(sim, [0, 1, 4], 2), 3 * Vanish, "slot 2 fixed on nodes 0, 1 and 4");
        Assert.True(sim.Session(0).Log.FixedAt(2) < reported, $"fixed at {sim.Session(0).Log.FixedAt(2)}, node 3 reported {reported}");
        sim.RunUntil(() => sim.Session(3).OutOfMatch, 3 * Vanish, "node 3 out of the match");
        sim.Run(3 * S);
        AssertFedPastTheFix(sim, [0, 1, 4], 2);
        foreach (ushort i in new ushort[] { 0, 1, 4 }) Assert.False(sim.Session(i).OutOfMatch);
        sim.AssertAgreement(3);
    }

    /// <summary>The coordinator hears nothing from node 3 directly, but its frames arrive through the others: not a vanish.</summary>
    [Fact]
    public void A_player_carried_to_the_coordinator_is_not_vanished()
    {
        var sim = new MeshSimulation(1);
        sim.SetPair(0, 3, false);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        Assert.Equal(MeshMode.Mesh, sim.Session(0).Mode);
        sim.Run(3 * Vanish);
        foreach (var i in Four)
            foreach (var slot in Four)
                Assert.False(sim.Session(i).Log.IsFrozen(slot) || sim.Session(i).Log.IsFixed(slot), $"node {i} froze or fixed slot {slot}");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_wrong_epoch_fails_fast()
    {
        var sim = new MeshSimulation(7, ready: _ => false);   // no game is ready, so the coordinator never starts
        sim.Run(300 * Ms);   // clock exchanges have completed
        Assert.False(sim.Session(1).Started);

        // A beacon from the coordinator that says the match started three hours ago.
        long coordinatorNow = sim.Local(sim.ByIndex[0]);
        var beacon = new MeshBeaconMessage(MeshSimulation.MatchHash, 0, 1_000, MeshModes.Mesh, true,
            coordinatorNow - 3L * 3600 * S, MeshBeaconMessage.NoPing, 0, []);
        sim.Inject(1, 0, P2PProtocol.Encode(beacon));

        var watch = Stopwatch.StartNew();
        var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => sim.Run(1 * S));
        watch.Stop();
        Assert.Contains("seed 7", failure.Message);
        Assert.Contains("wrong epoch", failure.Message);
        Assert.True(watch.ElapsedMilliseconds < 1_000, $"the failure took {watch.ElapsedMilliseconds} ms");
    }
}
