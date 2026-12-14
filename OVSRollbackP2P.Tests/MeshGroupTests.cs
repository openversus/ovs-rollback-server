using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// Contact, the group and the minimum (stage 2 spec, "Deciding a vanish", "The cut-off node", "A match called off"):
/// only a group that, with the players who left cleanly, still makes the minimum plays on after a loss; a node that
/// hears no other player ends its own game; fewer calls the match off. Four players 0..3, coordinator 0, 20 ms links,
/// VanishMicros 2 s, unless a test says otherwise. Every test ends by checking that no two nodes still in the match
/// hold different fixes for a slot.
/// </summary>
public class MeshGroupTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation Started(int seed = 1, IReadOnlyList<ushort>? players = null, Action<MeshSimulation>? before = null)
    {
        var sim = players == null ? new MeshSimulation(seed) : new MeshSimulation(seed, players: players, teamSlots: players.Count);
        before?.Invoke(sim);
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        return sim;
    }

    private static bool FixedOn(MeshSimulation sim, IEnumerable<ushort> nodes, int slot) =>
        nodes.All(n => sim.Session(n).Log.IsFixed(slot));

    private static void AssertNothingFixed(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var n in nodes)
            foreach (var slot in sim.Players)
                Assert.False(sim.Session(n).Log.IsFixed(slot), $"node {n} fixed slot {slot}");
    }

    private static void AssertPlaying(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var n in nodes)
        {
            Assert.False(sim.Session(n).CutOff, $"node {n} is cut off");
            Assert.False(sim.Session(n).CalledOff, $"node {n} called the match off");
            Assert.False(sim.Session(n).OutOfMatch, $"node {n} is out of the match");
        }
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

    [Fact]
    public void A_deaf_coordinator_steps_down_and_fixes_nobody()
    {
        var sim = Started();
        sim.RunUntil(() => sim.ByIndex[0].NextFrame > 300, 10 * S, "frame 300");
        sim.SetInbound(0, false);
        var frozen = new HashSet<(ushort, ushort)>();
        var touched = new HashSet<(ushort, ushort)>();
        sim.Run(Vanish + 1 * S, () =>
        {
            foreach (ushort n in new ushort[] { 1, 2, 3 })
                foreach (var slot in Four)
                {
                    if (sim.Session(n).Log.IsFrozen(slot)) frozen.Add((n, slot));
                    if (sim.Session(n).Log.IsFrozen(slot) || sim.Session(n).Log.IsFixed(slot)) touched.Add((n, slot));
                }
        });

        Assert.True(sim.Session(0).CutOff, "the deaf coordinator is not cut off");
        Assert.False(sim.Session(0).MatchOverAtCutOff, "three players still play: the match is not over");
        // Since succession, node 1 takes over at once and fixes slot 0 at the frame node 0's leave names; no slot
        // is frozen anywhere and no other slot is touched.
        Assert.Empty(frozen);
        Assert.True(touched.All(t => t.Item2 == 0), $"touched (node, slot): {string.Join(" ", touched)}");
        Assert.True(sim.Session(1).IsActingCoordinator, "node 1 did not take over");
        foreach (ushort n in new ushort[] { 1, 2, 3 })
            Assert.Equal(sim.ByIndex[0].LeftFrame, sim.Session(n).Log.FixedAt(0));
        AssertPlaying(sim, [1, 2, 3]);
        AssertSameFixes(sim, [1, 2, 3]);
        sim.AssertAgreement(0);
    }

    [Fact]
    public void Staggered_silences_are_decided_together()
    {
        var sim = Started(before: s =>
        {
            foreach (var (from, delay) in new (ushort, long)[] { (1, 20 * Ms), (2, 45 * Ms), (3, 70 * Ms) })
                s.LinkOf(from, 0).MinDelay = s.LinkOf(from, 0).MaxDelay = delay;
        });
        sim.SetInbound(0, false);
        var frozen = new HashSet<(ushort, ushort)>();
        sim.Run(Vanish + 1 * S, () =>
        {
            foreach (var n in Four)
            {
                if (sim.Session(n).FreezeMask != 0) frozen.Add((n, 99));
                foreach (var slot in Four)
                    if (sim.Session(n).Log.IsFrozen(slot)) frozen.Add((n, slot));
            }
        });

        Assert.True(sim.Session(0).CutOff, "node 0 is not cut off");
        Assert.True(frozen.Count == 0, $"frozen (node, slot; 99 = a freeze mask): {string.Join(" ", frozen)}");
        AssertPlaying(sim, [1, 2, 3]);
        AssertSameFixes(sim, [1, 2, 3]);
        sim.AssertAgreement(0);
    }

    [Fact]
    public void A_doubtful_player_heard_again_is_not_dropped()
    {
        var sim = Started();
        sim.Kill(3);
        sim.Run(300 * Ms);
        sim.SetNodeLinks(2, false);
        sim.Run(Vanish - 300 * Ms);
        sim.SetNodeLinks(2, true);

        bool twoFrozen = false;
        sim.RunUntil(() =>
        {
            foreach (ushort n in new ushort[] { 0, 1, 2 })
                twoFrozen |= sim.Session(n).Log.IsFrozen(2);
            return FixedOn(sim, [0, 1, 2], 3);
        }, 3 * S, "slot 3 fixed on nodes 0 to 2");
        sim.Run(2 * S, () =>
        {
            foreach (ushort n in new ushort[] { 0, 1, 2 })
                twoFrozen |= sim.Session(n).Log.IsFrozen(2);
        });

        Assert.False(twoFrozen, "node 2 was frozen");
        AssertPlaying(sim, [0, 1, 2]);
        AssertSameFixes(sim, [0, 1, 2]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_deaf_player_steps_down_and_is_fixed_at_its_leave()
    {
        var sim = Started();
        sim.SetInbound(2, false);
        sim.RunUntil(() => sim.Session(2).CutOff, Vanish + 1 * S, "node 2 cut off");
        uint left = sim.ByIndex[2].LeftFrame;
        Assert.True(left > 0, "node 2's game did not leave");
        sim.RunUntil(() => FixedOn(sim, [0, 1, 3], 2), 1 * S, "slot 2 fixed on nodes 0, 1 and 3");
        foreach (ushort n in new ushort[] { 0, 1, 3 }) Assert.Equal(left, sim.Session(n).Log.FixedAt(2));

        sim.RunUntil(() => new ushort[] { 0, 1, 3 }.All(n => sim.ByIndex[n].NextFrame > left + 200), 10 * S, "200 frames of play past the fix");
        AssertPlaying(sim, [0, 1, 3]);
        AssertSameFixes(sim, [0, 1, 3]);
        sim.AssertAgreement(2);
    }

    [Fact]
    public void Two_left_in_contact_is_called_off()
    {
        var sim = Started();
        sim.Kill(2);
        sim.Kill(3);
        sim.RunUntil(() => sim.Session(0).CalledOff && sim.Session(1).CalledOff, Vanish + 1 * S, "the match called off on nodes 0 and 1");
        sim.Run(1 * S);
        AssertNothingFixed(sim, [0, 1]);
        Assert.False(sim.Session(0).CutOff || sim.Session(1).CutOff);
        // Nothing was fixed, so what the two held before the call-off is all there is to compare.
        sim.AssertAgreement();
    }

    [Fact]
    public void A_leave_then_a_loss_plays_on_with_two()
    {
        var sim = Started();
        sim.Leave(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed at its leave");
        sim.Run(1 * S);
        sim.Kill(2);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 2), Vanish + 2 * S, "slot 2 fixed on nodes 0 and 1");
        uint fixedAt = sim.Session(0).Log.FixedAt(2);
        Assert.Equal(fixedAt, sim.Session(1).Log.FixedAt(2));

        sim.RunUntil(() => new ushort[] { 0, 1 }.All(n => sim.ByIndex[n].NextFrame > fixedAt + 200), 10 * S, "200 frames of play past the fix");
        AssertPlaying(sim, [0, 1]);
        AssertSameFixes(sim, [0, 1]);
        sim.AssertAgreement(2, 3);
    }

    [Fact]
    public void A_clean_leave_never_counts()
    {
        var sim = Started();
        sim.Leave(3);
        sim.Run(500 * Ms);
        sim.Leave(2);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 2) && FixedOn(sim, [0, 1], 3), 1 * S, "slots 2 and 3 fixed on nodes 0 and 1");
        foreach (ushort n in new ushort[] { 0, 1 })
            foreach (ushort slot in new ushort[] { 2, 3 })
                Assert.Equal(sim.ByIndex[slot].LeftFrame, sim.Session(n).Log.FixedAt(slot));
        sim.Run(3 * S);
        AssertPlaying(sim, [0, 1]);
        AssertSameFixes(sim, Four);
        sim.AssertAgreement();
    }

    [Fact]
    public void Everyone_else_leaving_is_not_being_cut_off()
    {
        var sim = Started();
        // Their nodes exit too, so nobody else is heard at all: no other player is playing, and none is lost.
        foreach (ushort n in new ushort[] { 1, 2, 3 }) sim.Exit(n);
        sim.RunUntil(() => new ushort[] { 1, 2, 3 }.All(s => sim.Session(0).Log.IsFixed(s)), 1 * S, "the three fixes");
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0]);
        sim.AssertAgreement();
    }

    [Fact]
    public void Two_left_after_leaves_that_lose_each_other_are_each_cut_off()
    {
        var sim = Started();
        sim.Exit(2);
        sim.Exit(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 2) && FixedOn(sim, [0, 1], 3) && sim.ByIndex[2].Stopped && sim.ByIndex[3].Stopped,
            3 * S, "slots 2 and 3 fixed and their nodes gone");
        sim.Run(500 * Ms);
        sim.SetPair(0, 1, false);
        sim.RunUntil(() => sim.Session(0).CutOff && sim.Session(1).CutOff, Vanish + 1 * S, "nodes 0 and 1 cut off");
        Assert.True(sim.Session(0).MatchOverAtCutOff, "node 0: the match is not over");
        Assert.True(sim.Session(1).MatchOverAtCutOff, "node 1: the match is not over");
        Assert.False(sim.Session(0).CalledOff || sim.Session(1).CalledOff);
        foreach (ushort slot in new ushort[] { 0, 1 }) Assert.False(FixedOn(sim, [0, 1], slot), $"slot {slot} was fixed");
        AssertSameFixes(sim, [0, 1]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_short_outage_changes_nothing()
    {
        var sim = Started();
        sim.SetNodeLinks(0, false);
        sim.Run(Vanish / 2);
        sim.SetNodeLinks(0, true);
        bool anyFrozen = false;
        sim.Run(2 * S, () =>
        {
            foreach (var n in Four)
                foreach (var slot in Four)
                    anyFrozen |= sim.Session(n).Log.IsFrozen(slot);
        });
        Assert.False(anyFrozen, "a slot was frozen");
        AssertPlaying(sim, Four);
        AssertNothingFixed(sim, Four);
        sim.AssertAgreement();
    }

    [Fact]
    public void Nobody_is_cut_off_at_the_start()
    {
        var sim = new MeshSimulation(1);
        var cut = new HashSet<ushort>();
        void Check()
        {
            foreach (var n in Four)
                if (sim.Session(n).CutOff || sim.Session(n).CalledOff) cut.Add(n);
        }
        sim.RunUntil(() =>
        {
            Check();
            return sim.AllStarted;
        }, 4 * S, "the start");
        sim.Run(3 * S, Check);
        Assert.Empty(cut);
        sim.AssertAgreement();
    }

    [Fact]
    public void Three_players_one_lost_is_called_off()
    {
        var sim = Started(players: [0, 1, 2]);
        sim.Kill(2);
        sim.RunUntil(() => sim.Session(0).CalledOff && sim.Session(1).CalledOff, Vanish + 1 * S, "the match called off on nodes 0 and 1");
        AssertNothingFixed(sim, [0, 1]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_node_that_does_not_report_is_not_frozen_below_the_minimum()
    {
        var sim = Started();
        sim.Kill(3);
        sim.SetInbound(2, false);
        sim.RunUntil(() => sim.Session(2).CutOff && sim.Session(0).CalledOff && sim.Session(1).CalledOff, 2 * Vanish,
            "node 2 cut off and the match called off on nodes 0 and 1");
        sim.Run(1 * S);
        foreach (ushort n in new ushort[] { 0, 1, 2 })
        {
            Assert.False(sim.Session(n).Log.IsFixed(3), $"node {n} fixed slot 3");
            Assert.False(sim.Session(n).Log.IsFrozen(2), $"node {n} froze slot 2");
        }
        AssertSameFixes(sim, [0, 1, 2]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_cut_off_player_is_not_a_clean_leaver()
    {
        var sim = Started();
        sim.SetInbound(3, false);
        sim.RunUntil(() => sim.Session(3).CutOff, Vanish + 1 * S, "node 3 cut off");
        uint left = sim.ByIndex[3].LeftFrame;
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed at its leave");
        foreach (ushort n in new ushort[] { 0, 1, 2 }) Assert.Equal(left, sim.Session(n).Log.FixedAt(3));
        sim.Run(1 * S);
        sim.Kill(2);
        sim.RunUntil(() => sim.Session(0).CalledOff && sim.Session(1).CalledOff, Vanish + 1 * S, "the match called off on nodes 0 and 1");
        foreach (ushort n in new ushort[] { 0, 1 }) Assert.False(sim.Session(n).Log.IsFixed(2), $"node {n} fixed slot 2");
        AssertSameFixes(sim, [0, 1]);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_left_node_delivers_its_last_frames_without_acks()
    {
        var sim = Started();
        sim.SetInbound(2, false);
        // Node 0 holds node 2's last ack plus 30 frames; node 2 is cut off 2 s (120 frames) into its deafness, so 80 frames
        // past what node 0 holds is about as far as a deaf node gets: well past one run of 30.
        sim.RunUntil(() => sim.ByIndex[2].NextFrame - 1 >= sim.Session(0).Log.Frontier(2) + 80, Vanish - 100 * Ms,
            "node 2 80 frames past what node 0 holds of it");
        Assert.False(sim.Session(2).CutOff);
        sim.Leave(2);
        uint left = sim.ByIndex[2].LeftFrame;
        sim.RunUntil(() => sim.Session(0).Log.Frontier(2) == left && sim.Session(0).Log.IsFixed(2), 500 * Ms,
            "node 0 holding slot 2 up to the leave and fixing it there");
        Assert.Equal(left, sim.Session(0).Log.FixedAt(2));
        sim.Run(1 * S);
        AssertPlaying(sim, [0, 1, 3]);
        AssertSameFixes(sim, Four);
        sim.AssertAgreement();
    }

    [Fact]
    public void Six_players_split_three_and_three_is_called_off_on_the_coordinator_s_side()
    {
        ushort[] near = [0, 1, 2], far = [3, 4, 5];
        var sim = Started(players: [0, 1, 2, 3, 4, 5]);
        foreach (var a in near)
            foreach (var b in far)
                sim.SetPair(a, b, false);
        sim.RunUntil(() => near.All(n => sim.Session(n).CalledOff), Vanish + 1 * S, "the match called off on nodes 0, 1 and 2");
        AssertNothingFixed(sim, near);
        sim.AssertAgreement();
    }
}
