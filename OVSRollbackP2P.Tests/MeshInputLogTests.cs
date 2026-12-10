using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

public class MeshInputLogTests
{
    private const int Slot = 1;

    /// <summary>The word stored for a frame in these tests: easy to tell apart, never zero.</summary>
    private static uint Word(uint frame) => 0x1000u + frame;

    private static uint[] Words(uint first, uint last)
    {
        var words = new uint[last - first + 1];
        for (uint f = first; f <= last; f++) words[f - first] = Word(f);
        return words;
    }

    private static bool Offer(MeshInputLog log, uint first, uint last, out uint newStart, out uint[] newValues) =>
        log.Offer(Slot, first, Words(first, last), out newStart, out newValues);

    private static void Offer(MeshInputLog log, uint first, uint last) => Offer(log, first, last, out _, out _);

    [Fact]
    public void Frames_become_contiguous_in_order()
    {
        var log = new MeshInputLog(4);

        Assert.True(Offer(log, 1, 3, out var s1, out var v1));
        Assert.Equal(1u, s1);
        Assert.Equal(Words(1, 3), v1);
        Assert.Equal(3u, log.Frontier(Slot));

        Assert.False(Offer(log, 6, 7, out _, out var v2));
        Assert.Empty(v2);
        Assert.Equal(3u, log.Frontier(Slot));

        Assert.True(Offer(log, 4, 5, out var s3, out var v3));
        Assert.Equal(4u, s3);
        Assert.Equal(Words(4, 7), v3);
        Assert.Equal(7u, log.Frontier(Slot));
        Assert.Equal(0u, log.Frontier(0));
    }

    [Fact]
    public void A_run_that_does_not_start_at_1_waits_for_the_beginning()
    {
        var log = new MeshInputLog(4);

        Assert.False(Offer(log, 20, 22, out _, out var v1));
        Assert.Empty(v1);
        Assert.Equal(0u, log.Frontier(Slot));

        Assert.True(Offer(log, 1, 19, out var s2, out var v2));
        Assert.Equal(1u, s2);
        Assert.Equal(Words(1, 22), v2);
        Assert.Equal(22u, log.Frontier(Slot));
    }

    [Fact]
    public void Frame_0_is_never_held()
    {
        var log = new MeshInputLog(4);

        Assert.True(log.Offer(Slot, 0, [Word(0), Word(1), Word(2)], out var start, out var values));
        Assert.Equal(1u, start);
        Assert.Equal(new[] { Word(1), Word(2) }, values);
        Assert.Equal(2u, log.Frontier(Slot));
        Assert.False(log.TryGet(Slot, 0, out _));
        Assert.True(log.TryGet(Slot, 1, out var w1));
        Assert.Equal(Word(1), w1);
        Assert.True(log.TryGet(Slot, 2, out var w2));
        Assert.Equal(Word(2), w2);
        Assert.False(log.TryGet(Slot, 3, out _));
    }

    [Fact]
    public void A_different_word_for_a_held_frame_is_ignored_and_counted()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 5);
        Offer(log, 8, 8);   // held, not contiguous
        Assert.Equal(0, log.Conflicts);

        // The same words again: no conflict, nothing new.
        Assert.False(Offer(log, 1, 5, out _, out _));
        Assert.Equal(0, log.Conflicts);

        // A different word for contiguous frame 3 and for gap-held frame 8.
        Assert.False(log.Offer(Slot, 3, [0xdeadu], out _, out _));
        Assert.Equal(1, log.Conflicts);
        Assert.True(log.TryGet(Slot, 3, out var w3));
        Assert.Equal(Word(3), w3);

        Assert.False(log.Offer(Slot, 8, [0xbeefu], out _, out _));
        Assert.Equal(2, log.Conflicts);

        // Filling the gap keeps the first word offered for frame 8.
        Assert.True(Offer(log, 6, 7, out var start, out var values));
        Assert.Equal(6u, start);
        Assert.Equal(Words(6, 8), values);
        Assert.Equal(2, log.Conflicts);
    }

    [Fact]
    public void A_frozen_slot_takes_nothing_new()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        Assert.False(log.IsFrozen(Slot));

        log.Freeze(Slot);
        Assert.True(log.IsFrozen(Slot));
        Assert.False(log.IsFrozen(0));

        Assert.False(Offer(log, 31, 35, out _, out var values));
        Assert.Empty(values);
        Assert.Equal(30u, log.Frontier(Slot));
        Assert.False(log.TryGet(Slot, 31, out _));
    }

    [Fact]
    public void A_frozen_slot_can_be_opened_up_to_a_frame_without_a_fix()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        Offer(log, 32, 33);   // held past a gap
        log.Freeze(Slot);

        Assert.False(log.AcceptFrozenUpTo(Slot, 34, out _, out var none));   // nothing new became contiguous
        Assert.Empty(none);
        Assert.False(log.IsFixed(Slot));
        Assert.True(log.IsFrozen(Slot));

        // Frame 31 closes the gap: 31 to 34 become contiguous, 35 and later are still refused.
        Assert.True(Offer(log, 31, 36, out var start, out var values));
        Assert.Equal(31u, start);
        Assert.Equal(Words(31, 34), values);
        Assert.Equal(34u, log.Frontier(Slot));

        // The limit only rises.
        Assert.False(log.AcceptFrozenUpTo(Slot, 32, out _, out _));
        Assert.False(Offer(log, 35, 35, out _, out _));
        Assert.Equal(34u, log.Frontier(Slot));
    }

    [Fact]
    public void Opening_a_frozen_slot_uses_frames_held_past_a_gap_up_to_the_new_limit_only()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        Offer(log, 32, 40);   // held past a gap before the freeze
        log.Freeze(Slot);
        Assert.False(Offer(log, 31, 31, out _, out _));   // refused while frozen at 30
        Assert.Equal(30u, log.Frontier(Slot));

        Assert.False(log.AcceptFrozenUpTo(Slot, 35, out _, out _));   // 31 is still missing
        Assert.True(Offer(log, 31, 31, out var start, out var values));
        Assert.Equal(31u, start);
        Assert.Equal(Words(31, 35), values);   // 32 to 35 waited behind it; 36 to 40 stay past the limit
        Assert.Equal(35u, log.Frontier(Slot));
    }

    [Fact]
    public void Opening_a_slot_that_is_not_frozen_or_is_fixed_does_nothing()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        Assert.False(log.AcceptFrozenUpTo(Slot, 40, out _, out _));
        Assert.True(Offer(log, 31, 50, out _, out _));   // not frozen: no limit was set
        Assert.Equal(50u, log.Frontier(Slot));

        log.Freeze(Slot);
        log.Fix(Slot, 55);
        Assert.False(log.AcceptFrozenUpTo(Slot, 60, out _, out _));
        Offer(log, 51, 60);
        Assert.Equal(55u, log.Frontier(Slot));
    }

    [Fact]
    public void A_fixed_slot_takes_frames_up_to_the_fix_only()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        log.Freeze(Slot);
        Assert.False(log.IsFixed(Slot));

        log.Fix(Slot, 33);
        Assert.True(log.IsFixed(Slot));
        Assert.Equal(33u, log.FixedAt(Slot));

        Assert.True(Offer(log, 31, 35, out var start, out var values));
        Assert.Equal(31u, start);
        Assert.Equal(Words(31, 33), values);
        Assert.Equal(33u, log.Frontier(Slot));
        Assert.False(log.TryGet(Slot, 34, out _));
    }

    [Fact]
    public void A_fix_drops_frames_held_beyond_it()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 30);
        Offer(log, 34, 36);   // held before the fix, not contiguous
        log.Fix(Slot, 33);

        Assert.True(Offer(log, 31, 33, out _, out var values));
        Assert.Equal(Words(31, 33), values);
        Assert.Equal(33u, log.Frontier(Slot));
    }

    [Fact]
    public void CopyRun_gives_at_most_what_it_is_asked()
    {
        var log = new MeshInputLog(4);
        Offer(log, 1, 45);
        Offer(log, 50, 52);   // not contiguous: never copied

        var into = new uint[30];
        Assert.Equal(30, log.CopyRun(Slot, 0, into));
        Assert.Equal(Words(1, 30), into);

        Assert.Equal(15, log.CopyRun(Slot, 30, into));
        Assert.Equal(Words(31, 45), into[..15]);

        Assert.Equal(0, log.CopyRun(Slot, 45, into));
        Assert.Equal(0, log.CopyRun(0, 0, into));
    }
}
