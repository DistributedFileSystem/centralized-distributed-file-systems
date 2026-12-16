using System.Globalization;
using System.Net.Sockets;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.MetadataServer.Security;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.MetadataServer.Hosting;

/// <summary>
/// Background garbage collector on the Metadata Server leader that dispatches
/// <see cref="DeleteChunk"/> requests to Data Servers for orphaned chunks.
/// </summary>
public sealed class ChunkGarbageCollector : IAsyncDisposable
{
    /// <summary>Default maximum number of retry attempts per (server, chunk) before dropping.</summary>
    public const int DefaultMaxRetries = 5;

    private readonly Func<bool> _isLeader;
    private readonly Func<string, bool>? _isChunkLive;
    private readonly Func<string, string, bool>? _isReplicaLive;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxRetries;
    private readonly string? _tlsCaCertificatePath;
    private readonly DataTokenSigner? _tokenSigner;
    private readonly Dictionary<string, HashSet<string>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _retryCounts = new(StringComparer.Ordinal);
    private readonly object _pendingLock = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly object _signalLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    /// <summary>
    /// Initializes a new instance of <see cref="ChunkGarbageCollector"/>.
    /// </summary>
    /// <param name="isLeader">Predicate returning true when this node is the active metadata leader.</param>
    /// <param name="isChunkLive">Optional predicate returning true if a chunk is still live in metadata.</param>
    /// <param name="requestTimeout">Timeout for connecting and sending <see cref="DeleteChunk"/> to a Data Server.</param>
    public ChunkGarbageCollector(
        Func<bool> isLeader,
        Func<string, bool>? isChunkLive = null,
        TimeSpan? requestTimeout = null,
        string? tlsCaCertificatePath = null,
        DataTokenSigner? tokenSigner = null,
        Func<string, string, bool>? isReplicaLive = null,
        int maxRetries = DefaultMaxRetries)
    {
        _isLeader = isLeader ?? throw new ArgumentNullException(nameof(isLeader));
        _isChunkLive = isChunkLive;
        _isReplicaLive = isReplicaLive;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        _maxRetries = Math.Max(0, maxRetries);
        _tokenSigner = tokenSigner;
        _tlsCaCertificatePath = tlsCaCertificatePath;
    }

    /// <summary>Returns the total number of pending (server, chunk) delete entries queued for GC.</summary>
    public int PendingCount
    {
        get
        {
            lock (_pendingLock)
            {
                return _pending.Values.Sum(s => s.Count);
            }
        }
    }

    /// <summary>Starts the background GC loop.</summary>
    public void Start(CancellationToken cancellationToken = default)
    {
        if (_loopTask is not null)
        {
            throw new InvalidOperationException("ChunkGarbageCollector is already running.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>Stops the background GC loop.</summary>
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

    /// <summary>Queues a single chunk on a Data Server for deletion.</summary>
    public void Enqueue(string serverAddress, string chunkId)
    {
        if (string.IsNullOrWhiteSpace(serverAddress) || string.IsNullOrWhiteSpace(chunkId))
        {
            return;
        }

        lock (_pendingLock)
        {
            EnqueueLocked(serverAddress, chunkId);
        }
        Signal();
    }

    /// <summary>Queues all <see cref="ChunkRecord"/> instances and their replica servers for deletion.</summary>
    public void EnqueueChunks(IEnumerable<ChunkRecord> chunks)
    {
        var added = false;
        lock (_pendingLock)
        {
            foreach (var chunk in chunks)
            {
                foreach (var server in chunk.Servers)
                {
                    added |= EnqueueLocked(server, chunk.ChunkId);
                }
            }
        }
        if (added) Signal();
    }

    /// <summary>Queues all <see cref="PlannedChunk"/> instances and their target servers for deletion.</summary>
    public void EnqueuePlannedChunks(IEnumerable<PlannedChunk> chunks)
    {
        var added = false;
        lock (_pendingLock)
        {
            foreach (var chunk in chunks)
            {
                foreach (var server in chunk.Servers)
                {
                    added |= EnqueueLocked(server, chunk.ChunkId);
                }
            }
        }
        if (added) Signal();
    }

    /// <summary>Deletes replicas that metadata has unassigned, after a final placement check.</summary>
    public async Task<int> DeleteExcessReplicasAsync(
        string serverAddress,
        IEnumerable<string> chunkIds,
        Func<string, bool> canDelete,
        CancellationToken cancellationToken = default)
    {
        if (!_isLeader()) return 0;
        var eligible = chunkIds.Distinct(StringComparer.Ordinal).Where(canDelete).ToList();
        return eligible.Count == 0 ? 0 : await SendDeleteChunkAsync(serverAddress, eligible, cancellationToken).ConfigureAwait(false);
    }

    private bool EnqueueLocked(string serverAddress, string chunkId)
    {
        if (string.IsNullOrWhiteSpace(serverAddress) || string.IsNullOrWhiteSpace(chunkId))
        {
            return false;
        }

        var trimmed = serverAddress.Trim();
        if (!_pending.TryGetValue(trimmed, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _pending[trimmed] = set;
        }
        return set.Add(chunkId);
    }

    /// <summary>Drains all currently queued chunks and sends <see cref="DeleteChunk"/> to each target Data Server.</summary>
    /// <returns>Total number of chunks reported deleted by Data Servers.</returns>
    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (!_isLeader())
        {
            return 0;
        }

        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<KeyValuePair<string, List<string>>> snapshot;
            lock (_pendingLock)
            {
                if (_pending.Count == 0)
                {
                    return 0;
                }

                snapshot = new List<KeyValuePair<string, List<string>>>(_pending.Count);
                foreach (var (serverAddress, chunkSet) in _pending)
                {
                    if (chunkSet.Count > 0)
                    {
                        snapshot.Add(new KeyValuePair<string, List<string>>(serverAddress, new List<string>(chunkSet)));
                    }
                }
                _pending.Clear();
            }

            var batches = new List<(string ServerAddress, List<string> ChunkIds)>(snapshot.Count);
            foreach (var (serverAddress, candidates) in snapshot)
            {
                var chunkIds = new List<string>(candidates.Count);
                foreach (var chunkId in candidates)
                {
                    var isLive = _isReplicaLive is not null
                        ? _isReplicaLive(serverAddress, chunkId)
                        : _isChunkLive?.Invoke(chunkId) == true;
                    if (!isLive)
                    {
                        chunkIds.Add(chunkId);
                    }
                }

                if (chunkIds.Count > 0)
                {
                    batches.Add((serverAddress, chunkIds));
                }
            }

            var totalDeleted = 0;
            foreach (var (serverAddress, chunkIds) in batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    totalDeleted += await SendDeleteChunkAsync(serverAddress, chunkIds, cancellationToken).ConfigureAwait(false);
                    lock (_pendingLock)
                    {
                        foreach (var chunkId in chunkIds)
                        {
                            _retryCounts.Remove($"{serverAddress.ToLowerInvariant()}\0{chunkId}");
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Re-queue failed deletes up to _maxRetries so transient Data Server outages do not leak orphans.
                    lock (_pendingLock)
                    {
                        foreach (var chunkId in chunkIds)
                        {
                            var key = $"{serverAddress.ToLowerInvariant()}\0{chunkId}";
                            var attempts = _retryCounts.GetValueOrDefault(key, 0) + 1;
                            if (attempts <= _maxRetries)
                            {
                                _retryCounts[key] = attempts;
                                if (!_pending.TryGetValue(serverAddress, out var set))
                                {
                                    set = new HashSet<string>(StringComparer.Ordinal);
                                    _pending[serverAddress] = set;
                                }
                                set.Add(chunkId);
                            }
                            else
                            {
                                _retryCounts.Remove(key);
                            }
                        }
                    }
                }
            }

            return totalDeleted;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private void Signal()
    {
        lock (_signalLock)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                await FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task<int> SendDeleteChunkAsync(
        string serverAddress,
        List<string> chunkIds,
        CancellationToken cancellationToken)
    {
        var (host, port) = ParseEndpoint(serverAddress);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_requestTimeout > TimeSpan.Zero && _requestTimeout != Timeout.InfiniteTimeSpan)
        {
            timeoutCts.CancelAfter(_requestTimeout);
        }

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
            _tlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Metadata);
        var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
        if (helloResponse.ProtocolVersion != ProtocolConstants.CurrentProtocolVersion)
        {
            return 0;
        }

        var requestId = Guid.NewGuid().ToString("D");
        var chunkList = new ValueList<string>(chunkIds);
        var token = _tokenSigner?.SignDelete(requestId, chunkList);
        var request = new DeleteChunk(requestId, chunkList, token);
        await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteChunk, request, timeoutCts.Token).ConfigureAwait(false);
        var response = await FrameCodec.ReadMessageAsync<DeleteChunkResponse>(stream, MessageType.DeleteChunkResponse, timeoutCts.Token).ConfigureAwait(false);
        return response?.Deleted ?? 0;
    }

    private static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var trimmed = endpoint.Trim();
        var colonIndex = trimmed.LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex == trimmed.Length - 1)
        {
            throw new ArgumentException($"Invalid endpoint format: {endpoint}", nameof(endpoint));
        }

        var host = trimmed[..colonIndex].TrimStart('[').TrimEnd(']');
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"Invalid host in endpoint: {endpoint}", nameof(endpoint));
        }

        var portStr = trimmed[(colonIndex + 1)..];
        if (!int.TryParse(portStr, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"Invalid port in endpoint: {endpoint}", nameof(endpoint));
        }

        return (host, port);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _signal.Dispose();
        _flushGate.Dispose();
    }
}
