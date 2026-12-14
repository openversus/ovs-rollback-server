using OVS.Rollback.P2P;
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
    [InlineData(true, "a freeze")]
    [InlineData(false, "a leave")]
    public void FixCause_names_the_cause(bool everFrozen, string expected) =>
        Assert.Equal(expected, MeshNodeRules.FixCause(everFrozen));
}
