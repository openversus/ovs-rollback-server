// MeshEngineTests.cs
using OVS.Rollback.Core;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The pure parts of the engine's mesh mode (Core/MeshHold): the rift that holds the local game near the slowest
/// player's frontier, and which of the three per-slot branches a slot takes. The wiring in RollbackServer has no
/// socket-free harness; it is proven on the bench.
/// </summary>
public class MeshEngineTests
{
    [Fact]
    public void The_hold_starts_past_the_threshold_and_is_capped()
    {
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 100, 95, 8, 20f));
        Assert.Equal(1f, MeshHold.Apply(0.4f, 109, 100, 8, 20f));
        Assert.Equal(11f, MeshHold.Apply(0.4f, 119, 100, 8, 20f));
        Assert.Equal(20f, MeshHold.Apply(0.4f, 200, 100, 8, 20f));
        Assert.Equal(3f, MeshHold.Apply(3f, 109, 100, 8, 20f));
        Assert.Equal(5f, MeshHold.Apply(-6f, 113, 100, 8, 20f));
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 500, uint.MaxValue, 8, 20f));
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 90, 100, 8, 20f));
    }

    [Fact]
    public void A_ready_game_is_sent_StartGame_only_after_the_epoch()
    {
        Assert.False(MeshHold.StartGameOnReady(false, true, 2000, 1000));
        Assert.False(MeshHold.StartGameOnReady(true, false, 2000, 1000));
        Assert.False(MeshHold.StartGameOnReady(true, true, 500, 1000));
        Assert.True(MeshHold.StartGameOnReady(true, true, 2000, 1000));
    }

    [Fact]
    public void Another_players_slot_is_never_predicted()
    {
        foreach (uint missed in new uint[] { 0, 9, 10, 500 })
        {
            Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(false, false, missed, 10));
            Assert.Equal(MeshHold.SlotAction.Send, MeshHold.For(false, true, missed, 10));
        }
    }

    [Fact]
    public void The_own_slot_keeps_todays_rule()
    {
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(true, false, 9, 10));
        Assert.Equal(MeshHold.SlotAction.Predict, MeshHold.For(true, false, 10, 10));
        Assert.Equal(MeshHold.SlotAction.Send, MeshHold.For(true, true, 10, 10));
    }
}
