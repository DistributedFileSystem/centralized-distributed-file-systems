using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using DotNext.Buffers;
using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using DotNext.Net.Cluster;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.Membership;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;

namespace Dfs.Consensus;

/// <summary>
/// Stage 2 <see cref="IMetadataStore"/> backed by a DotNext <see cref="RaftCluster"/>,
/// persistent <see cref="WriteAheadLog"/>, and local deterministic <see cref="IMetadataStateApplier"/>.
/// </summary>
public sealed class RaftMetadataStore : IMetadataStore, IAsyncDisposable
{
    public static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(10);

    private readonly RaftClusterOptions _options;
    private readonly TimeSpan _operationTimeout;
    private readonly IMetadataStateApplier _state;
    private readonly RaftMetadataStateMachine _stateMachine;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private WriteAheadLog? _wal;
    private RaftCluster? _cluster;
    private int _started;
    private int _stopped;
    private int _disposed;

    public RaftMetadataStore(RaftClusterOptions options, IMetadataStateApplier stateApplier)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _state = stateApplier ?? throw new ArgumentNullException(nameof(stateApplier));

        var operationTimeout = _options.OperationTimeout ?? DefaultOperationTimeout;
        if (operationTimeout <= TimeSpan.Zero && operationTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "OperationTimeout must be positive or Timeout.InfiniteTimeSpan.");
        }

        _operationTimeout = operationTimeout;

        Directory.CreateDirectory(_options.WalDirectory);

        var snapshotDirectory = string.IsNullOrWhiteSpace(_options.SnapshotDirectory)
            ? Path.Combine(_options.WalDirectory, "snapshots")
            : _options.SnapshotDirectory;
        _stateMachine = new RaftMetadataStateMachine(_state, snapshotDirectory, _options.SnapshotIntervalOps);
    }

    /// <summary>Returns true when this node currently holds Raft leadership.</summary>
    public bool IsLeader
    {
        get
        {
            if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var cluster = Volatile.Read(ref _cluster);
            var leader = cluster?.Leader;
            if (cluster is null || leader is null)
            {
                return false;
            }

            if (cluster.LeadershipToken.IsCancellationRequested)
            {
                return false;
            }

            return !leader.IsRemote || EndpointsEqual(leader.EndPoint, _options.PublicRaftEndPoint);
        }
    }

    /// <summary>Returns the client address of the current Raft leader, or null if unknown.</summary>
    public string? LeaderAddress
    {
        get
        {
            var leader = Volatile.Read(ref _cluster)?.Leader;
            if (leader is null)
            {
                return null;
            }

            return ResolveClientAddress(leader.EndPoint);
        }
    }

    /// <summary>Returns the current Raft term.</summary>
    public long CurrentTerm => Volatile.Read(ref _cluster)?.Term ?? 0L;

    /// <summary>Returns the Raft log index of the latest persisted SQLite snapshot, or 0 if none exists.</summary>
    public long LastSnapshotIndex => _stateMachine.LastSnapshotIndex;

    /// <summary>Returns the current view of all configured Metadata Server Raft peers.</summary>
    public IReadOnlyList<MetadataNodeInfo> GetMetadataNodes()
    {
        var cluster = Volatile.Read(ref _cluster);
        var leaderEndPoint = cluster?.Leader?.EndPoint;
        var term = cluster?.Term ?? 0L;
        var members = cluster is IRaftCluster raftCluster ? raftCluster.Members : null;
        var isStoppedOrDisposed = Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0;
        var appliedSeq = isStoppedOrDisposed ? 0L : _state.AppliedSeq();
        var result = new List<MetadataNodeInfo>(_options.Peers.Count);

        foreach (var peer in _options.Peers)
        {
            var isLeader = leaderEndPoint is not null && EndpointsEqual(leaderEndPoint, peer.RaftEndPoint);
            var role = isLeader ? MetadataNodeRole.Leader : MetadataNodeRole.Follower;
            var health = ResolvePeerHealth(members, peer.RaftEndPoint, isStoppedOrDisposed);
            var nodeAppliedSeq = health == MetadataNodeHealth.Alive ? appliedSeq : 0L;
            result.Add(new MetadataNodeInfo(peer.NodeId, peer.ClientAddress, role, isLeader, term, health, nodeAppliedSeq));
        }

        return result;
    }

    private static MetadataNodeHealth ResolvePeerHealth(
        IReadOnlyCollection<IRaftClusterMember>? members,
        EndPoint peerRaftEndPoint,
        bool isStoppedOrDisposed)
    {
        if (isStoppedOrDisposed || members is null)
        {
            return MetadataNodeHealth.Unknown;
        }

        foreach (var member in members)
        {
            if (!EndpointsEqual(member.EndPoint, peerRaftEndPoint))
            {
                continue;
            }

            if (!member.IsRemote)
            {
                return MetadataNodeHealth.Alive;
            }

            return member.Status switch
            {
                ClusterMemberStatus.Available => MetadataNodeHealth.Alive,
                ClusterMemberStatus.Unavailable => MetadataNodeHealth.Down,
                _ => MetadataNodeHealth.Unknown,
            };
        }

        return MetadataNodeHealth.Unknown;
    }

    /// <summary>Restores the state machine snapshot, initializes the WAL, and starts the Raft cluster node.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _started) != 0)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        WriteAheadLog? wal = null;
        RaftCluster? cluster = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _started) != 0 || Volatile.Read(ref _stopped) != 0)
            {
                return;
            }

            Directory.CreateDirectory(_options.WalDirectory);

            // DotNext's WriteAheadLog constructor reads stateMachine.Snapshot synchronously
            // to determine the replay starting index; RestoreAsync must complete first.
            await _stateMachine.RestoreAsync(cancellationToken).ConfigureAwait(false);

#pragma warning disable CS0618 // Explicitly set for ADR-0005 durability parity
            wal = new WriteAheadLog(
                new WriteAheadLog.Options
                {
                    Location = _options.WalDirectory,
                    FlushOnCommit = true,
                },
                _stateMachine);
#pragma warning restore CS0618

            cluster = new RaftCluster(BuildClusterConfiguration())
            {
                AuditTrail = wal,
            };

            await wal.InitializeAsync(cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _wal, wal);
            Volatile.Write(ref _cluster, cluster);

            await cluster.StartAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _started, 1);
        }
        catch
        {
            Volatile.Write(ref _cluster, null);
            Volatile.Write(ref _wal, null);

            if (cluster is not null)
            {
                try
                {
                    await cluster.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (wal is not null)
            {
                try
                {
                    await wal.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Gracefully stops the Raft cluster node.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        var cluster = Volatile.Read(ref _cluster);
        if (Volatile.Read(ref _started) == 0 || cluster is null)
        {
            return;
        }

        try
        {
            await cluster.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        var lifecycleAcquired = false;
        try
        {
            lifecycleAcquired = await _lifecycleGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (lifecycleAcquired)
            {
                try
                {
                    _lifecycleGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        var cluster = Interlocked.Exchange(ref _cluster, null);
        if (cluster is not null)
        {
            try
            {
                await cluster.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var wal = Interlocked.Exchange(ref _wal, null);
        if (wal is not null)
        {
            try
            {
                await wal.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var acquired = false;
        try
        {
            acquired = await _writeGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        _lifecycleGate.Dispose();
        _writeGate.Dispose();
        _state.Dispose();
    }

    /// <inheritdoc />
    public async Task<CommandResult> SubmitAsync(IMetadataCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();

        if (!CommandCodec.IsSupported(command))
        {
            return CommandResult.Fail(ErrorCode.BadRequest, $"Unsupported command {command.GetType().Name}.");
        }

        if (!IsLeader)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return CommandResult.Fail(ErrorCode.Unavailable, "RaftMetadataStore is disposed.");
        }

        var payload = CommandCodec.Serialize(command);

        var gateAcquired = false;
        using var timeoutCts = CreateOperationTimeoutCts();
        try
        {
            using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            await _writeGate.WaitAsync(gateCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0)
            {
                return CommandResult.Fail(ErrorCode.Unavailable, "RaftMetadataStore is disposed.");
            }

            if (!IsLeader)
            {
                return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
            }

            var cluster = Volatile.Read(ref _cluster);
            var wal = Volatile.Read(ref _wal);
            if (cluster is null || wal is null)
            {
                return CommandResult.Fail(ErrorCode.Unavailable, "RaftMetadataStore is not started or is disposed.");
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                cluster.LeadershipToken,
                timeoutCts.Token);
            var committedBeforeWrite = wal.LastCommittedEntryIndex;
            if (committedBeforeWrite > _state.AppliedSeq())
            {
                await wal.WaitForApplyAsync(committedBeforeWrite, linkedCts.Token).ConfigureAwait(false);
            }

            var rejected = _state.Validate(command);
            if (rejected is not null)
            {
                return rejected;
            }

            var applyTcs = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await cluster.ReplicateAsync(
                new ReadOnlyMemory<byte>(payload),
                context: applyTcs,
                linkedCts.Token).ConfigureAwait(false);

            var commitIndex = wal.LastCommittedEntryIndex;
            await wal.WaitForApplyAsync(commitIndex, linkedCts.Token).ConfigureAwait(false);
            return await ResolveCommittedResultAsync(applyTcs, committedBeforeWrite, commitIndex).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return CommandResult.Fail(ErrorCode.Unavailable, "RaftMetadataStore is disposed.");
        }
        catch (NotLeaderException)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (timeoutCts.IsCancellationRequested && IsLeader)
            {
                return CommandResult.Fail(
                    ErrorCode.Unavailable,
                    "Raft write operation timed out while waiting for quorum.");
            }

            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (InvalidOperationException) when (!IsLeader)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        finally
        {
            if (gateAcquired)
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindItemByPathAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindItemByIdAsync(itemId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListChildrenAsync(folderId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListVersionsAsync(itemId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.GetVersionChunksAsync(itemId, version, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChunkLocationRecord>> GetVersionChunkLocationsAsync(string itemId, int version, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.GetVersionChunkLocationsAsync(itemId, version, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindUploadAsync(uploadId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindUserByNameAsync(username, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindUserByIdAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListUsersAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OrganizationInfo?> FindOrganizationByIdAsync(string organizationId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindOrganizationByIdAsync(organizationId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OrganizationInfo?> FindOrganizationBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindOrganizationBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListRolesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListGrantsAsync(itemId, subjectId, systemOnly, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SessionRecord?> FindSessionAsync(string token, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindSessionAsync(token, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.ListAuditAsync(from, to, userId, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<WorkspaceRecord?> FindWorkspaceByUserIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindWorkspaceByUserIdAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<WorkspaceRecord?> FindWorkspaceByItemIdAsync(string itemId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.FindWorkspaceByItemIdAsync(itemId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> GetWorkspacePendingBytesAsync(string userId, CancellationToken cancellationToken = default)
    {
        await EnsureLinearizableLeaderReadAsync(cancellationToken).ConfigureAwait(false);
        return await _state.GetWorkspacePendingBytesAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<CommandResult> ResolveCommittedResultAsync(
        TaskCompletionSource<CommandResult> applyTcs,
        long committedBeforeWrite,
        long commitIndex)
    {
        if (applyTcs.Task.IsCompleted)
        {
            return await applyTcs.Task.ConfigureAwait(false);
        }

        if (commitIndex > committedBeforeWrite &&
            _stateMachine.TryGetAppliedResult(commitIndex, out var appliedResult))
        {
            return appliedResult;
        }

        var appliedSeq = _state.AppliedSeq();
        if (appliedSeq > committedBeforeWrite &&
            _stateMachine.TryGetAppliedResult(appliedSeq, out appliedResult))
        {
            return appliedResult;
        }

        if (!IsLeader)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }

        return CommandResult.Fail(
            ErrorCode.Unavailable,
            "Committed command outcome could not be verified on the leader.");
    }

    private CancellationTokenSource CreateOperationTimeoutCts() =>
        _operationTimeout == Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource()
            : new CancellationTokenSource(_operationTimeout);

    private async Task EnsureLinearizableLeaderReadAsync(CancellationToken cancellationToken)
    {
        EnsureLeader();
        var cluster = Volatile.Read(ref _cluster);
        var wal = Volatile.Read(ref _wal);
        if (cluster is null || wal is null)
        {
            throw new DfsException(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }

        using var timeoutCts = CreateOperationTimeoutCts();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            cluster.LeadershipToken,
            timeoutCts.Token);
        try
        {
            await cluster.ApplyReadBarrierAsync(linkedCts.Token).ConfigureAwait(false);
            var committedIndex = wal.LastCommittedEntryIndex;
            if (committedIndex > _state.AppliedSeq())
            {
                await wal.WaitForApplyAsync(committedIndex, linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            throw new DfsException(ErrorCode.Unavailable, "RaftMetadataStore is disposed.");
        }
        catch (NotLeaderException)
        {
            throw new DfsException(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (timeoutCts.IsCancellationRequested && IsLeader)
            {
                throw new DfsException(
                    ErrorCode.Unavailable,
                    "Raft read barrier timed out while waiting for quorum.");
            }

            throw new DfsException(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (InvalidOperationException) when (!IsLeader)
        {
            throw new DfsException(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
    }

    private void EnsureLeader()
    {
        if (!IsLeader)
        {
            throw new DfsException(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
    }

    private IReadOnlyDictionary<string, JsonElement>? BuildNotLeaderDetails()
    {
        var leaderAddress = LeaderAddress;
        if (string.IsNullOrWhiteSpace(leaderAddress))
        {
            return null;
        }

        return new Dictionary<string, JsonElement>
        {
            ["leader"] = JsonSerializer.SerializeToElement(leaderAddress),
        };
    }

    private string? ResolveClientAddress(EndPoint endpoint)
    {
        foreach (var peer in _options.Peers)
        {
            if (EndpointsEqual(peer.RaftEndPoint, endpoint))
            {
                return peer.ClientAddress;
            }
        }

        return null;
    }

    internal static bool EndpointsEqual(EndPoint a, EndPoint b)
    {
        if (Equals(a, b))
        {
            return true;
        }

        var (hostA, portA) = NormalizeEndPoint(a);
        var (hostB, portB) = NormalizeEndPoint(b);
        return portA == portB &&
               !string.IsNullOrEmpty(hostA) &&
               string.Equals(hostA, hostB, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Host, int Port) NormalizeEndPoint(EndPoint endpoint) => endpoint switch
    {
        IPEndPoint ip => (NormalizeIpAddress(ip.Address), ip.Port),
        DnsEndPoint dns => (NormalizeHost(dns.Host), dns.Port),
        _ => (endpoint.ToString() ?? string.Empty, -1),
    };

    internal static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return string.Empty;
        }

        var trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (IPAddress.TryParse(trimmed, out var parsedIp))
        {
            return NormalizeIpAddress(parsedIp);
        }

        trimmed = trimmed.TrimEnd('.');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return "127.0.0.1";
        }

        return trimmed.ToLowerInvariant();
    }

    private static string NormalizeIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback))
        {
            return "127.0.0.1";
        }

        return address.ToString();
    }

    private RaftCluster.TcpConfiguration BuildClusterConfiguration()
    {
        var membership = new EndPointConfigurationStorage();
        var builder = membership.CreateInitialConfigurationBuilder();
        foreach (var peer in _options.Peers)
        {
            builder.Add(peer.RaftEndPoint);
        }

        builder.Build();

        return new RaftCluster.TcpConfiguration(_options.ListenEndPoint)
        {
            PublicEndPoint = _options.PublicRaftEndPoint,
            LowerElectionTimeout = _options.LowerElectionTimeoutMs,
            UpperElectionTimeout = _options.UpperElectionTimeoutMs,
            HeartbeatThreshold = _options.HeartbeatThreshold,
            ColdStart = false,
            ConfigurationStorage = membership,
        };
    }

    private sealed class EndPointConfigurationStorage : InMemoryClusterConfigurationStorage<EndPoint>
    {
        protected override void Encode(EndPoint address, ref BufferWriterSlim<byte> writer)
        {
            Span<byte> intBuf = stackalloc byte[4];
            switch (address)
            {
                case IPEndPoint ip:
                    writer.Add(1);
                    var addrBytes = ip.Address.GetAddressBytes();
                    writer.Add((byte)addrBytes.Length);
                    writer.Write(addrBytes);
                    BinaryPrimitives.WriteInt32LittleEndian(intBuf, ip.Port);
                    writer.Write(intBuf);
                    break;
                case DnsEndPoint dns:
                    writer.Add(2);
                    var hostBytes = Encoding.UTF8.GetBytes(dns.Host);
                    BinaryPrimitives.WriteInt32LittleEndian(intBuf, hostBytes.Length);
                    writer.Write(intBuf);
                    writer.Write(hostBytes);
                    BinaryPrimitives.WriteInt32LittleEndian(intBuf, dns.Port);
                    writer.Write(intBuf);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported Raft endpoint type: {address.GetType().Name}.");
            }
        }

        protected override EndPoint Decode(ref SequenceReader reader)
        {
            Span<byte> tagBuf = stackalloc byte[1];
            reader.Read(tagBuf);
            Span<byte> intBuf = stackalloc byte[4];
            switch (tagBuf[0])
            {
                case 1:
                {
                    Span<byte> lenBuf = stackalloc byte[1];
                    reader.Read(lenBuf);
                    if (lenBuf[0] is not (4 or 16))
                    {
                        throw new InvalidDataException($"Invalid IP address byte length: {lenBuf[0]}.");
                    }

                    var addrBytes = new byte[lenBuf[0]];
                    reader.Read(addrBytes);
                    reader.Read(intBuf);
                    var port = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
                    if (port is <= 0 or > 65535)
                    {
                        throw new InvalidDataException($"Invalid Raft endpoint port: {port}.");
                    }

                    return new IPEndPoint(new IPAddress(addrBytes), port);
                }
                case 2:
                {
                    reader.Read(intBuf);
                    var hostLen = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
                    if (hostLen is <= 0 or > 255)
                    {
                        throw new InvalidDataException($"Invalid DNS host length: {hostLen}.");
                    }

                    var hostBytes = new byte[hostLen];
                    reader.Read(hostBytes);
                    reader.Read(intBuf);
                    var port = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
                    if (port is <= 0 or > 65535)
                    {
                        throw new InvalidDataException($"Invalid Raft endpoint port: {port}.");
                    }

                    return new DnsEndPoint(Encoding.UTF8.GetString(hostBytes), port);
                }
                default:
                    throw new InvalidDataException($"Unknown Raft endpoint tag: {tagBuf[0]}.");
            }
        }
    }
}
