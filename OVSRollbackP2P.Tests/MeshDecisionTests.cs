using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

public class MeshDecisionTests
{
    private static readonly ushort[] Players = [0, 1, 2, 3];

    private static (ushort, ushort) Key(ushort a, ushort b) => a < b ? (a, b) : (b, a);

    /// <summary>
    /// A view of players 0..3 (0 is the coordinator, which the verdict does not need to know): every player heard,
    /// none older, every pair open unless listed.
    /// </summary>
    private static MeshView View(
        bool deadlinePassed = false,
        (ushort, ushort)[]? failed = null,
        (ushort, ushort)[]? unresolved = null,
        ushort[]? older = null,
        ushort[]? unheard = null)
    {
        var pairs = new Dictionary<(ushort, ushort), MeshPair>();
        foreach (var (a, b) in failed ?? []) pairs[Key(a, b)] = MeshPair.Failed;
        foreach (var (a, b) in unresolved ?? []) pairs[Key(a, b)] = MeshPair.Unresolved;
        return new MeshView(
            Players,
            Heard: p => !(unheard ?? []).Contains(p),
            Older: p => (older ?? []).Contains(p),
            Pair: (a, b) => pairs.TryGetValue(Key(a, b), out var s) ? s : MeshPair.Open,
            DeadlinePassed: deadlinePassed);
    }

    [Fact]
    public void All_pairs_open_is_Mesh()
    {
        Assert.Equal(MeshVerdict.Mesh, MeshDecision.Decide(View(), carryUnpunched: false, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void One_pair_unresolved_before_the_deadline_is_Wait()
    {
        Assert.Equal(MeshVerdict.Wait, MeshDecision.Decide(View(unresolved: [(1, 3)]), carryUnpunched: true, out _));
    }

    [Fact]
    public void An_unresolved_pair_at_the_deadline_counts_as_failed()
    {
        var view = View(deadlinePassed: true, unresolved: [(1, 3)]);
        Assert.Equal(MeshVerdict.Relay, MeshDecision.Decide(view, carryUnpunched: false, out var reason));
        Assert.Contains("players 1 and 3", reason);
        Assert.Equal(MeshVerdict.Mesh, MeshDecision.Decide(view, carryUnpunched: true, out _));
    }

    [Fact]
    public void A_failed_pair_with_a_carrier_is_Mesh_when_carry_is_on()
    {
        Assert.Equal(MeshVerdict.Mesh, MeshDecision.Decide(View(failed: [(1, 2)]), carryUnpunched: true, out _));
    }

    [Fact]
    public void A_failed_pair_is_Relay_when_carry_is_off()
    {
        Assert.Equal(MeshVerdict.Relay, MeshDecision.Decide(View(failed: [(1, 2)]), carryUnpunched: false, out var reason));
        Assert.Contains("players 1 and 2", reason);
    }

    [Fact]
    public void A_node_that_reaches_nobody_is_Relay_even_with_carry_on()
    {
        var view = View(failed: [(1, 2), (1, 3), (1, 0)]);
        Assert.Equal(MeshVerdict.Relay, MeshDecision.Decide(view, carryUnpunched: true, out var reason));
        Assert.Contains("1", reason);
    }

    [Fact]
    public void A_carrier_needs_both_legs_open()
    {
        // (1,2) failed; 0 reaches 1 but not 2, 3 reaches 2 but not 1: no carrier.
        var view = View(failed: [(1, 2), (0, 2), (3, 1)]);
        Assert.Equal(MeshVerdict.Relay, MeshDecision.Decide(view, carryUnpunched: true, out _));
    }

    [Fact]
    public void An_older_node_is_Host_even_with_pairs_unresolved()
    {
        var view = View(unresolved: [(1, 3), (0, 2)], older: [2]);
        Assert.Equal(MeshVerdict.Host, MeshDecision.Decide(view, carryUnpunched: true, out var reason));
        Assert.Contains("Player 2", reason);
    }

    [Fact]
    public void A_node_never_heard_at_the_deadline_is_Relay()
    {
        var view = View(deadlinePassed: true, unheard: [3]);
        Assert.Equal(MeshVerdict.Relay, MeshDecision.Decide(view, carryUnpunched: true, out var reason));
        Assert.Contains("Player 3", reason);
    }

    [Fact]
    public void A_node_not_yet_heard_before_the_deadline_is_Wait()
    {
        Assert.Equal(MeshVerdict.Wait, MeshDecision.Decide(View(unheard: [3]), carryUnpunched: true, out _));
    }

    private static Func<ushort, ushort, int> Rtts(params (ushort a, ushort b, int ms)[] open)
    {
        var map = open.ToDictionary(o => Key(o.a, o.b), o => o.ms);
        return (a, b) => map.TryGetValue(Key(a, b), out var ms) ? ms : -1;
    }

    [Fact]
    public void EffectiveRttMs_of_an_open_pair_is_its_own()
    {
        var rtt = Rtts((1, 2, 80), (1, 0, 10), (0, 2, 10));
        Assert.Equal(80, MeshDecision.EffectiveRttMs(Players, 1, 2, rtt));
    }

    [Fact]
    public void EffectiveRttMs_of_a_failed_pair_is_its_best_carrier()
    {
        var rtt = Rtts((1, 0, 30), (0, 2, 40), (1, 3, 20), (3, 2, 90));
        Assert.Equal(70, MeshDecision.EffectiveRttMs(Players, 1, 2, rtt));
    }

    [Fact]
    public void EffectiveRttMs_without_a_carrier_is_minus_1()
    {
        var rtt = Rtts((1, 0, 30), (3, 2, 90));
        Assert.Equal(-1, MeshDecision.EffectiveRttMs(Players, 1, 2, rtt));
    }
}
