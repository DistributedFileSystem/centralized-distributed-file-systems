using System.Net.Sockets;
using Dfs.MetadataServer.Handlers;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.MetadataServer.Hosting;

/// <summary>
/// Background repair manager on the Metadata Server leader that detects under-replicated chunks,
/// prioritizes chunks with the fewest live replicas (1-replica chunks first), limits concurrent
/// <see cref="CopyChunk"/> transfers, and commits new replica locations through <see cref="IMetadataStore"/>.
/// </summary>
public sealed class RepairManager : IAsyncDisposable
{
    /// <summary>Default maximum number of concurrent <see cref="CopyChunk"/> operations.</summary>
    public const int DefaultMaxConcurrentRepairs = 2;

    /// <summary>Default timeout for a single <see cref="CopyChunk"/> RPC (must exceed DataServer copy timeout).</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly IMetadataStore _store;
    private readonly DataTokenSigner _tokenSigner;
    private readonly Func<bool> _isLeader;
    private readonly Func<int, IReadOnlyList<RepairCandidateChunk>> _getUnderReplicatedChunks;
    private readonly TimeProvider _timeProvider;
    private readonly int _replicationFactor;
    private readonly bool _allowSameHostReplicas;
    private readonly int _maxConcurrentRepairs;
    private readonly TimeSpan _scanInterval;
    private readonly TimeSpan _requestTimeout;
    private readonly string? _tlsCaCertificatePath;
    private readonly Func<DataServerInfo, CopyChunk, CancellationToken, Task<CopyChunkResponse>> _sendCopyChunk;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly object _signalLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    /// <summary>Initializes a new instance of <see cref="RepairManager"/>.</summary>
    /// <summary>Configured timeout for each CopyChunk RPC.</summary>
    public TimeSpan RequestTimeout => _requestTimeout;

    public RepairManager(
        IMetadataStore store,
        DataTokenSigner tokenSigner,
        Func<bool> isLeader,
        Func<int, IReadOnlyList<RepairCandidateChunk>> getUnderReplicatedChunks,
        TimeProvider? timeProvider = null,
        int replicationFactor = 1,
        bool allowSameHostReplicas = false,
        int maxConcurrentRepairs = DefaultMaxConcurrentRepairs,
        TimeSpan? scanInterval = null,
        TimeSpan? requestTimeout = null,
        string? tlsCaCertificatePath = null,
        Func<DataServerInfo, CopyChunk, CancellationToken, Task<CopyChunkResponse>>? sendCopyChunk = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tokenSigner = tokenSigner ?? throw new ArgumentNullException(nameof(tokenSigner));
        _isLeader = isLeader ?? throw new ArgumentNullException(nameof(isLeader));
        _getUnderReplicatedChunks = getUnderReplicatedChunks ?? throw new ArgumentNullException(nameof(getUnderReplicatedChunks));
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (replicationFactor < 1) throw new ArgumentOutOfRangeException(nameof(replicationFactor));
        if (maxConcurrentRepairs < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrentRepairs));
        _replicationFactor = replicationFactor;
        _allowSameHostReplicas = allowSameHostReplicas;
        _maxConcurrentRepairs = maxConcurrentRepairs;
        _scanInterval = scanInterval ?? TimeSpan.FromSeconds(5);
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        _tlsCaCertificatePath = tlsCaCertificatePath;
        _sendCopyChunk = sendCopyChunk ?? SendCopyChunkAsync;
    }

    /// <summary>Maximum number of concurrent copy operations enforced by this manager.</summary>
    public int MaxConcurrentRepairs => _maxConcurrentRepairs;

    /// <summary>Starts the background repair loop.</summary>
    public void Start(CancellationToken cancellationToken = default)
    {
        if (_loopTask is not null)
        {
            throw new InvalidOperationException("RepairManager is already running.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>Stops the background repair loop.</summary>
    public async Task StopAsync()
    {
        if (_cts is not null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _loopTask = null;
    }

    /// <summary>Wakes up the background repair loop immediately.</summary>
    public void Signal()
    {
        lock (_signalLock)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// Scans under-replicated chunks, dispatches up to <see cref="MaxConcurrentRepairs"/> parallel
    /// <see cref="CopyChunk"/> requests prioritized by fewest live replicas first, and commits new locations.
    /// </summary>
    /// <returns>The number of new chunk locations committed in this pass.</returns>
    public async Task<int> RepairOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_replicationFactor <= 1 || !_isLeader())
        {
            return 0;
        }

        await _passGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_replicationFactor <= 1 || !_isLeader())
            {
                return 0;
            }

            var candidates = _getUnderReplicatedChunks(_replicationFactor);
            if (candidates.Count == 0)
            {
                return 0;
            }

            var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
            var serversById = allServers.ToDictionary(s => s.NodeId, StringComparer.Ordinal);
            var aliveServers = ChunkPlacement.GetAliveServers(allServers);
            if (aliveServers.Count == 0)
            {
                return 0;
            }

            var remainingFreeBytes = aliveServers.ToDictionary(
                s => s.NodeId,
                s => s.FreeBytes,
                StringComparer.Ordinal);

            var plannedJobs = new List<(RepairCandidateChunk Chunk, DataServerInfo Source, DataServerInfo Target)>();

            // Plan across rounds so 1-replica chunks are prioritized first while still planning
            // multiple distinct target replicas for severely under-replicated chunks in a single pass.
            var states = new List<(RepairCandidateChunk Chunk, DataServerInfo Source, HashSet<string> OccupiedDomains, HashSet<string> AssignedNodes, int RemainingNeeded)>();
            foreach (var chunk in candidates)
            {
                DataServerInfo? source = null;
                var occupiedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var assignedNodes = new HashSet<string>(chunk.AllServerIds, StringComparer.Ordinal);
                foreach (var aliveId in chunk.AliveServerIds)
                {
                    assignedNodes.Add(aliveId);
                    if (serversById.TryGetValue(aliveId, out var aliveServer) &&
                        aliveServer.Status == DataServerStatus.Alive)
                    {
                        source ??= aliveServer;
                        var domain = ChunkPlacement.GetPlacementDomain(aliveServer.Address, _allowSameHostReplicas);
                        if (!string.IsNullOrEmpty(domain))
                        {
                            occupiedDomains.Add(domain);
                        }
                    }
                }

                var needed = _replicationFactor - chunk.AliveServerIds.Count;
                if (source is not null && needed > 0)
                {
                    states.Add((chunk, source, occupiedDomains, assignedNodes, needed));
                }
            }

            var progress = true;
            while (progress && _isLeader())
            {
                progress = false;
                for (var i = 0; i < states.Count; i++)
                {
                    if (!_isLeader())
                    {
                        break;
                    }

                    var st = states[i];
                    if (st.RemainingNeeded <= 0)
                    {
                        continue;
                    }

                    var target = aliveServers
                        .Where(s => !st.AssignedNodes.Contains(s.NodeId) &&
                                    remainingFreeBytes.GetValueOrDefault(s.NodeId, 0L) >= st.Chunk.Size)
                        .Where(s =>
                        {
                            var domain = ChunkPlacement.GetPlacementDomain(s.Address, _allowSameHostReplicas);
                            return !string.IsNullOrEmpty(domain) && !st.OccupiedDomains.Contains(domain);
                        })
                        .OrderByDescending(s => s.CapacityBytes > 0 ? (double)remainingFreeBytes.GetValueOrDefault(s.NodeId, 0L) / s.CapacityBytes : -1.0)
                        .ThenByDescending(s => remainingFreeBytes.GetValueOrDefault(s.NodeId, 0L))
                        .ThenBy(s => s.Address, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(s => s.NodeId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (target is null)
                    {
                        continue;
                    }

                    remainingFreeBytes[target.NodeId] -= st.Chunk.Size;
                    st.AssignedNodes.Add(target.NodeId);
                    var targetDomain = ChunkPlacement.GetPlacementDomain(target.Address, _allowSameHostReplicas);
                    if (!string.IsNullOrEmpty(targetDomain))
                    {
                        st.OccupiedDomains.Add(targetDomain);
                    }
                    states[i] = st with { RemainingNeeded = st.RemainingNeeded - 1 };
                    plannedJobs.Add((st.Chunk, st.Source, target));
                    progress = true;
                }
            }

            if (plannedJobs.Count == 0)
            {
                return 0;
            }

            using var concurrencyGate = new SemaphoreSlim(_maxConcurrentRepairs, _maxConcurrentRepairs);
            var activeTasks = new List<Task>(plannedJobs.Count);
            var repairedCount = 0;

            foreach (var job in plannedJobs)
            {
                if (!_isLeader())
                {
                    break;
                }

                // Acquire slot in priority order so 1-replica chunks start before 2-replica chunks.
                await concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        if (!_isLeader())
                        {
                            return;
                        }

                        var copied = await CopyAndCommitChunkAsync(job.Chunk, job.Source, job.Target, cancellationToken)
                            .ConfigureAwait(false);
                        if (copied)
                        {
                            Interlocked.Increment(ref repairedCount);
                        }
                    }
                    finally
                    {
                        concurrencyGate.Release();
                    }
                }, CancellationToken.None);

                activeTasks.Add(task);
            }

            await Task.WhenAll(activeTasks).ConfigureAwait(false);
            return repairedCount;
        }
        finally
        {
            _passGate.Release();
        }
    }

    private async Task<bool> CopyAndCommitChunkAsync(
        RepairCandidateChunk chunk,
        DataServerInfo source,
        DataServerInfo target,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = _tokenSigner.SignCopy(chunk.ChunkId, source.Address, chunk.Sha256);
            var request = new CopyChunk(
                Guid.NewGuid().ToString("D"),
                chunk.ChunkId,
                source.Address,
                chunk.Sha256,
                token);

            var response = await _sendCopyChunk(target, request, cancellationToken).ConfigureAwait(false);
            if (response.RequestId != request.RequestId ||
                response.ChunkId != chunk.ChunkId ||
                response.Size != chunk.Size ||
                !string.Equals(response.Sha256, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!_isLeader())
            {
                return false;
            }

            var result = await _store.SubmitAsync(
                new AddChunkLocation(target.NodeId, chunk.ChunkId, _timeProvider.GetUtcNow().UtcDateTime),
                cancellationToken).ConfigureAwait(false);

            return result.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var repaired = 0;
            try
            {
                repaired = await RepairOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
            }

            if (repaired > 0)
            {
                continue;
            }

            try
            {
                await _signal.WaitAsync(_scanInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<CopyChunkResponse> SendCopyChunkAsync(
        DataServerInfo target,
        CopyChunk request,
        CancellationToken cancellationToken)
    {
        var (host, port) = ParseEndpoint(target.Address);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_requestTimeout);

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
            _tlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Metadata);
        var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
        if (helloResponse.NodeType != NodeType.Data)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Target node '{target.NodeId}' is not a Data Server.");
        }

        await FrameCodec.WriteMessageAsync(stream, MessageType.CopyChunk, request, timeoutCts.Token).ConfigureAwait(false);
        var response = await FrameCodec.ReadMessageAsync<CopyChunkResponse>(
            stream, MessageType.CopyChunkResponse, timeoutCts.Token).ConfigureAwait(false);

        return response ?? throw new DfsException(
            ErrorCode.Unavailable,
            $"Data Server '{target.NodeId}' closed connection before CopyChunkResponse.");
    }

    private static (string Host, int Port) ParseEndpoint(string address)
    {
        var separator = address.LastIndexOf(':');
        if (separator <= 0 || separator == address.Length - 1 ||
            !int.TryParse(address[(separator + 1)..], out var port) || port is < 1 or > 65535)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid Data Server address '{address}'.");
        }

        var host = address[..separator].TrimStart('[').TrimEnd(']');
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid Data Server host '{address}'.");
        }

        return (host, port);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _signal.Dispose();
        _passGate.Dispose();
    }
}
