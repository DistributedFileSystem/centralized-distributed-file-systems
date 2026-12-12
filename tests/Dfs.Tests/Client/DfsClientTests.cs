using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dfs.Client.Core;
using Dfs.Fakes;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;

namespace Dfs.Tests.Client;

public class DfsClientTests : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _disposables = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables)
        {
            try
            {
                await d.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private T Register<T>(T disposable) where T : IAsyncDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private (FakeDataServer Data, FakeMetadataServer Meta) StartFakeCluster()
    {
        var data = Register(new FakeDataServer());
        data.Start();
        var meta = Register(new FakeMetadataServer(data));
        meta.Start();
        return (data, meta);
    }

    // -------------------------------------------------------------
    // Options & Parsing Tests
    // -------------------------------------------------------------

    [Fact]
    public void Options_ParseEndpoints_HandlesVariousDelimitersAndWhitespace()
    {
        var result = DfsClientOptions.ParseEndpoints(" 127.0.0.1:7000, 10.0.0.1:7001 ; 192.168.1.1:7002 , ");
        Assert.Equal(new[] { "127.0.0.1:7000", "10.0.0.1:7001", "192.168.1.1:7002" }, result);

        Assert.Empty(DfsClientOptions.ParseEndpoints(null));
        Assert.Empty(DfsClientOptions.ParseEndpoints("   "));
    }

    // -------------------------------------------------------------
    // Connection & Handshake Tests
    // -------------------------------------------------------------

    [Fact]
    public async Task ConnectAsync_ConnectsToFakeMetadataServer_AndPerformsHandshake()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        Assert.False(client.IsConnected);

        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        Assert.Equal(server.Address, client.ConnectedEndpoint);
        Assert.False(string.IsNullOrEmpty(client.ConnectedNodeId));

        // Subsequent call is idempotent
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_FailsOverToNextEndpoint_WhenFirstFails()
    {
        var (_, server) = StartFakeCluster();

        // 127.0.0.1:1 is guaranteed not running in our test
        var client = Register(new DfsClient(new[] { "127.0.0.1:1", server.Address }));
        await client.ConnectAsync();

        Assert.True(client.IsConnected);
        Assert.Equal(server.Address, client.ConnectedEndpoint);
    }

    [Fact]
    public async Task ConnectAsync_ThrowsUnavailable_WhenAllEndpointsDown()
    {
        var client = Register(new DfsClient(new[] { "127.0.0.1:1", "127.0.0.1:2" }));
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.ConnectAsync());
        Assert.Equal(ErrorCode.Unavailable, ex.Code);
    }

    [Fact]
    public async Task LoginAsync_FollowsNotLeaderHint_OutsideConfiguredEndpoints()
    {
        var follower = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var leader = Register(new MockMetadataServer());
        follower.Start();
        leader.Start();
        follower.RedirectTo = leader.Address;

        var client = Register(new DfsClient(follower.Address));
        var response = await client.LoginAsync("alice", "secret");

        Assert.Equal("mock-session-123", response.Session);
        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Equal(follower.ReceivedRequestIds.Single(), leader.ReceivedRequestIds.Single());
    }

    [Fact]
    public async Task LoginAsync_TriesThreeConfiguredEndpoints_WhenLeaderHintIsMissing()
    {
        var first = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var second = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var leader = Register(new MockMetadataServer());
        first.Start();
        second.Start();
        leader.Start();

        var client = Register(new DfsClient(new[] { first.Address, second.Address, leader.Address }));
        await client.LoginAsync("alice", "secret");

        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Equal(first.ReceivedRequestIds.Single(), second.ReceivedRequestIds.Single());
        Assert.Equal(second.ReceivedRequestIds.Single(), leader.ReceivedRequestIds.Single());
    }

    [Theory]
    [InlineData("\"invalid-endpoint\"")]
    [InlineData("42")]
    public async Task LoginAsync_IgnoresInvalidLeaderHint_AndTriesConfiguredEndpoints(string leaderJson)
    {
        var follower = Register(new MockMetadataServer
        {
            RejectAsNotLeader = true,
            RedirectValue = JsonSerializer.Deserialize<JsonElement>(leaderJson)
        });
        var leader = Register(new MockMetadataServer());
        follower.Start();
        leader.Start();

        var client = Register(new DfsClient(new[] { follower.Address, leader.Address }));
        await client.LoginAsync("alice", "secret");

        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Equal(follower.ReceivedRequestIds.Single(), leader.ReceivedRequestIds.Single());
    }

    [Fact]
    public async Task LoginAsync_FallsBackWhenHintedEndpointIsUnreachable()
    {
        var follower = Register(new MockMetadataServer { RejectAsNotLeader = true, RedirectTo = "127.0.0.1:1" });
        var leader = Register(new MockMetadataServer());
        follower.Start();
        leader.Start();

        var client = Register(new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = new[] { follower.Address, leader.Address },
            ConnectTimeout = TimeSpan.FromMilliseconds(250)
        }));
        await client.LoginAsync("alice", "secret");

        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Single(follower.ReceivedRequestIds);
        Assert.Single(leader.ReceivedRequestIds);
    }

    [Fact]
    public async Task LoginAsync_DoesNotRetryHintedEndpointAfterHandshakeFailure()
    {
        var failedHint = Register(new MockMetadataServer { RejectHelloWithVersionMismatch = true });
        var first = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var second = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var leader = Register(new MockMetadataServer());
        failedHint.Start();
        first.Start();
        second.Start();
        leader.Start();
        first.RedirectTo = failedHint.Address;
        second.RedirectTo = failedHint.Address;

        var client = Register(new DfsClient(new[] { first.Address, second.Address, leader.Address }));
        await client.LoginAsync("alice", "secret");

        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Equal(1, failedHint.AcceptedConnections);
        Assert.Single(first.ReceivedRequestIds);
        Assert.Single(second.ReceivedRequestIds);
        Assert.Single(leader.ReceivedRequestIds);
    }

    [Fact]
    public async Task LoginAsync_IgnoresTrimmedSelfRedirect()
    {
        var follower = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var leader = Register(new MockMetadataServer());
        follower.Start();
        leader.Start();
        follower.RedirectTo = $"  {follower.Address}  ";

        var client = Register(new DfsClient(new[] { follower.Address, leader.Address }));
        await client.LoginAsync("alice", "secret");

        Assert.Equal(leader.Address, client.ConnectedEndpoint);
        Assert.Single(follower.ReceivedRequestIds);
        Assert.Single(leader.ReceivedRequestIds);
    }

    [Fact]
    public async Task LoginAsync_StopsWhenNotLeaderRedirectsFormCycle()
    {
        var first = Register(new MockMetadataServer { RejectAsNotLeader = true });
        var second = Register(new MockMetadataServer { RejectAsNotLeader = true });
        first.Start();
        second.Start();
        first.RedirectTo = second.Address;
        second.RedirectTo = first.Address;

        var client = Register(new DfsClient(new[] { first.Address, second.Address }));
        var error = await Assert.ThrowsAsync<DfsException>(() => client.LoginAsync("alice", "secret"));

        Assert.Equal(ErrorCode.NotLeader, error.Code);
        Assert.Single(first.ReceivedRequestIds);
        Assert.Single(second.ReceivedRequestIds);
    }

    [Fact]
    public async Task CreateFolderAsync_FollowsNewLeader_AndPreservesSessionAndRequestId()
    {
        var formerLeader = Register(new MockMetadataServer());
        var newLeader = Register(new MockMetadataServer());
        formerLeader.Start();
        newLeader.Start();

        var client = Register(new DfsClient(new[] { formerLeader.Address, newLeader.Address }));
        await client.LoginAsync("alice", "secret");
        var session = client.Session;
        formerLeader.RejectAsNotLeader = true;
        formerLeader.RedirectTo = newLeader.Address;

        var item = await client.CreateFolderAsync("/projects/new");

        Assert.Equal("/projects/new", item.Path);
        Assert.Equal(newLeader.Address, client.ConnectedEndpoint);
        Assert.Equal(session, client.Session);
        Assert.Equal(session, formerLeader.ReceivedSessions.Single());
        Assert.Equal(session, newLeader.ReceivedSessions.Single());
        Assert.Equal(formerLeader.ReceivedRequestIds.Last(), newLeader.ReceivedRequestIds.Single());
    }

    [Fact]
    public async Task LogoutAsync_FollowsNewLeader_BeforeClearingSession()
    {
        var formerLeader = Register(new MockMetadataServer());
        var newLeader = Register(new MockMetadataServer());
        formerLeader.Start();
        newLeader.Start();

        var client = Register(new DfsClient(new[] { formerLeader.Address, newLeader.Address }));
        await client.LoginAsync("alice", "secret");
        formerLeader.RejectAsNotLeader = true;
        formerLeader.RedirectTo = newLeader.Address;

        await client.LogoutAsync();

        Assert.Null(client.Session);
        Assert.Equal(newLeader.Address, client.ConnectedEndpoint);
        Assert.Equal(formerLeader.ReceivedRequestIds.Last(), newLeader.ReceivedRequestIds.Single());
        Assert.Equal("mock-session-123", newLeader.ReceivedSessions.Single());
    }

    [Fact]
    public async Task ConcurrentLogoutAsync_SendsOnlyOneLogoutFrame()
    {
        var server = Register(new MockMetadataServer { DelayLogoutResponse = true });
        server.Start();
        var client = Register(new DfsClient(server.Address));
        await client.LoginAsync("alice", "secret");

        var firstLogout = client.LogoutAsync();
        await server.LogoutReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondLogout = client.LogoutAsync();
        await Task.WhenAll(firstLogout, secondLogout);

        Assert.Null(client.Session);
        Assert.Equal(2, server.ReceivedRequestIds.Count);
        Assert.Equal("mock-session-123", server.ReceivedSessions.Single());
    }

    // -------------------------------------------------------------
    // Login & Session Tests
    // -------------------------------------------------------------

    [Fact]
    public async Task Operations_RequireLogin_WhenNotLoggedIn()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        Assert.False(client.IsLoggedIn);

        var ex = await Assert.ThrowsAsync<DfsException>(() => client.ListDirAsync("/"));
        Assert.Equal(ErrorCode.Unauthorized, ex.Code);
    }

    [Fact]
    public async Task LoginAsync_RejectsEmptyUsername()
    {
        var client = Register(new DfsClient("127.0.0.1:7000"));
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.LoginAsync("", "pwd"));
        Assert.Equal(ErrorCode.BadRequest, ex.Code);
    }

    [Fact]
    public async Task LoginAsync_SucceedsWithValidCredentials_AndSetsSessionState()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        var res = await client.LoginAsync("demo", "demo");

        Assert.True(client.IsLoggedIn);
        Assert.Equal(res.Session, client.Session);
        Assert.False(string.IsNullOrEmpty(client.CurrentUser?.Id));
        Assert.Equal("demo", client.CurrentUser?.Username);
        Assert.NotNull(client.SystemRoles);
        Assert.NotNull(client.Permissions);
    }

    [Fact]
    public async Task LoginAsync_ThrowsUnauthorized_OnBadCredentials()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.LoginAsync("wrong", "pwd"));

        Assert.Equal(ErrorCode.Unauthorized, ex.Code);
        Assert.False(client.IsLoggedIn);
        Assert.Null(client.Session);
    }

    [Fact]
    public async Task LogoutAsync_ClearsSessionState()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        await client.LoginAsync("demo", "demo");
        Assert.True(client.IsLoggedIn);

        await client.LogoutAsync();
        Assert.False(client.IsLoggedIn);
        Assert.Null(client.Session);

        // Further requests throw Unauthorized
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.ListDirAsync("/"));
        Assert.Equal(ErrorCode.Unauthorized, ex.Code);
    }

    // -------------------------------------------------------------
    // Namespace Query Operations (Against FakeMetadataServer)
    // -------------------------------------------------------------

    [Fact]
    public async Task ListDirAsync_And_StatAsync_ReturnExpectedData()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        await client.LoginAsync("demo", "demo");

        var children = await client.ListDirAsync("/projects/dfs");
        Assert.Contains(children, c => c.Name == "readme.txt");

        var item = await client.StatAsync("/projects/dfs/readme.txt");
        Assert.Equal("readme.txt", item.Name);
        Assert.Equal(ItemKind.File, item.Kind);
    }

    [Fact]
    public async Task ListVersionsAsync_ReturnsVersions()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        await client.LoginAsync("demo", "demo");

        var versions = await client.ListVersionsAsync("/projects/dfs/readme.txt");
        Assert.NotEmpty(versions);
    }

    [Fact]
    public async Task ClusterStatusAsync_ReturnsRegisteredDataServers()
    {
        var (_, server) = StartFakeCluster();

        var client = Register(new DfsClient(server.Address));
        await client.LoginAsync("demo", "demo");

        var servers = await client.ClusterStatusAsync();
        Assert.Single(servers);
        Assert.Equal("d-demo", servers[0].NodeId);
    }

    // -------------------------------------------------------------
    // Namespace Mutation Operations (Against MockMetadataServer)
    // -------------------------------------------------------------

    [Fact]
    public async Task NamespaceMutations_DispatchCorrectMessages_AndParseResponses()
    {
        await using var mock = new MockMetadataServer();
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");

        // CreateFolder
        var created = await client.CreateFolderAsync("/projects/new");
        Assert.Equal("/projects/new", created.Path);
        Assert.Equal("new", created.Name);
        Assert.Equal(ItemKind.Folder, created.Kind);

        // Rename
        var renamed = await client.RenameAsync("/projects/new", "renamed");
        Assert.Equal("/projects/renamed", renamed.Path);
        Assert.Equal("renamed", renamed.Name);

        // Move
        var moved = await client.MoveAsync("/projects/renamed", "/archive");
        Assert.Equal("/archive/renamed", moved.Path);

        // DeleteItem
        await client.DeleteItemAsync("/archive/renamed");
    }

    [Fact]
    public async Task ServerError_ThrowsDfsException_WithCorrectErrorCode()
    {
        await using var mock = new MockMetadataServer();
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");

        mock.RejectWith = ErrorCode.AlreadyExists;
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.CreateFolderAsync("/duplicate"));
        Assert.Equal(ErrorCode.AlreadyExists, ex.Code);
    }

    [Fact]
    public async Task ServerUnauthorized_ClearsSessionLocally()
    {
        await using var mock = new MockMetadataServer();
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");
        Assert.True(client.IsLoggedIn);

        mock.RejectWith = ErrorCode.Unauthorized;
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.StatAsync("/any"));
        Assert.Equal(ErrorCode.Unauthorized, ex.Code);
        Assert.False(client.IsLoggedIn);
        Assert.Null(client.Session);
    }

    [Fact]
    public async Task AdminOperations_ThrowUnauthorized_WhenNotLoggedIn()
    {
        var client = Register(new DfsClient("127.0.0.1:7000"));

        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.CreateUserAsync("u", "p"))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.ListUsersAsync())).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.SetUserDisabledAsync("u", true))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.ResetPasswordAsync("u", "p"))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.CreateGroupAsync("g"))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.ListGroupsAsync())).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.SetGroupMemberAsync("g", "u", true))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.CreateGrantAsync("r", SubjectType.User, "u"))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.ListGrantsAsync())).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => client.RevokeGrantAsync("g"))).Code);
    public async Task AdminOperations_RequireLogin()
    {
        var client = Register(new DfsClient("127.0.0.1:7000"));

        Func<Task>[] operations =
        [
            () => client.CreateUserAsync("u", "p"),
            () => client.ListUsersAsync(),
            () => client.SetUserDisabledAsync("u", true),
            () => client.ResetPasswordAsync("u", "p"),
            () => client.CreateGroupAsync("g"),
            () => client.ListGroupsAsync(),
            () => client.SetGroupMemberAsync("g", "u", true),
            () => client.CreateGrantAsync("r", SubjectType.User, "u"),
            () => client.ListGrantsAsync(),
            () => client.RevokeGrantAsync("g"),
        ];
        foreach (var operation in operations)
            Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(operation)).Code);
    }

    [Fact]
    public void ParseEndpoint_InvalidFormats_ThrowArgumentException()
    {
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint(""));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("   "));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint(":7000"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("[]:7000"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("host:0"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("host:99999"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("host:-1"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("host"));
        Assert.Throws<ArgumentException>(() => DfsClient.ParseEndpoint("[::1]"));

        var (host, port) = DfsClient.ParseEndpoint("127.0.0.1:7000");
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(7000, port);

        var (v6Host, v6Port) = DfsClient.ParseEndpoint("[::1]:8080");
        Assert.Equal("::1", v6Host);
        Assert.Equal(8080, v6Port);
    }

    [Fact]
    public async Task Failover_WithMalformedAndDeadEndpoints_StillReachesValidEndpoint()
    {
        var (_, server) = StartFakeCluster();

        // Endpoints list contains malformed, unreachable port, and then valid server
        var client = Register(new DfsClient(new[] { ":7000", "127.0.0.1:65534", server.Address }));
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        Assert.Equal(server.Address, client.ConnectedEndpoint);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesOperationCanceledException()
    {
        var (_, server) = StartFakeCluster();
        var client = Register(new DfsClient(server.Address));

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Already cancelled

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(cts.Token));
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var client = new DfsClient("127.0.0.1:7000");
        await client.DisposeAsync();
        await client.DisposeAsync(); // Second call must not throw ObjectDisposedException on semaphore
        client.Dispose();
    }

    [Fact]
    public async Task Hello_ReturningVersionMismatch_ThrowsVersionMismatchNotUnavailable()
    {
        await using var mock = new MockMetadataServer { RejectHelloWithVersionMismatch = true };
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.ConnectAsync());
        Assert.Equal(ErrorCode.VersionMismatch, ex.Code);
    }

    [Fact]
    public async Task LoginAsync_Failure_DoesNotClearExistingSession()
    {
        await using var mock = new MockMetadataServer();
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        var res = await client.LoginAsync("alice", "secret");
        Assert.True(client.IsLoggedIn);
        Assert.Equal("mock-session-123", client.Session);
        Assert.Equal("alice", client.CurrentUser?.Username);

        // Subsequent failed login attempt with wrong credentials
        mock.RejectWith = ErrorCode.Unauthorized;
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.LoginAsync("bob", "wrong-pwd"));
        Assert.Equal(ErrorCode.Unauthorized, ex.Code);

        // Previous session should still be intact and valid
        Assert.True(client.IsLoggedIn);
        Assert.Equal(res.Session, client.Session);
        Assert.Equal("alice", client.CurrentUser?.Username);
    }

    [Fact]
    public async Task LocalSessionExpired_ThrowsUnauthorized()
    {
        await using var mock = new MockMetadataServer
        {
            SessionDuration = TimeSpan.FromMilliseconds(-100) // already expired
        };
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");

        // Expired session should be detected locally without sending request
        Assert.False(client.IsLoggedIn);
        Assert.Null(client.Session);

        var ex = await Assert.ThrowsAsync<DfsException>(() => client.CreateFolderAsync("/test"));
        Assert.Equal(ErrorCode.Unauthorized, ex.Code);
        Assert.Contains("expired", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TcpDrop_ReconnectionPreservesSession()
    {
        await using var mock = new MockMetadataServer();
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");
        Assert.True(client.IsLoggedIn);
        var originalSession = client.Session;

        // Disconnect underlying connection abruptly (simulating server drop or network glitch)
        mock.CloseAllClients();

        // Give TCP stack a moment to reflect disconnect
        await Task.Delay(50);

        // Next namespace call should automatically reconnect and maintain existing session
        var created = await client.CreateFolderAsync("/projects/reconnected");
        Assert.Equal("/projects/reconnected", created.Path);
        Assert.True(client.IsLoggedIn);
        Assert.Equal(originalSession, client.Session);
    }

    [Fact]
    public async Task LogoutAsync_WhenCancelledOrSlow_DisconnectsAndAllowsSubsequentLogin()
    {
        await using var mock = new MockMetadataServer { DelayLogoutResponse = true };
        mock.Start();

        var client = Register(new DfsClient(mock.Address));
        await client.LoginAsync("alice", "secret");
        Assert.True(client.IsLoggedIn);

        // Cancel logout midway to trigger socket disconnection
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.LogoutAsync(cts.Token));

        // Client local state is dropped
        Assert.False(client.IsLoggedIn);
        Assert.Null(client.Session);

        // Subsequent login on the same client must succeed because dirty/delayed connection was disconnected
        var loginRes = await client.LoginAsync("alice", "secret");
        Assert.True(client.IsLoggedIn);
        Assert.Equal("mock-session-123", loginRes.Session);
    }

    // -------------------------------------------------------------
    // Helper Mock Server
    // -------------------------------------------------------------

    private sealed class MockMetadataServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _activeClients = new();
        private readonly object _clientsLock = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public ErrorCode? RejectWith { get; set; }
        public bool RejectAsNotLeader { get; set; }
        public string? RedirectTo { get; set; }
        public JsonElement? RedirectValue { get; set; }
        public ConcurrentQueue<string> ReceivedRequestIds { get; } = new();
        public ConcurrentQueue<string> ReceivedSessions { get; } = new();
        public TaskCompletionSource<bool> LogoutReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);
        private int _acceptedConnections;
        public bool RejectHelloWithVersionMismatch { get; set; }
        public bool DelayLogoutResponse { get; set; }
        public TimeSpan? SessionDuration { get; set; }
        public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public void Start()
        {
            _listener.Start();
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void CloseAllClients()
        {
            lock (_clientsLock)
            {
                foreach (var c in _activeClients)
                {
                    try { c.Close(); } catch { }
                }
                _activeClients.Clear();
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _acceptedConnections);
                    lock (_clientsLock)
                    {
                        _activeClients.Add(client);
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleClientAsync(client, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (_clientsLock)
                            {
                                _activeClients.Remove(client);
                            }
                        }
                    }, CancellationToken.None);
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                if (RejectHelloWithVersionMismatch)
                {
                    var helloRaw = await FrameCodec.ReadRawFrameAsync(stream, ct).ConfigureAwait(false);
                    if (helloRaw is not null)
                    {
                        var err = new ErrorResponse("hello-err", ErrorCode.VersionMismatch, "Server requires protocol version 999.");
                        await FrameCodec.WriteMessageAsync(stream, MessageType.Error, err, ct).ConfigureAwait(false);
                    }
                    return;
                }

                var hello = await HandshakeHandler.ServerHandshakeAsync(stream, "mock-meta", NodeType.Metadata, ct);
                if (hello is null) return;

                while (!ct.IsCancellationRequested)
                {
                    var frame = await FrameCodec.ReadRawFrameAsync(stream, ct).ConfigureAwait(false);
                    if (frame is null) break;

                    using (var payload = JsonDocument.Parse(frame.Payload))
                    {
                        ReceivedRequestIds.Enqueue(payload.RootElement.GetProperty("requestId").GetString()!);
                        if (payload.RootElement.TryGetProperty("session", out var session))
                        {
                            ReceivedSessions.Enqueue(session.GetString()!);
                        }
                    }

                    if (RejectAsNotLeader)
                    {
                        var leaderHint = RedirectValue ?? (RedirectTo is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(RedirectTo));
                        var details = leaderHint is null
                            ? null
                            : new Dictionary<string, JsonElement> { ["leader"] = leaderHint.Value };
                        var err = new ErrorResponse("req-redirect", ErrorCode.NotLeader, "Not leader.", details);
                        await FrameCodec.WriteMessageAsync(stream, MessageType.Error, err, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (RejectWith.HasValue)
                    {
                        var err = new ErrorResponse("req-err", RejectWith.Value, "Rejected by mock server.");
                        await FrameCodec.WriteMessageAsync(stream, MessageType.Error, err, ct).ConfigureAwait(false);
                        continue;
                    }

                    switch (frame.Type)
                    {
                        case MessageType.Login:
                            var loginReq = FrameSerialization.DeserializeJson<Login>(frame.Payload);
                            var expiresAt = SessionDuration.HasValue ? DateTime.UtcNow.Add(SessionDuration.Value) : DateTime.UtcNow.AddHours(1);
                            var loginRes = new LoginResponse(loginReq.RequestId, "mock-session-123", expiresAt,
                                new UserRef("u-1", loginReq.Username), new ValueList<string>(new[] { "Admin" }), new ValueList<string>(new[] { "item.list" }));
                            await FrameCodec.WriteMessageAsync(stream, MessageType.LoginResponse, loginRes, ct).ConfigureAwait(false);
                            break;

                        case MessageType.Logout:
                            var logoutReq = FrameSerialization.DeserializeJson<Logout>(frame.Payload);
                            LogoutReceived.TrySetResult(true);
                            if (DelayLogoutResponse)
                            {
                                await Task.Delay(300, ct).ConfigureAwait(false);
                            }
                            await FrameCodec.WriteMessageAsync(stream, MessageType.LogoutResponse, new LogoutResponse(logoutReq.RequestId), ct).ConfigureAwait(false);
                            break;

                        case MessageType.CreateFolder:
                            var cfReq = FrameSerialization.DeserializeJson<CreateFolder>(frame.Payload);
                            var folder = new ItemInfo("item-f", cfReq.Path, "new", ItemKind.Folder, 0, "u-1", 0, DateTime.UtcNow);
                            await FrameCodec.WriteMessageAsync(stream, MessageType.CreateFolderResponse, new CreateFolderResponse(cfReq.RequestId, folder), ct).ConfigureAwait(false);
                            break;

                        case MessageType.Rename:
                            var renReq = FrameSerialization.DeserializeJson<Rename>(frame.Payload);
                            var renamed = new ItemInfo("item-f", "/projects/renamed", renReq.NewName, ItemKind.Folder, 0, "u-1", 0, DateTime.UtcNow);
                            await FrameCodec.WriteMessageAsync(stream, MessageType.RenameResponse, new RenameResponse(renReq.RequestId, renamed), ct).ConfigureAwait(false);
                            break;

                        case MessageType.Move:
                            var movReq = FrameSerialization.DeserializeJson<Move>(frame.Payload);
                            var moved = new ItemInfo("item-f", "/archive/renamed", "renamed", ItemKind.Folder, 0, "u-1", 0, DateTime.UtcNow);
                            await FrameCodec.WriteMessageAsync(stream, MessageType.MoveResponse, new MoveResponse(movReq.RequestId, moved), ct).ConfigureAwait(false);
                            break;

                        case MessageType.DeleteItem:
                            var delReq = FrameSerialization.DeserializeJson<DeleteItem>(frame.Payload);
                            await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteItemResponse, new DeleteItemResponse(delReq.RequestId), ct).ConfigureAwait(false);
                            break;

                        default:
                            var unsupp = new ErrorResponse("req-unsupp", ErrorCode.BadRequest, "Unsupported by mock.");
                            await FrameCodec.WriteMessageAsync(stream, MessageType.Error, unsupp, ct).ConfigureAwait(false);
                            break;
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts?.Cancel();
            _listener.Stop();
            if (_loopTask is not null)
            {
                try
                {
                    await _loopTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            _cts?.Dispose();
        }
    }
}

[Collection("EnvironmentVariables")]
public class DfsClientEnvironmentTests
{
    [Fact]
    public void Options_FromEnvironment_FallsBackToDefaultWhenUnset()
    {
        var original = Environment.GetEnvironmentVariable("METADATA_ENDPOINTS");
        try
        {
            Environment.SetEnvironmentVariable("METADATA_ENDPOINTS", null);
            var options = DfsClientOptions.FromEnvironment();
            Assert.Equal(new[] { DfsClientOptions.DefaultEndpoint }, options.MetadataEndpoints);

            Environment.SetEnvironmentVariable("METADATA_ENDPOINTS", "10.0.0.5:8000, 10.0.0.6:8000");
            var custom = DfsClientOptions.FromEnvironment();
            Assert.Equal(new[] { "10.0.0.5:8000", "10.0.0.6:8000" }, custom.MetadataEndpoints);
        }
        finally
        {
            Environment.SetEnvironmentVariable("METADATA_ENDPOINTS", original);
        }
    }
}
