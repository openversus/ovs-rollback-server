using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The words of every notice. The expected strings are written out here a second time, not built from the constants,
/// so an accidental edit of a constant in MatchNotices.cs fails a test. A deliberate change of wording is made in
/// both places.
/// </summary>
public class MatchNoticesTests
{
    private static void Is(MatchNotice notice, MatchNoticeKind kind, string title, string caption)
    {
        Assert.Equal(kind, notice.Kind);
        Assert.Equal(title, notice.Title);
        Assert.Equal(caption, notice.Caption);
    }

    [Fact]
    public void Row_1_left() =>
        Is(MatchNotices.Left("Reindog"), MatchNoticeKind.Left,
            "Reindog has left the match",
            "Reindog decided to ragequit.");

    [Fact]
    public void Row_2_lost_connection() =>
        Is(MatchNotices.LostConnection("Reindog"), MatchNoticeKind.LostConnection,
            "Reindog lost connection",
            "Reindog is having network issues and lagged out.");

    [Fact]
    public void Row_3_your_connection() =>
        Is(MatchNotices.YourConnection(), MatchNoticeKind.YourConnection,
            "Your connection caused a disconnect",
            "YOUR connection to the other players dropped. This is NOT a problem with the mod, the servers, or the game.");

    [Fact]
    public void Row_4_called_off() =>
        Is(MatchNotices.CalledOff(["Reindog"]), MatchNoticeKind.CalledOff,
            "Match called off",
            "Reindog lost connection. Too few players are left to continue.");

    [Fact]
    public void Row_5_waiting() =>
        Is(MatchNotices.Waiting(["Reindog"]), MatchNoticeKind.Waiting,
            "Waiting for Reindog",
            "The match is paused as a last-ditch effort until Reindog's connection responds.");

    [Fact]
    public void Row_6_poor_quality() =>
        Is(MatchNotices.PoorQuality("Reindog"), MatchNoticeKind.PoorQuality,
            "Poor quality match",
            "This match may be poor quality due to Reindog");

    [Fact]
    public void Row_7_waiting_on_you() =>
        Is(MatchNotices.WaitingOnYou(), MatchNoticeKind.WaitingOnYou,
            "Waiting for your connection",
            "The match is paused as a last-ditch effort until YOUR connection responds.");

    [Fact]
    public void Row_8_abandoned() =>
        Is(MatchNotices.Abandoned(["Reindog"]), MatchNoticeKind.Abandoned,
            "Match abandoned",
            "Reindog never responded, and the match could not continue.");

    [Fact]
    public void Row_9_dropped() =>
        Is(MatchNotices.Dropped(), MatchNoticeKind.Dropped,
            "Disconnected from the match",
            "A player's poor network connection caused the match to drop.");

    [Fact]
    public void Row_10_game_froze() =>
        Is(MatchNotices.GameFroze(), MatchNoticeKind.GameFroze,
            "Your game stopped responding",
            "YOUR game froze and the other players could not continue. This is NOT a problem with the mod, the servers, or the other players.");

    [Fact]
    public void Every_notice_shows_for_8_seconds_and_a_nameless_player_reads_A_player()
    {
        Assert.Equal(8, MatchNotices.Seconds);
        Assert.Equal("A player", MatchNotices.NamelessPlayer);
    }

    [Fact]
    public void Names_are_joined_as_a_sentence()
    {
        Assert.Equal("Reindog", MatchNotices.JoinNames(["Reindog"]));
        Assert.Equal("Reindog and Garnet", MatchNotices.JoinNames(["Reindog", "Garnet"]));
        Assert.Equal("Reindog, Garnet and Jake", MatchNotices.JoinNames(["Reindog", "Garnet", "Jake"]));
        Assert.Equal("Reindog, Garnet, Jake and Velma", MatchNotices.JoinNames(["Reindog", "Garnet", "Jake", "Velma"]));
    }

    [Fact]
    public void A_null_or_blank_name_reads_A_player()
    {
        Assert.Equal("A player", MatchNotices.JoinNames([""]));
        Assert.Equal("A player", MatchNotices.JoinNames([null]));
        Assert.Equal("Reindog and A player", MatchNotices.JoinNames(["Reindog", "  "]));
        Is(MatchNotices.Left(""), MatchNoticeKind.Left, "A player has left the match", "A player decided to ragequit.");
        Is(MatchNotices.LostConnection(null), MatchNoticeKind.LostConnection,
            "A player lost connection", "A player is having network issues and lagged out.");
    }

    [Fact]
    public void Called_off_with_no_names_names_nobody()
    {
        Is(MatchNotices.CalledOff([]), MatchNoticeKind.CalledOff, "Match called off", "Too few players are left to continue.");
    }

    [Fact]
    public void Called_off_names_every_player_given()
    {
        Is(MatchNotices.CalledOff(["Reindog", "Garnet"]), MatchNoticeKind.CalledOff,
            "Match called off", "Reindog and Garnet lost connection. Too few players are left to continue.");
    }

    [Fact]
    public void Waiting_with_two_names_takes_the_joined_names()
    {
        Is(MatchNotices.Waiting(["Reindog", "Garnet"]), MatchNoticeKind.Waiting,
            "Waiting for Reindog and Garnet",
            "The match is paused as a last-ditch effort until Reindog and Garnet's connection responds.");
    }

    [Fact]
    public void Abandoned_and_waiting_with_no_names_name_nobody()
    {
        Is(MatchNotices.Abandoned([]), MatchNoticeKind.Abandoned,
            "Match abandoned", "A player never responded, and the match could not continue.");
        Is(MatchNotices.Waiting([]), MatchNoticeKind.Waiting,
            "Waiting for A player", "The match is paused as a last-ditch effort until A player's connection responds.");
    }

    [Fact]
    public void Poor_quality_ends_in_its_reason()
    {
        Assert.EndsWith("due to x", MatchNotices.PoorQuality("x").Caption);
    }

    [Fact]
    public void A_name_holding_a_placeholder_is_not_filled_again()
    {
        Is(MatchNotices.Left("{name}"), MatchNoticeKind.Left, "{name} has left the match", "{name} decided to ragequit.");
    }
}
