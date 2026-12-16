using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Dfs.Consensus;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Handlers;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Diagnostics;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using CreateRoleCommand = Dfs.Shared.Commands.CreateRole;
using CreateRoleRequest = Dfs.Shared.Messages.CreateRole;
using CreateUserCommand = Dfs.Shared.Commands.CreateUser;
using CreateUserRequest = Dfs.Shared.Messages.CreateUser;
using CreateGroupCommand = Dfs.Shared.Commands.CreateGroup;
using CreateOrganizationCommand = Dfs.Shared.Commands.CreateOrganization;
using DeleteOrganizationCommand = Dfs.Shared.Commands.DeleteOrganization;
using SetOrganizationMemberCommand = Dfs.Shared.Commands.SetOrganizationMember;
using CreateOrganizationRequest = Dfs.Shared.Messages.CreateOrganization;
using ListOrganizationsRequest = Dfs.Shared.Messages.ListOrganizations;
using DeleteOrganizationRequest = Dfs.Shared.Messages.DeleteOrganization;
using SetOrganizationMemberRequest = Dfs.Shared.Messages.SetOrganizationMember;
using CreateGroupRequest = Dfs.Shared.Messages.CreateGroup;
using DeleteGroupCommand = Dfs.Shared.Commands.DeleteGroup;
using DeleteGroupRequest = Dfs.Shared.Messages.DeleteGroup;
using SetUserDisabledCommand = Dfs.Shared.Commands.SetUserDisabled;
using SetUserDisabledRequest = Dfs.Shared.Messages.SetUserDisabled;
using ResetPasswordCommand = Dfs.Shared.Commands.ResetPassword;
using ResetPasswordRequest = Dfs.Shared.Messages.ResetPassword;
using SetGroupMemberCommand = Dfs.Shared.Commands.SetGroupMember;
using SetGroupMemberRequest = Dfs.Shared.Messages.SetGroupMember;
using RevokeGrantCommand = Dfs.Shared.Commands.RevokeGrant;
using RevokeGrantRequest = Dfs.Shared.Messages.RevokeGrant;
using CreateGrantRequest = Dfs.Shared.Messages.CreateGrant;
using UpdateRoleCommand = Dfs.Shared.Commands.UpdateRole;
using UpdateRoleRequest = Dfs.Shared.Messages.UpdateRole;

namespace Dfs.MetadataServer.Hosting;

/// <summary>
/// TCP server host for the Metadata Server that listens on LISTEN_PORT,
/// executes the Hello handshake on incoming connections, and handles control requests against the metadata store.
/// </summary>
public sealed class MetadataServerHost : IAsyncDisposable
{
    private readonly bool _ownsStore;
    private readonly SqliteRaftStateAdapter? _raftStateAdapter;
    private readonly NamespaceHandler _namespaceHandler;
    private readonly TransferHandler _transferHandler;
    private readonly SessionService _sessions;
    private readonly IAuthorizer _authorizer;
    private readonly DataTokenVerifier _tokenVerifier;
    private readonly TimeProvider _timeProvider;
    /// <summary>Maximum number of concurrent TCP client/node connections.</summary>
    public const int DefaultMaxConcurrentConnections = 512;

    /// <summary>Maximum time allowed for TLS + Hello handshake before closing a stalled connection.</summary>
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Grace period after Raft leader election before marking Data Servers dead.</summary>
    public static readonly TimeSpan DefaultLeaderElectionGracePeriod = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Task, bool> _activeConnections = new();
    private readonly ConcurrentDictionary<string, NodeTelemetry> _dataNodeTelemetry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<HeartbeatSample>> _heartbeatHistory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _lastDataNodeHeartbeatUtc = new(StringComparer.Ordinal);
    private readonly object _telemetryLock = new();
    private const int MaxHeartbeatHistoryPoints = 30;
    private readonly SemaphoreSlim _connectionSlots = new(DefaultMaxConcurrentConnections, DefaultMaxConcurrentConnections);
    private readonly TimeSpan _leaderElectionGracePeriod;
    private DateTime? _leaderSinceUtc;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private Task? _heartbeatMonitorTask;
    private Task? _raftSeedTask;
    private int _disposed;

    /// <summary>Server configuration.</summary>
    public MetadataServerConfig Config { get; }

    /// <summary>The metadata store backing this server instance.</summary>
    public IMetadataStore Store { get; }

    /// <summary>Background garbage collector sending DeleteChunk requests for orphaned chunks.</summary>
    public ChunkGarbageCollector GarbageCollector { get; }

    /// <summary>Background repair manager restoring under-replicated chunks via CopyChunk.</summary>
    public RepairManager RepairManager { get; }

    /// <summary>Actual TCP port bound by the listener.</summary>
    public int BoundPort { get; private set; }

    /// <summary>True if the server is currently listening.</summary>
    public bool IsRunning => _listener is not null;

    /// <summary>
    /// Initializes a new instance of <see cref="MetadataServerHost"/>.
    /// </summary>
    /// <param name="config">The configuration parameters.</param>
    /// <param name="store">Optional existing store instance; if null, creates a default MetadataStore.</param>
    /// <param name="authorizer">Optional override for the default RBAC authorizer.</param>
    /// <param name="timeProvider">Optional time provider used for timestamps and heartbeat monitoring.</param>
    public MetadataServerHost(MetadataServerConfig config, IMetadataStore? store = null, IAuthorizer? authorizer = null, TimeProvider? timeProvider = null)
    {
        Config = config;
        TlsTransport.ValidateServerConfiguration(config.TlsCertificatePath, config.TlsCaCertificatePath, config.RequireTls);
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (store is not null)
        {
            Store = store;
            _ownsStore = false;
        }
        else
        {
            Directory.CreateDirectory(config.DataDir);
            var hasRaftPort = config.RaftPort > 0;
            var hasRaftPeers = config.RaftPeers is { Count: > 0 };
            if (hasRaftPort != hasRaftPeers)
            {
                throw new InvalidOperationException("Both RAFT_PORT (> 0) and RAFT_PEERS (non-empty) must be configured together to enable Raft mode.");
            }

            if (hasRaftPort && hasRaftPeers)
            {
                var raftOptions = BuildRaftOptions(config);
                _raftStateAdapter = new SqliteRaftStateAdapter(config.DatabasePath);
                Store = new RaftMetadataStore(raftOptions, _raftStateAdapter);
            }
            else
            {
                Store = new MetadataStore(config.OpLogPath, config.DatabasePath, config.SnapshotDir, config.SnapshotIntervalOps);
            }
            _ownsStore = true;
        }

        _authorizer = authorizer ?? new RbacAuthorizer(Store);
        var tokenSigner = new DataTokenSigner(Config.TokenKey, _timeProvider);
        _tokenVerifier = new DataTokenVerifier(Config.TokenKey, _timeProvider);
        Func<bool> isLeader = () => Store is not RaftMetadataStore raft || raft.IsLeader;
        _leaderElectionGracePeriod = Store is RaftMetadataStore ? DefaultLeaderElectionGracePeriod : TimeSpan.Zero;
        GarbageCollector = new ChunkGarbageCollector(
            isLeader: isLeader,
            isChunkLive: IsChunkLive,
            tlsCaCertificatePath: Config.TlsCaCertificatePath,
            tokenSigner: tokenSigner,
            isReplicaLive: IsReplicaLive);
        _namespaceHandler = new NamespaceHandler(Store, _authorizer, GarbageCollector);
        RepairManager = new RepairManager(
            Store,
            tokenSigner,
            isLeader,
            GetUnderReplicatedChunks,
            _timeProvider,
            Config.ReplicationFactor,
            Config.AllowSameHostReplicas,
            tlsCaCertificatePath: Config.TlsCaCertificatePath);
        _transferHandler = new TransferHandler(
            Store,
            tokenSigner,
            _authorizer,
            _timeProvider,
            keepVersions: Config.KeepVersions,
            garbageCollector: GarbageCollector,
            replicationFactor: Config.ReplicationFactor,
            allowSameHostReplicas: Config.AllowSameHostReplicas,
            onRepairNeeded: () => RepairManager.Signal(),
            getInFlightReservedBytesByServer: GetInFlightReservedBytesByServer);
        _sessions = new SessionService(Store, _timeProvider);
    }

    /// <summary>
    /// Starts the TCP listener on the configured port and begins accepting connections.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("MetadataServerHost is already running.");
        }

        RaftMetadataStore? raftStore = Store as RaftMetadataStore;
        if (raftStore is not null)
        {
            await raftStore.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await new BuiltInRoleSeeder(Store).SeedAsync(cancellationToken).ConfigureAwait(false);
            await _sessions.BootstrapAdminAsync(Config.AdminUser, Config.AdminPassword, cancellationToken)
                .ConfigureAwait(false);
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener = new TcpListener(IPAddress.Any, Config.ListenPort);
        _listener.Start();

        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        _heartbeatMonitorTask = Task.Run(() => HeartbeatMonitorLoopAsync(_cts.Token), CancellationToken.None);
        GarbageCollector.Start(_cts.Token);
        RepairManager.Start(_cts.Token);
        if (raftStore is not null)
        {
            _raftSeedTask = Task.Run(() => SeedRaftClusterWhenLeaderAsync(raftStore, _cts.Token), CancellationToken.None);
        }

    }

    /// <summary>
    /// Runs the server host until the cancellation token is cancelled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to signal shutdown.</param>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Awaits server shutdown.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_acceptLoopTask is null)
        {
            return;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _cts?.Token ?? CancellationToken.None);

            await Task.Delay(Timeout.Infinite, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }

        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the TCP listener and waits for active connections to drain.
    /// </summary>
    public async Task StopAsync()
    {
        if (_cts is not null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        _listener?.Stop();

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore accept loop shutdown errors
            }
        }

        if (_heartbeatMonitorTask is not null)
        {
            try
            {
                await _heartbeatMonitorTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore monitor loop shutdown errors
            }
        }

        await GarbageCollector.StopAsync().ConfigureAwait(false);
        await RepairManager.StopAsync().ConfigureAwait(false);

        if (_raftSeedTask is not null)
        {
            try
            {
                await _raftSeedTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore Raft seed task shutdown errors
            }
        }

        var activeTasks = _activeConnections.Keys.ToArray();
        if (activeTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(activeTasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore connection errors on shutdown
            }
        }

        _listener = null;
        _acceptLoopTask = null;
        _heartbeatMonitorTask = null;
        _raftSeedTask = null;

        if (_ownsStore && Store is RaftMetadataStore raftStore)
        {
            try
            {
                await raftStore.StopAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore Raft shutdown errors
            }
        }
    }

    /// <summary>
    /// Checks for and transitions any alive data servers that missed heartbeats for over 9 seconds to Dead.
    /// </summary>
    /// <returns>The number of data servers marked Dead.</returns>
    public int CheckDeadServers() => CheckDeadServersAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Checks for and transitions any alive data servers that missed heartbeats for over 9 seconds to Dead
    /// by submitting a deterministic <see cref="MarkDataServersDead"/> command through the metadata store.
    /// </summary>
    /// <returns>The number of data servers marked Dead.</returns>
    public async Task<int> CheckDeadServersAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (Store is RaftMetadataStore raft)
        {
            if (!raft.IsLeader)
            {
                _leaderSinceUtc = null;
                return 0;
            }

            _leaderSinceUtc ??= now;
            if (_leaderElectionGracePeriod > TimeSpan.Zero && now - _leaderSinceUtc.Value < _leaderElectionGracePeriod)
            {
                return 0;
            }
        }
        var cutoff = now - TimeSpan.FromSeconds(9);
        var servers = await Store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
        var deadIds = servers
            .Where(s => s.Status == DataServerStatus.Alive && s.LastHeartbeat < cutoff)
            .Select(s => s.NodeId)
            .ToList();
        if (deadIds.Count == 0)
        {
            return 0;
        }

        var res = await Store.SubmitAsync(
            new MarkDataServersDead(new ValueList<string>(deadIds), now),
            cancellationToken).ConfigureAwait(false);
        if (!res.Success)
        {
            return 0;
        }

        Log($"Marked {deadIds.Count} data server(s) as Dead (heartbeat timeout > 9s).");
        RepairManager.Signal();
        return deadIds.Count;
    }

    /// <summary>
    /// Expires in-flight uploads older than <see cref="MetadataServerConfig.UploadTimeoutMinutes"/>
    /// and queues their chunks for garbage collection.
    /// </summary>
    /// <returns>The number of expired uploads aborted.</returns>
    public async Task<int> CollectExpiredUploadsAsync(CancellationToken cancellationToken = default)
    {
        if (Config.UploadTimeoutMinutes <= 0)
        {
            return 0;
        }

        if (Store is RaftMetadataStore { IsLeader: false })
        {
            return 0;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = now - TimeSpan.FromMinutes(Config.UploadTimeoutMinutes);

        IReadOnlyList<UploadRecord> expired;
        if (Store is MetadataStore concreteStore)
        {
            expired = concreteStore.ListExpiredUploads(cutoff);
        }
        else if (_raftStateAdapter is not null && Store is RaftMetadataStore { IsLeader: true })
        {
            expired = _raftStateAdapter.ListExpiredUploads(cutoff);
        }
        else
        {
            return 0;
        }

        var aborted = 0;
        foreach (var upload in expired)
        {
            var res = await Store.SubmitAsync(new Dfs.Shared.Commands.AbortUpload(upload.UploadId, now), cancellationToken).ConfigureAwait(false);
            if (res.Success)
            {
                GarbageCollector.EnqueuePlannedChunks(upload.Chunks);
                aborted++;
            }
        }

        return aborted;
    }

    private async Task HeartbeatMonitorLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, cancellationToken).ConfigureAwait(false);
                await CheckDeadServersAsync(cancellationToken).ConfigureAwait(false);
                await CollectExpiredUploadsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Keep monitor loop alive
            }
        }
    }

    private bool IsChunkLive(string chunkId)
    {
        if (Store is MetadataStore concreteStore)
        {
            return concreteStore.IsChunkLive(chunkId);
        }
        if (_raftStateAdapter is not null)
        {
            return _raftStateAdapter.IsChunkLive(chunkId);
        }
        return false;
    }

    private bool IsReplicaLive(string serverAddress, string chunkId)
    {
        if (Store is MetadataStore concreteStore)
        {
            return concreteStore.IsReplicaLive(serverAddress, chunkId);
        }
        if (_raftStateAdapter is not null)
        {
            return _raftStateAdapter.IsReplicaLive(serverAddress, chunkId);
        }
        return false;
    }

    private IReadOnlyList<string> GetMissingChunkIdsForNode(string nodeId, IEnumerable<string> reportedChunkIds)
    {
        if (Store is MetadataStore concreteStore)
        {
            return concreteStore.GetMissingChunkIdsForNode(nodeId, reportedChunkIds);
        }
        if (_raftStateAdapter is not null)
        {
            return _raftStateAdapter.GetMissingChunkIdsForNode(nodeId, reportedChunkIds);
        }
        return Array.Empty<string>();
    }

    private IReadOnlyDictionary<string, long> GetInFlightReservedBytesByServer()
    {
        if (Store is MetadataStore concreteStore)
        {
            return concreteStore.GetInFlightReservedBytesByServer();
        }
        if (_raftStateAdapter is not null)
        {
            return _raftStateAdapter.GetInFlightReservedBytesByServer();
        }
        return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    }

    private IReadOnlyList<string> GetUnknownChunkIds(IEnumerable<string> chunkIds)
    {
        if (Store is MetadataStore concreteStore)
        {
            return concreteStore.GetUnknownChunkIds(chunkIds);
        }
        if (_raftStateAdapter is not null)
        {
            return _raftStateAdapter.GetUnknownChunkIds(chunkIds);
        }
        return Array.Empty<string>();
    }

    private IReadOnlyList<string> GetExcessReplicaChunkIds(string nodeId, IEnumerable<string> chunkIds)
    {
        if (Store is MetadataStore concreteStore)
            return concreteStore.GetExcessReplicaChunkIds(nodeId, chunkIds, Config.ReplicationFactor);
        return _raftStateAdapter?.GetExcessReplicaChunkIds(nodeId, chunkIds, Config.ReplicationFactor)
            ?? Array.Empty<string>();
    }

    private bool CanDeleteUnassignedReplica(string nodeId, string chunkId)
    {
        if (Store is MetadataStore concreteStore)
            return concreteStore.CanDeleteUnassignedReplica(nodeId, chunkId, Config.ReplicationFactor);
        return _raftStateAdapter?.CanDeleteUnassignedReplica(nodeId, chunkId, Config.ReplicationFactor) == true;
    }

    private IReadOnlyList<RepairCandidateChunk> GetUnderReplicatedChunks(int replicationFactor)
    {
        if (Store is MetadataStore concreteStore)
            return concreteStore.GetUnderReplicatedChunks(replicationFactor);
        if (_raftStateAdapter is not null && Store is RaftMetadataStore { IsLeader: true })
            return _raftStateAdapter.GetUnderReplicatedChunks(replicationFactor);
        return Array.Empty<RepairCandidateChunk>();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (!_connectionSlots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                client.NoDelay = true;
                var connectionTask = Task.Run(() => HandleConnectionAsync(client, cancellationToken), CancellationToken.None);

                _activeConnections.TryAdd(connectionTask, true);
                _ = connectionTask.ContinueWith(t => _activeConnections.TryRemove(t, out _), TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested) break;
            }
        }
    }

    private void Log(string message)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [Metadata:{Config.NodeId}] {message}");
        if (message.StartsWith("CONN ", StringComparison.Ordinal) ||
            message.StartsWith("REQ  Heartbeat", StringComparison.Ordinal) ||
            message.StartsWith("OK   Heartbeat", StringComparison.Ordinal) ||
            message.StartsWith("REQ  ClusterStatus", StringComparison.Ordinal))
            return;
        var isErr = message.StartsWith("ERR", StringComparison.Ordinal);
        if (isErr) NodeMetricsCollector.Shared.IncrementError();
        NodeMetricsCollector.Shared.RecordLog(isErr ? "ERR" : "INFO", message);
    }

    private void RecordHeartbeatSample(string key, DateTime nowUtc, double intervalSeconds, bool alive)
    {
        lock (_telemetryLock)
        {
            if (!_heartbeatHistory.TryGetValue(key, out var queue))
            {
                queue = new Queue<HeartbeatSample>(MaxHeartbeatHistoryPoints + 1);
                _heartbeatHistory[key] = queue;
            }
            if (queue.Count >= MaxHeartbeatHistoryPoints)
            {
                queue.Dequeue();
            }
            queue.Enqueue(new HeartbeatSample(nowUtc, Math.Round(Math.Max(0.1, intervalSeconds), 2), alive));
        }
    }

    private ValueList<HeartbeatSample>? GetHeartbeatHistorySnapshot(string key)
    {
        lock (_telemetryLock)
        {
            return _heartbeatHistory.TryGetValue(key, out var queue) && queue.Count > 0
                ? new ValueList<HeartbeatSample>(queue.ToList())
                : null;
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        using (client)
        try
        {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCts.CancelAfter(DefaultHandshakeTimeout);
        await using (var stream = await TlsTransport.OpenServerAsync(client.GetStream(),
            Config.TlsCertificatePath, Config.TlsCertificatePassword, handshakeCts.Token).ConfigureAwait(false))
        {
            try
            {
                Log($"CONN accepted from {remote}");
                var hello = await HandshakeHandler.ServerHandshakeAsync(
                    stream,
                    Config.NodeId,
                    NodeType.Metadata,
                    handshakeCts.Token).ConfigureAwait(false);

                if (hello is null)
                {
                    Log($"CONN closed before handshake from {remote}");
                    return;
                }

                Log($"HELLO ok from {remote} (nodeType={hello.NodeType}, proto=v{hello.ProtocolVersion})");

                // Keep reading and dispatching request frames until the client closes the connection or cancellation is triggered.
                while (!cancellationToken.IsCancellationRequested)
                {
                    RawFrame? frame;
                    try
                    {
                        frame = await FrameCodec.ReadRawFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                    }
                    catch (DfsException ex)
                    {
                        Log($"FRAME error from {remote}: {ex.Code} - {ex.Message}");
                        await WriteErrorAsync(stream, Guid.NewGuid().ToString("D"), ex.Code, ex.Message, ex.Details, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    if (frame is null)
                    {
                        break;
                    }

                    await DispatchFrameAsync(stream, frame, remote, hello.NodeType, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (DfsException)
            {
                // HandshakeHandler writes the ErrorResponse frame before throwing.
            }
            catch (OperationCanceledException)
            {
                // Server is shutting down
            }
            catch (IOException)
            {
                // Client dropped connection
            }
            catch (SocketException)
            {
                // Client dropped connection
            }
            finally
            {
                Log($"CONN closed {remote}");
            }
        }
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
        {
            // Reject connections that do not complete TLS or Hello handshake in time.
        }
        finally
        {
            _connectionSlots.Release();
        }
    }

    private async Task DispatchFrameAsync(Stream stream, RawFrame frame, string remote, NodeType peerNodeType, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var reqId = ExtractRequestId(frame.Payload);
        Log($"REQ  {frame.Type} reqId={reqId} from={remote} bytes={frame.Payload.Length}");
        try
        {
            switch (frame.Type)
            {
                case MessageType.Login:
                {
                    var request = FrameSerialization.DeserializeJson<Login>(frame.Payload);
                    LoginResponse response;
                    try
                    {
                        response = await _sessions.LoginAsync(request, cancellationToken).ConfigureAwait(false);
                    }
                    catch (DfsException ex) when (ex.Code is ErrorCode.Unauthorized or ErrorCode.Forbidden)
                    {
                        var attemptedUser = string.IsNullOrWhiteSpace(request.Username) ? "anonymous" : request.Username.Trim();
                        var existing = await Store.FindUserByNameAsync(attemptedUser, cancellationToken).ConfigureAwait(false);
                        var failDetails = JsonSerializer.Serialize(new
                        {
                            leaderNodeId = Config.NodeId,
                            username = attemptedUser,
                            errorCode = ex.Code.ToString(),
                            reason = ex.Message
                        });
                        await RecordAuditEntryAsync(existing?.Id ?? attemptedUser, nameof(MessageType.Login), "session", false, cancellationToken, failDetails).ConfigureAwait(false);
                        throw;
                    }
                    var loginDetails = JsonSerializer.Serialize(new
                    {
                        leaderNodeId = Config.NodeId,
                        username = response.User.Username
                    });
                    await RecordAuditEntryAsync(response.User.Id, nameof(MessageType.Login), "session", true, cancellationToken, loginDetails).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.LoginResponse, response, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.Logout:
                {
                    var request = FrameSerialization.DeserializeJson<Logout>(frame.Payload);
                    var sessionRecord = string.IsNullOrWhiteSpace(request.Session)
                        ? null
                        : await Store.FindSessionAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var response = await _sessions.LogoutAsync(request, cancellationToken).ConfigureAwait(false);
                    if (sessionRecord is not null)
                    {
                        var logoutDetails = JsonSerializer.Serialize(new { leaderNodeId = Config.NodeId });
                        await RecordAuditEntryAsync(sessionRecord.UserId, nameof(MessageType.Logout), "session", true, cancellationToken, logoutDetails).ConfigureAwait(false);
                    }
                    await FrameCodec.WriteMessageAsync(stream, MessageType.LogoutResponse, response, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.Register:
                {
                    var request = FrameSerialization.DeserializeJson<Register>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (string.IsNullOrWhiteSpace(request.NodeId))
                        throw new DfsException(ErrorCode.BadRequest, "NodeId must not be empty.");
                    if (string.IsNullOrWhiteSpace(request.Address))
                        throw new DfsException(ErrorCode.BadRequest, "Address must not be empty.");
                    RequireDataNodeAuth(peerNodeType, request.Token, request.NodeId);

                    var command = new RegisterDataServer(
                        request.NodeId,
                        request.Address,
                        request.CapacityBytes,
                        request.FreeBytes,
                        _timeProvider.GetUtcNow().UtcDateTime);

                    var result = await Store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
                    if (!result.Success)
                        throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Failed to register data server.", result.Details);

                    var response = new RegisterResponse(request.RequestId, HeartbeatIntervalSeconds: 3);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.RegisterResponse, response, cancellationToken).ConfigureAwait(false);
                    Log($"OK   Register node={request.NodeId} addr={request.Address} free={request.FreeBytes}/{request.CapacityBytes} ({sw.ElapsedMilliseconds}ms)");
                    return;
                }
                case MessageType.Heartbeat:
                {
                    var request = FrameSerialization.DeserializeJson<Heartbeat>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (string.IsNullOrWhiteSpace(request.NodeId))
                        throw new DfsException(ErrorCode.BadRequest, "NodeId must not be empty.");
                    RequireDataNodeAuth(peerNodeType, request.Token, request.NodeId);

                    var command = new UpdateHeartbeat(
                        request.NodeId,
                        request.FreeBytes,
                        request.ChunkCount,
                        _timeProvider.GetUtcNow().UtcDateTime);

                    var result = await Store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
                    if (!result.Success)
                        throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Heartbeat rejected.", result.Details);

                    var hbNow = _timeProvider.GetUtcNow().UtcDateTime;
                    if (request.Telemetry is not null)
                    {
                        _dataNodeTelemetry[request.NodeId] = request.Telemetry;
                    }
                    var intervalSec = _lastDataNodeHeartbeatUtc.TryGetValue(request.NodeId, out var prevHb)
                        ? Math.Clamp((hbNow - prevHb).TotalSeconds, 0.2, 60.0)
                        : 3.0;
                    _lastDataNodeHeartbeatUtc[request.NodeId] = hbNow;
                    RecordHeartbeatSample($"ds:{request.NodeId}", hbNow, intervalSec, alive: true);

                    var response = new HeartbeatResponse(request.RequestId);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.HeartbeatResponse, response, cancellationToken).ConfigureAwait(false);
                    Log($"OK   Heartbeat node={request.NodeId} chunks={request.ChunkCount} free={request.FreeBytes} ({sw.ElapsedMilliseconds}ms)");
                    return;
                }
                case MessageType.ChunkReport:
                {
                    var request = FrameSerialization.DeserializeJson<ChunkReport>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (string.IsNullOrWhiteSpace(request.NodeId))
                        throw new DfsException(ErrorCode.BadRequest, "NodeId must not be empty.");
                    if (request.Chunks is null)
                        throw new DfsException(ErrorCode.BadRequest, "Chunks must not be null.");
                    RequireDataNodeAuth(peerNodeType, request.Token, request.NodeId);

                    foreach (var reported in request.Chunks)
                    {
                        if (reported is null || string.IsNullOrWhiteSpace(reported.ChunkId))
                            throw new DfsException(ErrorCode.BadRequest, "Reported chunk entries must have a non-empty ChunkId.");
                    }

                    var servers = await Store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
                    var reportingServer = servers.FirstOrDefault(s => string.Equals(s.NodeId, request.NodeId, StringComparison.Ordinal));
                    if (reportingServer is null)
                        throw new DfsException(ErrorCode.NotFound, $"Data server '{request.NodeId}' is not registered.");

                    var reportedIds = request.Chunks.Select(c => c.ChunkId).ToList();
                    var missingChunkIds = GetMissingChunkIdsForNode(request.NodeId, reportedIds);
                    var removedAnyMissing = false;
                    foreach (var missingChunkId in missingChunkIds)
                    {
                        var removeResult = await Store.SubmitAsync(
                            new RemoveChunkLocation(request.NodeId, missingChunkId, _timeProvider.GetUtcNow().UtcDateTime),
                            cancellationToken).ConfigureAwait(false);
                        if (removeResult.Success)
                        {
                            removedAnyMissing = true;
                        }
                    }
                    if (removedAnyMissing)
                    {
                        RepairManager.Signal();
                    }

                    var unknownChunkIds = GetUnknownChunkIds(reportedIds);
                    var excessChunkIds = GetExcessReplicaChunkIds(request.NodeId, reportedIds);
                    var removableChunkIds = new List<string>();
                    foreach (var chunkId in excessChunkIds)
                    {
                        var result = await Store.SubmitAsync(
                            new RemoveExcessReplica(request.NodeId, chunkId, Config.ReplicationFactor,
                                _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                        if (result.Success) removableChunkIds.Add(chunkId);
                    }
                    if (removableChunkIds.Count > 0)
                    {
                        try
                        {
                            await GarbageCollector.DeleteExcessReplicasAsync(reportingServer.Address, removableChunkIds,
                                chunkId => CanDeleteUnassignedReplica(request.NodeId, chunkId), cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception) when (!cancellationToken.IsCancellationRequested)
                        {
                            // A later ChunkReport retries deletion of an unassigned replica.
                        }
                    }
                    var response = new ChunkReportResponse(request.RequestId, new ValueList<string>(unknownChunkIds));
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ChunkReportResponse, response, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ClusterStatus:
                {
                    var request = FrameSerialization.DeserializeJson<ClusterStatus>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");

                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var auth = await _authorizer.AuthorizeAsync(user.Id, Permission.ClusterView, null, cancellationToken).ConfigureAwait(false);
                    if (!auth.Allowed)
                        throw new DfsException(ErrorCode.Forbidden, "Forbidden: requires cluster.view permission.");

                    var statusNow = _timeProvider.GetUtcNow().UtcDateTime;
                    var rawServers = await Store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
                    var enrichedServers = new List<DataServerInfo>(rawServers.Count);
                    foreach (var ds in rawServers)
                    {
                        var dsKey = $"ds:{ds.NodeId}";
                        if (ds.Status == DataServerStatus.Dead)
                        {
                            RecordHeartbeatSample(dsKey, statusNow, Math.Max(1.0, (statusNow - ds.LastHeartbeat).TotalSeconds), alive: false);
                        }
                        _dataNodeTelemetry.TryGetValue(ds.NodeId, out var dsTel);
                        enrichedServers.Add(ds with
                        {
                            Telemetry = dsTel,
                            HeartbeatHistory = GetHeartbeatHistorySnapshot(dsKey)
                        });
                    }

                    var localMetaTelemetry = NodeMetricsCollector.Shared.Capture();
                    var rawMetaNodes = Store is RaftMetadataStore raftStore
                        ? raftStore.GetMetadataNodes()
                        : new[]
                        {
                            new MetadataNodeInfo(
                                Config.NodeId,
                                $"{Config.AdvertiseHost}:{BoundPort}",
                                MetadataNodeRole.Leader,
                                IsLeader: true,
                                Term: 1,
                                Health: MetadataNodeHealth.Alive)
                        };
                    var enrichedMetaNodes = new List<MetadataNodeInfo>(rawMetaNodes.Count);
                    foreach (var mn in rawMetaNodes)
                    {
                        var metaKey = $"meta:{mn.NodeId}";
                        var isAlive = mn.Health == MetadataNodeHealth.Alive;
                        RecordHeartbeatSample(metaKey, statusNow, 3.0, alive: isAlive);
                        var isSelf = string.Equals(mn.NodeId, Config.NodeId, StringComparison.Ordinal);
                        enrichedMetaNodes.Add(mn with
                        {
                            Telemetry = isSelf ? localMetaTelemetry : null,
                            HeartbeatHistory = GetHeartbeatHistorySnapshot(metaKey)
                        });
                    }

                    var response = new ClusterStatusResponse(
                        request.RequestId,
                        new ValueList<DataServerInfo>(enrichedServers),
                        new ValueList<MetadataNodeInfo>(enrichedMetaNodes));
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ClusterStatusResponse, response, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListAudit:
                {
                    var request = FrameSerialization.DeserializeJson<ListAudit>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId) || request.Limit < 1 || request.Limit > 1000 ||
                        (request.From is not null && request.To is not null && request.From > request.To))
                        throw new DfsException(ErrorCode.BadRequest, "Invalid audit query.");
                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var decision = await _authorizer.AuthorizeAsync(user.Id, Permission.AuditView, null, cancellationToken).ConfigureAwait(false);
                    if (!decision.Allowed)
                        throw new DfsException(ErrorCode.Forbidden, decision.Reason);
                    var entries = await Store.ListAuditAsync(request.From, request.To, request.UserId, request.Limit, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListAuditResponse,
                        new ListAuditResponse(request.RequestId, new ValueList<AuditEntry>(entries)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.CreateUser:
                {
                    var request = FrameSerialization.DeserializeJson<CreateUserRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    await RequireAdminPermissionAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
                        throw new DfsException(ErrorCode.BadRequest, "Username and password are required.");
                    var userId = "u-" + Guid.NewGuid().ToString("N");
                    var (hash, salt) = PasswordHasher.HashPassword(request.Password);
                    await SubmitAdminCommandAsync(new CreateUserCommand(userId, request.Username, hash, salt,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, userId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUserResponse,
                        new CreateUserResponse(request.RequestId, new UserInfo(userId, request.Username, false, [])), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListUsers:
                {
                    var request = FrameSerialization.DeserializeJson<ListUsers>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var canManageUsers = (await _authorizer.AuthorizeAsync(actor.Id, Permission.UserManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
                    var users = await Store.ListUsersAsync(cancellationToken).ConfigureAwait(false);
                    List<UserInfo> visibleUsers;
                    if (canManageUsers)
                    {
                        visibleUsers = users.ToList();
                    }
                    else
                    {
                        visibleUsers = [];
                        foreach (var u in users)
                        {
                            if (u.Disabled) continue;
                            if (await AuthorizationPathResolver.IsSystemAdminAsync(Store, u.Id, cancellationToken).ConfigureAwait(false))
                                continue;
                            visibleUsers.Add(new UserInfo(u.Id, u.Username, false, []));
                        }
                    }
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListUsersResponse,
                        new ListUsersResponse(request.RequestId, new ValueList<UserInfo>(visibleUsers)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.SetUserDisabled:
                {
                    var request = FrameSerialization.DeserializeJson<SetUserDisabledRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    await RequireAdminPermissionAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
                    await RequireAdminForPrivilegedUserAsync(request.Session, request.UserId, cancellationToken).ConfigureAwait(false);
                    await SubmitAdminCommandAsync(new SetUserDisabledCommand(request.UserId, request.Disabled,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.SetUserDisabledResponse,
                        new SetUserDisabledResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ResetPassword:
                {
                    var request = FrameSerialization.DeserializeJson<ResetPasswordRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    await RequireAdminPermissionAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
                    await RequireAdminForPrivilegedUserAsync(request.Session, request.UserId, cancellationToken).ConfigureAwait(false);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(request.NewPassword))
                        throw new DfsException(ErrorCode.BadRequest, "NewPassword is required.");
                    var (hash, salt) = PasswordHasher.HashPassword(request.NewPassword);
                    await SubmitAdminCommandAsync(new ResetPasswordCommand(request.UserId, hash, salt,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, actorIdOverride: actor.Id).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ResetPasswordResponse,
                        new ResetPasswordResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.RegisterUser:
                {
                    var request = FrameSerialization.DeserializeJson<RegisterUser>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var username = (request.Username ?? "").Trim();
                    if (username.Length < 3 || username.Length > 32 || !username.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.'))
                        throw new DfsException(ErrorCode.BadRequest, "Tên đăng nhập phải dài 3-32 ký tự (chữ, số, _, -, .).");
                    if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 6)
                        throw new DfsException(ErrorCode.BadRequest, "Mật khẩu phải có ít nhất 6 ký tự.");
                    var userId = "u-" + Guid.NewGuid().ToString("N");
                    var (hash, salt) = PasswordHasher.HashPassword(request.Password);
                    await SubmitAdminCommandAsync(new CreateUserCommand(userId, username, hash, salt,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, userId, actorIdOverride: userId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.RegisterUserResponse,
                        new RegisterUserResponse(request.RequestId, new UserRef(userId, username)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.UpdateWorkspaceQuota:
                {
                    var request = FrameSerialization.DeserializeJson<UpdateWorkspaceQuota>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    await RequireAdminPermissionAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
                    if (request.QuotaLimitBytes < 0)
                        throw new DfsException(ErrorCode.BadRequest, "Hạn mức dung lượng không được âm.");
                    await SubmitAdminCommandAsync(new Dfs.Shared.Commands.SetWorkspaceQuota(
                        request.UserId, request.QuotaLimitBytes, _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, request.UserId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.UpdateWorkspaceQuotaResponse,
                        new UpdateWorkspaceQuotaResponse(request.RequestId, request.UserId, request.QuotaLimitBytes), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.CreateOrganization:
                {
                    var request = FrameSerialization.DeserializeJson<CreateOrganizationRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var slug = request.Slug.Trim().ToLowerInvariant();
                    var orgId = "org-" + Guid.NewGuid().ToString("N");
                    var rootItemId = "org-root-" + Guid.NewGuid().ToString("N");
                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    await SubmitAdminCommandAsync(new CreateOrganizationCommand(orgId, request.Name.Trim(), slug, rootItemId, actor.Id, now), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, $"/orgs/{slug}").ConfigureAwait(false);
                    var created = new OrganizationInfo(orgId, request.Name.Trim(), slug, $"/orgs/{slug}", new ValueList<string>([actor.Id]), now);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CreateOrganizationResponse,
                        new CreateOrganizationResponse(request.RequestId, created), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListOrganizations:
                {
                    var request = FrameSerialization.DeserializeJson<ListOrganizationsRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var allOrgs = await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false);
                    var visible = allOrgs.Where(o => o.MemberIds.Contains(actor.Id, StringComparer.Ordinal)).ToList();
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListOrganizationsResponse,
                        new ListOrganizationsResponse(request.RequestId, new ValueList<OrganizationInfo>(visible)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.DeleteOrganization:
                {
                    var request = FrameSerialization.DeserializeJson<DeleteOrganizationRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var org = await Store.FindOrganizationByIdAsync(request.OrganizationId, cancellationToken).ConfigureAwait(false)
                        ?? throw new DfsException(ErrorCode.NotFound, $"Organization '{request.OrganizationId}' not found.");
                    if (!NamespacePath.TryParseAbsolute(org.RootPath, out var orgSegs))
                        throw new DfsException(ErrorCode.BadRequest, "Invalid organization root path.");
                    var orgRoot = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
                        Store, _authorizer, actor.Id, orgSegs, Permission.OrgMemberManage, Permission.OrgMemberManage, cancellationToken).ConfigureAwait(false);
                    var orgChunksToCollect = await CollectSubtreeChunksAsync(orgRoot, cancellationToken).ConfigureAwait(false);
                    await SubmitAdminCommandAsync(new DeleteOrganizationCommand(request.OrganizationId, _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    if (orgChunksToCollect.Count > 0)
                    {
                        GarbageCollector.EnqueueChunks(orgChunksToCollect);
                    }
                    await RecordRequestAuditAsync(frame, true, cancellationToken, request.OrganizationId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteOrganizationResponse,
                        new DeleteOrganizationResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.SetOrganizationMember:
                {
                    var request = FrameSerialization.DeserializeJson<SetOrganizationMemberRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var org = await Store.FindOrganizationByIdAsync(request.OrganizationId, cancellationToken).ConfigureAwait(false)
                        ?? throw new DfsException(ErrorCode.NotFound, $"Organization '{request.OrganizationId}' not found.");
                    if (!NamespacePath.TryParseAbsolute(org.RootPath, out var orgSegs))
                        throw new DfsException(ErrorCode.BadRequest, "Invalid organization root path.");
                    await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
                        Store, _authorizer, actor.Id, orgSegs, Permission.OrgMemberManage, Permission.OrgMemberManage, cancellationToken).ConfigureAwait(false);
                    var orgRoot = await Store.FindItemByPathAsync(org.RootPath, cancellationToken).ConfigureAwait(false);
                    if (!request.Member && orgRoot?.OwnerId == request.UserId)
                        throw new DfsException(ErrorCode.Forbidden, "Không thể gỡ người tạo khỏi tổ chức.");
                    if (request.Member && await AuthorizationPathResolver.IsSystemAdminAsync(Store, request.UserId, cancellationToken).ConfigureAwait(false))
                        throw new DfsException(ErrorCode.Forbidden, "Tài khoản quản trị hệ thống không tham gia tổ chức của người dùng.");
                    await SubmitAdminCommandAsync(new SetOrganizationMemberCommand(request.OrganizationId, request.UserId, request.Member, _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, request.OrganizationId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.SetOrganizationMemberResponse,
                        new SetOrganizationMemberResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.CreateGroup:
                {
                    var request = FrameSerialization.DeserializeJson<CreateGroupRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    if (request.OrganizationId is not null)
                        await RequireOrganizationGroupManagerAsync(actor.Id, request.OrganizationId, cancellationToken).ConfigureAwait(false);
                    var groupId = "g-" + Guid.NewGuid().ToString("N");
                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    await SubmitAdminCommandAsync(new CreateGroupCommand(groupId, request.Name, now, request.OrganizationId), cancellationToken).ConfigureAwait(false);
                    await SubmitAdminCommandAsync(new SetGroupMemberCommand(groupId, actor.Id, true, now), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, groupId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CreateGroupResponse,
                        new CreateGroupResponse(request.RequestId, new GroupInfo(groupId, request.Name, new ValueList<string>([actor.Id]), request.OrganizationId)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.DeleteGroup:
                {
                    var request = FrameSerialization.DeserializeJson<DeleteGroupRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var scopedGroup = (await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(g => g.Id == request.GroupId);
                    if (scopedGroup?.OrganizationId is string deleteOrgId)
                        await RequireOrganizationGroupManagerAsync(actor.Id, deleteOrgId, cancellationToken).ConfigureAwait(false);
                    var canManageAll = (await _authorizer.AuthorizeAsync(actor.Id, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
                    if (!canManageAll && scopedGroup?.OrganizationId is null)
                    {
                        var allGroups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                        var targetGroup = allGroups.FirstOrDefault(g => string.Equals(g.Id, request.GroupId, StringComparison.Ordinal))
                            ?? throw new DfsException(ErrorCode.NotFound, $"Group '{request.GroupId}' not found.");
                        if (!targetGroup.MemberIds.Contains(actor.Id, StringComparer.Ordinal))
                            throw new DfsException(ErrorCode.Forbidden, "You can only delete groups you belong to.");
                    }
                    await RequireAdminForPrivilegedGroupAsync(request.Session, request.GroupId, cancellationToken).ConfigureAwait(false);
                    await SubmitAdminCommandAsync(new DeleteGroupCommand(request.GroupId,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteGroupResponse,
                        new DeleteGroupResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListGroups:
                {
                    var request = FrameSerialization.DeserializeJson<ListGroups>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var groups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                    var canManageAll = (await _authorizer.AuthorizeAsync(actor.Id, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
                    var visibleOrgIds = (await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false))
                        .Where(o => o.MemberIds.Contains(actor.Id, StringComparer.Ordinal)).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
                    var visible = canManageAll
                        ? groups
                        : groups.Where(g => g.OrganizationId is string orgId ? visibleOrgIds.Contains(orgId)
                            : g.MemberIds.Contains(actor.Id, StringComparer.Ordinal)).ToList();
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListGroupsResponse,
                        new ListGroupsResponse(request.RequestId, new ValueList<GroupInfo>(visible)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.SetGroupMember:
                {
                    var request = FrameSerialization.DeserializeJson<SetGroupMemberRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var scopedGroup = (await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(g => g.Id == request.GroupId);
                    if (scopedGroup?.OrganizationId is string memberOrgId)
                    {
                        await RequireOrganizationGroupManagerAsync(actor.Id, memberOrgId, cancellationToken).ConfigureAwait(false);
                        var org = await Store.FindOrganizationByIdAsync(memberOrgId, cancellationToken).ConfigureAwait(false);
                        if (request.Member && (org is null || !org.MemberIds.Contains(request.UserId)))
                            throw new DfsException(ErrorCode.Forbidden, "Người dùng phải thuộc tổ chức của nhóm.");
                    }
                    var canManageAll = (await _authorizer.AuthorizeAsync(actor.Id, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
                    if (!canManageAll && scopedGroup?.OrganizationId is null)
                    {
                        var allGroups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                        var targetGroup = allGroups.FirstOrDefault(g => string.Equals(g.Id, request.GroupId, StringComparison.Ordinal))
                            ?? throw new DfsException(ErrorCode.NotFound, $"Group '{request.GroupId}' not found.");
                        if (!targetGroup.MemberIds.Contains(actor.Id, StringComparer.Ordinal))
                            throw new DfsException(ErrorCode.Forbidden, "You can only manage members of groups you belong to.");
                    }
                    await RequireAdminForPrivilegedGroupAsync(request.Session, request.GroupId, cancellationToken).ConfigureAwait(false);
                    if (request.Member)
                    {
                        if (await AuthorizationPathResolver.IsSystemAdminAsync(Store, request.UserId, cancellationToken).ConfigureAwait(false))
                            throw new DfsException(ErrorCode.Forbidden, "Tài khoản quản trị hệ thống không tham gia nhóm của người dùng.");

                        var groupGrants = await Store.ListGrantsAsync(null, request.GroupId, false, cancellationToken).ConfigureAwait(false);
                        var orgGrants = groupGrants
                            .Where(g => g.SubjectType == SubjectType.Group
                                && string.Equals(g.SubjectId, request.GroupId, StringComparison.Ordinal)
                                && g.Path is not null
                                && g.Path.StartsWith("/orgs/", StringComparison.Ordinal))
                            .ToList();
                        if (orgGrants.Count > 0)
                        {
                            var orgs = await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false);
                            foreach (var orgGrant in orgGrants)
                            {
                                var parentOrg = orgs.FirstOrDefault(o =>
                                    string.Equals(orgGrant.Path, o.RootPath, StringComparison.Ordinal)
                                    || orgGrant.Path!.StartsWith(o.RootPath + "/", StringComparison.Ordinal));
                                if (parentOrg is not null && !parentOrg.MemberIds.Contains(request.UserId, StringComparer.Ordinal))
                                    throw new DfsException(ErrorCode.Forbidden, "Không thể thêm người dùng ngoài tổ chức vào nhóm đang có quyền trên tài nguyên của tổ chức.");
                            }
                        }
                    }
                    await SubmitAdminCommandAsync(new SetGroupMemberCommand(request.GroupId, request.UserId, request.Member,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.SetGroupMemberResponse,
                        new SetGroupMemberResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.CreateRole:
                {
                    var request = FrameSerialization.DeserializeJson<CreateRoleRequest>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (request.Scope == RoleScope.System)
                    {
                        await RequireRoleManagerAsync(request.Session, cancellationToken).ConfigureAwait(false);
                        await RequireSystemAdminAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await RequireItemRoleManagerAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    }
                    var roleId = "r-" + Guid.NewGuid().ToString("N");
                    await SubmitRoleCommandAsync(new CreateRoleCommand(roleId, request.Name, request.Scope,
                        request.Permissions, _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    var role = new RoleInfo(roleId, request.Name, request.Scope, false,
                        new ValueList<string>(request.Permissions));
                    await RecordRequestAuditAsync(frame, true, cancellationToken, roleId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CreateRoleResponse,
                        new CreateRoleResponse(request.RequestId, role), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.CreateGrant:
                {
                    var request = FrameSerialization.DeserializeJson<CreateGrantRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var item = await RequireGrantScopeAsync(request.Session, request.Path, cancellationToken).ConfigureAwait(false);
                    if (request.SubjectType == SubjectType.Group)
                    {
                        var group = (await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(g => g.Id == request.SubjectId);
                        if (group?.OrganizationId is string groupOrgId)
                        {
                            var org = await Store.FindOrganizationByIdAsync(groupOrgId, cancellationToken).ConfigureAwait(false);
                            if (org is null || item is null || !(item.Path == org.RootPath || item.Path.StartsWith(org.RootPath + "/", StringComparison.Ordinal)))
                                throw new DfsException(ErrorCode.Forbidden, "Nhóm chỉ được cấp quyền trong tổ chức của nhóm.");
                        }
                    }
                    if (item is null)
                        await RequireSystemAdminAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    else if (request.SubjectType == SubjectType.User
                        && await AuthorizationPathResolver.IsSystemAdminAsync(Store, request.SubjectId, cancellationToken).ConfigureAwait(false))
                        throw new DfsException(ErrorCode.Forbidden, "Tài khoản quản trị hệ thống không tham gia phân quyền tài nguyên cá nhân hoặc tổ chức.");
                    else if (item.Path.StartsWith("/orgs/", StringComparison.Ordinal))
                    {
                        var orgs = await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false);
                        var parentOrg = orgs.FirstOrDefault(o =>
                            string.Equals(item.Path, o.RootPath, StringComparison.Ordinal)
                            || item.Path.StartsWith(o.RootPath + "/", StringComparison.Ordinal));
                        if (parentOrg is not null)
                        {
                            if (request.SubjectType == SubjectType.User)
                            {
                                if (!parentOrg.MemberIds.Contains(request.SubjectId, StringComparer.Ordinal))
                                    throw new DfsException(ErrorCode.Forbidden, "Chỉ có thể cấp quyền tài nguyên tổ chức cho thành viên thuộc tổ chức này.");
                            }
                            else if (request.SubjectType == SubjectType.Group)
                            {
                                var groups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                                var targetGroup = groups.FirstOrDefault(g => string.Equals(g.Id, request.SubjectId, StringComparison.Ordinal))
                                    ?? throw new DfsException(ErrorCode.NotFound, $"Group '{request.SubjectId}' not found.");
                                foreach (var memberId in targetGroup.MemberIds)
                                {
                                    if (!parentOrg.MemberIds.Contains(memberId, StringComparer.Ordinal))
                                        throw new DfsException(ErrorCode.Forbidden, "Chỉ có thể cấp quyền tài nguyên tổ chức cho nhóm mà mọi thành viên đều thuộc tổ chức này.");
                                    if (await AuthorizationPathResolver.IsSystemAdminAsync(Store, memberId, cancellationToken).ConfigureAwait(false))
                                        throw new DfsException(ErrorCode.Forbidden, "Tài khoản quản trị hệ thống không tham gia phân quyền tài nguyên cá nhân hoặc tổ chức.");
                                }
                            }
                        }
                    }
                    var grantId = "gr-" + Guid.NewGuid().ToString("N");
                    await SubmitAdminCommandAsync(new SetGrant(grantId, request.RoleId, request.SubjectType,
                        request.SubjectId, item?.Id, _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    var grant = new GrantInfo(grantId, request.RoleId, request.SubjectType, request.SubjectId, item?.Path, item?.Id);
                    await RecordRequestAuditAsync(frame, true, cancellationToken, item?.Path ?? grantId).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CreateGrantResponse,
                        new CreateGrantResponse(request.RequestId, grant), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListGrants:
                {
                    var request = FrameSerialization.DeserializeJson<ListGrants>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var item = await RequireGrantScopeAsync(request.Session, request.Path, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<GrantInfo> grants;
                    if (item is not null && item.Path.StartsWith("/orgs/", StringComparison.Ordinal)
                        && item.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2)
                    {
                        var allGrants = await Store.ListGrantsAsync(null, request.SubjectId, false, cancellationToken).ConfigureAwait(false);
                        var prefix = item.Path + "/";
                        grants = allGrants
                            .Where(g => g.Path is not null && (string.Equals(g.Path, item.Path, StringComparison.Ordinal) || g.Path.StartsWith(prefix, StringComparison.Ordinal)))
                            .ToList();
                    }
                    else
                    {
                        grants = await Store.ListGrantsAsync(item?.Id, request.SubjectId, item is null, cancellationToken).ConfigureAwait(false);
                    }
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListGrantsResponse,
                        new ListGrantsResponse(request.RequestId, new ValueList<GrantInfo>(grants)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.RevokeGrant:
                {
                    var request = FrameSerialization.DeserializeJson<RevokeGrantRequest>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(request.GrantId))
                        throw new DfsException(ErrorCode.BadRequest, "GrantId is required.");
                    var grant = (await Store.ListGrantsAsync(null, null, false, cancellationToken).ConfigureAwait(false))
                        .FirstOrDefault(g => g.Id == request.GrantId);
                    var isAdmin = await AuthorizationPathResolver.IsSystemAdminAsync(Store, user.Id, cancellationToken).ConfigureAwait(false);
                    if (grant is null)
                    {
                        if (!isAdmin)
                            throw new DfsException(ErrorCode.Forbidden, "Access denied.");
                        throw new DfsException(ErrorCode.NotFound, "Grant not found.");
                    }
                    if (grant.SubjectType == SubjectType.User && grant.Id.StartsWith("g-org-admin-", StringComparison.Ordinal))
                    {
                        var org = (await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false))
                            .FirstOrDefault(o => o.RootPath == grant.Path);
                        var root = org is null ? null : await Store.FindItemByPathAsync(org.RootPath, cancellationToken).ConfigureAwait(false);
                        if (org is not null && root?.OwnerId == grant.SubjectId && grant.Id == "g-org-admin-" + org.Id + "-" + grant.SubjectId)
                            throw new DfsException(ErrorCode.Forbidden, "Không thể thu hồi quyền của người tạo tổ chức.");
                    }
                    await RequirePermissionForUserAsync(user.Id, grant.ItemId is null ? Permission.RoleManage : Permission.ItemShare,
                        grant.ItemId, cancellationToken).ConfigureAwait(false);
                    if (grant.ItemId is null)
                        await RequireSystemAdminAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    if (!isAdmin)
                    {
                        if (grant.Id.StartsWith("g-owner-ws-", StringComparison.Ordinal) ||
                            grant.ItemId == SqliteMetadataState.HomeRootId)
                            throw new DfsException(ErrorCode.Forbidden, "Cannot revoke workspace root owner grant.");
                        if (grant.ItemId is not null)
                        {
                            var ws = await Store.FindWorkspaceByItemIdAsync(grant.ItemId, cancellationToken).ConfigureAwait(false);
                            if (ws is not null &&
                                grant.SubjectType == SubjectType.User &&
                                string.Equals(grant.SubjectId, ws.UserId, StringComparison.Ordinal))
                                throw new DfsException(ErrorCode.Forbidden, "Cannot revoke workspace owner permissions.");
                        }
                    }
                    await SubmitAdminCommandAsync(new RevokeGrantCommand(request.GrantId,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.RevokeGrantResponse,
                        new RevokeGrantResponse(request.RequestId), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.GetWorkspaceInfo:
                {
                    var request = FrameSerialization.DeserializeJson<GetWorkspaceInfo>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var isAdmin = await AuthorizationPathResolver.IsSystemAdminAsync(Store, user.Id, cancellationToken).ConfigureAwait(false);
                    var ws = await Store.FindWorkspaceByUserIdAsync(user.Id, cancellationToken).ConfigureAwait(false);
                    WorkspaceInfo info;
                    if (ws is not null)
                    {
                        var pending = await Store.GetWorkspacePendingBytesAsync(user.Id, cancellationToken).ConfigureAwait(false);
                        info = new WorkspaceInfo(user.Id, ws.HomePath, ws.RootItemId, ws.QuotaLimitBytes, ws.UsedBytes, pending, isAdmin);
                    }
                    else
                    {
                        info = new WorkspaceInfo(user.Id, "/", SqliteMetadataState.RootId, 0, 0, 0, isAdmin);
                    }
                    await FrameCodec.WriteMessageAsync(stream, MessageType.GetWorkspaceInfoResponse,
                        new GetWorkspaceInfoResponse(request.RequestId, info), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListSharedWithMe:
                {
                    var request = FrameSerialization.DeserializeJson<ListSharedWithMe>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var groups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                    var groupIds = groups.Where(g => g.MemberIds.Contains(user.Id)).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
                    var roles = (await Store.ListRolesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.Id, StringComparer.Ordinal);
                    var users = (await Store.ListUsersAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(u => u.Id, u => u.Username, StringComparer.Ordinal);
                    var grants = await Store.ListGrantsAsync(null, null, false, cancellationToken).ConfigureAwait(false);
                    var ownWs = await Store.FindWorkspaceByUserIdAsync(user.Id, cancellationToken).ConfigureAwait(false);

                    var sharedByItemId = new Dictionary<string, SharedFolderInfo>(StringComparer.Ordinal);
                    foreach (var g in grants)
                    {
                        if (g.ItemId is null) continue;
                        var matchesUser = g.SubjectType == SubjectType.User && g.SubjectId == user.Id;
                        var matchesGroup = g.SubjectType == SubjectType.Group && groupIds.Contains(g.SubjectId);
                        if (!matchesUser && !matchesGroup) continue;

                        if (!roles.TryGetValue(g.RoleId, out var role) || role.Scope != RoleScope.Item) continue;
                        if (!role.Permissions.Contains(Permission.ItemList) && !role.Permissions.Contains(Permission.FileRead)) continue;

                        var item = await Store.FindItemByIdAsync(g.ItemId, cancellationToken).ConfigureAwait(false);
                        if (item is null || item.Id == SqliteMetadataState.HomeRootId || item.Id == SqliteMetadataState.OrgsRootId) continue;
                        if (string.Equals(item.Path, "/orgs", StringComparison.Ordinal) || item.Path.StartsWith("/orgs/", StringComparison.Ordinal)) continue;

                        if (ownWs is not null && (item.Id == ownWs.RootItemId ||
                            string.Equals(item.Path, ownWs.HomePath, StringComparison.Ordinal) ||
                            item.Path.StartsWith(ownWs.HomePath + "/", StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        var auth = await _authorizer.AuthorizeAsync(user.Id, Permission.ItemList, item.Id, cancellationToken).ConfigureAwait(false);
                        if (!auth.Allowed)
                        {
                            var readAuth = await _authorizer.AuthorizeAsync(user.Id, Permission.FileRead, item.Id, cancellationToken).ConfigureAwait(false);
                            if (!readAuth.Allowed) continue;
                        }

                        var ownerWs = await Store.FindWorkspaceByItemIdAsync(item.Id, cancellationToken).ConfigureAwait(false);
                        var ownerId = ownerWs?.UserId ?? item.OwnerId;
                        var ownerName = users.GetValueOrDefault(ownerId) ?? ownerId;
                        var candidate = new SharedFolderInfo(item, role.Id, role.Name, ownerName);
                        if (!sharedByItemId.TryGetValue(item.Id, out var existing) ||
                            roles.TryGetValue(existing.RoleId, out var existingRole) && role.Permissions.Count > existingRole.Permissions.Count)
                        {
                            sharedByItemId[item.Id] = candidate;
                        }
                    }

                    var ordered = sharedByItemId.Values.OrderBy(s => s.Item.Path, StringComparer.Ordinal).ToList();
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListSharedWithMeResponse,
                        new ListSharedWithMeResponse(request.RequestId, new ValueList<SharedFolderInfo>(ordered)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListShareTargets:
                {
                    var request = FrameSerialization.DeserializeJson<ListShareTargets>(frame.Payload);
                    RequireRequestId(request.RequestId);
                    var user = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var allUsers = await Store.ListUsersAsync(cancellationToken).ConfigureAwait(false);
                    var allGroups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
                    var userRefs = allUsers
                        .Where(u => !u.Disabled && !string.Equals(u.Id, user.Id, StringComparison.Ordinal))
                        .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
                        .Select(u => new UserRef(u.Id, u.Username))
                        .ToList();
                    var groupRefs = allGroups
                        .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(g => new GroupRef(g.Id, g.Name))
                        .ToList();
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListShareTargetsResponse,
                        new ListShareTargetsResponse(request.RequestId, new ValueList<UserRef>(userRefs), new ValueList<GroupRef>(groupRefs)),
                        cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.ListRoles:
                {
                    var request = FrameSerialization.DeserializeJson<ListRoles>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    var actor = await _sessions.RequireActiveUserAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    var canManageRoles = (await _authorizer.AuthorizeAsync(actor.Id, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
                    var roles = await Store.ListRolesAsync(cancellationToken).ConfigureAwait(false);
                    var visibleRoles = canManageRoles ? roles : roles.Where(r => r.Scope == RoleScope.Item).ToList();
                    await FrameCodec.WriteMessageAsync(stream, MessageType.ListRolesResponse,
                        new ListRolesResponse(request.RequestId, new ValueList<RoleInfo>(visibleRoles)), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case MessageType.UpdateRole:
                {
                    var request = FrameSerialization.DeserializeJson<UpdateRoleRequest>(frame.Payload);
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    var existingRole = (await Store.ListRolesAsync(cancellationToken).ConfigureAwait(false))
                        .FirstOrDefault(role => role.Id == request.RoleId);
                    if (existingRole?.Scope == RoleScope.System)
                    {
                        await RequireRoleManagerAsync(request.Session, cancellationToken).ConfigureAwait(false);
                        await RequireSystemAdminAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await RequireItemRoleManagerAsync(request.Session, cancellationToken).ConfigureAwait(false);
                    }
                    await SubmitRoleCommandAsync(new UpdateRoleCommand(request.RoleId, request.Permissions,
                        _timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false);
                    var role = (await Store.ListRolesAsync(cancellationToken).ConfigureAwait(false))
                        .Single(r => r.Id == request.RoleId);
                    await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.UpdateRoleResponse,
                        new UpdateRoleResponse(request.RequestId, role), cancellationToken).ConfigureAwait(false);
                    return;
                }
                default:
                {
                    if (NamespaceHandler.CanHandle(frame.Type))
                    {
                        var response = await _namespaceHandler.HandleAsync(frame, cancellationToken).ConfigureAwait(false);
                        if (IsAuditedMutation(frame.Type)) await RecordRequestAuditAsync(frame, true, cancellationToken).ConfigureAwait(false);
                        await FrameCodec.WriteRawFrameAsync(stream, response.Type, response.Payload, cancellationToken).ConfigureAwait(false);
                        Log($"OK   {frame.Type} -> {response.Type} reqId={reqId} ({sw.ElapsedMilliseconds}ms)");
                        return;
                    }

                    if (TransferHandler.CanHandle(frame.Type))
                    {
                        var response = await _transferHandler.HandleAsync(frame, cancellationToken).ConfigureAwait(false);
                        if (IsAuditedMutation(frame.Type))
                        {
                            var (targetOverride, detailsJson) = await BuildTransferAuditDetailsAsync(frame, response, cancellationToken).ConfigureAwait(false);
                            await RecordRequestAuditAsync(frame, true, cancellationToken, targetOverride: targetOverride, detailsJson: detailsJson).ConfigureAwait(false);
                        }
                        await FrameCodec.WriteRawFrameAsync(stream, response.Type, response.Payload, cancellationToken).ConfigureAwait(false);
                        Log($"OK   {frame.Type} -> {response.Type} reqId={reqId} ({sw.ElapsedMilliseconds}ms)");
                        return;
                    }

                    throw new DfsException(ErrorCode.BadRequest, $"Unsupported metadata message {frame.Type} (0x{(byte)frame.Type:X2}).");
                }
            }
        }
        catch (DfsException ex)
        {
            Log($"ERR  {frame.Type} reqId={reqId} code={ex.Code} msg=\"{ex.Message}\" ({sw.ElapsedMilliseconds}ms)");
            if (ex.Code == ErrorCode.Forbidden)
            {
                var deniedDetails = JsonSerializer.Serialize(new
                {
                    leaderNodeId = Config.NodeId,
                    errorCode = ex.Code.ToString(),
                    reason = ex.Message
                });
                await RecordRequestAuditAsync(frame, false, cancellationToken, detailsJson: deniedDetails).ConfigureAwait(false);
            }
            await WriteErrorAsync(stream, reqId, ex.Code, ex.Message, ex.Details, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"FAIL {frame.Type} reqId={reqId} {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            await WriteErrorAsync(stream, reqId, ErrorCode.Internal, "Internal server error.", null, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsAuditedMutation(MessageType type) => type is
        MessageType.CreateFolder or MessageType.Rename or MessageType.Move or MessageType.DeleteItem or
        MessageType.CreateUpload or MessageType.CommitUpload or MessageType.AbortUpload or
        MessageType.Open;

    private static void RequireRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
    }

    private void RequireDataNodeAuth(NodeType peerNodeType, string? token, string nodeId)
    {
        if (peerNodeType != NodeType.Data)
            throw new DfsException(ErrorCode.Forbidden, "Only Data nodes may send cluster registration, heartbeat, or chunk report messages.");
        _tokenVerifier.VerifyNode(token, nodeId);
    }

    private async Task<List<ChunkRecord>> CollectSubtreeChunksAsync(ItemInfo root, CancellationToken cancellationToken)
    {
        var collected = new List<ChunkRecord>();
        var stack = new Stack<ItemInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.Kind == ItemKind.File)
            {
                var versions = await Store.ListVersionsAsync(current.Id, cancellationToken).ConfigureAwait(false);
                foreach (var version in versions)
                {
                    var chunks = await Store.GetVersionChunksAsync(current.Id, version.Version, cancellationToken).ConfigureAwait(false);
                    if (chunks.Count > 0)
                        collected.AddRange(chunks);
                }
            }
            else
            {
                var children = await Store.ListChildrenAsync(current.Id, cancellationToken).ConfigureAwait(false);
                foreach (var child in children)
                    stack.Push(child);
            }
        }

        return collected;
    }

    private async Task RequireAdminPermissionAsync(string session, string permission, string? itemId,
        CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        await RequirePermissionForUserAsync(user.Id, permission, itemId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RequirePermissionForUserAsync(string userId, string permission, string? itemId,
        CancellationToken cancellationToken)
    {
        var decision = await _authorizer.AuthorizeAsync(userId, permission, itemId, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
            throw new DfsException(ErrorCode.Forbidden, decision.Reason);
    }

    private async Task<ItemInfo?> RequireGrantScopeAsync(string session, string? path,
        CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        if (path is null)
        {
            await RequirePermissionForUserAsync(user.Id, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
            return null;
        }
        if (!NamespacePath.TryParseAbsolute(path, out var segments) || segments.Length == 0)
            throw new DfsException(ErrorCode.BadRequest, "Grant path must name a file or folder.");
        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            Store, _authorizer, user.Id, segments, Permission.ItemShare, Permission.ItemShare, cancellationToken).ConfigureAwait(false);
        if (item.Id == SqliteMetadataState.HomeRootId || item.Id == SqliteMetadataState.OrgsRootId)
            throw new DfsException(ErrorCode.Forbidden, "Cannot create or list grants on /home.");
        return item;
    }

    private async Task RequireOrganizationGroupManagerAsync(string userId, string organizationId, CancellationToken cancellationToken)
    {
        var org = await Store.FindOrganizationByIdAsync(organizationId, cancellationToken).ConfigureAwait(false)
            ?? throw new DfsException(ErrorCode.NotFound, "Organization not found.");
        if (!NamespacePath.TryParseAbsolute(org.RootPath, out var segments))
            throw new DfsException(ErrorCode.BadRequest, "Invalid organization root path.");
        await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(Store, _authorizer, userId, segments,
            Permission.OrgMemberManage, Permission.OrgMemberManage, cancellationToken).ConfigureAwait(false);
    }

    private async Task SubmitAdminCommandAsync(IMetadataCommand command, CancellationToken cancellationToken)
    {
        var result = await Store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Admin change failed.", result.Details);
    }

    private async Task RequireRoleManagerAsync(string session, CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        var decision = await _authorizer.AuthorizeAsync(user.Id, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
            throw new DfsException(ErrorCode.Forbidden, decision.Reason);
    }

    private async Task RequireItemRoleManagerAsync(string session, CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        var decision = await _authorizer.AuthorizeAsync(user.Id, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
        if (decision.Allowed)
            return;

        var orgs = await Store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var org in orgs)
        {
            if (!org.MemberIds.Contains(user.Id, StringComparer.Ordinal))
                continue;
            if (!NamespacePath.TryParseAbsolute(org.RootPath, out var orgSegs))
                continue;
            try
            {
                await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
                    Store, _authorizer, user.Id, orgSegs, Permission.OrgMemberManage, Permission.OrgMemberManage, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (DfsException) { }
        }

        throw new DfsException(ErrorCode.Forbidden, decision.Reason);
    }

    private async Task RequireSystemAdminAsync(string session, CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        var systemGrants = await Store.ListGrantsAsync(null, null, true, cancellationToken).ConfigureAwait(false);
        if (systemGrants.Any(grant => grant.RoleId == BuiltInRoles.AdminId &&
            grant.SubjectType == SubjectType.User && grant.SubjectId == user.Id))
            return;
        var groups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
        var memberIds = groups.Where(group => group.MemberIds.Contains(user.Id))
            .Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        if (!systemGrants.Any(grant => grant.RoleId == BuiltInRoles.AdminId &&
            grant.SubjectType == SubjectType.Group && memberIds.Contains(grant.SubjectId)))
            throw new DfsException(ErrorCode.Forbidden, "System privilege changes require an Admin grant.");
    }

    private async Task RequireAdminForPrivilegedGroupAsync(string session, string groupId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        var grants = await Store.ListGrantsAsync(null, groupId, true, cancellationToken).ConfigureAwait(false);
        if (grants.Any(grant => grant.SubjectType == SubjectType.Group && grant.SubjectId == groupId))
            await RequireSystemAdminAsync(session, cancellationToken).ConfigureAwait(false);
    }

    private async Task RequireAdminForPrivilegedUserAsync(string session, string userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        var grants = await Store.ListGrantsAsync(null, null, true, cancellationToken).ConfigureAwait(false);
        if (grants.Any(grant => grant.SubjectType == SubjectType.User && grant.SubjectId == userId))
        {
            await RequireSystemAdminAsync(session, cancellationToken).ConfigureAwait(false);
            return;
        }

        var grantedGroupIds = grants.Where(grant => grant.SubjectType == SubjectType.Group)
            .Select(grant => grant.SubjectId).ToHashSet(StringComparer.Ordinal);
        if (grantedGroupIds.Count == 0) return;
        var groups = await Store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
        if (groups.Any(group => grantedGroupIds.Contains(group.Id) && group.MemberIds.Contains(userId)))
            await RequireSystemAdminAsync(session, cancellationToken).ConfigureAwait(false);
    }

    private async Task SubmitRoleCommandAsync(IMetadataCommand command, CancellationToken cancellationToken)
    {
        var result = await Store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Role change failed.", result.Details);
    }

    private async Task<(string? TargetOverride, string? DetailsJson)> BuildTransferAuditDetailsAsync(
        RawFrame requestFrame, RawFrame responseFrame, CancellationToken cancellationToken)
    {
        try
        {
            var servers = await Store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
            var nodeLabelByAddress = servers.ToDictionary(
                s => s.Address,
                s => $"{s.NodeId} ({s.Address})",
                StringComparer.OrdinalIgnoreCase);

            string FormatNode(string addr) => nodeLabelByAddress.TryGetValue(addr, out var label) ? label : addr;

            if (requestFrame.Type == MessageType.Open)
            {
                var openRes = FrameSerialization.DeserializeJson<OpenResponse>(responseFrame.Payload);
                var dataNodes = openRes.Chunks
                    .SelectMany(c => c.Servers)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(FormatNode)
                    .ToList();
                var chunks = openRes.Chunks.Select(c => new
                {
                    index = c.Index,
                    chunkId = c.ChunkId,
                    size = c.Size,
                    sha256 = c.Sha256,
                    servers = c.Servers.Select(FormatNode).ToList()
                }).ToList();
                var json = JsonSerializer.Serialize(new
                {
                    leaderNodeId = Config.NodeId,
                    filePath = openRes.Item.Path,
                    version = openRes.Version,
                    fileSize = openRes.Size,
                    chunkCount = openRes.Chunks.Count,
                    dataNodes,
                    chunks
                });
                var target = openRes.Version > 0 ? $"{openRes.Item.Path} (v{openRes.Version})" : openRes.Item.Path;
                return (target, json);
            }

            if (requestFrame.Type == MessageType.CreateUpload)
            {
                var req = FrameSerialization.DeserializeJson<CreateUpload>(requestFrame.Payload);
                var res = FrameSerialization.DeserializeJson<CreateUploadResponse>(responseFrame.Payload);
                var dataNodes = res.Chunks
                    .SelectMany(c => c.Servers)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(FormatNode)
                    .ToList();
                var chunks = res.Chunks.Select(c => new
                {
                    index = c.Index,
                    chunkId = c.ChunkId,
                    size = c.Index == res.Chunks.Count - 1
                        ? Math.Max(0, req.Size - (long)c.Index * res.ChunkSize)
                        : (long)res.ChunkSize,
                    sha256 = "",
                    servers = c.Servers.Select(FormatNode).ToList()
                }).ToList();
                var json = JsonSerializer.Serialize(new
                {
                    leaderNodeId = Config.NodeId,
                    filePath = req.Path,
                    uploadId = res.UploadId,
                    fileSize = req.Size,
                    chunkCount = res.Chunks.Count,
                    dataNodes,
                    chunks
                });
                return (req.Path, json);
            }

            if (requestFrame.Type == MessageType.CommitUpload)
            {
                var req = FrameSerialization.DeserializeJson<Dfs.Shared.Messages.CommitUpload>(requestFrame.Payload);
                var res = FrameSerialization.DeserializeJson<CommitUploadResponse>(responseFrame.Payload);
                var versionChunks = await Store.GetVersionChunksAsync(res.Item.Id, res.Version, cancellationToken).ConfigureAwait(false);
                var dataNodes = versionChunks
                    .SelectMany(c => c.Servers)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(FormatNode)
                    .ToList();
                var chunks = versionChunks.Select(c => new
                {
                    index = c.Index,
                    chunkId = c.ChunkId,
                    size = c.Size,
                    sha256 = c.Sha256,
                    servers = c.Servers.Select(FormatNode).ToList()
                }).ToList();
                var json = JsonSerializer.Serialize(new
                {
                    leaderNodeId = Config.NodeId,
                    filePath = res.Item.Path,
                    uploadId = req.UploadId,
                    version = res.Version,
                    fileSize = res.Item.Size,
                    chunkCount = versionChunks.Count,
                    dataNodes,
                    chunks
                });
                return ($"{res.Item.Path} (v{res.Version})", json);
            }

            return (null, JsonSerializer.Serialize(new { leaderNodeId = Config.NodeId }));
        }
        catch
        {
            return (null, JsonSerializer.Serialize(new { leaderNodeId = Config.NodeId }));
        }
    }

    private async Task RecordRequestAuditAsync(RawFrame frame, bool allowed, CancellationToken cancellationToken,
        string? targetOverride = null, string? actorIdOverride = null, string? detailsJson = null)
    {
        using var document = JsonDocument.Parse(frame.Payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.String)
            return;
        var token = session.GetString();
        if (string.IsNullOrWhiteSpace(token)) return;
        var actorId = actorIdOverride;
        if (actorId is null)
        {
            var record = await Store.FindSessionAsync(token, cancellationToken).ConfigureAwait(false);
            if (record is null) return;
            actorId = record.UserId;
        }
        var target = targetOverride ?? "/";
        if (targetOverride is null)
        {
            foreach (var property in new[] { "path", "uploadId", "grantId", "userId", "groupId", "roleId", "name" })
            {
                if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    target = value.GetString() ?? "/";
                    break;
                }
            }
            if (frame.Type == MessageType.Open &&
                root.TryGetProperty("version", out var ver) &&
                ver.ValueKind == JsonValueKind.Number &&
                ver.TryGetInt32(out var version) &&
                version > 0)
            {
                target = $"{target} (v{version})";
            }
        }
        var effectiveDetails = detailsJson ?? JsonSerializer.Serialize(new { leaderNodeId = Config.NodeId });
        await RecordAuditEntryAsync(actorId, frame.Type.ToString(), target, allowed, cancellationToken, effectiveDetails).ConfigureAwait(false);
    }

    private async Task RecordAuditEntryAsync(string actorId, string action, string target, bool allowed,
        CancellationToken cancellationToken, string? details = null)
    {
        var result = await Store.SubmitAsync(new RecordAudit(actorId, action, target,
            allowed, _timeProvider.GetUtcNow().UtcDateTime, details), cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Failed to record audit.", result.Details);
    }

    private static Task WriteErrorAsync(
        Stream stream,
        string requestId,
        ErrorCode code,
        string message,
        IReadOnlyDictionary<string, JsonElement>? details,
        CancellationToken cancellationToken)
    {
        var copy = details is null
            ? null
            : details as Dictionary<string, JsonElement> ?? new Dictionary<string, JsonElement>(details);
        var error = new ErrorResponse(requestId, code, message, copy);
        return FrameCodec.WriteMessageAsync(stream, MessageType.Error, error, cancellationToken);
    }

    private static string ExtractRequestId(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                (doc.RootElement.TryGetProperty("requestId", out var prop) ||
                 doc.RootElement.TryGetProperty("RequestId", out prop)) &&
                prop.ValueKind == JsonValueKind.String &&
                prop.GetString() is { } id)
            {
                return id;
            }
        }
        catch (JsonException)
        {
        }

        return Guid.NewGuid().ToString("D");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        await GarbageCollector.DisposeAsync().ConfigureAwait(false);
        await RepairManager.DisposeAsync().ConfigureAwait(false);
        _cts?.Dispose();
        if (_ownsStore && Store is MetadataStore ms)
        {
            try
            {
                if (ms.AppliedSeq > 0)
                {
                    ms.TakeSnapshot();
                }
            }
            catch
            {
                // Best-effort snapshot on graceful shutdown
            }
        }
        if (_ownsStore && Store is IAsyncDisposable asyncDisposableStore)
        {
            await asyncDisposableStore.DisposeAsync().ConfigureAwait(false);
        }
        else if (_ownsStore && Store is IDisposable disposableStore)
        {
            disposableStore.Dispose();
        }
    }

    private static RaftClusterOptions BuildRaftOptions(MetadataServerConfig config)
    {
        var peers = new List<RaftPeerConfig>();
        foreach (var raw in config.RaftPeers!)
        {
            peers.Add(ParseRaftPeer(raw));
        }

        var selfPeer = peers.FirstOrDefault(p => string.Equals(p.NodeId, config.NodeId, StringComparison.Ordinal));
        var publicRaftEndPoint = selfPeer?.RaftEndPoint ?? ParseEndPoint($"{config.AdvertiseHost}:{config.RaftPort}");
        var clientAddress = selfPeer?.ClientAddress ?? $"{config.AdvertiseHost}:{config.ListenPort}";

        return new RaftClusterOptions(
            NodeId: config.NodeId,
            ListenEndPoint: new IPEndPoint(IPAddress.Any, config.RaftPort),
            PublicRaftEndPoint: publicRaftEndPoint,
            ClientAddress: clientAddress,
            Peers: peers,
            WalDirectory: config.RaftWalDir,
            LowerElectionTimeoutMs: config.RaftLowerElectionTimeoutMs,
            UpperElectionTimeoutMs: config.RaftUpperElectionTimeoutMs,
            SnapshotDirectory: config.SnapshotDir,
            SnapshotIntervalOps: config.SnapshotIntervalOps);
    }

    private static RaftPeerConfig ParseRaftPeer(string entry)
    {
        var eqIdx = entry.IndexOf('=');
        var pipeIdx = entry.IndexOf('|', eqIdx + 1);
        if (eqIdx <= 0 || pipeIdx <= eqIdx + 1 || pipeIdx >= entry.Length - 1)
        {
            throw new FormatException($"Invalid RAFT_PEERS entry '{entry}'. Expected 'nodeId=raftHost:raftPort|clientHost:clientPort'.");
        }

        var nodeId = entry[..eqIdx].Trim();
        var raftAddr = entry[(eqIdx + 1)..pipeIdx].Trim();
        var clientAddr = entry[(pipeIdx + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(nodeId) || string.IsNullOrWhiteSpace(raftAddr) || string.IsNullOrWhiteSpace(clientAddr))
        {
            throw new FormatException($"Invalid RAFT_PEERS entry '{entry}'. NodeId, Raft endpoint, and client address must be non-empty.");
        }

        _ = ParseEndPoint(clientAddr);
        return new RaftPeerConfig(nodeId, ParseEndPoint(raftAddr), clientAddr);
    }

    private static EndPoint ParseEndPoint(string hostPort)
    {
        var lastColon = hostPort.LastIndexOf(':');
        if (lastColon <= 0 || lastColon >= hostPort.Length - 1 ||
            !int.TryParse(hostPort[(lastColon + 1)..], out var port) ||
            port is <= 0 or > 65535)
        {
            throw new FormatException($"Invalid endpoint '{hostPort}'. Expected 'host:port' with port in 1..65535.");
        }

        var host = hostPort[..lastColon].Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new FormatException($"Invalid endpoint '{hostPort}'. Host must not be empty.");
        }

        return IPAddress.TryParse(host, out var ip)
            ? new IPEndPoint(ip, port)
            : new DnsEndPoint(host, port);
    }

    private async Task SeedRaftClusterWhenLeaderAsync(RaftMetadataStore raftStore, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!raftStore.IsLeader)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await new BuiltInRoleSeeder(Store).SeedAsync(cancellationToken).ConfigureAwait(false);
                await _sessions.BootstrapAdminAsync(Config.AdminUser, Config.AdminPassword, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.NotLeader)
            {
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (raftStore.IsLeader)
                {
                    Console.Error.WriteLine($"[MetadataServerHost] Permanent error during Raft startup seeding: {ex.Message}");
                    return;
                }

                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Transient leadership cancellation while seeding; delay and retry if still running.
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
