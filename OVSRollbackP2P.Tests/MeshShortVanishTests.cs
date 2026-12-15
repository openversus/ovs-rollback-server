using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// A vanish limit of 400 ms, below twice the 500 ms settling window: the window shrinks to half the limit, so healthy
/// players are never doubtful, a dead player is still frozen and fixed, and a dead coordinator is still taken over from.
/// Four players 0..3, coordinator 0, 20 ms links.
/// </summary>
public class MeshShortVanishTests
{
    private const long Ms = 1_000;
    private const long S = 1_000_000;
    private const long Vanish = 400 * Ms;
    private static readonly ushort[] Four = [0, 1, 2, 3];

    private static MeshSimulation Started()
    {
        var sim = new MeshSimulation(1, configure: o => o with { VanishMicros = Vanish });
        sim.RunUntil(() => sim.AllStarted, 4 * S, "the start");
        sim.Run(3 * S);
        return sim;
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

    [Fact]
    public void Healthy_players_are_not_lost()
    {
        var sim = Started();
        sim.Run(1 * S, () =>
        {
            foreach (var n in Four)
                Assert.True(sim.Session(n).LostPlayers().Count == 0,
                    $"node {n} lists players {string.Join(", ", sim.Session(n).LostPlayers())} as lost");
        });
        sim.AssertAgreement();
    }

    [Fact]
    public void A_killed_player_is_frozen_and_fixed_and_the_others_play_on()
    {
        var sim = Started();
        sim.Kill(3);
        sim.RunUntil(() => new ushort[] { 0, 1, 2 }.All(n => sim.Session(n).Log.IsFixed(3)), 5 * Vanish, "slot 3 fixed on 0, 1 and 2");
        Assert.True((sim.Session(0).EverFrozenMask & (1 << 3)) != 0, "slot 3 was fixed without a freeze round");
        var before = new ushort[] { 0, 1, 2 }.ToDictionary(n => n, n => sim.Session(n).Log.Frontier(n));
        sim.Run(2 * S);
        AssertPlaying(sim, [0, 1, 2]);
        foreach (ushort n in new ushort[] { 0, 1, 2 })
            Assert.True(sim.Session(n).Log.Frontier(n) > before[n] + 60, $"node {n} stopped playing");
        sim.AssertAgreement();
    }

    [Fact]
    public void A_dead_coordinator_is_taken_over_from()
    {
        var sim = Started();
        sim.Kill(0);
        sim.RunUntil(() => sim.Session(1).IsActingCoordinator, 5 * Vanish, "node 1 acting coordinator");
        sim.RunUntil(() => new ushort[] { 1, 2, 3 }.All(n => sim.Session(n).Log.IsFixed(0)), 5 * Vanish, "slot 0 fixed on 1, 2 and 3");
        sim.Run(2 * S);
        AssertPlaying(sim, [1, 2, 3]);
        sim.AssertAgreement();
    }
}
