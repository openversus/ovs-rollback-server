using System.Text.Json;
using OVS.Rollback.Common;
using OVS.Rollback.P2P;
using OVS.Rollback.Utils;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The node's own choices at the end of a mesh match (stage 2 spec, "The cut-off node", "A match called off", "Out of
/// the match", "The Kick and a match that really ended", "Server notices", "Logs"), tested without a socket.
/// </summary>
public class MeshNodeRulesTests
{
    [Theory]
    //          acting  allFixed calledOff cutOff  overAtCut outOfMatch posted  expected
    [InlineData(true,   true,    false,    false,  false,    false,     false,  true)]    // acting, every player fixed
    [InlineData(true,   false,   true,     false,  false,    false,     false,  true)]    // acting, called off
    [InlineData(false,  false,   false,    true,   false,    false,     false,  false)]   // cut off, the match not over
    [InlineData(false,  false,   false,    true,   true,     false,     false,  true)]    // cut off, the match over
    [InlineData(true,   true,    false,    false,  false,    true,      false,  false)]   // out of the match
    [InlineData(false,  true,    false,    false,  false,    false,     false,  false)]   // not acting, every player fixed
    [InlineData(false,  false,   true,     false,  false,    false,     false,  false)]   // not acting, called off
    [InlineData(true,   true,    false,    false,  false,    false,     true,   false)]   // already posted
    [InlineData(false,  false,   false,    true,   true,     false,     true,   false)]   // cut off, the match over, already posted
    [InlineData(true,   false,   false,    false,  false,    false,     false,  false)]   // acting, the match still on
    public void PostEndOfMatch_follows_the_rules(bool acting, bool allFixed, bool calledOff, bool cutOff, bool overAtCutOff,
        bool outOfMatch, bool posted, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.PostEndOfMatch(acting, allFixed, calledOff, cutOff, overAtCutOff, outOfMatch, posted));

    [Theory]
    //          calledOff cutOff  overAtCut everyEnd expected
    [InlineData(true,     false,  false,    false,   true)]    // called off
    [InlineData(false,    true,   true,     false,   true)]    // cut off, the match over for everyone
    [InlineData(true,     true,   true,     false,   true)]    // called off and cut off
    [InlineData(false,    false,  false,    false,   false)]   // every player fixed, an ordinary end
    [InlineData(false,    true,   false,    false,   false)]   // cut off, the others play on
    [InlineData(true,     false,  false,    true,    false)]   // called off after the match ended for everyone
    [InlineData(false,    true,   true,     true,    false)]   // cut off after the match ended for everyone
    [InlineData(false,    false,  false,    true,    false)]   // the match ended on its results
    public void EndIsCallOff_follows_the_rules(bool calledOff, bool cutOff, bool overAtCutOff, bool everyPlayerReportedTheEnd, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.EndIsCallOff(calledOff, cutOff, overAtCutOff, everyPlayerReportedTheEnd));

    private static string EndMatchJson(bool calledOff)
    {
        object body = HTTPHelper.EndMatchBody("m1", "k1", calledOff);
        return JsonSerializer.Serialize(body, body.GetType(), OVSJsonContext.Default);
    }

    [Fact]
    public void An_ordinary_end_body_is_the_match_id_and_key_alone() =>
        Assert.Equal("""{"matchId":"m1","key":"k1"}""", EndMatchJson(calledOff: false));

    [Fact]
    public void A_called_off_end_body_says_so() =>
        Assert.Equal("""{"matchId":"m1","key":"k1","calledOff":true}""", EndMatchJson(calledOff: true));

    [Theory]
    //          cutOff  calledOff outOfMatch everyEnd expected
    [InlineData(false,  false,    false,     false,   false)]   // playing on
    [InlineData(false,  false,    false,     true,    false)]   // a finished match
    [InlineData(true,   false,    false,     false,   true)]    // cut off
    [InlineData(false,  true,     false,     false,   true)]    // called off
    [InlineData(false,  false,    true,      false,   true)]    // out of the match
    [InlineData(true,   false,    false,     true,    false)]   // cut off after the match ended for everyone
    [InlineData(false,  true,     false,     true,    false)]   // called off after the match ended for everyone
    [InlineData(false,  false,    true,      true,    false)]   // out of the match after it ended for everyone
    public void KickGame_follows_the_rules(bool cutOff, bool calledOff, bool outOfMatch, bool everyPlayerReportedTheEnd, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.KickGame(cutOff, calledOff, outOfMatch, everyPlayerReportedTheEnd));

    [Theory]
    [InlineData(true, false, true)]    // held too long
    [InlineData(true, true, false)]    // held too long after a real end
    [InlineData(false, false, false)]  // not held
    public void GiveUpGame_follows_the_rules(bool heldTooLong, bool everyPlayerReportedTheEnd, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.GiveUpGame(heldTooLong, everyPlayerReportedTheEnd));

    [Theory]
    [InlineData(2)]    // Input
    [InlineData(4)]    // MatchResult
    public void ResendKick_answers_play_traffic(byte type) =>
        Assert.True(MeshNodeRules.ResendKick(type, 250_000, 1_000_000, disconnectingSeen: false));

    [Theory]
    [InlineData(1)]    // NewConnection
    [InlineData(3)]    // PlayerInputAck
    [InlineData(5)]    // QualityData
    [InlineData(6)]    // Disconnecting
    [InlineData(8)]    // ReadyToStartMatch
    [InlineData(9)]    // PlayerDisconnectedAck
    public void ResendKick_never_answers_other_traffic(byte type) =>
        Assert.False(MeshNodeRules.ResendKick(type, 10_000_000, 20_000_000, disconnectingSeen: false));

    [Theory]
    [InlineData(249_999, false)]
    [InlineData(249_000, false)]   // 249 ms
    [InlineData(250_000, true)]    // 250 ms
    [InlineData(5_000_000, true)]
    public void ResendKick_waits_250_ms_since_the_last_send(long sinceLast, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.ResendKick(2, sinceLast, 30_000_000, disconnectingSeen: false));

    [Theory]
    [InlineData(59_999_999, true)]
    [InlineData(60_000_000, true)]     // 60 s: the last yes
    [InlineData(60_000_001, false)]    // after it: no
    [InlineData(90_000_000, false)]
    public void ResendKick_stops_60_s_after_the_first_kick(long sinceFirst, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.ResendKick(4, 1_000_000, sinceFirst, disconnectingSeen: false));

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void ResendKick_never_after_a_disconnecting(byte type) =>
        Assert.False(MeshNodeRules.ResendKick(type, 1_000_000, 5_000_000, disconnectingSeen: true));

    [Theory]
    [InlineData(0, false)]
    [InlineData(60_000_000, false)]
    [InlineData(60_000_001, true)]
    public void KickResendExpired_after_60_s(long sinceFirst, bool expected) =>
        Assert.Equal(expected, MeshNodeRules.KickResendExpired(sinceFirst));

    [Theory]
    [InlineData(true, "a freeze")]
    [InlineData(false, "a leave")]
    public void FixCause_names_the_cause(bool everFrozen, string expected) =>
        Assert.Equal(expected, MeshNodeRules.FixCause(everFrozen));
}
