using OVS.Rollback.P2P;
using Xunit;
using Xunit.Abstractions;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// A player whose node gave up on a game held too long is a lost player
/// for the minimum, never one who left cleanly, and the minimum is checked when such a leave is settled, as at a vanish
/// decision. Three or more accounted for and a group of at least 2 play on; fewer is called off for everyone still
/// playing (their games are kicked, nobody posts a result). A quit or an unmarked leave counts as clean, as before. Four
/// players 0..3, coordinator 0, 20 ms links, VanishMicros 2 s. Every test ends by checking that no two nodes hold
/// different fixes for a slot and that the frames handed on agree.
/// </summary>
public class MeshGiveUpMinimumTests(ITestOutputHelper output)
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

    private static void AssertPlaying(MeshSimulation sim, IEnumerable<ushort> nodes)
    {
        foreach (var n in nodes)
        {
            Assert.False(sim.Session(n).CutOff, $"node {n} is cut off");
            Assert.False(sim.Session(n).CalledOff, $"node {n} called the match off");
            Assert.False(sim.Session(n).OutOfMatch, $"node {n} is out of the match");
            Assert.False(sim.ByIndex[n].Left || sim.ByIndex[n].LeftMatch, $"node {n}'s game left");
        }
    }

    /// <summary>Every slot fixed on two of the nodes is fixed at one frame.</summary>
    private static void AssertSameFixes(MeshSimulation sim)
    {
        foreach (var slot in sim.Players)
        {
            var frames = Four.Where(n => sim.Session(n).Log.IsFixed(slot)).Select(n => sim.Session(n).Log.FixedAt(slot)).Distinct().ToList();
            Assert.True(frames.Count <= 1, $"slot {slot} is fixed at {string.Join(", ", frames)}");
        }
    }

    /// <summary>
    /// The match is over for everyone: no node's game is still playing (each left, or was told the match ended for it),
    /// every node whose game had not left is called off or cut off and its game is to be kicked, and exactly one node
    /// posts the end of the match.
    /// </summary>
    private static void AssertNobodyLeftPlaying(MeshSimulation sim, IEnumerable<ushort> lastStanding)
    {
        foreach (var n in lastStanding)
        {
            var s = sim.Session(n);
            Assert.True(s.CalledOff || s.CutOff, $"node {n} is neither called off nor cut off");
            Assert.True(MeshNodeRules.KickGame(s.CutOff, s.CalledOff, s.OutOfMatch, s.EveryPlayerReportedTheEnd), $"node {n}'s game is not kicked");
            Assert.True(sim.ByIndex[n].LeftMatch, $"node {n}'s game was not told the match ended");
        }
        foreach (var n in Four)
            Assert.True(sim.ByIndex[n].Left || sim.ByIndex[n].LeftMatch, $"node {n}'s game is still playing");
        var posters = Four.Where(n =>
        {
            var s = sim.Session(n);
            return MeshNodeRules.PostEndOfMatch(s.IsActingCoordinator, s.AllPlayersFixed, s.CalledOff, s.CutOff, s.MatchOverAtCutOff,
                s.OutOfMatch, alreadyPosted: false);
        }).ToList();
        Assert.True(posters.Count == 1, $"the end of the match is posted by {posters.Count} nodes ({string.Join(", ", posters)})");
    }

    /// <summary>Runs until each node named is called off or cut off; logs how long after the last give-up each one was.</summary>
    private void RunUntilOut(MeshSimulation sim, ushort[] nodes, long maxMicros)
    {
        long from = sim.Now;
        var at = new Dictionary<ushort, long>();
        sim.RunUntil(() =>
        {
            foreach (var n in nodes)
                if (!at.ContainsKey(n) && (sim.Session(n).CalledOff || sim.Session(n).CutOff)) at[n] = sim.Now - from;
            return at.Count == nodes.Length;
        }, maxMicros, $"nodes {string.Join(", ", nodes)} called off or cut off");
        foreach (var (n, micros) in at.OrderBy(e => e.Key))
            output.WriteLine($"node {n}: {(sim.Session(n).CalledOff ? "called off" : "cut off")} {micros / 1000} ms after the last give-up");
    }

    [Fact]
    public void One_give_up_and_three_play_on()
    {
        var sim = Started();
        sim.Leave(3, gaveUp: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0, 1, 2]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void Two_give_ups_call_the_match_off_for_the_two_left()
    {
        var sim = Started();
        sim.Leave(2, gaveUp: true);
        sim.Leave(3, gaveUp: true);
        RunUntilOut(sim, [0, 1], Vanish);
        Assert.True(sim.Session(0).CalledOff && sim.Session(1).CalledOff, "nodes 0 and 1 are not both called off");
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [0, 1]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_quit_then_a_give_up_leaves_two_playing()
    {
        var sim = Started();
        sim.Leave(3, playerQuit: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Leave(2, gaveUp: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 2), 1 * S, "slot 2 fixed on 0 and 1");
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0, 1]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_quit_then_two_give_ups_and_the_last_one_is_out()
    {
        var sim = Started();
        sim.Leave(3, playerQuit: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Leave(1, gaveUp: true);
        sim.Leave(2, gaveUp: true);
        RunUntilOut(sim, [0], Vanish);
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [0]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void A_quit_then_two_give_ups_with_the_coordinator_among_them()
    {
        var sim = Started();
        sim.Leave(3, playerQuit: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 1 * S, "slot 3 fixed on 0, 1 and 2");
        sim.Leave(0, gaveUp: true);
        sim.Leave(1, gaveUp: true);
        RunUntilOut(sim, [2], Vanish);
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [2]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void Three_give_ups_and_the_last_one_is_out()
    {
        var sim = Started();
        foreach (ushort n in new ushort[] { 1, 2, 3 }) sim.Leave(n, gaveUp: true);
        RunUntilOut(sim, [0], Vanish);
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [0]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void Three_give_ups_with_the_coordinator_among_them()
    {
        var sim = Started();
        foreach (ushort n in new ushort[] { 0, 1, 2 }) sim.Leave(n, gaveUp: true);
        RunUntilOut(sim, [3], Vanish);
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [3]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    [Fact]
    public void Three_give_ups_half_a_second_apart_are_called_off_at_the_second()
    {
        var sim = Started();
        sim.Leave(1, gaveUp: true);
        sim.Run(500 * Ms);
        AssertPlaying(sim, [0, 2, 3]);
        sim.Leave(2, gaveUp: true);
        RunUntilOut(sim, [0, 3], Vanish);
        Assert.True(sim.Session(0).CalledOff, "node 0 did not call the match off");
        sim.Run(1 * S);
        AssertNobodyLeftPlaying(sim, [0, 3]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }

    /// <summary>
    /// The frozen-game case: one game stops (a hung game, its node alive and heard), the three others give up on it, and the
    /// stopped game then resumes. It must not be left playing alone.
    /// </summary>
    [Theory]
    [InlineData((ushort)0)]   // the frozen game's node is the coordinator
    [InlineData((ushort)3)]   // the frozen game's node is not; the coordinator is among the givers
    public void A_frozen_game_whose_three_others_give_up_is_not_left_playing_alone(ushort frozen)
    {
        var sim = Started();
        var node = sim.ByIndex[frozen];
        sim.StopAfter(frozen, node.NextFrame - 1);
        sim.Run(1 * S);
        var givers = Four.Where(n => n != frozen).ToArray();
        foreach (var n in givers) sim.Leave(n, gaveUp: true);
        sim.Run(20 * Ms);
        // The game wakes (unless the match has already ended for it).
        if (!node.LeftMatch) sim.StopAfter(frozen, uint.MaxValue);
        RunUntilOut(sim, [frozen], Vanish);
        sim.Run(1 * S);
        uint frameAtEnd = node.NextFrame;
        sim.Run(1 * S);
        Assert.Equal(frameAtEnd, node.NextFrame);
        AssertNobodyLeftPlaying(sim, [frozen]);
        AssertSameFixes(sim);
        sim.AssertAgreement();
    }
}
