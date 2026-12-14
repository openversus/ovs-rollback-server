using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// Which in-match notice the node sends, and when (design "When each one fires"), tested without a socket.
/// </summary>
public class MeshNoticeRulesTests
{
    private static MeshPlayerFacts Facts(bool isFixed = false, bool frozen = false, bool everFrozen = false, bool gameLeft = false,
        bool steppedDown = false, bool playerQuit = false, bool reportedEnd = false, long silence = 0, bool gaveUp = false) =>
        new(HasRecord: true, Fixed: isFixed, Frozen: frozen, EverFrozen: everFrozen, GameLeft: gameLeft, SteppedDown: steppedDown,
            PlayerQuit: playerQuit, GaveUp: gaveUp, ReportedEnd: reportedEnd, SilenceMicros: silence);

    // How many players are stalled (MeshNoticeRules.IsStalled).
    private const int Nobody = 0;
    private const int One = 1;
    private const int Two = 2;
    private const int EveryOther = 3;

    // ── ForOtherPlayer ──

    [Fact]
    public void The_ordinary_end_of_a_match_fires_nothing()
    {
        // A leaver whose game reported the end: fixed after a leave, even marked.
        var leaver = Facts(isFixed: true, gameLeft: true, reportedEnd: true);
        Assert.Null(MeshNoticeRules.ForOtherPlayer(leaver, localReportedEnd: false, localGone: false, microsSinceOutFirstSeen: 10_000_000));
        Assert.Null(MeshNoticeRules.ForOtherPlayer(leaver with { PlayerQuit = true }, false, false, 10_000_000));
        // This game reported the end: nothing about anyone.
        var plain = Facts(isFixed: true, gameLeft: true);
        Assert.Null(MeshNoticeRules.ForOtherPlayer(plain, localReportedEnd: true, localGone: false, microsSinceOutFirstSeen: 10_000_000));
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true), localReportedEnd: true, localGone: false, microsSinceOutFirstSeen: 10_000_000));
    }

    [Fact]
    public void A_give_up_leaver_gets_no_notice_at_once_or_after_the_wait()
    {
        // It gave up waiting: nobody's lost connection, whatever the freeze or the fix says, now and after the record wait.
        foreach (var giver in new[]
                 {
                     Facts(gameLeft: true, gaveUp: true),
                     Facts(isFixed: true, gameLeft: true, gaveUp: true),
                     Facts(isFixed: true, everFrozen: true, gameLeft: true, gaveUp: true),
                 })
        {
            Assert.True(MeshNoticeRules.IsGiveUpLeave(giver));
            Assert.Null(MeshNoticeRules.ForOtherPlayer(giver, false, false, 0));
            Assert.Null(MeshNoticeRules.ForOtherPlayer(giver, false, false, MeshNoticeRules.RecordWaitMicros));
            Assert.Null(MeshNoticeRules.ForOtherPlayer(giver, false, false, 10_000_000));
        }
        // Not a give-up: no mark, or the quit mark as well (the quit mark wins).
        Assert.False(MeshNoticeRules.IsGiveUpLeave(Facts(gameLeft: true)));
        Assert.False(MeshNoticeRules.IsGiveUpLeave(Facts(gameLeft: true, playerQuit: true, gaveUp: true)));
    }

    [Fact]
    public void The_quit_mark_wins_over_the_give_up_mark() =>
        Assert.Equal(MatchNoticeKind.Left,
            MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true, everFrozen: true, gameLeft: true, playerQuit: true, gaveUp: true), false, false, 0));

    [Fact]
    public void A_quit_is_left() =>
        Assert.Equal(MatchNoticeKind.Left, MeshNoticeRules.ForOtherPlayer(Facts(gameLeft: true, playerQuit: true), false, false, 0));

    [Fact]
    public void A_quit_that_was_frozen_is_still_left() =>
        Assert.Equal(MatchNoticeKind.Left,
            MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true, everFrozen: true, gameLeft: true, playerQuit: true), false, false, 0));

    [Fact]
    public void A_leave_without_the_mark_is_a_lost_connection() =>
        Assert.Equal(MatchNoticeKind.LostConnection, MeshNoticeRules.ForOtherPlayer(Facts(gameLeft: true), false, false, 0));

    [Fact]
    public void A_stepped_down_player_is_a_lost_connection() =>
        Assert.Equal(MatchNoticeKind.LostConnection, MeshNoticeRules.ForOtherPlayer(Facts(steppedDown: true), false, false, 0));

    [Fact]
    public void A_vanish_is_a_lost_connection() =>
        Assert.Equal(MatchNoticeKind.LostConnection, MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true, everFrozen: true), false, false, 0));

    [Fact]
    public void A_fix_with_no_record_waits_then_is_a_lost_connection()
    {
        var fixedOnly = Facts(isFixed: true);
        Assert.Null(MeshNoticeRules.ForOtherPlayer(fixedOnly, false, false, 499_999));
        Assert.Equal(MatchNoticeKind.LostConnection, MeshNoticeRules.ForOtherPlayer(fixedOnly, false, false, 500_000));
    }

    [Fact]
    public void A_mark_that_arrives_after_the_fix_is_still_a_quit()
    {
        // The beacon's fix first: nothing decided yet.
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true), false, false, 200_000));
        // The marked record within the wait: left.
        Assert.Equal(MatchNoticeKind.Left,
            MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true, gameLeft: true, playerQuit: true), false, false, 499_999));
    }

    [Fact]
    public void Nothing_about_others_once_this_game_is_gone()
    {
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(gameLeft: true, playerQuit: true), false, localGone: true, 0));
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(steppedDown: true), false, localGone: true, 0));
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(isFixed: true), false, localGone: true, 10_000_000));
    }

    [Fact]
    public void A_player_still_in_the_match_fires_nothing() =>
        Assert.Null(MeshNoticeRules.ForOtherPlayer(Facts(frozen: true, everFrozen: true), false, false, 10_000_000));

    // ── ForOwnEnd ──

    [Fact]
    public void Cut_off_and_kicked_is_your_connection() =>
        Assert.Equal(MatchNoticeKind.YourConnection, MeshNoticeRules.ForOwnEnd(true, true, MeshOutCause.None, false, false, Nobody, false));

    [Fact]
    public void Own_slot_out_and_kicked_is_your_connection() =>
        Assert.Equal(MatchNoticeKind.YourConnection, MeshNoticeRules.ForOwnEnd(true, false, MeshOutCause.OwnSlot, false, false, Nobody, false));

    [Fact]
    public void Out_for_another_cause_and_kicked_is_dropped() =>
        Assert.Equal(MatchNoticeKind.Dropped, MeshNoticeRules.ForOwnEnd(true, false, MeshOutCause.Other, false, false, Nobody, false));

    [Fact]
    public void Called_off_and_kicked_is_called_off() =>
        Assert.Equal(MatchNoticeKind.CalledOff, MeshNoticeRules.ForOwnEnd(true, false, MeshOutCause.None, true, false, Nobody, false));

    [Fact]
    public void Not_kicked_is_nothing()
    {
        Assert.Null(MeshNoticeRules.ForOwnEnd(false, true, MeshOutCause.OwnSlot, true, false, EveryOther, false));
        Assert.Null(MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.Other, false, false, One, false));
    }

    [Fact]
    public void A_give_up_with_every_other_player_stalled_is_abandoned_never_your_connection() =>
        Assert.Equal(MatchNoticeKind.Abandoned, MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.None, false, true, EveryOther, false));

    [Fact]
    public void A_give_up_with_players_stalled_is_abandoned()
    {
        Assert.Equal(MatchNoticeKind.Abandoned, MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.None, false, true, One, false));
        Assert.Equal(MatchNoticeKind.Abandoned, MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.None, false, true, Two, false));
    }

    [Fact]
    public void A_give_up_with_nobody_stalled_is_dropped() =>
        Assert.Equal(MatchNoticeKind.Dropped, MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.None, false, true, Nobody, false));

    [Fact]
    public void Cut_off_wins_over_called_off() =>
        Assert.Equal(MatchNoticeKind.YourConnection, MeshNoticeRules.ForOwnEnd(true, true, MeshOutCause.None, true, false, Nobody, false));

    [Fact]
    public void Only_one_explanation()
    {
        Assert.Null(MeshNoticeRules.ForOwnEnd(true, true, MeshOutCause.OwnSlot, true, false, Nobody, alreadyExplained: true));
        Assert.Null(MeshNoticeRules.ForOwnEnd(false, false, MeshOutCause.None, false, true, EveryOther, alreadyExplained: true));
    }

    // ── ForHold ──

    [Fact]
    public void A_hold_under_two_seconds_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(1.999, false, false, true, One, false));

    [Fact]
    public void A_hold_with_a_frozen_slot_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(3.0, anySlotFrozen: true, false, true, One, false));

    [Fact]
    public void A_hold_with_a_fix_since_it_began_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(3.0, false, aSlotFixedSinceTheHoldBegan: true, true, One, false));

    [Fact]
    public void A_hold_on_a_game_no_longer_served_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(3.0, false, false, gameStillServed: false, One, false));

    [Fact]
    public void A_hold_already_announced_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(3.0, false, false, true, One, alreadyThisHold: true));

    [Fact]
    public void A_hold_with_nobody_stalled_is_nothing() =>
        Assert.Null(MeshNoticeRules.ForHold(3.0, false, false, true, Nobody, false));

    [Fact]
    public void A_hold_with_one_player_stalled_is_waiting() =>
        Assert.Equal(MatchNoticeKind.Waiting, MeshNoticeRules.ForHold(2.0, false, false, true, One, false));

    [Fact]
    public void A_hold_with_two_players_stalled_is_waiting() =>
        Assert.Equal(MatchNoticeKind.Waiting, MeshNoticeRules.ForHold(2.0, false, false, true, Two, false));

    [Fact]
    public void A_hold_with_every_other_player_stalled_is_waiting_never_waiting_on_you() =>
        Assert.Equal(MatchNoticeKind.Waiting, MeshNoticeRules.ForHold(2.0, false, false, true, EveryOther, false));

    // ── IsStalled ──

    [Fact]
    public void A_player_in_contact_whose_frontier_has_not_moved_is_stalled()
    {
        Assert.True(MeshNoticeRules.IsStalled(Facts(), 500, 500));
        Assert.True(MeshNoticeRules.IsStalled(Facts(silence: MeshNoticeRules.ContactMicros - 1), 500, 500));
    }

    [Fact]
    public void A_silent_player_is_not_stalled() =>
        Assert.False(MeshNoticeRules.IsStalled(Facts(silence: MeshNoticeRules.ContactMicros), 500, 500));

    [Fact]
    public void A_player_whose_frontier_moved_by_one_frame_is_not_stalled() =>
        Assert.False(MeshNoticeRules.IsStalled(Facts(), 500, 501));

    [Fact]
    public void A_fixed_frozen_left_or_stepped_down_player_is_not_stalled()
    {
        Assert.False(MeshNoticeRules.IsStalled(Facts(isFixed: true), 500, 500));
        Assert.False(MeshNoticeRules.IsStalled(Facts(frozen: true, everFrozen: true), 500, 500));
        Assert.False(MeshNoticeRules.IsStalled(Facts(gameLeft: true), 500, 500));
        Assert.False(MeshNoticeRules.IsStalled(Facts(steppedDown: true), 500, 500));
    }

    // ── IsPlayerQuit ──

    [Theory]
    //          served kicked reportedEnd expected      (reason 0, no failure before, play 44 ms before)
    [InlineData(true,   false, false,      true)]    // the player chose to leave
    [InlineData(false,  false, false,      false)]   // no longer served (a give-up)
    [InlineData(true,   true,  false,      false)]   // kicked
    [InlineData(true,   false, true,       false)]   // the game reported the end
    public void IsPlayerQuit_cases(bool served, bool kicked, bool reportedEnd, bool expected) =>
        Assert.Equal(expected, MeshNoticeRules.IsPlayerQuit(served, kicked, reportedEnd, reason: 0, failedBefore: false, microsSinceLastPlay: 44_000));

    [Fact]
    public void A_reason_0_with_play_44_ms_before_is_a_quit() =>
        Assert.True(MeshNoticeRules.IsPlayerQuit(true, false, false, reason: 0, failedBefore: false, microsSinceLastPlay: 44_000));

    [Fact]
    public void A_reason_3_is_never_a_quit() =>
        Assert.False(MeshNoticeRules.IsPlayerQuit(true, false, false, reason: 3, failedBefore: false, microsSinceLastPlay: 44_000));

    [Fact]
    public void A_reason_0_after_a_reason_3_is_not_a_quit() =>
        // Recent play on purpose: only the earlier failure decides it.
        Assert.False(MeshNoticeRules.IsPlayerQuit(true, false, false, reason: 0, failedBefore: true, microsSinceLastPlay: 44_000));

    [Theory]
    [InlineData(0L, true)]
    [InlineData(MeshNoticeRules.QuitLiveMicros, true)]          // 3,000,000: still a quit
    [InlineData(MeshNoticeRules.QuitLiveMicros + 1, false)]     // 3,000,001: not
    [InlineData(5_000_000L, false)]                             // the failed game's reason 0, 5.0 s after it stopped playing
    public void A_quit_needs_play_within_the_live_window(long microsSinceLastPlay, bool expected) =>
        Assert.Equal(expected, MeshNoticeRules.IsPlayerQuit(true, false, false, reason: 0, failedBefore: false, microsSinceLastPlay));

    [Fact]
    public void No_play_ever_seen_is_not_a_quit() =>
        // The node passes -1 when the game never sent an Input or a MatchResult in this session.
        Assert.False(MeshNoticeRules.IsPlayerQuit(true, false, false, reason: 0, failedBefore: false, microsSinceLastPlay: -1));

    [Theory]
    //          served kicked reportedEnd reason expected
    [InlineData(true,   false, false,      3,     true)]    // the game's own session failed
    [InlineData(true,   false, false,      0,     false)]   // a goodbye, not a failure
    [InlineData(true,   true,  false,      3,     false)]   // kicked: explained by the kick
    [InlineData(false,  false, false,      3,     false)]   // no longer served
    [InlineData(true,   false, true,       3,     false)]   // the game reported the end
    public void IsOwnFailure_cases(bool served, bool kicked, bool reportedEnd, byte reason, bool expected) =>
        Assert.Equal(expected, MeshNoticeRules.IsOwnFailure(served, kicked, reportedEnd, reason));

    // ── Names ──

    [Fact]
    public void Names_never_carry_this_player_or_a_spectator()
    {
        var config = new Dictionary<ushort, string> { [0] = "Self", [1] = "Reindog", [2] = "Velma" };
        string? Lookup(ushort p) => config.TryGetValue(p, out var n) ? n : null;
        var names = MeshNoticeRules.NamesOf([0, 1, 5, 8888, 2], self: 0, Lookup);
        Assert.Equal(new string?[] { "Reindog", null, "Velma" }, names);
        Assert.DoesNotContain("Self", names);
        // An index with no entry reads "A player", never this player's name.
        Assert.Equal("A player", MatchNotices.JoinNames(MeshNoticeRules.NamesOf([5], self: 0, Lookup)));
        Assert.Empty(MeshNoticeRules.NamesOf([0], self: 0, Lookup));
    }

    [Fact]
    public void Own_freeze_needs_a_give_up_leaver_a_silent_game_still_served_no_end_and_not_told_yet()
    {
        const long Silent = 5_000_000;
        Assert.True(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, Silent, localGone: false, localReportedEnd: false, alreadyTold: false));
        // Each condition alone turns it off.
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: false, Silent, localGone: false, localReportedEnd: false, alreadyTold: false));
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, 1_000_000, localGone: false, localReportedEnd: false, alreadyTold: false));
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, Silent, localGone: true, localReportedEnd: false, alreadyTold: false));
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, Silent, localGone: false, localReportedEnd: true, alreadyTold: false));
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, Silent, localGone: false, localReportedEnd: false, alreadyTold: true));
    }

    [Fact]
    public void Own_freeze_starts_at_two_seconds_of_silence_and_never_for_a_game_never_seen_playing()
    {
        Assert.Equal(2_000_000, MeshNoticeRules.OwnFreezeMicros);
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, 1_999_999, localGone: false, localReportedEnd: false, alreadyTold: false));
        Assert.True(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, 2_000_000, localGone: false, localReportedEnd: false, alreadyTold: false));
        Assert.False(MeshNoticeRules.IsOwnFreeze(sawGiveUpLeaver: true, -1, localGone: false, localReportedEnd: false, alreadyTold: false));
    }
}
