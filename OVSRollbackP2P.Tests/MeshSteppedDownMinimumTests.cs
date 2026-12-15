using OVS.Rollback.P2P;
using Xunit;
using Xunit.Abstractions;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// A player whose node stepped down (it heard nobody, was cut off, kicked its own game and left) is a lost player for the
/// minimum, and the minimum is checked when its leave is settled, as for a give-up: a group of at least 2 that, with the
/// players who left cleanly, makes the minimum plays on; anything less is called off for everyone still playing. Its node
/// still sends, so it never vanishes for the others. 20 ms links, VanishMicros 2 s, coordinator 0.
/// </summary>
public class MeshSteppedDownMinimumTests(ITestOutputHelper output)
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 2 * S;   // MeshSimulation's VanishMicros

    private static MeshSimulation Started(IReadOnlyList<ushort> players)
    {
        var sim = new MeshSimulation(1, players: players, teamSlots: 4);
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

    /// <summary>
    /// The deaf node is cut off with the match over for everyone, and the others are called off (their games kicked)
    /// within the time its leave takes to settle; its slot is fixed at the frame its leave named. Never left playing.
    /// </summary>
    private void DeafenAndAssertCalledOff(MeshSimulation sim, ushort deaf, ushort[] others)
    {
        sim.SetInbound(deaf, false);
        sim.RunUntil(() => sim.Session(deaf).CutOff, Vanish + 1 * S, $"node {deaf} cut off");
        Assert.True(sim.Session(deaf).MatchOverAtCutOff, $"node {deaf} is cut off without the match over for everyone");
        long cutAt = sim.Now;
        sim.RunUntil(() => others.All(n => sim.Session(n).CalledOff), Vanish, $"nodes {string.Join(", ", others)} called off");
        output.WriteLine($"called off {(sim.Now - cutAt) / 1000} ms after node {deaf} was cut off");
        sim.Run(1 * S);
        foreach (var n in others)
        {
            var s = sim.Session(n);
            Assert.True(MeshNodeRules.KickGame(s.CutOff, s.CalledOff, s.OutOfMatch, s.EveryPlayerReportedTheEnd), $"node {n}'s game is not kicked");
            Assert.True(sim.ByIndex[n].LeftMatch, $"node {n}'s game was not told the match ended");
            Assert.Equal(sim.ByIndex[deaf].LeftFrame, s.Log.FixedAt(deaf));
        }
        sim.AssertAgreement(deaf);
    }

    [Theory]
    [InlineData((ushort)0)]   // the coordinator: the next in line takes over and settles its leave
    [InlineData((ushort)2)]
    public void Three_players_one_deafened_is_over_for_everyone(ushort deaf)
    {
        ushort[] three = [0, 1, 2];
        var sim = Started(three);
        DeafenAndAssertCalledOff(sim, deaf, three.Where(n => n != deaf).ToArray());
    }

    [Theory]
    [InlineData((ushort)0)]
    [InlineData((ushort)2)]
    public void Three_left_of_four_and_one_deafened_calls_off_the_two_left(ushort deaf)
    {
        ushort[] four = [0, 1, 2, 3];
        var sim = Started(four);
        sim.Kill(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 2], 3), 2 * Vanish, "slot 3 fixed on 0, 1 and 2");
        sim.Run(500 * Ms);
        AssertPlaying(sim, [0, 1, 2]);
        DeafenAndAssertCalledOff(sim, deaf, new ushort[] { 0, 1, 2 }.Where(n => n != deaf).ToArray());
    }

    /// <summary>The coordinator's case is MeshGroupTests.A_deaf_coordinator_steps_down_and_fixes_nobody.</summary>
    [Fact]
    public void Four_players_one_deafened_and_three_play_on()
    {
        ushort[] four = [0, 1, 2, 3];
        var sim = Started(four);
        sim.SetInbound(2, false);
        sim.RunUntil(() => sim.Session(2).CutOff, Vanish + 1 * S, "node 2 cut off");
        Assert.False(sim.Session(2).MatchOverAtCutOff, "three players still play: the match is not over");
        sim.RunUntil(() => FixedOn(sim, [0, 1, 3], 2), Vanish, "slot 2 fixed on 0, 1 and 3");
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0, 1, 3]);
        foreach (ushort n in new ushort[] { 0, 1, 3 })
            Assert.Equal(sim.ByIndex[2].LeftFrame, sim.Session(n).Log.FixedAt(2));
        sim.AssertAgreement(2);
    }

    private static bool RecordSays(MeshSimulation sim, IEnumerable<ushort> nodes, ushort of, int state) =>
        nodes.All(n => (sim.Session(n).RecordOf(of)?.State & state) == state);

    /// <summary>
    /// Node <paramref name="leaver"/>'s game leaves (a quit when <paramref name="playerQuit"/>) and its slot is fixed on
    /// <paramref name="others"/>, who play on; then its node is deafened and steps down, and the others hold its record
    /// saying so. The others' fate is left to the caller.
    /// </summary>
    private static void LeaveThenStepDown(MeshSimulation sim, ushort leaver, ushort[] others, bool playerQuit)
    {
        sim.Leave(leaver, playerQuit: playerQuit);
        sim.RunUntil(() => FixedOn(sim, others, leaver), 2 * Vanish, $"slot {leaver} fixed on {string.Join(", ", others)}");
        sim.Run(500 * Ms);
        AssertPlaying(sim, others);
        if (playerQuit)
            Assert.True(RecordSays(sim, others, leaver, MeshState.GameLeft | MeshState.PlayerQuit), $"node {leaver}'s quit is not marked");

        sim.SetInbound(leaver, false);
        sim.RunUntil(() => sim.Session(leaver).CutOff, Vanish + 1 * S, $"node {leaver} cut off");
        sim.RunUntil(() => RecordSays(sim, others, leaver, MeshState.SteppedDown), Vanish,
            $"node {leaver}'s record saying SteppedDown on {string.Join(", ", others)}");
    }

    [Fact]
    public void Three_players_one_quits_and_its_node_then_steps_down_and_the_two_left_play_on()
    {
        ushort[] three = [0, 1, 2];
        var sim = Started(three);
        LeaveThenStepDown(sim, 2, [0, 1], playerQuit: true);
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0, 1]);
        sim.AssertAgreement(2);
    }

    [Fact]
    public void Four_players_one_quits_one_is_lost_and_the_quitter_then_steps_down_and_the_two_left_play_on()
    {
        ushort[] four = [0, 1, 2, 3];
        var sim = Started(four);
        sim.Leave(2, playerQuit: true);
        sim.RunUntil(() => FixedOn(sim, [0, 1, 3], 2), 2 * Vanish, "slot 2 fixed on 0, 1 and 3");
        sim.Run(500 * Ms);
        sim.Kill(3);
        sim.RunUntil(() => FixedOn(sim, [0, 1], 3), 2 * Vanish, "slot 3 fixed on 0 and 1");
        sim.Run(500 * Ms);
        AssertPlaying(sim, [0, 1]);   // two playing and the quitter: three accounted for

        sim.SetInbound(2, false);
        sim.RunUntil(() => sim.Session(2).CutOff, Vanish + 1 * S, "node 2 cut off");
        sim.RunUntil(() => RecordSays(sim, [0, 1], 2, MeshState.GameLeft | MeshState.PlayerQuit | MeshState.SteppedDown), Vanish,
            "node 2's record saying a quit and SteppedDown on 0 and 1");
        sim.Run(Vanish + 1 * S);
        AssertPlaying(sim, [0, 1]);
        sim.AssertAgreement(2, 3);
    }

    /// <summary>An unmarked leave followed by a step-down: the node is a lost player, and the two left are called off.</summary>
    [Fact]
    public void Three_players_one_leaves_unmarked_and_its_node_then_steps_down_and_the_two_left_are_called_off()
    {
        ushort[] three = [0, 1, 2];
        var sim = Started(three);
        LeaveThenStepDown(sim, 2, [0, 1], playerQuit: false);
        sim.RunUntil(() => new ushort[] { 0, 1 }.All(n => sim.Session(n).CalledOff), Vanish, "nodes 0 and 1 called off");
        sim.Run(1 * S);
        foreach (ushort n in new ushort[] { 0, 1 })
        {
            var s = sim.Session(n);
            Assert.False(s.CutOff, $"node {n} is cut off");
            Assert.True(MeshNodeRules.KickGame(s.CutOff, s.CalledOff, s.OutOfMatch, s.EveryPlayerReportedTheEnd), $"node {n}'s game is not kicked");
        }
        sim.AssertAgreement(2);
    }
}
