using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dfs.DataServer.Config;
using Dfs.DataServer.Hosting;
using Dfs.DataServer.Storage;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;

namespace Dfs.Tests.DataServer;

public sealed class HeartbeatLeaderFailoverTests : IAsyncDisposable
{
    private readonly string _dataDir;
    private readonly ChunkStorage _storage;
    private readonly List<MockMetadataNode> _nodes = new();
    private HeartbeatClient? _heartbeatClient;

    public HeartbeatLeaderFailoverTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "dfs-hb-failover-" + Guid.NewGuid().ToString("N"));
        _storage = new ChunkStorage(_dataDir, configuredCapacity: 10L * 1024 * 1024 * 1024);
    }

    private DataServerConfig CreateConfig(params string[] metadataEndpoints) => new(
        NodeRole: "data",
        NodeId: "ds-failover-1",
        ListenPort: 7001,
        AdvertiseHost: "127.0.0.1",
        MetadataEndpoints: metadataEndpoints,
        DataDir: _dataDir,
        TokenKey: "test-token-key",
        CapacityBytes: 10L * 1024 * 1024 * 1024);

    private MockMetadataNode CreateNode()
    {
        var node = new MockMetadataNode();
        node.Start();
        _nodes.Add(node);
        return node;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    [Fact]
    public async Task Register_WhenFollowerReturnsNotLeaderWithHint_RedirectsDirectlyToLeader()
    {
        var follower1 = CreateNode();
        var follower2 = CreateNode();
        var leader = CreateNode();

        // follower1 redirects straight to leader (skipping follower2)
        follower1.OnRegister = req => new ErrorResponse(
            req.RequestId, ErrorCode.NotLeader, "Not leader.", LeaderDetails(leader.Endpoint));
        leader.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        leader.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(follower1.Endpoint, follower2.Endpoint, leader.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

        await _heartbeatClient.StartAsync();

        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && leader.HeartbeatCount >= 1);

        Assert.Equal(leader.Endpoint, _heartbeatClient.CurrentEndpoint);
        Assert.Equal(1, follower1.RegisterCount);
        Assert.Equal(0, follower2.RegisterCount);
        Assert.Equal(1, leader.RegisterCount);
    }

    [Fact]
    public async Task Heartbeat_WhenLeaderStepsDownWithNotLeader_ReconnectsAndReRegistersWithNewLeader()
    {
        var node1 = CreateNode();
        var node2 = CreateNode();

        var stepDown = false;
        node1.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        node1.OnHeartbeat = req =>
        {
            if (stepDown)
            {
                return new ErrorResponse(req.RequestId, ErrorCode.NotLeader, "Stepped down.", LeaderDetails(node2.Endpoint));
            }
            return new HeartbeatResponse(req.RequestId);
        };

        node2.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        node2.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(node1.Endpoint, node2.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

        await _heartbeatClient.StartAsync();
        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && node1.HeartbeatCount >= 1);
        Assert.Equal(node1.Endpoint, _heartbeatClient.CurrentEndpoint);

        // Node 1 steps down and points to node 2
        stepDown = true;

        await WaitUntilAsync(() => _heartbeatClient.CurrentEndpoint == node2.Endpoint && node2.HeartbeatCount >= 1);

        Assert.True(_heartbeatClient.IsRegistered);
        Assert.True(node2.RegisterCount >= 1);
    }

    [Fact]
    public async Task Heartbeat_WhenActiveLeaderCrashes_FailsOverToNextHealthyEndpointAndReRegisters()
    {
        var node1 = CreateNode();
        var node2 = CreateNode();

        node1.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        node1.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        node2.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        node2.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(node1.Endpoint, node2.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50),
            requestTimeout: TimeSpan.FromSeconds(1));

        await _heartbeatClient.StartAsync();
        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && node1.HeartbeatCount >= 1);

        // Crash node 1
        await node1.DisposeAsync();

        await WaitUntilAsync(() => _heartbeatClient.CurrentEndpoint == node2.Endpoint && node2.HeartbeatCount >= 1);

        Assert.True(_heartbeatClient.IsRegistered);
        Assert.True(node2.RegisterCount >= 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]:7000")]
    [InlineData(" :7000")]
    [InlineData("not-a-valid-endpoint")]
    public async Task Register_WhenNotLeaderMissingOrInvalidHint_FallsBackAcrossEndpoints(string? invalidHint)
    {
        var follower = CreateNode();
        var leader = CreateNode();

        follower.OnRegister = req => new ErrorResponse(
            req.RequestId,
            ErrorCode.NotLeader,
            "Not leader.",
            invalidHint is null ? null : LeaderDetails(invalidHint));
        leader.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        leader.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(follower.Endpoint, leader.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

        await _heartbeatClient.StartAsync();
        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && leader.HeartbeatCount >= 1);

        Assert.Equal(leader.Endpoint, _heartbeatClient.CurrentEndpoint);
        Assert.Equal(1, follower.RegisterCount);
        Assert.Equal(1, leader.RegisterCount);
    }

    [Fact]
    public async Task Register_WhenRedirectedToUnreachableNode_SkipsFailedNodeInSameSweep()
    {
        var follower = CreateNode();
        var hangingNode = CreateNode();
        var leader = CreateNode();

        // hangingNode accepts TCP but never completes handshake, forcing a timeout
        hangingNode.HangOnAccept = true;

        follower.OnRegister = req => new ErrorResponse(
            req.RequestId, ErrorCode.NotLeader, "Not leader.", LeaderDetails($" {hangingNode.Endpoint} "));
        leader.OnRegister = req => new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1);
        leader.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(follower.Endpoint, hangingNode.Endpoint, leader.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50),
            requestTimeout: TimeSpan.FromMilliseconds(250));

        await _heartbeatClient.StartAsync();
        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && leader.HeartbeatCount >= 1);

        Assert.Equal(leader.Endpoint, _heartbeatClient.CurrentEndpoint);
        // CI may need more than one sweep before the leader completes its handshake.
        // Each follower redirect must still cause at most one attempt at the hanging node.
        Assert.True(follower.RegisterCount >= 1);
        Assert.Equal(follower.RegisterCount, hangingNode.ConnectionCount);
        Assert.True(leader.RegisterCount >= 1);
    }

    [Fact]
    public async Task Register_WhenNodesPingPongRedirect_BoundsSweepAndRecoversWhenLeaderElected()
    {
        var node1 = CreateNode();
        var node2 = CreateNode();
        var node2IsLeader = false;

        node1.OnRegister = req => new ErrorResponse(req.RequestId, ErrorCode.NotLeader, "Not leader.", LeaderDetails(node2.Endpoint));
        node2.OnRegister = req => node2IsLeader
            ? new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: 1)
            : new ErrorResponse(req.RequestId, ErrorCode.NotLeader, "Not leader.", LeaderDetails(node1.Endpoint));
        node2.OnHeartbeat = req => new HeartbeatResponse(req.RequestId);

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(node1.Endpoint, node2.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(200));

        await _heartbeatClient.StartAsync();
        // Wait for at least one full sweep where node1 and node2 each get tried once (skipped on ping-pong via failedInSweep)
        await WaitUntilAsync(() => node1.RegisterCount >= 1 && node2.RegisterCount >= 1);
        await Task.Delay(50);
        Assert.False(_heartbeatClient.IsRegistered);

        // Elect node2 as leader and verify HeartbeatClient registers and heartbeats
        node2IsLeader = true;
        await WaitUntilAsync(() => _heartbeatClient.IsRegistered && node2.HeartbeatCount >= 1);
        Assert.Equal(node2.Endpoint, _heartbeatClient.CurrentEndpoint);
    }

    [Fact]
    public async Task Heartbeat_WhenServerReturnsNotFound_ReRegistersAndUpdatesInterval()
    {
        var leader = CreateNode();
        var forgotRegistration = true;
        var registerCalls = 0;

        leader.OnRegister = req =>
        {
            var call = Interlocked.Increment(ref registerCalls);
            return new RegisterResponse(req.RequestId, HeartbeatIntervalSeconds: call == 1 ? 1 : 2);
        };
        leader.OnHeartbeat = req =>
        {
            if (forgotRegistration)
            {
                forgotRegistration = false;
                return new ErrorResponse(req.RequestId, ErrorCode.NotFound, "Unknown nodeId.");
            }
            return new HeartbeatResponse(req.RequestId);
        };

        _heartbeatClient = new HeartbeatClient(
            CreateConfig(leader.Endpoint),
            _storage,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

        await _heartbeatClient.StartAsync();
        await WaitUntilAsync(() => leader.RegisterCount >= 2 && leader.HeartbeatCount >= 2);

        Assert.True(_heartbeatClient.IsRegistered);
        Assert.Equal(leader.Endpoint, _heartbeatClient.CurrentEndpoint);
    }

    private static Dictionary<string, JsonElement> LeaderDetails(string leaderEndpoint)
    {
        var json = JsonSerializer.Serialize(new { leader = leaderEndpoint });
        using var doc = JsonDocument.Parse(json);
        return new Dictionary<string, JsonElement>
        {
            ["leader"] = doc.RootElement.GetProperty("leader").Clone()
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_heartbeatClient is not null)
        {
            await _heartbeatClient.DisposeAsync();
        }
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
        _storage.Dispose();
        try
        {
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class MockMetadataNode : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = new();
        private Task? _acceptTask;
        private int _connectionCount;
        private int _registerCount;
        private int _heartbeatCount;

        public string Endpoint { get; private set; } = string.Empty;
        public bool HangOnAccept { get; set; }
        public int ConnectionCount => Volatile.Read(ref _connectionCount);
        public int RegisterCount => Volatile.Read(ref _registerCount);
        public int HeartbeatCount => Volatile.Read(ref _heartbeatCount);

        public Func<Register, object>? OnRegister { get; set; }
        public Func<Heartbeat, object>? OnHeartbeat { get; set; }

        public void Start()
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Endpoint = $"127.0.0.1:{port}";
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    lock (_clients) _clients.Add(client);
                    _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            Interlocked.Increment(ref _connectionCount);
            try
            {
                using var _ = client;
                await using var stream = client.GetStream();

                if (HangOnAccept)
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return;
                }

                var helloFrame = await FrameCodec.ReadRawFrameAsync(stream, ct).ConfigureAwait(false);
                if (helloFrame is null || helloFrame.Type != MessageType.Hello) return;
                var hello = FrameSerialization.DeserializeJson<Hello>(helloFrame.Payload);
                await FrameCodec.WriteMessageAsync(
                    stream,
                    MessageType.HelloResponse,
                    new HelloResponse(hello.RequestId, ProtocolConstants.CurrentProtocolVersion, NodeType.Metadata, "m-mock"),
                    ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    var frame = await FrameCodec.ReadRawFrameAsync(stream, ct).ConfigureAwait(false);
                    if (frame is null) break;

                    if (frame.Type == MessageType.Register)
                    {
                        Interlocked.Increment(ref _registerCount);
                        var req = FrameSerialization.DeserializeJson<Register>(frame.Payload);
                        var reply = OnRegister?.Invoke(req) ?? new RegisterResponse(req.RequestId, 1);
                        await WriteReplyAsync(stream, MessageType.RegisterResponse, reply, ct).ConfigureAwait(false);
                    }
                    else if (frame.Type == MessageType.Heartbeat)
                    {
                        Interlocked.Increment(ref _heartbeatCount);
                        var req = FrameSerialization.DeserializeJson<Heartbeat>(frame.Payload);
                        var reply = OnHeartbeat?.Invoke(req) ?? new HeartbeatResponse(req.RequestId);
                        await WriteReplyAsync(stream, MessageType.HeartbeatResponse, reply, ct).ConfigureAwait(false);
                    }
                    else if (frame.Type == MessageType.ChunkReport)
                    {
                        var req = FrameSerialization.DeserializeJson<ChunkReport>(frame.Payload);
                        var reply = new ChunkReportResponse(req.RequestId, new ValueList<string>());
                        await WriteReplyAsync(stream, MessageType.ChunkReportResponse, reply, ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
        }

        private static Task WriteReplyAsync(Stream stream, MessageType normalType, object reply, CancellationToken ct) =>
            reply is ErrorResponse err
                ? FrameCodec.WriteMessageAsync(stream, MessageType.Error, err, ct)
                : FrameCodec.WriteMessageAsync(stream, normalType, reply, ct);

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    try { client.Dispose(); } catch { }
                }
                _clients.Clear();
            }
            if (_acceptTask is not null)
            {
                try { await _acceptTask.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
        }
    }
}
