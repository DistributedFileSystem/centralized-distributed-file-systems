using System.Text.Json;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;

namespace Dfs.Tests.Contract;

/// <summary>S1-01 Stage 2 contract tests: WriteChunk/ForwardChunk/CopyChunk, MetadataNodeInfo/Role, ClusterStatusResponse, NotLeader, and protocol.md.</summary>
public class Stage2ContractTests
{
    private const string Rid = "3f2504e0-4f89-41d3-9a0c-d0b6e6e8c1a0";
    private const string SampleSha256 = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    private static T SerializeAndInspect<T>(T value, Action<JsonElement> inspect)
    {
        var bytes = FrameSerialization.SerializeJson(value);
        using (var doc = JsonDocument.Parse(bytes)) inspect(doc.RootElement);
        return FrameSerialization.DeserializeJson<T>(bytes);
    }

    private static T RoundTripJson<T>(T value, Action<JsonElement> inspect)
    {
        var deserialized = SerializeAndInspect(value, inspect);
        Assert.Equal(value, deserialized);
        return deserialized;
    }

    private static async Task RoundTripControlFrameAsync<T>(MessageType type, T message) where T : class
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteMessageAsync(stream, type, message);
        stream.Position = 0;
        Assert.Equal(message, await FrameCodec.ReadMessageAsync<T>(stream, type));
    }

    private static async Task RoundTripChunkFrameAsync<THeader>(MessageType type, THeader header, int size, int seed) where THeader : class
    {
        var chunkBytes = new byte[size];
        new Random(seed).NextBytes(chunkBytes);
        using var stream = new MemoryStream();
        await FrameCodec.WriteChunkFrameAsync(stream, type, header, chunkBytes);
        stream.Position = 0;
        var received = await FrameCodec.ReadChunkFrameAsync<THeader>(stream, type);
        Assert.NotNull(received);
        Assert.Equal(header, received!.Header);
        Assert.True(chunkBytes.AsSpan().SequenceEqual(received.ChunkBytes.Span));
    }

    private static void AssertWriteHeader(JsonElement root, string chunkId, string token, long size)
    {
        Assert.False(root.TryGetProperty("targets", out _));
        Assert.Equal(Rid, root.GetProperty("requestId").GetString());
        Assert.Equal(chunkId, root.GetProperty("chunkId").GetString());
        Assert.Equal(token, root.GetProperty("token").GetString());
        Assert.Equal(size, root.GetProperty("size").GetInt64());
    }

    private static void AssertTargets(JsonElement root, params string[] expected)
    {
        var targets = root.GetProperty("targets");
        Assert.Equal(JsonValueKind.Array, targets.ValueKind);
        Assert.Equal(expected, targets.EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    private static void AssertChunkAck(JsonElement root, string chunkId, long size)
    {
        Assert.Equal(Rid, root.GetProperty("requestId").GetString());
        Assert.Equal(chunkId, root.GetProperty("chunkId").GetString());
        Assert.Equal(size, root.GetProperty("size").GetInt64());
        Assert.Equal(SampleSha256, root.GetProperty("sha256").GetString());
    }

    private static ValueList<DataServerInfo> SampleDataServer() => new([
        new DataServerInfo("d1", "192.168.10.13:7001", DataServerStatus.Alive, 1000, 800, 10, new DateTime(2026, 11, 20, 9, 15, 2, DateTimeKind.Utc)),
    ]);

    [Fact]
    public void WriteChunk_WithoutTargets_IsBackwardCompatibleAndOmitsTargetsInJson()
    {
        var write = new WriteChunk(Rid, "c-01H", "tok-write", 4096);
        Assert.Null(write.Targets);
        Assert.Null(RoundTripJson(write, r => AssertWriteHeader(r, "c-01H", "tok-write", 4096L)).Targets);
    }

    [Fact]
    public async Task WriteChunk_WithTargets_RoundTripsJsonAndChunkFrame()
    {
        var header = new WriteChunk(Rid, "c-02H", "tok-write-2", 512, new ValueList<string>(["192.168.10.14:7001", "192.168.10.15:7001"]));
        RoundTripJson(header, r => AssertTargets(r, "192.168.10.14:7001", "192.168.10.15:7001"));
        await RoundTripChunkFrameAsync(MessageType.WriteChunk, header, 512, seed: 101);
    }

    [Fact]
    public void ForwardChunk_WithoutTargets_OmitsTargetsAndHasNoSession()
    {
        Assert.Null(typeof(ForwardChunk).GetProperty("Session"));
        var forward = new ForwardChunk(Rid, "c-03H", "tok-fwd", 256);
        Assert.Null(forward.Targets);
        Assert.Null(RoundTripJson(forward, r => AssertWriteHeader(r, "c-03H", "tok-fwd", 256L)).Targets);
    }

    [Fact]
    public async Task ForwardChunk_WithTargets_RoundTripsJsonAndChunkFrame()
    {
        var header = new ForwardChunk(Rid, "c-04H", "tok-fwd-2", 512, new ValueList<string>(["192.168.10.15:7001"]));
        RoundTripJson(header, r => AssertTargets(r, "192.168.10.15:7001"));
        await RoundTripChunkFrameAsync(MessageType.ForwardChunk, header, 512, seed: 202);
    }

    [Fact]
    public async Task ForwardChunkResponse_RoundTripsJsonAndFrameAndHasNoSession()
    {
        Assert.Null(typeof(ForwardChunkResponse).GetProperty("Session"));
        var response = new ForwardChunkResponse(Rid, "c-04H", 512, SampleSha256);
        RoundTripJson(response, r => AssertChunkAck(r, "c-04H", 512L));
        await RoundTripControlFrameAsync(MessageType.ForwardChunkResponse, response);
    }

    [Fact]
    public async Task CopyChunk_AndResponse_RoundTripJsonAndFrameAndHaveNoSession()
    {
        Assert.Null(typeof(CopyChunk).GetProperty("Session"));
        Assert.Null(typeof(CopyChunkResponse).GetProperty("Session"));
        var request = new CopyChunk(Rid, "c-05H", "192.168.10.13:7001", SampleSha256, "tok-copy-read");
        RoundTripJson(request, root =>
        {
            Assert.Equal(Rid, root.GetProperty("requestId").GetString());
            Assert.Equal("c-05H", root.GetProperty("chunkId").GetString());
            Assert.Equal("192.168.10.13:7001", root.GetProperty("sourceAddress").GetString());
            Assert.Equal(SampleSha256, root.GetProperty("expectedSha256").GetString());
            Assert.Equal("tok-copy-read", root.GetProperty("token").GetString());
        });
        var response = new CopyChunkResponse(Rid, "c-05H", 4096, SampleSha256);
        RoundTripJson(response, r => AssertChunkAck(r, "c-05H", 4096L));
        await RoundTripControlFrameAsync(MessageType.CopyChunk, request);
        await RoundTripControlFrameAsync(MessageType.CopyChunkResponse, response);
    }

    [Theory]
    [InlineData(MetadataNodeRole.Leader, "Leader")]
    [InlineData(MetadataNodeRole.Follower, "Follower")]
    [InlineData(MetadataNodeRole.Candidate, "Candidate")]
    public void MetadataNodeRole_SerializesAsPascalCaseStrings(MetadataNodeRole role, string expected) =>
        RoundTripJson(role, root => Assert.Equal(expected, root.GetString()));

    [Theory]
    [InlineData(MetadataNodeHealth.Alive, "Alive")]
    [InlineData(MetadataNodeHealth.Down, "Down")]
    [InlineData(MetadataNodeHealth.Unknown, "Unknown")]
    public void MetadataNodeHealth_SerializesAsPascalCaseStrings(MetadataNodeHealth health, string expected) =>
        RoundTripJson(health, root => Assert.Equal(expected, root.GetString()));

    [Fact]
    public void MetadataNodeInfo_RoundTripsJson() =>
        RoundTripJson(new MetadataNodeInfo("m1", "192.168.10.10:7000", MetadataNodeRole.Leader, true, 7L, MetadataNodeHealth.Alive), root =>
        {
            Assert.Equal("m1", root.GetProperty("nodeId").GetString());
            Assert.Equal("192.168.10.10:7000", root.GetProperty("address").GetString());
            Assert.Equal("Leader", root.GetProperty("role").GetString());
            Assert.True(root.GetProperty("isLeader").GetBoolean());
            Assert.Equal(7L, root.GetProperty("term").GetInt64());
            Assert.Equal("Alive", root.GetProperty("health").GetString());
        });

    [Fact]
    public void MetadataNodeInfo_WithoutHealthField_DefaultsToUnknown()
    {
        const string legacyJson = """{"nodeId":"m1","address":"192.168.10.10:7000","role":"Follower","isLeader":false,"term":2}""";
        var deserialized = System.Text.Json.JsonSerializer.Deserialize<MetadataNodeInfo>(
            legacyJson,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(deserialized);
        Assert.Equal(MetadataNodeHealth.Unknown, deserialized!.Health);
    }

    [Fact]
    public void ClusterStatusResponse_WithoutMetadataNodes_IsBackwardCompatibleAndOmitsField()
    {
        var response = new ClusterStatusResponse(Rid, SampleDataServer());
        Assert.Null(response.MetadataNodes);
        Assert.Null(RoundTripJson(response, root =>
        {
            Assert.False(root.TryGetProperty("metadataNodes", out _));
            Assert.Equal(1, root.GetProperty("dataServers").GetArrayLength());
        }).MetadataNodes);
    }

    [Fact]
    public void ClusterStatusResponse_WithMetadataNodes_RoundTripsJson()
    {
        var metadataNodes = new ValueList<MetadataNodeInfo>([
            new MetadataNodeInfo("m1", "192.168.10.10:7000", MetadataNodeRole.Leader, true, 3L),
            new MetadataNodeInfo("m2", "192.168.10.11:7000", MetadataNodeRole.Follower, false, 3L),
        ]);
        RoundTripJson(new ClusterStatusResponse(Rid, SampleDataServer(), metadataNodes), root =>
        {
            var nodes = root.GetProperty("metadataNodes");
            Assert.Equal(JsonValueKind.Array, nodes.ValueKind);
            Assert.Equal(2, nodes.GetArrayLength());
            Assert.Equal("Leader", nodes[0].GetProperty("role").GetString());
            Assert.True(nodes[0].GetProperty("isLeader").GetBoolean());
            Assert.Equal("Follower", nodes[1].GetProperty("role").GetString());
            Assert.False(nodes[1].GetProperty("isLeader").GetBoolean());
        });
    }

    [Theory]
    [InlineData("192.168.10.10:7000")]
    [InlineData(null)]
    public async Task ErrorResponse_NotLeader_RoundTripsJsonAndUnpacksDfsException(string? leader)
    {
        var details = leader is null ? null : new Dictionary<string, JsonElement> { ["leader"] = JsonSerializer.SerializeToElement(leader) };
        var error = new ErrorResponse(Rid, ErrorCode.NotLeader, leader is null ? "Leader unknown" : "Redirect to leader", details);
        var deserialized = SerializeAndInspect(error, root =>
        {
            Assert.Equal("NotLeader", root.GetProperty("code").GetString());
            if (leader is null) Assert.False(root.TryGetProperty("details", out _));
            else Assert.Equal(leader, root.GetProperty("details").GetProperty("leader").GetString());
        });
        Assert.Equal(ErrorCode.NotLeader, deserialized.Code);
        Assert.Equal(leader, deserialized.Details?["leader"].GetString());
        using var stream = new MemoryStream();
        await FrameCodec.WriteMessageAsync(stream, MessageType.Error, error);
        stream.Position = 0;
        var ex = await Assert.ThrowsAsync<DfsException>(() => FrameCodec.ReadMessageAsync<ClusterStatusResponse>(stream, MessageType.ClusterStatusResponse));
        Assert.Equal(ErrorCode.NotLeader, ex.Code);
        Assert.Equal(leader, ex.Details?["leader"].GetString());
    }

    [Fact]
    public async Task ReplicationStatus_AndResponse_RoundTripJsonAndFrame()
    {
        var request = new ReplicationStatus(Rid, "s-1", "i-1", 4);
        RoundTripJson(request, root =>
        {
            Assert.Equal(Rid, root.GetProperty("requestId").GetString());
            Assert.Equal("s-1", root.GetProperty("session").GetString());
            Assert.Equal("i-1", root.GetProperty("fileId").GetString());
            Assert.Equal(4, root.GetProperty("version").GetInt32());
        });
        await RoundTripControlFrameAsync(MessageType.ReplicationStatus, request);

        var item = new ItemInfo("i-1", "/a.txt", "a.txt", ItemKind.File, 4096, "u-1", 4,
            new DateTime(2026, 11, 20, 9, 15, 2, DateTimeKind.Utc));
        var replica = new ChunkReplicaInfo("ds-1", "192.168.10.11:7001", DataServerStatus.Alive,
            "192.168.10.11", "192.168.10.11", true);
        var chunk = new ChunkReplicationStatus(0, "c-01H", 4096, 3, 1, 1, 1, false,
            ReplicationHealth.UnderReplicated, new ValueList<ChunkReplicaInfo>([replica]));
        var response = new ReplicationStatusResponse(Rid, item, 4, 3, false,
            ReplicationHealth.UnderReplicated, 0, 1, 0, 0, new ValueList<ChunkReplicationStatus>([chunk]));

        RoundTripJson(response, root =>
        {
            Assert.Equal("UnderReplicated", root.GetProperty("status").GetString());
            Assert.Equal(3, root.GetProperty("replicationFactor").GetInt32());
            Assert.Single(root.GetProperty("chunks").EnumerateArray());
        });
        await RoundTripControlFrameAsync(MessageType.ReplicationStatusResponse, response);
    }

    [Fact]
    public void ProtocolDoc_DocumentsStage2RowsAndContractFields()
    {
        var lines = ContractSupport.DocLines("docs/protocol.md");
        var rows = ContractSupport.Section(lines, "Message id");
        foreach (var (hex, name) in new[] { ("0x35", "ReplicationStatus"), ("0x70", "ForwardChunk"), ("0x71", "CopyChunk") })
        {
            var row = rows.FirstOrDefault(l => l.Contains(hex, StringComparison.Ordinal) && l.Contains(name, StringComparison.Ordinal));
            Assert.NotNull(row);
            Assert.DoesNotContain("chưa định nghĩa field", row!, StringComparison.OrdinalIgnoreCase);
        }
        var doc = string.Join(Environment.NewLine, lines);
        foreach (var token in new[] { "NotLeader", "ForwardChunk", "CopyChunk", "ReplicationStatus", "sourceAddress", "expectedSha256", "targets", "metadataNodes" })
            Assert.Contains(token, doc, StringComparison.Ordinal);
    }
}
