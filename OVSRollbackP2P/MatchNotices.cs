// MatchNotices.cs
namespace OVS.Rollback.P2P
{
    /// <summary>Which notice a <see cref="MatchNotice"/> is: the row of the design's table it comes from.</summary>
    public enum MatchNoticeKind : byte
    {
        Left = 1,
        LostConnection = 2,
        YourConnection = 3,
        CalledOff = 4,
        Waiting = 5,
        PoorQuality = 6,
        WaitingOnYou = 7,
        Abandoned = 8,
        Dropped = 9,
        GameFroze = 10
    }

    /// <summary>A finished notice: the text the node sends to its game, as it is shown.</summary>
    public readonly record struct MatchNotice(MatchNoticeKind Kind, string Title, string Caption);

    /// <summary>
    /// Every title and caption a player can be shown during a mesh match, in one place so the wording can be edited
    /// without hunting. The wording is deliberately sharp, so that a player cannot pass their own disconnect off as
    /// someone else's: do not soften it. Placeholders: {name} takes one name or the joined names, {names} the joined
    /// names, {reason} the stub's reason.
    /// </summary>
    public static class MatchNotices
    {
        /// <summary>How long every notice is shown, in seconds.</summary>
        public const byte Seconds = 8;

        /// <summary>What a player with an empty name reads as.</summary>
        public const string NamelessPlayer = "A player";

        // 1: another player quits mid-match.
        public const string LeftTitle = "{name} has left the match";
        public const string LeftCaption = "{name} decided to ragequit.";

        // 2: another player loses contact.
        public const string LostConnectionTitle = "{name} lost connection";
        public const string LostConnectionCaption = "{name} is having network issues and lagged out.";

        // 3: this player is the one cut off.
        public const string YourConnectionTitle = "Your connection caused a disconnect";
        public const string YourConnectionCaption =
            "YOUR connection to the other players dropped. This is NOT a problem with the mod, the servers, or the game.";

        // 4: the match is called off.
        public const string CalledOffTitle = "Match called off";
        public const string CalledOffCaption = "{names} lost connection. Too few players are left to continue.";
        /// <summary>Row 4's caption when no player can be named.</summary>
        public const string CalledOffCaptionNoNames = "Too few players are left to continue.";

        // 5: a hold that keeps going.
        public const string WaitingTitle = "Waiting for {name}";
        public const string WaitingCaption = "The match is paused as a last-ditch effort until {name}'s connection responds.";

        // 6: the stub, never fired.
        public const string PoorQualityTitle = "Poor quality match";
        public const string PoorQualityCaption = "This match may be poor quality due to {reason}";

        // 7: a hold that keeps going, and it is this player's own frames.
        public const string WaitingOnYouTitle = "Waiting for your connection";
        public const string WaitingOnYouCaption = "The match is paused as a last-ditch effort until YOUR connection responds.";

        // 8: the match gave up on a hold.
        public const string AbandonedTitle = "Match abandoned";
        public const string AbandonedCaption = "{names} never responded, and the match could not continue.";

        // 9: dropped, cause unknown.
        public const string DroppedTitle = "Disconnected from the match";
        public const string DroppedCaption = "A player's poor network connection caused the match to drop.";

        // 10: this player's own game froze and the others gave up waiting.
        public const string GameFrozeTitle = "Your game stopped responding";
        public const string GameFrozeCaption =
            "YOUR game froze and the other players could not continue. This is NOT a problem with the mod, the servers, or the other players.";

        public static MatchNotice Left(string? name) => Named(MatchNoticeKind.Left, LeftTitle, LeftCaption, "{name}", NameOf(name));

        public static MatchNotice LostConnection(string? name) =>
            Named(MatchNoticeKind.LostConnection, LostConnectionTitle, LostConnectionCaption, "{name}", NameOf(name));

        public static MatchNotice YourConnection() => new(MatchNoticeKind.YourConnection, YourConnectionTitle, YourConnectionCaption);

        /// <summary>With no names, the caption is <see cref="CalledOffCaptionNoNames"/>.</summary>
        public static MatchNotice CalledOff(IReadOnlyList<string?> names) =>
            names.Count == 0
                ? new(MatchNoticeKind.CalledOff, CalledOffTitle, CalledOffCaptionNoNames)
                : Named(MatchNoticeKind.CalledOff, CalledOffTitle, CalledOffCaption, "{names}", JoinNames(names));

        /// <summary>{name} takes the joined names; with none, <see cref="NamelessPlayer"/>.</summary>
        public static MatchNotice Waiting(IReadOnlyList<string?> names) =>
            Named(MatchNoticeKind.Waiting, WaitingTitle, WaitingCaption, "{name}", JoinNames(names));

        /// <summary>The stub: nothing calls it.</summary>
        public static MatchNotice PoorQuality(string reason) =>
            Named(MatchNoticeKind.PoorQuality, PoorQualityTitle, PoorQualityCaption, "{reason}", reason);

        public static MatchNotice WaitingOnYou() => new(MatchNoticeKind.WaitingOnYou, WaitingOnYouTitle, WaitingOnYouCaption);

        /// <summary>With no names, {names} reads <see cref="NamelessPlayer"/>.</summary>
        public static MatchNotice Abandoned(IReadOnlyList<string?> names) =>
            Named(MatchNoticeKind.Abandoned, AbandonedTitle, AbandonedCaption, "{names}", JoinNames(names));

        public static MatchNotice Dropped() => new(MatchNoticeKind.Dropped, DroppedTitle, DroppedCaption);

        public static MatchNotice GameFroze() => new(MatchNoticeKind.GameFroze, GameFrozeTitle, GameFrozeCaption);

        /// <summary>
        /// "A", "A and B", "A, B and C". A null or blank name reads <see cref="NamelessPlayer"/>; no names at all read
        /// <see cref="NamelessPlayer"/> too, so a notice never names someone it was not given.
        /// </summary>
        public static string JoinNames(IReadOnlyList<string?> names)
        {
            if (names.Count == 0) return NamelessPlayer;
            var filled = names.Select(NameOf).ToList();
            if (filled.Count == 1) return filled[0];
            return string.Join(", ", filled.Take(filled.Count - 1)) + " and " + filled[^1];
        }

        private static string NameOf(string? name) => string.IsNullOrWhiteSpace(name) ? NamelessPlayer : name;

        // string.Replace scans the template only, so a name holding a placeholder is not filled a second time.
        private static MatchNotice Named(MatchNoticeKind kind, string title, string caption, string placeholder, string value) =>
            new(kind, title.Replace(placeholder, value), caption.Replace(placeholder, value));
    }
}
