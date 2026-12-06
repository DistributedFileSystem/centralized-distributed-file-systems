using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.MetadataServer.Hosting;

/// <summary>
/// Background garbage collector on the Metadata Server leader that dispatches
/// <see cref="DeleteChunk"/> requests to Data Servers for orphaned chunks.
/// </summary>
public sealed class ChunkGarbageCollector : IAsyncDisposable
{
    private readonly Func<bool> _isLeader;
    private readonly Func<string, bool>? _isChunkLive;
    private readonly TimeSpan _requestTimeout;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _pending =
        new(StringComparer.OrdinalIgnoreCase);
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
        TimeSpan? requestTimeout = null)
    {
        _isLeader = isLeader ?? throw new ArgumentNullException(nameof(isLeader));
        _isChunkLive = isChunkLive;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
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

        var set = _pending.GetOrAdd(serverAddress.Trim(), _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[chunkId] = 0;
        Signal();
    }

    /// <summary>Queues all <see cref="ChunkRecord"/> instances and their replica servers for deletion.</summary>
    public void EnqueueChunks(IEnumerable<ChunkRecord> chunks)
    {
        foreach (var chunk in chunks)
        {
            foreach (var server in chunk.Servers)
            {
                Enqueue(server, chunk.ChunkId);
            }
        }
    }

    /// <summary>Queues all <see cref="PlannedChunk"/> instances and their target servers for deletion.</summary>
    public void EnqueuePlannedChunks(IEnumerable<PlannedChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            foreach (var server in chunk.Servers)
            {
                Enqueue(server, chunk.ChunkId);
            }
        }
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
            var batches = new List<(string ServerAddress, List<string> ChunkIds)>();
            foreach (var serverAddress in _pending.Keys.ToArray())
            {
                if (!_pending.TryRemove(serverAddress, out var chunkSet) || chunkSet.IsEmpty)
                {
                    continue;
                }

                var chunkIds = new List<string>(chunkSet.Count);
                foreach (var chunkId in chunkSet.Keys)
                {
                    if (_isChunkLive?.Invoke(chunkId) != true)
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
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Data Server may be temporarily offline; ChunkReport on reconnect/restart will clean up remaining chunks.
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

        using var client = new TcpClient();
        await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        await using var stream = client.GetStream();

        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Metadata);
        var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
        if (helloResponse.ProtocolVersion != ProtocolConstants.CurrentProtocolVersion)
        {
            return 0;
        }

        var request = new DeleteChunk(Guid.NewGuid().ToString("D"), new ValueList<string>(chunkIds));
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
