// MatchStart.cs
namespace OVS.Rollback.Core
{
    /// <summary>When a match that is not a mesh match starts its ping phase.</summary>
    internal static class MatchStart
    {
        /// <summary>
        /// How many connected non-spectator players the ping phase waits for. The relay (an engine that owns its receive
        /// loop) waits as it always has: the config's max players (spectator entries included) minus the spectators
        /// connected so far and the bots, so it waits for every configured spectator. An engine hosted by a node does
        /// not wait for spectators: the team-side slots (max players minus spectator entries) that are not bots. Bots
        /// occupy slots but never connect.
        /// </summary>
        public static int PlayersToWaitFor(bool hostedByNode, int maxPlayers, int teamSlotCount, int connectedSpectators, int bots)
            => hostedByNode ? teamSlotCount - bots : maxPlayers - connectedSpectators - bots;

        /// <summary>
        /// Whether a Ready that completes "every connected game is ready" sends StartGame to every game (and raises the
        /// start events). The relay always does, as it always has. An engine hosted by a node whose tick loop already
        /// runs does not: that Ready is a late one, and only its sender is sent StartGame.
        /// </summary>
        public static bool StartGameToEveryone(bool hostedByNode, bool tickRunning) => !hostedByNode || !tickRunning;
    }
}
