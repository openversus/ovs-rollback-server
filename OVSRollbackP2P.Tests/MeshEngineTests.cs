// MeshEngineTests.cs
using System.Diagnostics;
using OVS.Rollback.Core;
using OVS.Rollback.Models;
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
    public void The_hold_ramps_past_the_threshold_and_is_capped()
    {
        // Frontier 100, holdFrames 8, cap 45: the hold is 10 + 6 x (gap - 8).
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 100, 95, 8, 45f));
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 108, 100, 8, 45f));
        Assert.Equal(16f, MeshHold.Apply(0.4f, 109, 100, 8, 45f));
        Assert.Equal(22f, MeshHold.Apply(0.4f, 110, 100, 8, 45f));
        Assert.Equal(40f, MeshHold.Apply(0.4f, 113, 100, 8, 45f));
        Assert.Equal(45f, MeshHold.Apply(0.4f, 114, 100, 8, 45f));   // 46, capped
        Assert.Equal(45f, MeshHold.Apply(0.4f, 200, 100, 8, 45f));
        // A reported rift above the hold wins; a negative one is replaced.
        Assert.Equal(30f, MeshHold.Apply(30f, 109, 100, 8, 45f));
        Assert.Equal(22f, MeshHold.Apply(-6f, 110, 100, 8, 45f));
        // No frontier, or a game behind it: unchanged.
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 500, uint.MaxValue, 8, 45f));
        Assert.Equal(0.4f, MeshHold.Apply(0.4f, 90, 100, 8, 45f));
    }

    [Fact]
    public void The_hold_never_reports_more_than_49_whatever_the_setting()
    {
        Assert.Equal(49f, MeshHold.Apply(0.4f, 200, 100, 8, 80f));
        Assert.Equal(49f, MeshHold.RiftCeiling);
    }

    [Fact]
    public void The_games_rate_law_is_20_over_20_plus_n()
    {
        // n = |rift| up to 10, 3 x |rift| above 10: rift 10 is n 10, rift 11 jumps to n 33.
        Assert.Equal(0.8, MeshHold.SpeedAt(5f), 3);       // 20/25
        Assert.Equal(0.667, MeshHold.SpeedAt(10f), 3);    // 20/30
        Assert.Equal(0.377, MeshHold.SpeedAt(11f), 3);    // 20/53
        Assert.Equal(0.25, MeshHold.SpeedAt(20f), 3);     // 20/80
        Assert.Equal(0.129, MeshHold.SpeedAt(45f), 3);    // 20/155
        // At the default cap a game still makes about 7.7 frames a second at 60 Hz, 8.5 at 66, 9.3 at 72.
        Assert.Equal(7.7, 60 * MeshHold.SpeedAt(45f), 1);
        Assert.Equal(8.5, 66 * MeshHold.SpeedAt(45f), 1);
        Assert.Equal(9.3, 72 * MeshHold.SpeedAt(45f), 1);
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
            foreach (bool held in new[] { false, true })
            {
                Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(false, false, missed, 10, held));
                Assert.Equal(MeshHold.SlotAction.Send, MeshHold.For(false, true, missed, 10, held));
            }
    }

    [Fact]
    public void The_own_slot_keeps_todays_rule()
    {
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(true, false, 9, 10, false));
        Assert.Equal(MeshHold.SlotAction.Predict, MeshHold.For(true, false, 10, 10, false));
        Assert.Equal(MeshHold.SlotAction.Send, MeshHold.For(true, true, 10, 10, false));
    }

    [Fact]
    public void The_own_slot_is_not_predicted_while_held()
    {
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(true, false, 10, 10, held: true));
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(true, false, 500, 10, held: true));
        Assert.Equal(MeshHold.SlotAction.Send, MeshHold.For(true, true, 500, 10, held: true));
        // A game that hitches while nothing is held is still predicted.
        Assert.Equal(MeshHold.SlotAction.Predict, MeshHold.For(true, false, 10, 10, held: false));
        // Another player's slot is unaffected by the hold.
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(false, false, 500, 10, held: true));
        Assert.Equal(MeshHold.SlotAction.Resend, MeshHold.For(false, false, 500, 10, held: false));
    }

    [Fact]
    public void The_own_slots_misses_are_not_counted_while_held()
    {
        Assert.False(MeshHold.CountsMiss(ownSlot: true, held: true));
        Assert.True(MeshHold.CountsMiss(ownSlot: true, held: false));
        Assert.True(MeshHold.CountsMiss(ownSlot: false, held: true));
        Assert.True(MeshHold.CountsMiss(ownSlot: false, held: false));
    }

    [Fact]
    public void The_hold_is_engaged_from_a_term_of_one()
    {
        Assert.False(MeshHold.Engaged(108, 100, 8));
        Assert.True(MeshHold.Engaged(109, 100, 8));
        Assert.True(MeshHold.Engaged(119, 100, 8));
        Assert.False(MeshHold.Engaged(500, uint.MaxValue, 8));
        Assert.False(MeshHold.Engaged(90, 100, 8));
    }

    [Fact]
    public void The_held_timer_counts_an_unbroken_stretch()
    {
        var state = new MeshMatchState(new RollbackServer.MeshMatchOptions(0, 8, 20f));
        long f = Stopwatch.Frequency;
        long t = 1_000 * f;

        Assert.Equal(0.0, state.HeldSeconds(t));
        Assert.Equal(0, state.HeldFrames());
        state.ObserveHeld(true, t, 100);
        Assert.Equal(0.0, state.HeldSeconds(t));
        Assert.Equal(0, state.HeldFrames());
        state.ObserveHeld(true, t + 4 * f, 104);
        Assert.Equal(4.0, state.HeldSeconds(t + 4 * f), 6);
        Assert.Equal(4, state.HeldFrames());

        // One tick with the term below 1 ends the stretch, and its frame count with it.
        state.ObserveHeld(false, t + 5 * f, 110);
        Assert.Equal(0.0, state.HeldSeconds(t + 5 * f));
        Assert.Equal(0.0, state.HeldSeconds(t + 9 * f));
        Assert.Equal(0, state.HeldFrames());

        // Engaged again: counted from there, seconds and frames.
        state.ObserveHeld(true, t + 10 * f, 200);
        state.ObserveHeld(true, t + 12 * f, 203);
        Assert.Equal(2.0, state.HeldSeconds(t + 12 * f), 6);
        Assert.Equal(3.5, state.HeldSeconds(t + 13 * f + f / 2), 6);
        Assert.Equal(3, state.HeldFrames());
    }

    [Fact]
    public void The_start_gate_stays_open_once_passed_in_a_mesh_match()
    {
        // Mesh: a slot short before the gate has passed sends StartGame only; after it has passed, never.
        Assert.True(MeshHold.SendStartGameOnly(true, false, false));
        Assert.False(MeshHold.SendStartGameOnly(true, true, false));
        // Not a mesh match: today's rule, whether or not it "passed" before.
        Assert.True(MeshHold.SendStartGameOnly(false, false, false));
        Assert.True(MeshHold.SendStartGameOnly(false, true, false));
        // Every slot holds the minimum: never.
        Assert.False(MeshHold.SendStartGameOnly(true, false, true));
        Assert.False(MeshHold.SendStartGameOnly(true, true, true));
        Assert.False(MeshHold.SendStartGameOnly(false, false, true));
        Assert.False(MeshHold.SendStartGameOnly(false, true, true));
    }

    [Fact]
    public void The_mesh_start_gate_latches_on_the_first_tick_every_slot_holds_the_minimum()
    {
        var state = new MeshMatchState(new RollbackServer.MeshMatchOptions(0, 8, 20f));
        Assert.False(state.StartGatePassed);
        // Before the match starts: shut while a slot is short, and it stays shut.
        Assert.True(state.SendStartGameOnly(false));
        Assert.True(state.SendStartGameOnly(false));
        Assert.False(state.StartGatePassed);
        // Every slot holds the minimum once: open, and latched.
        Assert.False(state.SendStartGameOnly(true));
        Assert.True(state.StartGatePassed);
        // A slot pruned below the minimum mid-match does not close it again.
        Assert.False(state.SendStartGameOnly(false));
        Assert.False(state.SendStartGameOnly(false));
        Assert.True(state.StartGatePassed);
    }

    [Fact]
    public void Only_a_game_that_creeps_below_a_quarter_of_real_time_is_given_up()
    {
        const double sixtyFps = 1_000_000.0 / 60;
        Assert.True(MeshHold.GiveUp(10.0, 19, 10, sixtyFps));
        // Held at the cap, about an eighth of real time: given up.
        Assert.True(MeshHold.GiveUp(10.0, 86, 10, sixtyFps));
        Assert.False(MeshHold.GiveUp(10.0, 400, 10, sixtyFps));
        Assert.False(MeshHold.GiveUp(9.9, 0, 10, sixtyFps));
        // The line: a quarter of real time, 150 frames over 10 s at 60 fps.
        Assert.True(MeshHold.GiveUp(10.0, 149, 10, sixtyFps));
        Assert.False(MeshHold.GiveUp(10.0, 150, 10, sixtyFps));
        Assert.False(MeshHold.GiveUp(0.0, 0, 10, sixtyFps));
        // At 66 Hz (frame time 15,151.5 us) the line is a quarter of 660 frames, 165.
        const double sixtySixFps = 15_151.5;
        Assert.True(MeshHold.GiveUp(10.0, 100, 10, sixtySixFps));
        Assert.True(MeshHold.GiveUp(10.0, 164, 10, sixtySixFps));
        Assert.False(MeshHold.GiveUp(10.0, 200, 10, sixtySixFps));
    }
}
