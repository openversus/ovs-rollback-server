// MeshNoticeRules.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// Which in-match notice the node sends its own player, and when (design "When each one fires"), kept pure so it is
    /// tested without a socket. The node reads the session's facts and latches and calls these; the words are in
    /// <see cref="MatchNotices"/>. Nothing here changes a mesh decision.
    /// </summary>
    public static class MeshNoticeRules
    {
        /// <summary>How long a fix with no record of how the player left waits for that record (the quit mark may follow the beacon).</summary>
        public const long RecordWaitMicros = 500_000;

        /// <summary>How long the hold must be on without a break before a waiting notice.</summary>
        public const double HoldSeconds = 2.0;

        /// <summary>
        /// How long this node's own game must have sent no play traffic (an Input or a MatchResult) for a give-up leave
        /// by another player to be its game's freeze: the hold's <see cref="HoldSeconds"/>, as micros.
        /// </summary>
        public const long OwnFreezeMicros = 2_000_000;

        /// <summary>How recently a player must have been heard from to count as in contact for a stalled hold.</summary>
        public const long ContactMicros = 500_000;

        /// <summary>
        /// How recent the game's last play traffic (an Input or a MatchResult) must be for its goodbye to be a quit. A
        /// player who leaves sends reason 0 tens of milliseconds after the last Input (at most about 1.5 s with the mod's
        /// exit hook); a failed session stops play traffic and sends reason 0 only 5.0 s after its reason 3.
        /// </summary>
        public const long QuitLiveMicros = 3_000_000;

        /// <summary>
        /// A leave is the player's own when the game is still served, was not kicked, has reported no end of match, says
        /// reason 0, sent no Disconnecting with another reason before in this session, and sent play traffic within
        /// <see cref="QuitLiveMicros"/>. A negative <paramref name="microsSinceLastPlay"/> means no play traffic was ever
        /// seen: not a quit. The mod's ParentQuit passes reason 0.
        /// </summary>
        public static bool IsPlayerQuit(bool gameStillServed, bool kicked, bool localReportedEnd, byte reason, bool failedBefore, long microsSinceLastPlay) =>
            gameStillServed && !kicked && !localReportedEnd && reason == 0 && !failedBefore
            && microsSinceLastPlay >= 0 && microsSinceLastPlay <= QuitLiveMicros;

        /// <summary>
        /// The game's own session failed: a Disconnecting with a reason other than 0 from a game still served, not kicked,
        /// that reported no end of match. This player's own abnormal end (notice 9 to it; the others see notice 2).
        /// </summary>
        public static bool IsOwnFailure(bool gameStillServed, bool kicked, bool localReportedEnd, byte reason) =>
            gameStillServed && !kicked && !localReportedEnd && reason != 0;

        /// <summary>
        /// The notice about another player: null while nothing is to be said or it is not decided yet. Nothing once this
        /// node's game is gone or the match ended (for this game, or by that player's game reporting the end). A marked
        /// leave is "left", whatever the freeze says; a give-up leave (<see cref="IsGiveUpLeave"/>) is nothing, for good:
        /// that player gave up waiting and is nobody's lost connection; a cut-off, a freeze or an unmarked leave is "lost
        /// connection"; a fix with no record of how waits <see cref="RecordWaitMicros"/> for the record, then is "lost
        /// connection".
        /// </summary>
        public static MatchNoticeKind? ForOtherPlayer(MeshPlayerFacts p, bool localReportedEnd, bool localGone, long microsSinceOutFirstSeen)
        {
            if (localGone || localReportedEnd || p.ReportedEnd) return null;
            if (!(p.Fixed || p.GameLeft || p.SteppedDown)) return null;
            if (p.PlayerQuit) return MatchNoticeKind.Left;
            if (IsGiveUpLeave(p)) return null;
            if (p.SteppedDown || p.EverFrozen || p.GameLeft) return MatchNoticeKind.LostConnection;
            return microsSinceOutFirstSeen >= RecordWaitMicros ? MatchNoticeKind.LostConnection : null;
        }

        /// <summary>
        /// The player's record carries the give-up mark and not the quit mark (the quit mark wins): no notice about that
        /// player, and the null from <see cref="ForOtherPlayer"/> is final for the match, not "not yet".
        /// </summary>
        public static bool IsGiveUpLeave(MeshPlayerFacts p) => p.GaveUp && !p.PlayerQuit;

        /// <summary>
        /// Notice 10: another player left with the give-up mark while this node's own game has sent no play traffic for
        /// at least <see cref="OwnFreezeMicros"/>, so the others gave up waiting on this game. A negative
        /// <paramref name="microsSinceLastPlay"/> (a game never seen playing) is not a freeze. Not when this game is gone
        /// (left, no longer served, kicked) or reported an end, and once per match.
        /// </summary>
        public static bool IsOwnFreeze(bool sawGiveUpLeaver, long microsSinceLastPlay, bool localGone, bool localReportedEnd, bool alreadyTold) =>
            sawGiveUpLeaver && microsSinceLastPlay >= OwnFreezeMicros && !localGone && !localReportedEnd && !alreadyTold;

        /// <summary>
        /// Why this player's own match ended abnormally, once: cut off or its own slot fixed below its game is this
        /// player's connection; out of the match for another cause is a drop of unknown cause; then a call-off; a give-up
        /// is the abandoned notice when some player was stalled at the give-up (<see cref="IsStalled"/>), else a drop. A
        /// give-up is never this player's connection: every game in a hold is slowed, so nothing at a give-up shows whose
        /// connection it was.
        /// </summary>
        public static MatchNoticeKind? ForOwnEnd(bool kick, bool cutOff, MeshOutCause outCause, bool calledOff, bool gaveUp, int stalledPlayers, bool alreadyExplained)
        {
            if (alreadyExplained) return null;
            if (cutOff && kick) return MatchNoticeKind.YourConnection;
            if (outCause == MeshOutCause.OwnSlot && kick) return MatchNoticeKind.YourConnection;
            if (outCause == MeshOutCause.Other && kick) return MatchNoticeKind.Dropped;
            if (calledOff && kick) return MatchNoticeKind.CalledOff;
            if (gaveUp) return stalledPlayers > 0 ? MatchNoticeKind.Abandoned : MatchNoticeKind.Dropped;
            return null;
        }

        /// <summary>
        /// A hold that keeps going: on for <see cref="HoldSeconds"/> without a break, nothing frozen, nothing fixed since
        /// it began, the game still served, not yet announced, and at least one player stalled (<see cref="IsStalled"/>);
        /// the stalled players are named.
        /// </summary>
        public static MatchNoticeKind? ForHold(double heldSeconds, bool anySlotFrozen, bool aSlotFixedSinceTheHoldBegan, bool gameStillServed, int stalledPlayers, bool alreadyThisHold)
        {
            if (heldSeconds < HoldSeconds || anySlotFrozen || aSlotFixedSinceTheHoldBegan || !gameStillServed || alreadyThisHold) return null;
            // WaitingOnYou is never returned: nothing a node holds shows that a hold is its own player's connection (every
            // game in a hold is slowed). Its text stays in MatchNotices, unfired.
            return stalledPlayers > 0 ? MatchNoticeKind.Waiting : null;
        }

        /// <summary>
        /// A player a hold can be said to wait on: still in contact with this node (silent for less than
        /// <see cref="ContactMicros"/>), not fixed, not frozen, with no record of having left or stepped down, and whose slot
        /// has produced no new frame here since the hold began. A held but healthy game keeps producing frames (slowed,
        /// never stopped); a silent player is a vanish in progress, which other notices cover.
        /// </summary>
        public static bool IsStalled(MeshPlayerFacts p, uint frontierAtHoldStart, uint frontierNow) =>
            !p.Fixed && !p.Frozen && !p.GameLeft && !p.SteppedDown && p.SilenceMicros < ContactMicros
            && frontierNow == frontierAtHoldStart;

        /// <summary>
        /// The names a notice may carry for <paramref name="players"/>: never this node's own player and never a
        /// spectator's index (both dropped); an index the lookup does not know reads as null ("A player"), never as
        /// someone else's name. Order kept.
        /// </summary>
        public static IReadOnlyList<string?> NamesOf(IEnumerable<ushort> players, ushort self, Func<ushort, string?> lookup)
        {
            var names = new List<string?>();
            foreach (var p in players)
            {
                if (p == self || p >= P2PProtocol.FirstSpectatorIndex) continue;
                names.Add(lookup(p));
            }
            return names;
        }
    }
}
