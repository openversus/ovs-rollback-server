// MatchStartTests.cs
using OVS.Rollback.Core;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>How many players a match that is not a mesh match waits for before its ping phase (Core/MatchStart).</summary>
public class MatchStartTests
{
    // A 2v2 with one spectator entry: max players 5, team-side slots 4.
    [Fact]
    public void The_relay_waits_for_every_configured_spectator_as_before()
    {
        Assert.Equal(5, MatchStart.PlayersToWaitFor(hostedByNode: false, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 0, bots: 0));
        Assert.Equal(4, MatchStart.PlayersToWaitFor(hostedByNode: false, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 1, bots: 0));
        Assert.Equal(3, MatchStart.PlayersToWaitFor(hostedByNode: false, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 1, bots: 1));
    }

    [Fact]
    public void An_engine_hosted_by_a_node_does_not_wait_for_spectators()
    {
        Assert.Equal(4, MatchStart.PlayersToWaitFor(hostedByNode: true, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 0, bots: 0));
        Assert.Equal(4, MatchStart.PlayersToWaitFor(hostedByNode: true, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 1, bots: 0));
        Assert.Equal(3, MatchStart.PlayersToWaitFor(hostedByNode: true, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 0, bots: 1));
        Assert.Equal(3, MatchStart.PlayersToWaitFor(hostedByNode: true, maxPlayers: 5, teamSlotCount: 4, connectedSpectators: 1, bots: 1));
    }

    [Fact]
    public void A_late_Ready_on_a_node_hosted_engine_starts_only_its_sender()
    {
        // The relay: everyone, whether or not the match is running (unchanged).
        Assert.True(MatchStart.StartGameToEveryone(hostedByNode: false, tickRunning: false));
        Assert.True(MatchStart.StartGameToEveryone(hostedByNode: false, tickRunning: true));
        // A node-hosted engine: everyone at the start, only the late sender once the match runs.
        Assert.True(MatchStart.StartGameToEveryone(hostedByNode: true, tickRunning: false));
        Assert.False(MatchStart.StartGameToEveryone(hostedByNode: true, tickRunning: true));
    }
}
