using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

public class MeshProtocolTests
{
    private const ulong Hash = 0x0123456789ABCDEFUL;

    private static MeshNodeStatus Node(ushort node, int paths, sbyte team = -1) =>
        new(node, 1000u + node, (byte)(MeshState.GameConnected | MeshState.GameReady | MeshState.Started), team,
            Enumerable.Range(0, paths)
                .Select(i => new MeshPathReport((ushort)(i + 1), i % 2 == 0 ? MeshPathStates.Open : MeshPathStates.Failed, (ushort)(20 + i)))
                .ToList());

    /// <summary>A valid node index for the i-th record: slots 0 to 7, then spectators from 8888.</summary>
    private static ushort Index(int i) => (ushort)(i < 8 ? i : P2PProtocol.FirstSpectatorIndex + i);

    private static MeshNodeStatus Frozen(MeshNodeStatus n, byte mask, uint[] frontiers) =>
        n with { FrozenMask = mask, FrozenFrontiers = frontiers };

    private static uint[] Values(int n, uint seed) => Enumerable.Range(0, n).Select(i => seed + (uint)i * 7919u).ToArray();

    public static IEnumerable<object[]> Samples() =>
    [
        ["status-empty", new MeshStatusMessage(Hash, 3, [])],
        ["status-frozen", new MeshStatusMessage(Hash, 2, [Node(0, 1), Frozen(Node(1, 2), 0b1010_0100, [5u, 600u, uint.MaxValue]), Node(2, 0)])],
        ["status-lag", new MeshStatusMessage(Hash, 2, [Node(0, 1) with { LagFrames = 65535 }, Frozen(Node(1, 2), 0b0000_0001, [9u]) with { LagFrames = 40 }, Node(2, 0)])],
        ["status-full", new MeshStatusMessage(ulong.MaxValue, 8888,
            Enumerable.Range(0, 15).Select(i => Node(Index(i), 2, i == 0 ? (sbyte)-1 : i == 1 ? (sbyte)1 : (sbyte)0))
                .Append(Node(65535, 16, 1)).ToList())],
        ["beacon", new MeshBeaconMessage(Hash, 2, uint.MaxValue, MeshModes.Mesh, true, long.MinValue + 1, MeshBeaconMessage.NoPing, 0xA5,
            Enumerable.Range(0, 8).Select(i => new MeshFinal((byte)i, (uint)(i * 100_003 + 1))).ToList())],
        ["beacon-minimal", new MeshBeaconMessage(1, 0, 0, MeshModes.Deciding, false, long.MaxValue, 160, 0, [])],
        ["beacon-relay", new MeshBeaconMessage(Hash, 0, 1, MeshModes.Relay, false, 0, MeshBeaconMessage.NoPing, 0, [])],
        ["inputs", new MeshInputsMessage(Hash, 1, [0u, 1u, 12345u, uint.MaxValue], 0x0F,
            [new MeshRun(0, 0, 1, Values(1, 42)), new MeshRun(3, 0x80, uint.MaxValue - 29, Values(30, 0xDEAD0000))])],
        ["time", new MeshTimeMessage(Hash, 4, true, long.MinValue, -1, long.MaxValue, true, -123_456_789_012L)],
        ["time-request", new MeshTimeMessage(Hash, 5, false, 1, 2, 3, false, 0)],
        ["leave", new MeshLeaveMessage(Hash, 7, uint.MaxValue)],
    ];

    private static byte[] Encode(object m) => m switch
    {
        MeshStatusMessage s => P2PProtocol.Encode(s),
        MeshBeaconMessage b => P2PProtocol.Encode(b),
        MeshInputsMessage i => P2PProtocol.Encode(i),
        MeshTimeMessage t => P2PProtocol.Encode(t),
        MeshLeaveMessage l => P2PProtocol.Encode(l),
        _ => throw new ArgumentException(m.GetType().Name),
    };

    private static object? Decode(object m, byte[] d) => m switch
    {
        MeshStatusMessage => P2PProtocol.DecodeMeshStatus(d),
        MeshBeaconMessage => P2PProtocol.DecodeMeshBeacon(d),
        MeshInputsMessage => P2PProtocol.DecodeMeshInputs(d),
        MeshTimeMessage => P2PProtocol.DecodeMeshTime(d),
        MeshLeaveMessage => P2PProtocol.DecodeMeshLeave(d),
        _ => throw new ArgumentException(m.GetType().Name),
    };

    private static P2PMessageKind KindFor(object m) => m switch
    {
        MeshStatusMessage => P2PMessageKind.MeshStatus,
        MeshBeaconMessage => P2PMessageKind.MeshBeacon,
        MeshInputsMessage => P2PMessageKind.MeshInputs,
        MeshTimeMessage => P2PMessageKind.MeshTime,
        MeshLeaveMessage => P2PMessageKind.MeshLeave,
        _ => throw new ArgumentException(m.GetType().Name),
    };

    [Fact]
    public void The_kinds_are_8_to_12()
    {
        Assert.Equal(8, (byte)P2PMessageKind.MeshStatus);
        Assert.Equal(9, (byte)P2PMessageKind.MeshBeacon);
        Assert.Equal(10, (byte)P2PMessageKind.MeshInputs);
        Assert.Equal(11, (byte)P2PMessageKind.MeshTime);
        Assert.Equal(12, (byte)P2PMessageKind.MeshLeave);
    }

    [Fact]
    public void The_beacon_modes_are_0_to_3()
    {
        Assert.Equal(0, MeshModes.Deciding);
        Assert.Equal(1, MeshModes.Mesh);
        Assert.Equal(2, MeshModes.Host);
        Assert.Equal(3, MeshModes.Relay);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Each_message_round_trips(string name, object m)
    {
        var bytes = Encode(m);
        Assert.True(P2PProtocol.IsP2P(bytes), name);
        Assert.Equal(KindFor(m), P2PProtocol.KindOf(bytes));
        var back = Decode(m, bytes);
        Assert.NotNull(back);
        switch (m)
        {
            case MeshStatusMessage s:
            {
                var b = Assert.IsType<MeshStatusMessage>(back);
                Assert.Equal(s.MatchHash, b.MatchHash);
                Assert.Equal(s.FromIndex, b.FromIndex);
                Assert.Equal(s.Nodes.Count, b.Nodes.Count);
                for (int i = 0; i < s.Nodes.Count; i++)
                {
                    Assert.Equal(s.Nodes[i].Node, b.Nodes[i].Node);
                    Assert.Equal(s.Nodes[i].Seq, b.Nodes[i].Seq);
                    Assert.Equal(s.Nodes[i].State, b.Nodes[i].State);
                    Assert.Equal(s.Nodes[i].WinningTeam, b.Nodes[i].WinningTeam);
                    Assert.Equal(s.Nodes[i].Paths.Count, b.Nodes[i].Paths.Count);
                    for (int p = 0; p < s.Nodes[i].Paths.Count; p++)
                    {
                        Assert.Equal(s.Nodes[i].Paths[p].Peer, b.Nodes[i].Paths[p].Peer);
                        Assert.Equal(s.Nodes[i].Paths[p].PathState, b.Nodes[i].Paths[p].PathState);
                        Assert.Equal(s.Nodes[i].Paths[p].RttMs, b.Nodes[i].Paths[p].RttMs);
                    }
                    Assert.Equal(s.Nodes[i].FrozenMask, b.Nodes[i].FrozenMask);
                    Assert.Equal(s.Nodes[i].FrozenFrontiers, b.Nodes[i].FrozenFrontiers);
                    Assert.Equal(s.Nodes[i].LagFrames, b.Nodes[i].LagFrames);
                }
                break;
            }
            case MeshBeaconMessage s:
            {
                var b = Assert.IsType<MeshBeaconMessage>(back);
                Assert.Equal(s.MatchHash, b.MatchHash);
                Assert.Equal(s.Coordinator, b.Coordinator);
                Assert.Equal(s.Generation, b.Generation);
                Assert.Equal(s.Mode, b.Mode);
                Assert.Equal(s.Started, b.Started);
                Assert.Equal(s.EpochMicros, b.EpochMicros);
                Assert.Equal(s.ToldPing, b.ToldPing);
                Assert.Equal(s.FreezeMask, b.FreezeMask);
                Assert.Equal(s.Final.Count, b.Final.Count);
                for (int i = 0; i < s.Final.Count; i++)
                {
                    Assert.Equal(s.Final[i].Slot, b.Final[i].Slot);
                    Assert.Equal(s.Final[i].LastFrame, b.Final[i].LastFrame);
                }
                break;
            }
            case MeshInputsMessage s:
            {
                var b = Assert.IsType<MeshInputsMessage>(back);
                Assert.Equal(s.MatchHash, b.MatchHash);
                Assert.Equal(s.FromIndex, b.FromIndex);
                Assert.Equal(s.Acks, b.Acks);
                Assert.Equal(s.FrozenMask, b.FrozenMask);
                Assert.Equal(s.Runs.Count, b.Runs.Count);
                for (int i = 0; i < s.Runs.Count; i++)
                {
                    Assert.Equal(s.Runs[i].Slot, b.Runs[i].Slot);
                    Assert.Equal(s.Runs[i].Flags, b.Runs[i].Flags);
                    Assert.Equal(s.Runs[i].Start, b.Runs[i].Start);
                    Assert.Equal(s.Runs[i].Values, b.Runs[i].Values);
                }
                break;
            }
            case MeshTimeMessage s:
            {
                var b = Assert.IsType<MeshTimeMessage>(back);
                Assert.Equal(s.MatchHash, b.MatchHash);
                Assert.Equal(s.FromIndex, b.FromIndex);
                Assert.Equal(s.Reply, b.Reply);
                Assert.Equal(s.T1, b.T1);
                Assert.Equal(s.T2, b.T2);
                Assert.Equal(s.T3, b.T3);
                Assert.Equal(s.OffsetValid, b.OffsetValid);
                Assert.Equal(s.OffsetToCoordinator, b.OffsetToCoordinator);
                break;
            }
            case MeshLeaveMessage s:
            {
                var b = Assert.IsType<MeshLeaveMessage>(back);
                Assert.Equal(s.MatchHash, b.MatchHash);
                Assert.Equal(s.FromIndex, b.FromIndex);
                Assert.Equal(s.LastFrame, b.LastFrame);
                break;
            }
            default:
                Assert.Fail(name);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_truncation_decodes_to_null(string name, object m)
    {
        var bytes = Encode(m);
        for (int length = 0; length < bytes.Length; length++)
            Assert.True(Decode(m, bytes[..length]) is null, $"{name}: {length} of {bytes.Length} bytes decoded");
    }

    // The offset of the first run's count byte in an inputs message with no acks:
    // header, u64 hash, u16 from, u8 slots, u8 frozenMask, u8 runs, then u8 slot, u8 flags, u32 start.
    private const int FirstRunCountOffset = P2PProtocol.HeaderLength + 8 + 2 + 1 + 1 + 1 + 1 + 1 + 4;

    [Fact]
    public void A_run_of_31_values_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            P2PProtocol.Encode(new MeshInputsMessage(Hash, 1, [], 0, [new MeshRun(0, 0, 1, Values(31, 1))])));

        var thirty = P2PProtocol.Encode(new MeshInputsMessage(Hash, 1, [], 0, [new MeshRun(0, 0, 1, Values(30, 1))]));
        Assert.Equal(30, thirty[FirstRunCountOffset]);
        Assert.NotNull(P2PProtocol.DecodeMeshInputs(thirty));
        var thirtyOne = thirty.Concat(new byte[] { 1, 2, 3, 4 }).ToArray();
        thirtyOne[FirstRunCountOffset] = 31;
        Assert.Null(P2PProtocol.DecodeMeshInputs(thirtyOne));
    }

    [Fact]
    public void A_run_of_0_values_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            P2PProtocol.Encode(new MeshInputsMessage(Hash, 1, [], 0, [new MeshRun(0, 0, 1, [])])));

        var one = P2PProtocol.Encode(new MeshInputsMessage(Hash, 1, [], 0, [new MeshRun(0, 0, 1, Values(1, 1))]));
        Assert.Equal(1, one[FirstRunCountOffset]);
        Assert.NotNull(P2PProtocol.DecodeMeshInputs(one));
        var zero = one[..^4];
        zero[FirstRunCountOffset] = 0;
        Assert.Null(P2PProtocol.DecodeMeshInputs(zero));
    }

    [Fact]
    public void Counts_over_the_limits_are_refused_by_Encode()
    {
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshStatusMessage(Hash, 0,
            Enumerable.Range(0, 17).Select(i => Node(Index(i), 0)).ToList())));
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshStatusMessage(Hash, 0, [Node(0, 17)])));
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshBeaconMessage(Hash, 0, 0, 0, false, 0, 0, 0,
            Enumerable.Range(0, 9).Select(i => new MeshFinal((byte)i, 1)).ToList())));
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshInputsMessage(Hash, 0, new uint[9], 0, [])));
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshInputsMessage(Hash, 0, [], 0,
            Enumerable.Range(0, 9).Select(i => new MeshRun((byte)i, 0, 1, Values(1, 1))).ToList())));
    }

    // Each case: a datagram at a limit (decodes), then the same with the count byte one over the limit and the bytes
    // of one more item added, so only the limit check can refuse it.
    public static IEnumerable<object[]> OverLimitDatagrams()
    {
        const int afterFrom = P2PProtocol.HeaderLength + 8 + 2;

        var nodes = P2PProtocol.Encode(new MeshStatusMessage(Hash, 0, Enumerable.Range(0, 16).Select(i => Node(Index(i), 0)).ToList()));
        var nodesOver = nodes.Concat(new byte[] { 1, 0, 2, 0, 0, 0, 1, 0xFF, 0, 0, 0, 0 }).ToArray();
        nodesOver[afterFrom] = 17;
        yield return ["status nodes", nodes, nodesOver];

        var paths = P2PProtocol.Encode(new MeshStatusMessage(Hash, 0, [Node(0, 16)]));
        // The 17th path goes before the record's last three bytes, its frozen mask (0) and its lag (0).
        var pathsOver = paths[..^3].Concat(new byte[] { 9, 0, 1, 20, 0, 0, 0, 0 }).ToArray();
        pathsOver[afterFrom + 1 + 2 + 4 + 1 + 1] = 17;
        yield return ["status paths", paths, pathsOver];

        var finals = P2PProtocol.Encode(new MeshBeaconMessage(Hash, 0, 1, MeshModes.Mesh, true, 5, 60, 0,
            Enumerable.Range(0, 8).Select(i => new MeshFinal((byte)i, 10)).ToList()));
        var finalsOver = finals.Concat(new byte[] { 0, 10, 0, 0, 0 }).ToArray();
        finalsOver[afterFrom + 4 + 1 + 1 + 8 + 2 + 1] = 9;
        yield return ["beacon finals", finals, finalsOver];

        var slots = P2PProtocol.Encode(new MeshInputsMessage(Hash, 0, new uint[8], 0, []));
        int afterAcks = afterFrom + 1 + 8 * 4;
        var slotsOver = slots[..afterAcks].Concat(new byte[] { 0, 0, 0, 0 }).Concat(slots[afterAcks..]).ToArray();
        slotsOver[afterFrom] = 9;
        yield return ["inputs slots", slots, slotsOver];

        var runs = P2PProtocol.Encode(new MeshInputsMessage(Hash, 0, [], 0,
            Enumerable.Range(0, 8).Select(i => new MeshRun((byte)i, 0, 1, Values(1, 1))).ToList()));
        var runsOver = runs.Concat(new byte[] { 0, 0, 1, 0, 0, 0, 1, 7, 0, 0, 0 }).ToArray();
        runsOver[afterFrom + 1 + 1] = 9;
        yield return ["inputs runs", runs, runsOver];
    }

    [Theory]
    [MemberData(nameof(OverLimitDatagrams))]
    public void Counts_over_the_limits_are_refused_by_the_decoders(string name, byte[] atLimit, byte[] overLimit)
    {
        object? Decode(byte[] d) => name.StartsWith("status") ? P2PProtocol.DecodeMeshStatus(d)
            : name.StartsWith("beacon") ? P2PProtocol.DecodeMeshBeacon(d)
            : P2PProtocol.DecodeMeshInputs(d);
        Assert.NotNull(Decode(atLimit));
        Assert.Null(Decode(overLimit));
    }

    [Fact]
    public void A_message_over_a_datagram_makes_Encode_throw()
    {
        // 16 records of 16 paths each: 19 + 16 * (12 + 16 * 5) = 1491 bytes with the header, over 1024.
        var m = new MeshStatusMessage(Hash, 0, Enumerable.Range(0, 16).Select(i => Node(Index(i), 16)).ToList());
        Assert.Throws<InvalidOperationException>(() => P2PProtocol.Encode(m));
    }

    [Fact]
    public void A_frozen_report_round_trips_with_a_mask_of_0_and_with_three_bits()
    {
        var none = P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Node(1, 2)])))!;
        Assert.Equal(0, none.Nodes[0].FrozenMask);
        Assert.Empty(none.Nodes[0].FrozenFrontiers);
        Assert.False(none.Nodes[0].TryGetFrozenFrontier(2, out _));

        var three = P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1,
            [Frozen(Node(1, 2), 0b1000_1001, [7u, 300u, 12u])])))!;
        var n = three.Nodes[0];
        Assert.Equal(0b1000_1001, n.FrozenMask);
        Assert.Equal([7u, 300u, 12u], n.FrozenFrontiers);
        Assert.True(n.TryGetFrozenFrontier(0, out var f0) && f0 == 7);
        Assert.True(n.TryGetFrozenFrontier(3, out var f3) && f3 == 300);
        Assert.True(n.TryGetFrozenFrontier(7, out var f7) && f7 == 12);
        Assert.False(n.TryGetFrozenFrontier(1, out _));
    }

    [Fact]
    public void A_frontier_count_that_disagrees_with_the_mask_is_refused()
    {
        Assert.Throws<ArgumentException>(() => P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Frozen(Node(1, 0), 0b0111, [1u, 2u])])));

        var bytes = P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Frozen(Node(1, 2), 0b0111, [1u, 2u, 3u])]));
        int maskAt = bytes.Length - 2 - 1 - 3 * 4;
        Assert.Equal(0b0111, bytes[maskAt]);

        var fewer = (byte[])bytes.Clone();
        fewer[maskAt] = 0b0011;   // two bits, three frontiers on the wire
        Assert.Null(P2PProtocol.DecodeMeshStatus(fewer));
        var more = (byte[])bytes.Clone();
        more[maskAt] = 0b1111;    // four bits, three frontiers on the wire
        Assert.Null(P2PProtocol.DecodeMeshStatus(more));
    }

    [Fact]
    public void A_lag_round_trips_at_0_and_65535()
    {
        foreach (ushort lag in new ushort[] { 0, 65535 })
        {
            var back = P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1,
                [Frozen(Node(1, 2), 0b0101, [3u, 4u]) with { LagFrames = lag }, Node(2, 1) with { LagFrames = lag }])))!;
            Assert.All(back.Nodes, n => Assert.Equal(lag, n.LagFrames));
            Assert.Equal([3u, 4u], back.Nodes[0].FrozenFrontiers);
        }
    }

    /// <summary>The table as an older layout wrote it: each record without its last <paramref name="dropped"/> bytes.</summary>
    private static byte[] OlderLayout(IReadOnlyList<MeshNodeStatus> nodes, int dropped)
    {
        const int afterCount = P2PProtocol.HeaderLength + 8 + 2 + 1;
        var current = P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, nodes));
        var older = current[..afterCount].ToList();
        int at = afterCount;
        foreach (var n in nodes)
        {
            int bytes = 2 + 4 + 1 + 1 + 1 + 5 * n.Paths.Count + 1 + 4 * n.FrozenFrontiers.Count + 2;
            older.AddRange(current.Skip(at).Take(bytes - dropped));
            at += bytes;
        }
        Assert.Equal(current.Length, at);
        return older.ToArray();
    }

    [Fact]
    public void A_record_of_the_older_layout_decodes_to_null()
    {
        // Two older layouts: before the lag (the records without their last two bytes) and before the frozen report too
        // (without their last three, a mask of 0 and a lag of 0).
        foreach (int records in new[] { 1, 2, 3 })
        {
            var nodes = Enumerable.Range(0, records).Select(i => Node((ushort)i, 2)).ToList();
            Assert.NotNull(P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, nodes))));
            Assert.Null(P2PProtocol.DecodeMeshStatus(OlderLayout(nodes, 2)));
            Assert.Null(P2PProtocol.DecodeMeshStatus(OlderLayout(nodes, 3)));
        }
    }

    [Fact]
    public void Tables_of_the_layout_before_the_lag_decode_to_null_over_a_sweep()
    {
        // Tables as a node of the layout before the lag sends them: seqs below 8888, few paths, some slots frozen. The
        // second record onward is read two bytes out of step, its node index taken from the low half of its seq, which
        // for a seq from 8 to 8887 is neither a slot nor a spectator. (Not a guarantee for any seq: with seqs over the
        // whole u32 range a few tables in 20,000 decode, so this rests on the layout checks.)
        var (tested, decoded, firstRound, firstCount) = OlderLayoutSweep(smallSeqs: true);
        Assert.True(tested > 15_000, $"only {tested} tables were tested");
        Assert.True(decoded == 0, $"{decoded} of {tested} tables decoded, the first at round {firstRound} ({firstCount} records)");
    }

    private static (int Tested, int Decoded, int FirstRound, int FirstCount) OlderLayoutSweep(bool smallSeqs)
    {
        var rng = new Random(20261210);
        int tested = 0, decoded = 0, firstRound = -1, firstCount = 0;
        for (int round = 0; round < 20_000; round++)
        {
            int count = rng.Next(1, 17);
            var nodes = new List<MeshNodeStatus>();
            for (int i = 0; i < count; i++)
            {
                int pathCount = rng.Next(0, 5);
                var paths = Enumerable.Range(0, pathCount).Select(_ => new MeshPathReport(
                    (ushort)(rng.Next(2) == 0 ? rng.Next(0, 8) : P2PProtocol.FirstSpectatorIndex + rng.Next(0, 8)),
                    rng.Next(4) == 0 ? MeshPathStates.Failed : MeshPathStates.Open,
                    rng.Next(3) == 0 ? MeshBeaconMessage.NoPing : (ushort)rng.Next(0, 400))).ToList();
                byte mask = rng.Next(3) == 0 ? (byte)rng.Next(1, 256) : (byte)0;
                var frontiers = Enumerable.Range(0, System.Numerics.BitOperations.PopCount(mask)).Select(_ => (uint)rng.Next(0, 20_000)).ToArray();
                var state = (byte)(rng.Next(0, 32) & (MeshState.GameConnected | MeshState.GameReady | MeshState.ModeSeen | MeshState.Started | MeshState.GameLeft));
                // Small seqs and any u32 alike: a record read out of step takes the next record's seq for its node index.
                uint seq = smallSeqs ? (uint)rng.Next(0, 8_888) : (uint)rng.NextInt64(0, 1L << 32);
                nodes.Add(new MeshNodeStatus(Index(i), seq, state, (sbyte)rng.Next(-1, 2), paths, mask, frontiers));
            }
            if (nodes.Sum(n => 12 + 5 * n.Paths.Count + 4 * n.FrozenFrontiers.Count) + 19 > P2PProtocol.MaxDatagram) continue;
            tested++;
            if (P2PProtocol.DecodeMeshStatus(OlderLayout(nodes, 2)) is null) continue;
            if (decoded++ == 0) (firstRound, firstCount) = (round, count);
        }
        return (tested, decoded, firstRound, firstCount);
    }

    [Fact]
    public void A_record_with_an_impossible_node_state_or_path_state_is_refused()
    {
        Assert.NotNull(P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Node(7, 1), Node(8888, 1)]))));
        Assert.Null(P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Node(8, 1)]))));
        Assert.Null(P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1, [Node(1, 1) with { State = 32 }]))));
        Assert.Null(P2PProtocol.DecodeMeshStatus(P2PProtocol.Encode(new MeshStatusMessage(Hash, 1,
            [Node(1, 0) with { Paths = [new MeshPathReport(2, 0, 20)] }]))));
    }

    [Fact]
    public void The_version_is_still_1()
    {
        Assert.Equal(1, P2PProtocol.Version);
        var bytes = P2PProtocol.Encode(new MeshInputsMessage(Hash, 1, [5u], 0, [new MeshRun(0, 0, 5, Values(3, 9))]));
        Assert.True(P2PProtocol.IsP2P(bytes));
        Assert.Equal(1, bytes[P2PProtocol.Magic.Length]);
    }

    [Fact]
    public void A_decoder_refuses_another_kind()
    {
        var leave = P2PProtocol.Encode(new MeshLeaveMessage(Hash, 7, 100));
        Assert.Null(P2PProtocol.DecodeMeshBeacon(leave));
        Assert.Null(P2PProtocol.DecodeMeshStatus(leave));
        Assert.Null(P2PProtocol.DecodeMeshInputs(leave));
        Assert.Null(P2PProtocol.DecodeMeshTime(leave));
        Assert.NotNull(P2PProtocol.DecodeMeshLeave(leave));
        Assert.Null(P2PProtocol.DecodeMeshLeave(P2PProtocol.Encode(new KeepAliveMessage(Hash, 7))));
    }
}
