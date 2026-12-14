// MeshDecision.cs
namespace OVS.Rollback.P2P
{
    /// <summary>A player pair's path as both ends report it.</summary>
    public enum MeshPair
    {
        /// <summary>Neither end has reported failure, and not both have reported it open.</summary>
        Unresolved,
        /// <summary>Both ends report it open.</summary>
        Open,
        /// <summary>Either end reports its punch failed.</summary>
        Failed
    }

    public enum MeshVerdict
    {
        /// <summary>Not decided yet: ask again when more reports arrive or the deadline passes.</summary>
        Wait,
        /// <summary>Every node runs its own engine and exchanges inputs with every other.</summary>
        Mesh,
        /// <summary>An older node is in the match: host + forwarders, exactly as today.</summary>
        Host,
        /// <summary>No P2P for this match: the cloud relay, as today.</summary>
        Relay
    }

    /// <summary>
    /// What the coordinator knows when it decides. Spectators are not part of it: only player nodes and player pairs
    /// count. Heard and Older are per player and supplied by the caller, so the verdict need not know who the
    /// coordinator is.
    /// </summary>
    public sealed record MeshView(
        IReadOnlyList<ushort> Players,
        Func<ushort, bool> Heard,
        Func<ushort, bool> Older,
        Func<ushort, ushort, MeshPair> Pair,
        bool DeadlinePassed);

    /// <summary>
    /// The coordinator's verdict on whether a match runs as a mesh, a pure function of what the nodes report (the
    /// spec's "When a match is a mesh match", rules 1 to 7 in that order), so it can be tested without a network and
    /// gives the same answer for the same reports.
    /// </summary>
    public static class MeshDecision
    {
        public static MeshVerdict Decide(MeshView view, bool carryUnpunched, out string reason)
        {
            var players = view.Players;

            // Rule 1: an older node decides it, whatever else is pending; the match must run the way it understands.
            foreach (var p in players)
            {
                if (view.Older(p))
                {
                    reason = $"Player {p} runs an older node, so the match runs with a host.";
                    return MeshVerdict.Host;
                }
            }

            // Rules 2 and 7: before the deadline, anything unknown means wait; at it, a silent node means relay.
            foreach (var p in players)
            {
                if (view.Heard(p)) continue;
                if (!view.DeadlinePassed)
                {
                    reason = $"Waiting for a status from player {p}.";
                    return MeshVerdict.Wait;
                }
                reason = $"Player {p} was never heard from by the punch deadline, so the match uses the relay.";
                return MeshVerdict.Relay;
            }

            var failed = new List<(ushort A, ushort B)>();
            for (int i = 0; i < players.Count; i++)
            {
                for (int j = i + 1; j < players.Count; j++)
                {
                    ushort a = players[i], b = players[j];
                    switch (view.Pair(a, b))
                    {
                        case MeshPair.Open:
                            break;
                        case MeshPair.Unresolved when !view.DeadlinePassed:
                            reason = $"Waiting for the punch between players {a} and {b}.";
                            return MeshVerdict.Wait;
                        default:   // Failed, or Unresolved at the deadline (rule 7)
                            failed.Add((a, b));
                            break;
                    }
                }
            }

            // Rule 3.
            if (failed.Count == 0)
            {
                reason = "Every player pair has an open path.";
                return MeshVerdict.Mesh;
            }

            // Rule 4.
            if (!carryUnpunched)
            {
                var (a, b) = failed[0];
                reason = $"No direct path between players {a} and {b}, and carrying is off, so the match uses the relay.";
                return MeshVerdict.Relay;
            }

            // Rule 5.
            foreach (var (a, b) in failed)
            {
                if (!HasCarrier(view, a, b))
                {
                    reason = $"No direct path between players {a} and {b} and no player reaches both, so the match uses the relay.";
                    return MeshVerdict.Relay;
                }
            }
            reason = failed.Count == 1
                ? $"Players {failed[0].A} and {failed[0].B} have no direct path but another player carries them."
                : $"{failed.Count} player pairs have no direct path but each has a player that carries it.";
            return MeshVerdict.Mesh;
        }

        private static bool HasCarrier(MeshView view, ushort a, ushort b)
        {
            foreach (var c in view.Players)
            {
                if (c == a || c == b) continue;
                if (view.Pair(a, c) == MeshPair.Open && view.Pair(c, b) == MeshPair.Open) return true;
            }
            return false;
        }

        /// <summary>
        /// The pair's effective round trip: its own when open, else the lowest sum of two open legs through a player;
        /// -1 when neither. <paramref name="rttMs"/> gives a negative value for a pair that is not open.
        /// </summary>
        public static int EffectiveRttMs(IReadOnlyList<ushort> players, ushort a, ushort b, Func<ushort, ushort, int> rttMs)
        {
            int direct = rttMs(a, b);
            if (direct >= 0) return direct;

            int best = -1;
            foreach (var c in players)
            {
                if (c == a || c == b) continue;
                int first = rttMs(a, c), second = rttMs(c, b);
                if (first < 0 || second < 0) continue;
                int sum = first + second;
                if (best < 0 || sum < best) best = sum;
            }
            return best;
        }

        /// <summary>
        /// The order of coordinators (stage 2 spec, "Terms used below"): the config's host first, then the other players
        /// by ascending index. A node's place is its position here; the place of whoever speaks as coordinator is the
        /// beacon's term. Spectators are never in it.
        /// </summary>
        public static IReadOnlyList<ushort> SuccessionOrder(ushort host, IEnumerable<ushort> players)
        {
            var order = new List<ushort> { host };
            order.AddRange(players.Where(p => p != host && p < P2PProtocol.FirstSpectatorIndex).Distinct().OrderBy(p => p));
            return order;
        }
    }
}
