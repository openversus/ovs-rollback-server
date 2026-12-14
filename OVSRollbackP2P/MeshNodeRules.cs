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
        /// Whether the local game is sent the Kick (and no longer answered): when this node is cut off, the match is called
        /// off, or this node is out of the match, unless the match ended for everyone (every player still in it reported
        /// the end). A game that reported an end alone is kicked.
        /// </summary>
        public static bool KickGame(bool cutOff, bool calledOff, bool outOfMatch, bool everyPlayerReportedTheEnd) =>
            (cutOff || calledOff || outOfMatch) && !everyPlayerReportedTheEnd;

        /// <summary>Whether the node gives up a game held too long: never once the match ended for everyone (its game is left to finish).</summary>
        public static bool GiveUpGame(bool heldTooLong, bool everyPlayerReportedTheEnd) => heldTooLong && !everyPlayerReportedTheEnd;

        /// <summary>What a fix line names as its cause: a slot ever frozen was fixed after a freeze, any other after a leave.</summary>
        public static string FixCause(bool everFrozen) => everFrozen ? "a freeze" : "a leave";
    }
}
