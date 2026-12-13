// MissToleranceTests.cs
using System;
using System.Collections.Generic;
using OVS.Rollback.Core;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The pure rule for a slot's miss count after a prediction burst (Core/MissTolerance), used by the engine's per-slot
/// loop outside mesh mode. The wiring in RollbackServer has no socket-free harness; it is proven on the bench.
/// </summary>
public class MissToleranceTests
{
    [Fact]
    public void A_burst_restarts_the_count_when_the_owner_was_heard_recently()
    {
        Assert.Equal(0u, MissTolerance.AfterPrediction(10, true));     // at the tolerance
        Assert.Equal(0u, MissTolerance.AfterPrediction(11, true));     // above it
        Assert.Equal(0u, MissTolerance.AfterPrediction(5000, true));   // far above it
        Assert.Equal(0u, MissTolerance.AfterPrediction(uint.MaxValue, true));
    }

    [Fact]
    public void A_burst_keeps_the_count_when_the_owner_is_silent()
    {
        Assert.Equal(10u, MissTolerance.AfterPrediction(10, false));
        Assert.Equal(11u, MissTolerance.AfterPrediction(11, false));
        Assert.Equal(5000u, MissTolerance.AfterPrediction(5000, false));
        Assert.Equal(0u, MissTolerance.AfterPrediction(0, false));
    }

    [Fact]
    public void Heard_recently_is_inside_the_window_and_on_its_edge_but_not_past_it_at_60_Hz()
    {
        const float tick = 16.6667f;
        double edge = 10 * tick;
        Assert.True(MissTolerance.HeardRecently(0, 10, tick));
        Assert.True(MissTolerance.HeardRecently(100, 10, tick));
        Assert.True(MissTolerance.HeardRecently(edge, 10, tick));
        Assert.False(MissTolerance.HeardRecently(edge + 0.001, 10, tick));
        Assert.False(MissTolerance.HeardRecently(1000, 10, tick));
    }

    [Fact]
    public void Heard_recently_is_inside_the_window_and_on_its_edge_but_not_past_it_at_66_Hz()
    {
        const float tick = 15.1515f;
        double edge = 10 * tick;
        Assert.True(MissTolerance.HeardRecently(0, 10, tick));
        Assert.True(MissTolerance.HeardRecently(150, 10, tick));
        Assert.True(MissTolerance.HeardRecently(edge, 10, tick));
        Assert.False(MissTolerance.HeardRecently(edge + 0.001, 10, tick));
        Assert.False(MissTolerance.HeardRecently(160, 10, tick));   // inside a 60 Hz window, past a 66 Hz one
    }

    [Fact]
    public void A_tolerance_of_zero_counts_only_an_input_this_instant()
    {
        Assert.True(MissTolerance.HeardRecently(0, 0, 16.6667f));
        Assert.False(MissTolerance.HeardRecently(0.001, 0, 16.6667f));
        Assert.False(MissTolerance.HeardRecently(16.6667, 0, 16.6667f));
    }

    /// <summary>
    /// Models the per-slot branch, it is not the engine: one map per slot written with TryAdd by both real inputs and
    /// predictions, a frontier (the horizon) that advances one frame a tick, and an owner whose real frames arrive one
    /// a tick but <paramref name="lag"/> frames behind the frontier. The slot starts at the tolerance, so the first
    /// tick predicts. Returns how many real frames were accepted afterwards and the tick of the first one (-1 if none).
    /// </summary>
    private static (int Accepted, int FirstTick) Run(uint lag, uint tolerance, Func<uint, uint> afterPrediction, int ticks)
    {
        const uint start = 100;
        var map = new Dictionary<uint, uint>();
        uint ack = start - lag;
        uint missed = tolerance;
        int accepted = 0, firstTick = -1;
        for (int t = 0; t < ticks; t++)
        {
            uint horizon = start + (uint)t;
            if (t > 0 && map.TryAdd(horizon - lag, 1))                  // the real frame that arrives this tick
            {
                accepted++;
                if (firstTick < 0) firstTick = t;
            }

            if (map.ContainsKey(ack + 1))                               // present: send what is there
            {
                while (map.ContainsKey(ack + 1)) ack++;
                missed = 0;
            }
            else if (missed < tolerance)                                // miss: resend the last acked frame
            {
                missed++;
            }
            else                                                        // predict up to the horizon
            {
                for (uint f = ack + 1; f < horizon; f++) map.TryAdd(f, 0);
                if (horizon > ack + 1) ack = horizon - 1;
                missed = afterPrediction(missed);
            }
        }
        return (accepted, firstTick);
    }

    [Fact]
    public void A_player_trailing_the_horizon_gets_real_frames_in_again_only_if_the_count_restarts()
    {
        const uint tolerance = 10;
        foreach (uint lag in new uint[] { 2, 4, 9 })
        {
            // Count never restarted: every real frame lands on a predicted one and is dropped, for good.
            var old = Run(lag, tolerance, count => count, 300);
            Assert.Equal(0, old.Accepted);

            // Count restarted after each burst: no new prediction inside the window, so the owner's frames pass the
            // predicted frontier within it and then arrive in time every tick.
            var restarted = Run(lag, tolerance, count => MissTolerance.AfterPrediction(count, true), 300);
            Assert.InRange(restarted.FirstTick, 1, (int)tolerance);
            Assert.Equal(300 - restarted.FirstTick, restarted.Accepted);
        }
    }
}
