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
    private readonly RaftClusterOptions _options;
    private readonly IMetadataStateApplier _state;
    private readonly RaftMetadataStateMachine _stateMachine;
    private readonly WriteAheadLog _wal;
    private readonly RaftCluster _cluster;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _started;
    private int _stopped;
    private int _disposed;

    public RaftMetadataStore(RaftClusterOptions options, IMetadataStateApplier stateApplier)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _state = stateApplier ?? throw new ArgumentNullException(nameof(stateApplier));

        Directory.CreateDirectory(_options.WalDirectory);

        _stateMachine = new RaftMetadataStateMachine(_state);
#pragma warning disable CS0618 // Explicitly set for ADR-0005 durability parity
        _wal = new WriteAheadLog(
            new WriteAheadLog.Options
            {
                Location = _options.WalDirectory,
                FlushOnCommit = true,
            },
            _stateMachine);
#pragma warning restore CS0618

        var membership = new EndPointConfigurationStorage();
        var builder = membership.CreateInitialConfigurationBuilder();
        foreach (var peer in _options.Peers)
        {
            builder.Add(peer.RaftEndPoint);
        }

        builder.Build();

        var config = new RaftCluster.TcpConfiguration(_options.ListenEndPoint)
        {
            PublicEndPoint = _options.PublicRaftEndPoint,
            LowerElectionTimeout = _options.LowerElectionTimeoutMs,
            UpperElectionTimeout = _options.UpperElectionTimeoutMs,
            HeartbeatThreshold = _options.HeartbeatThreshold,
            ColdStart = false,
            ConfigurationStorage = membership,
        };

        _cluster = new RaftCluster(config)
        {
            AuditTrail = _wal,
        };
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

            var leader = _cluster.Leader;
            if (leader is null)
            {
                return false;
            }

            if (_cluster.LeadershipToken.IsCancellationRequested)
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
            var leader = _cluster.Leader;
            if (leader is null)
            {
                return null;
            }

            return ResolveClientAddress(leader.EndPoint);
        }
    }

    /// <summary>Returns the current Raft term.</summary>
    public long CurrentTerm => _cluster.Term;

    /// <summary>Returns the current view of all configured Metadata Server Raft peers.</summary>
    public IReadOnlyList<MetadataNodeInfo> GetMetadataNodes()
    {
        var leaderEndPoint = _cluster.Leader?.EndPoint;
        var term = _cluster.Term;
        var result = new List<MetadataNodeInfo>(_options.Peers.Count);

        foreach (var peer in _options.Peers)
        {
            var isLeader = leaderEndPoint is not null && EndpointsEqual(leaderEndPoint, peer.RaftEndPoint);
            var role = isLeader ? MetadataNodeRole.Leader : MetadataNodeRole.Follower;
            result.Add(new MetadataNodeInfo(peer.NodeId, peer.ClientAddress, role, isLeader, term));
        }

        return result;
    }

    /// <summary>Initializes the WAL and starts the Raft cluster node.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        Directory.CreateDirectory(_options.WalDirectory);
        await _wal.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _cluster.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gracefully stops the Raft cluster node.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _started) == 0)
        {
            return;
        }

        try
        {
            await _cluster.StopAsync(cancellationToken).ConfigureAwait(false);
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

        try
        {
            await _cluster.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await _wal.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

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

        var payload = CommandCodec.Serialize(command);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsLeader)
            {
                return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cluster.LeadershipToken);
            var committedBeforeWrite = _wal.LastCommittedEntryIndex;
            if (committedBeforeWrite > _state.AppliedSeq())
            {
                await _wal.WaitForApplyAsync(committedBeforeWrite, linkedCts.Token).ConfigureAwait(false);
            }

            var rejected = _state.Validate(command);
            if (rejected is not null)
            {
                return rejected;
            }

            await _cluster.ReplicateAsync(
                new ReadOnlyMemory<byte>(payload),
                context: null,
                linkedCts.Token).ConfigureAwait(false);

            var commitIndex = _wal.LastCommittedEntryIndex;
            await _wal.WaitForApplyAsync(commitIndex, linkedCts.Token).ConfigureAwait(false);
            return CommandResult.Ok(_state.AppliedSeq());
        }
        catch (NotLeaderException)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        catch (InvalidOperationException) when (!IsLeader)
        {
            return CommandResult.Fail(ErrorCode.NotLeader, "Not leader.", BuildNotLeaderDetails());
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindItemByPathAsync(path, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindItemByIdAsync(itemId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListChildrenAsync(folderId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListVersionsAsync(itemId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.GetVersionChunksAsync(itemId, version, cancellationToken);
    }

    /// <inheritdoc />
    public Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindUploadAsync(uploadId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindUserByNameAsync(username, cancellationToken);
    }

    /// <inheritdoc />
    public Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindUserByIdAsync(userId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListUsersAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListGroupsAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListRolesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListGrantsAsync(itemId, subjectId, systemOnly, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SessionRecord?> FindSessionAsync(string token, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.FindSessionAsync(token, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListDataServersAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken cancellationToken = default)
    {
        EnsureLeader();
        return _state.ListAuditAsync(from, to, userId, limit, cancellationToken);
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

    private static bool EndpointsEqual(EndPoint a, EndPoint b)
    {
        if (Equals(a, b))
        {
            return true;
        }

        var (hostA, portA) = NormalizeEndPoint(a);
        var (hostB, portB) = NormalizeEndPoint(b);
        return portA == portB && string.Equals(hostA, hostB, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Host, int Port) NormalizeEndPoint(EndPoint endpoint) => endpoint switch
    {
        IPEndPoint ip => (NormalizeHost(ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4().ToString() : ip.Address.ToString()), ip.Port),
        DnsEndPoint dns => (NormalizeHost(dns.Host), dns.Port),
        _ => (endpoint.ToString() ?? string.Empty, -1),
    };

    private static string NormalizeHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase))
        {
            return "127.0.0.1";
        }

        return host;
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
