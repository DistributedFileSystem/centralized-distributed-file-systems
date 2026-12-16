using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Dfs.DataServer.Config;
using Dfs.DataServer.Storage;
using Dfs.Shared.Diagnostics;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.DataServer.Hosting;

/// <summary>
/// TCP server host for the Data Server that listens on LISTEN_PORT,
/// handles client handshakes, validates data access tokens, and processes chunk read, write, and delete operations.
/// </summary>
public sealed class DataServerHost : IAsyncDisposable
{
    /// <summary>Default maximum number of concurrent TCP client connections.</summary>
    public const int DefaultMaxConcurrentConnections = 256;

    /// <summary>Default maximum duration allowed for TLS and Hello handshake.</summary>
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Default maximum idle duration allowed while awaiting the next frame on a connection.</summary>
    public static readonly TimeSpan DefaultIdleReadTimeout = TimeSpan.FromSeconds(60);

    private readonly bool _ownsStorage;
    private readonly IChunkStorage _storage;
    private readonly DataTokenVerifier _tokenVerifier;
    private readonly SemaphoreSlim _connectionLimiter;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeSpan _idleReadTimeout;
    private readonly ConcurrentDictionary<Task, bool> _activeConnections = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;

    /// <summary>Configuration used by this Data Server.</summary>
    public DataServerConfig Config { get; }

    /// <summary>Actual bound TCP port.</summary>
    public int BoundPort { get; private set; }

    /// <summary>True if server is currently listening.</summary>
    public bool IsRunning => _listener is not null;

    /// <summary>Number of currently active client connection tasks.</summary>
    public int ActiveConnectionCount => _activeConnections.Count;

    /// <summary>
    /// Initializes a new instance of <see cref="DataServerHost"/>.
    /// </summary>
    /// <param name="config">Configuration for the server.</param>
    /// <param name="storage">Optional chunk storage; creates a default ChunkStorage if null.</param>
    /// <param name="timeProvider">Optional time provider for token verification.</param>
    /// <param name="maxConcurrentConnections">Maximum concurrent TCP connections accepted by this host.</param>
    /// <param name="handshakeTimeout">Timeout for TLS + Hello handshake.</param>
    /// <param name="idleReadTimeout">Idle timeout while awaiting the next request frame.</param>
    public DataServerHost(
        DataServerConfig config,
        IChunkStorage? storage = null,
        TimeProvider? timeProvider = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? idleReadTimeout = null)
    {
        if (maxConcurrentConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentConnections), "MaxConcurrentConnections must be positive.");

        Config = config;
        TlsTransport.ValidateServerConfiguration(config.TlsCertificatePath, config.TlsCaCertificatePath, config.RequireTls);
        if (storage is not null)
        {
            _storage = storage;
            _ownsStorage = false;
        }
        else
        {
            _storage = new ChunkStorage(config.DataDir, config.CapacityBytes, config.ReservedHeadroomPercent);
            _ownsStorage = true;
        }

        _tokenVerifier = new DataTokenVerifier(config.TokenKey, timeProvider);
        _connectionLimiter = new SemaphoreSlim(maxConcurrentConnections, maxConcurrentConnections);
        _handshakeTimeout = handshakeTimeout ?? DefaultHandshakeTimeout;
        _idleReadTimeout = idleReadTimeout ?? DefaultIdleReadTimeout;
    }

    /// <summary>
    /// Starts the TCP listener on the configured port.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("DataServerHost is already running.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener = new TcpListener(IPAddress.Any, Config.ListenPort);
        _listener.Start();

        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the server host until the cancellation token is cancelled.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Awaits server shutdown.
    /// </summary>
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
            }
        }

        _listener = null;
        _acceptLoopTask = null;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            var acquired = false;
            try
            {
                await _connectionLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;

                var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                client.NoDelay = true;
                acquired = false; // ownership transferred to HandleConnectionAsync
                var connectionTask = Task.Run(() => HandleConnectionAsync(client, cancellationToken), CancellationToken.None);
                _activeConnections.TryAdd(connectionTask, true);
                _ = connectionTask.ContinueWith(
                    t => _activeConnections.TryRemove(t, out _),
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                if (acquired) _connectionLimiter.Release();
                break;
            }
            catch (SocketException)
            {
                if (acquired) _connectionLimiter.Release();
                if (cancellationToken.IsCancellationRequested) break;
            }
            catch (Exception)
            {
                if (acquired) _connectionLimiter.Release();
                if (cancellationToken.IsCancellationRequested) break;
            }
        }
    }

    private void Log(string message)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [Data:{Config.NodeId}] {message}");
        if (message.StartsWith("CONN ", StringComparison.Ordinal) || message.StartsWith("REQ ", StringComparison.Ordinal))
            return;
        var isErr = message.StartsWith("ERR", StringComparison.Ordinal) || message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
        if (isErr) NodeMetricsCollector.Shared.IncrementError();
        NodeMetricsCollector.Shared.RecordLog(isErr ? "ERR" : "INFO", message);
    }

    private static CancellationTokenSource CreateLinkedTimeoutCts(CancellationToken cancellationToken, TimeSpan timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(timeout);
        }
        return cts;
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        try
        {
            using (client)
            try
            {
                using var handshakeCts = CreateLinkedTimeoutCts(cancellationToken, _handshakeTimeout);
                await using (var stream = await TlsTransport.OpenServerAsync(client.GetStream(),
                    Config.TlsCertificatePath, Config.TlsCertificatePassword, handshakeCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        Log($"CONN accepted from {remote}");
                        var hello = await HandshakeHandler.ServerHandshakeAsync(
                            stream,
                            Config.NodeId,
                            NodeType.Data,
                            handshakeCts.Token).ConfigureAwait(false);

                        if (hello is null)
                        {
                            Log($"CONN closed before handshake from {remote}");
                            return;
                        }

                        Log($"HELLO ok from {remote} (nodeType={hello.NodeType}, proto=v{hello.ProtocolVersion})");

                        while (!cancellationToken.IsCancellationRequested)
                        {
                            RawFrame? frame;
                            try
                            {
                                using var readCts = CreateLinkedTimeoutCts(cancellationToken, _idleReadTimeout);
                                frame = await FrameCodec.ReadRawFrameAsync(stream, readCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                Log($"CONN idle read timeout from {remote}");
                                break;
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

                            await DispatchFrameAsync(stream, frame, hello.NodeType, remote, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (DfsException ex)
                    {
                        Log($"HANDSHAKE error from {remote}: {ex.Code} - {ex.Message}");
                    }
                    catch (OperationCanceledException)
                    {
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            Log($"HANDSHAKE timeout from {remote}");
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (SocketException)
                    {
                    }
                    finally
                    {
                        Log($"CONN closed {remote}");
                    }
                }
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
            {
                // Reject connections that fail or time out during TLS authentication.
            }
        }
        finally
        {
            _connectionLimiter.Release();
        }
    }

    private async Task DispatchFrameAsync(Stream stream, RawFrame frame, NodeType peerNodeType, string remote, CancellationToken cancellationToken)
    {
        NodeMetricsCollector.Shared.IncrementActive();
        var sw = Stopwatch.StartNew();
        string? currentRequestId = null;
        try
        {
            switch (frame.Type)
            {
                case MessageType.WriteChunk:
                case MessageType.ForwardChunk:
                {
                    var isForward = frame.Type == MessageType.ForwardChunk;
                    var writeFrame = isForward ? null : FrameCodec.DecodeChunkPayload<WriteChunk>(frame.Payload);
                    var forwardFrame = isForward ? FrameCodec.DecodeChunkPayload<ForwardChunk>(frame.Payload) : null;
                    var requestId = isForward ? forwardFrame!.Header.RequestId : writeFrame!.Header.RequestId;
                    var chunkId = isForward ? forwardFrame!.Header.ChunkId : writeFrame!.Header.ChunkId;
                    var token = isForward ? forwardFrame!.Header.Token : writeFrame!.Header.Token;
                    var size = isForward ? forwardFrame!.Header.Size : writeFrame!.Header.Size;
                    var targets = isForward ? forwardFrame!.Header.Targets : writeFrame!.Header.Targets;
                    var chunkBytes = isForward ? forwardFrame!.ChunkBytes : writeFrame!.ChunkBytes;
                    currentRequestId = requestId;

                    if (string.IsNullOrWhiteSpace(requestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (string.IsNullOrWhiteSpace(chunkId))
                        throw new DfsException(ErrorCode.BadRequest, "ChunkId must not be empty.");
                    if (size < 0)
                        throw new DfsException(ErrorCode.BadRequest, "Size cannot be negative.");
                    if (size != chunkBytes.Length)
                        throw new DfsException(ErrorCode.BadRequest, $"Payload size ({chunkBytes.Length}) does not match declared size ({size}).");

                    _tokenVerifier.Verify(token, chunkId, "w");

                    if (targets is not null)
                    {
                        foreach (var target in targets)
                            _ = ParseReplicationTarget(target);
                    }

                    var freeBytes = await _storage.GetFreeBytesAsync(cancellationToken).ConfigureAwait(false);
                    if (freeBytes < size)
                    {
                        throw new DfsException(
                            ErrorCode.Unavailable,
                            $"Insufficient free space on DataServer '{Config.NodeId}': required {size} bytes, available {freeBytes} bytes.");
                    }

                    Log($"REQ  {frame.Type} reqId={requestId} from={remote} chunk={chunkId} size={size} targets=[{(targets is { Count: > 0 } ? string.Join(",", targets) : "")}]");
                    var result = await _storage.WriteChunkAsync(chunkId, chunkBytes, cancellationToken).ConfigureAwait(false);
                    if (targets is { Count: > 0 })
                        await ForwardChunkAsync(requestId, chunkId, token, chunkBytes, targets, result.Sha256, cancellationToken).ConfigureAwait(false);

                    if (isForward)
                    {
                        var response = new ForwardChunkResponse(requestId, chunkId, result.Size, result.Sha256);
                        await FrameCodec.WriteMessageAsync(stream, MessageType.ForwardChunkResponse, response, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var response = new WriteChunkResponse(requestId, chunkId, result.Size, result.Sha256);
                        await FrameCodec.WriteMessageAsync(stream, MessageType.WriteChunkResponse, response, cancellationToken).ConfigureAwait(false);
                    }
                    Log($"OK   {frame.Type} reqId={requestId} chunk={chunkId} size={result.Size} sha256={result.Sha256[..Math.Min(12, result.Sha256.Length)]}... ({sw.ElapsedMilliseconds}ms)");
                    return;
                }

                case MessageType.ReadChunk:
                {
                    var request = FrameSerialization.DeserializeJson<ReadChunk>(frame.Payload);
                    currentRequestId = request.RequestId;
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (string.IsNullOrWhiteSpace(request.ChunkId))
                        throw new DfsException(ErrorCode.BadRequest, "ChunkId must not be empty.");

                    _tokenVerifier.Verify(request.Token, request.ChunkId, "r");

                    Log($"REQ  ReadChunk reqId={request.RequestId} from={remote} chunk={request.ChunkId}");
                    var result = await _storage.ReadChunkAsync(request.ChunkId, cancellationToken).ConfigureAwait(false);
                    var responseHeader = new ReadChunkResponse(request.RequestId, request.ChunkId, result.Size, result.Sha256);
                    await FrameCodec.WriteChunkFrameAsync(stream, MessageType.ReadChunkResponse, responseHeader, result.Data, cancellationToken).ConfigureAwait(false);
                    Log($"OK   ReadChunk reqId={request.RequestId} chunk={request.ChunkId} size={result.Size} ({sw.ElapsedMilliseconds}ms)");
                    return;
                }

                case MessageType.DeleteChunk:
                {
                    var request = FrameSerialization.DeserializeJson<DeleteChunk>(frame.Payload);
                    currentRequestId = request.RequestId;
                    if (peerNodeType != NodeType.Metadata)
                        throw new DfsException(ErrorCode.Forbidden, "DeleteChunk is only permitted from a Metadata Server.");
                    if (string.IsNullOrWhiteSpace(request.RequestId))
                        throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
                    if (request.ChunkIds is null)
                        throw new DfsException(ErrorCode.BadRequest, "ChunkIds must not be null.");
                    _tokenVerifier.VerifyDelete(request.Token, request.RequestId, request.ChunkIds);

                    Log($"REQ  DeleteChunk reqId={request.RequestId} from={remote} count={request.ChunkIds.Count}");
                    var deleted = await _storage.DeleteChunksAsync(request.ChunkIds, cancellationToken).ConfigureAwait(false);
                    var response = new DeleteChunkResponse(request.RequestId, deleted);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteChunkResponse, response, cancellationToken).ConfigureAwait(false);
                    Log($"OK   DeleteChunk reqId={request.RequestId} deleted={deleted} ({sw.ElapsedMilliseconds}ms)");
                    return;
                }

                case MessageType.CopyChunk:
                {
                    var request = FrameSerialization.DeserializeJson<CopyChunk>(frame.Payload);
                    currentRequestId = request.RequestId;
                    var response = await HandleCopyChunkAsync(request, peerNodeType, remote, sw, cancellationToken).ConfigureAwait(false);
                    await FrameCodec.WriteMessageAsync(stream, MessageType.CopyChunkResponse, response, cancellationToken).ConfigureAwait(false);
                    Log($"OK   CopyChunk reqId={request.RequestId} chunk={request.ChunkId} size={response.Size} ({sw.ElapsedMilliseconds}ms)");
                    return;
                }

                default:
                    throw new DfsException(ErrorCode.BadRequest, $"Unsupported data server message {frame.Type} (0x{(byte)frame.Type:X2}).");
            }
        }
        catch (DfsException ex)
        {
            var reqId = !string.IsNullOrWhiteSpace(currentRequestId) ? currentRequestId : ExtractRequestId(frame);
            Log($"ERR  {frame.Type} reqId={reqId} from={remote} code={ex.Code} msg=\"{ex.Message}\" ({sw.ElapsedMilliseconds}ms)");
            await WriteErrorAsync(stream, reqId, ex.Code, ex.Message, ex.Details, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var reqId = !string.IsNullOrWhiteSpace(currentRequestId) ? currentRequestId : ExtractRequestId(frame);
            Log($"FAIL {frame.Type} reqId={reqId} from={remote} {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            await WriteErrorAsync(stream, reqId, ErrorCode.Internal, "Internal server error.", null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            NodeMetricsCollector.Shared.DecrementActive();
        }
    }

    private async Task ForwardChunkAsync(
        string requestId,
        string chunkId,
        string token,
        ReadOnlyMemory<byte> chunkBytes,
        ValueList<string> targets,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var target = targets[0];
        var (host, port) = ParseReplicationTarget(target);
        Log($"FWD  ForwardChunk chunk={chunkId} -> {target} (remaining={targets.Count - 1})");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
                Config.TlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);
            var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Data);
            var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
            if (helloResponse.NodeType != NodeType.Data)
                throw new DfsException(ErrorCode.BadRequest, $"Replication target '{target}' is not a Data Server.");

            var remaining = targets.Count > 1 ? new ValueList<string>(targets.Skip(1)) : null;
            var header = new ForwardChunk(requestId, chunkId, token, chunkBytes.Length, remaining);
            await FrameCodec.WriteChunkFrameAsync(stream, MessageType.ForwardChunk, header, chunkBytes, timeoutCts.Token).ConfigureAwait(false);
            var response = await FrameCodec.ReadMessageAsync<ForwardChunkResponse>(stream, MessageType.ForwardChunkResponse, timeoutCts.Token).ConfigureAwait(false);
            if (response is null)
                throw new DfsException(ErrorCode.Unavailable, $"Replication target '{target}' closed the connection without a response.");
            if (response.RequestId != requestId)
                throw new DfsException(ErrorCode.Internal, $"Replication target '{target}' returned a mismatched requestId.");
            if (response.ChunkId != chunkId)
                throw new DfsException(ErrorCode.Internal, $"Replication target '{target}' returned a mismatched chunkId.");
            if (response.Size != chunkBytes.Length)
                throw new DfsException(ErrorCode.Internal, $"Replication target '{target}' returned a mismatched size.");
            if (!string.Equals(response.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new DfsException(ErrorCode.Internal, $"Replication target '{target}' returned a mismatched sha256.");
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Internal &&
                                      ex.Message.Contains("handshake", StringComparison.OrdinalIgnoreCase) &&
                                      !cancellationToken.IsCancellationRequested)
        {
            // A target can close the connection during handshake, which the framing
            // layer reports as an Internal error. From the pipeline's perspective
            // that target is unavailable and the client must re-plan the upload.
            throw new DfsException(
                ErrorCode.Unavailable,
                $"Replication target '{target}' is unavailable: {ex.Message}");
        }
        catch (Exception ex) when ((ex is SocketException or IOException or AuthenticationException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            throw new DfsException(ErrorCode.Unavailable, $"Replication target '{target}' is unavailable: {ex.Message}");
        }
    }

    private async Task<CopyChunkResponse> HandleCopyChunkAsync(
        CopyChunk request,
        NodeType peerNodeType,
        string remote,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        if (peerNodeType != NodeType.Metadata)
            throw new DfsException(ErrorCode.Forbidden, "CopyChunk is only permitted from a Metadata Server.");
        if (string.IsNullOrWhiteSpace(request.RequestId))
            throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
        if (string.IsNullOrWhiteSpace(request.ChunkId))
            throw new DfsException(ErrorCode.BadRequest, "ChunkId must not be empty.");
        if (!IsLowerHex64(request.ExpectedSha256))
            throw new DfsException(ErrorCode.BadRequest, "ExpectedSha256 must be a valid 64-character hex string.");
        if (string.IsNullOrWhiteSpace(request.Token))
            throw new DfsException(ErrorCode.BadRequest, "Token must not be empty.");

        var (host, port) = ParseReplicationTarget(request.SourceAddress);
        _tokenVerifier.VerifyCopy(request.Token, request.ChunkId, request.SourceAddress, request.ExpectedSha256);

        Log($"REQ  CopyChunk reqId={request.RequestId} from={remote} chunk={request.ChunkId} source={request.SourceAddress}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        ChunkFrame<ReadChunkResponse>? chunkFrame;
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
                Config.TlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

            var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Data);
            var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
            if (helloResponse.NodeType != NodeType.Data)
                throw new DfsException(ErrorCode.BadRequest, $"Copy source '{request.SourceAddress}' is not a Data Server.");

            var readToken = _tokenVerifier.CreateReadToken("system-repair", request.ChunkId);
            var readRequest = new ReadChunk(request.RequestId, request.ChunkId, readToken);
            await FrameCodec.WriteMessageAsync(stream, MessageType.ReadChunk, readRequest, timeoutCts.Token).ConfigureAwait(false);
            chunkFrame = await FrameCodec.ReadChunkFrameAsync<ReadChunkResponse>(stream, MessageType.ReadChunkResponse, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Internal &&
                                      ex.Message.Contains("handshake", StringComparison.OrdinalIgnoreCase) &&
                                      !cancellationToken.IsCancellationRequested)
        {
            throw new DfsException(ErrorCode.Unavailable, $"Copy source '{request.SourceAddress}' is unavailable: {ex.Message}");
        }
        catch (Exception ex) when ((ex is SocketException or IOException or AuthenticationException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            throw new DfsException(ErrorCode.Unavailable, $"Copy source '{request.SourceAddress}' is unavailable: {ex.Message}");
        }

        if (chunkFrame is null)
            throw new DfsException(ErrorCode.Unavailable, $"Copy source '{request.SourceAddress}' closed the connection without a response.");
        if (chunkFrame.Header.RequestId != request.RequestId ||
            chunkFrame.Header.ChunkId != request.ChunkId ||
            chunkFrame.Header.Size != chunkFrame.ChunkBytes.Length)
        {
            throw new DfsException(ErrorCode.Internal, $"Copy source '{request.SourceAddress}' returned invalid chunk metadata for '{request.ChunkId}'.");
        }

        var actualSha = Convert.ToHexStringLower(SHA256.HashData(chunkFrame.ChunkBytes.Span));
        if (!string.Equals(actualSha, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(chunkFrame.Header.Sha256, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new DfsException(ErrorCode.Internal, $"Checksum mismatch while copying chunk '{request.ChunkId}' from '{request.SourceAddress}'.");
        }

        var requiredBytes = chunkFrame.ChunkBytes.Length;
        var freeBytes = await _storage.GetFreeBytesAsync(cancellationToken).ConfigureAwait(false);
        if (freeBytes < requiredBytes)
        {
            throw new DfsException(
                ErrorCode.Unavailable,
                $"Insufficient free space on DataServer '{Config.NodeId}': required {requiredBytes} bytes, available {freeBytes} bytes.");
        }

        var stored = await _storage.WriteChunkAsync(request.ChunkId, chunkFrame.ChunkBytes, cancellationToken).ConfigureAwait(false);
        _ = sw;
        return new CopyChunkResponse(request.RequestId, request.ChunkId, stored.Size, stored.Sha256);
    }

    private static bool IsLowerHex64(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64)
            return false;
        foreach (var ch in sha256)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return true;
    }

    private static (string Host, int Port) ParseReplicationTarget(string? target)
    {
        var separator = target?.LastIndexOf(':') ?? -1;
        if (separator <= 0 || separator == target!.Length - 1 ||
            !int.TryParse(target[(separator + 1)..], out var port) || port is < 1 or > 65535)
            throw new DfsException(ErrorCode.BadRequest, $"Invalid replication target '{target}'.");

        var host = target[..separator].TrimStart('[').TrimEnd(']');
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace))
            throw new DfsException(ErrorCode.BadRequest, $"Invalid replication target '{target}'.");

        return (host, port);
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

    private static string ExtractRequestId(RawFrame frame)
    {
        var payload = frame.Payload.AsSpan();
        if (frame.Type is MessageType.WriteChunk or MessageType.ForwardChunk)
        {
            if (payload.Length < 4)
            {
                return Guid.NewGuid().ToString("D");
            }
            var headerLength = BinaryPrimitives.ReadInt32BigEndian(payload[..4]);
            if (headerLength <= 0 || payload.Length < 4 + headerLength)
            {
                return Guid.NewGuid().ToString("D");
            }
            payload = payload.Slice(4, headerLength);
        }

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
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _connectionLimiter.Dispose();
        if (_ownsStorage && _storage is IDisposable disposableStorage)
        {
            disposableStorage.Dispose();
        }
    }
}
