// MeshNodeRules.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// The node's own choices at the end of a mesh match, kept pure so they are tested without a socket (stage 2 spec,
    /// "The cut-off node", "A match called off", "Out of the match", "The Kick and a match that really ended", "Server
    /// notices", "Logs"). The node reads the session's latches and calls these.
    /// </summary>
    public static class MeshNodeRules
    {
        /// <summary>
        /// Whether this node posts the end-of-match notice now. Never when it already posted or is out of the match; when
        /// cut off, only if the others could not go on by the rule (the match is over for everyone); otherwise only the
        /// acting coordinator, once every player's slot is fixed or the match is called off.
        /// </summary>
        public static bool PostEndOfMatch(bool actingCoordinator, bool everyPlayerFixed, bool calledOff, bool cutOff, bool matchOverAtCutOff,
            bool outOfMatch, bool alreadyPosted)
        {
            if (alreadyPosted || outOfMatch) return false;
            if (cutOff) return matchOverAtCutOff;
            return actingCoordinator && (everyPlayerFixed || calledOff);
        }

        /// <summary>
        /// Whether the end-of-match notice says the match was called off (the server then voids it): the match was called
        /// off, or this node was cut off with the match over for everyone, unless every player still in it reported the end
        /// (the match ended on its results). Every other end is posted as an ordinary one.
        /// </summary>
        public static bool EndIsCallOff(bool calledOff, bool cutOff, bool matchOverAtCutOff, bool everyPlayerReportedTheEnd) =>
            (calledOff || (cutOff && matchOverAtCutOff)) && !everyPlayerReportedTheEnd;

        /// <summary>
        /// Whether the local game is sent the Kick (and no longer answered): when this node is cut off, the match is called
        /// off, or this node is out of the match, unless the match ended for everyone (every player still in it reported
        /// the end). A game that reported an end alone is kicked.
        /// </summary>
        public static bool KickGame(bool cutOff, bool calledOff, bool outOfMatch, bool everyPlayerReportedTheEnd) =>
            (cutOff || calledOff || outOfMatch) && !everyPlayerReportedTheEnd;

        /// <summary>Whether the node gives up a game held too long: never once the match ended for everyone (its game is left to finish).</summary>
        public static bool GiveUpGame(bool heldTooLong, bool everyPlayerReportedTheEnd) => heldTooLong && !everyPlayerReportedTheEnd;

        /// <summary>The shortest time between two sends of the Kick to a game still playing after it (the first Kick counts).</summary>
        public const long KickResendIntervalMicros = 250_000;

        /// <summary>How long after the first Kick a game still playing is told again; after it, never.</summary>
        public const long KickResendWindowMicros = 60_000_000;

        /// <summary>
        /// Whether a datagram from a game this node kicked is answered with the Kick again: only play traffic (Input, client
        /// type 2, or MatchResult, 4; never acks or quality data), at least <see cref="KickResendIntervalMicros"/> after the
        /// last send (the first Kick or the last re-send), at most <see cref="KickResendWindowMicros"/> after the first Kick
        /// (inclusive), and never once the game sent a Disconnecting (it read the Kick, or left).
        /// </summary>
        public static bool ResendKick(byte clientType, long microsSinceLastSend, long microsSinceFirstKick, bool disconnectingSeen) =>
            clientType is 2 or 4
            && !disconnectingSeen
            && microsSinceLastSend >= KickResendIntervalMicros
            && microsSinceFirstKick <= KickResendWindowMicros;

        /// <summary>Whether the re-sending of a Kick is over for time: more than <see cref="KickResendWindowMicros"/> since the first Kick.</summary>
        public static bool KickResendExpired(long microsSinceFirstKick) => microsSinceFirstKick > KickResendWindowMicros;

        /// <summary>What a fix line names as its cause: a slot ever frozen was fixed after a freeze, any other after a leave.</summary>
        public static string FixCause(bool everFrozen) => everFrozen ? "a freeze" : "a leave";
    }
}
