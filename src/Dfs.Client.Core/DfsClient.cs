using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Dfs.Shared.Client;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;

namespace Dfs.Client.Core;

/// <summary>
/// Default implementation of <see cref="IDfsClient"/> communicating with the DFS cluster over TCP.
/// Maintains candidate metadata endpoints, automatic connection and Hello handshake,
/// session caching, and namespace request dispatching.
/// </summary>
public class DfsClient : IDfsClient, IAsyncDisposable, IDisposable
{
    private readonly DfsClientOptions _options;
    private readonly IReadOnlyList<string> _endpoints;
    private readonly SemaphoreSlim _streamLock = new(1, 1);
    private readonly object _sessionLock = new();

    private TcpClient? _tcpClient;
    private Stream? _stream;
    private string? _connectedEndpoint;
    private string? _connectedNodeId;

    private string? _session;
    private UserRef? _currentUser;
    private IReadOnlyList<string>? _systemRoles;
    private IReadOnlyList<string>? _permissions;
    private DateTime? _sessionExpiresAt;
    private bool _sessionExpired;

    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="DfsClient"/> with the specified options.
    /// </summary>
    /// <param name="options">Client options.</param>
    public DfsClient(DfsClientOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.RequireTls && string.IsNullOrWhiteSpace(options.TlsCaCertificatePath))
            throw new ArgumentException("REQUIRE_TLS requires TLS_CA_CERT_PATH.", nameof(options));
        _endpoints = options.MetadataEndpoints.Count > 0
            ? options.MetadataEndpoints
            : new[] { DfsClientOptions.DefaultEndpoint };
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DfsClient"/> targeting the provided metadata endpoints.
    /// </summary>
    /// <param name="endpoints">Sequence of "host:port" endpoints.</param>
    public DfsClient(IEnumerable<string> endpoints)
        : this(OptionsForEndpoints(endpoints?.ToArray() ?? Array.Empty<string>()))
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DfsClient"/> with a delimited list of endpoints (e.g. "127.0.0.1:7000,127.0.0.1:7001").
    /// </summary>
    /// <param name="endpoint">Delimited endpoint string.</param>
    public DfsClient(string endpoint)
        : this(OptionsForEndpoints(DfsClientOptions.ParseEndpoints(endpoint)))
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DfsClient"/> reading from <c>METADATA_ENDPOINTS</c> environment variable.
    /// </summary>
    public DfsClient()
        : this(DfsClientOptions.FromEnvironment())
    {
    }

    private static DfsClientOptions OptionsForEndpoints(IReadOnlyList<string> endpoints)
    {
        var environment = DfsClientOptions.FromEnvironment();
        return new DfsClientOptions
        {
            MetadataEndpoints = endpoints,
            TlsCaCertificatePath = environment.TlsCaCertificatePath,
            RequireTls = environment.RequireTls
        };
    }

    /// <summary>
    /// True if the client is currently logged in with an active session token.
    /// </summary>
    public bool IsLoggedIn
    {
        get
        {
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                return _session is not null;
            }
        }
    }

    /// <summary>
    /// Active session token, or null if not logged in.
    /// </summary>
    public string? Session
    {
        get
        {
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                return _session;
            }
        }
    }

    /// <summary>
    /// Currently logged in user reference, or null.
    /// </summary>
    public UserRef? CurrentUser
    {
        get
        {
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                return _currentUser;
            }
        }
    }

    /// <summary>
    /// System roles assigned to the current user, or null.
    /// </summary>
    public IReadOnlyList<string>? SystemRoles
    {
        get
        {
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                return _systemRoles;
            }
        }
    }

    /// <summary>
    /// Permissions granted to the current user, or null.
    /// </summary>
    public IReadOnlyList<string>? Permissions
    {
        get
        {
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                return _permissions;
            }
        }
    }

    /// <summary>
    /// True if the underlying TCP client is connected.
    /// </summary>
    public bool IsConnected => _tcpClient is not null && _stream is not null && IsSocketConnected(_tcpClient);

    /// <summary>
    /// The endpoint string currently connected to, or null.
    /// </summary>
    public string? ConnectedEndpoint => _connectedEndpoint;

    /// <summary>
    /// The node id of the metadata server currently connected to, or null.
    /// </summary>
    public string? ConnectedNodeId => _connectedNodeId;

    /// <summary>
    /// Connects to one of the configured <see cref="DfsClientOptions.MetadataEndpoints"/>,
    /// executing the Hello handshake. If already connected, this is a no-op.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await _streamLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ConnectInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseStreamLockSafe();
        }
    }

    private async Task ConnectInternalAsync(
        CancellationToken cancellationToken,
        IEnumerable<string>? candidates = null,
        ISet<string>? failedEndpoints = null)
    {
        if (IsConnected)
        {
            return;
        }

        DisconnectInternal();

        List<Exception> errors = new();
        DfsException? versionMismatchError = null;
        DfsException? badRequestError = null;

        var endpoints = candidates?.ToArray() ?? _endpoints;
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var endpointKey = endpoint?.Trim() ?? string.Empty;
            if (failedEndpoints?.Contains(endpointKey) == true)
            {
                continue;
            }

            TcpClient? tcpClient = null;
            try
            {
                var (host, port) = ParseEndpoint(endpointKey);

                tcpClient = new TcpClient { NoDelay = true };
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_options.ConnectTimeout);

                await tcpClient.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                var stream = await TlsTransport.OpenClientAsync(tcpClient.GetStream(), host,
                    _options.TlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

                var helloReqId = Guid.NewGuid().ToString("D");
                var hello = new Hello(helloReqId, ProtocolConstants.CurrentProtocolVersion, NodeType.Client);
                var response = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);

                if (response.ProtocolVersion != ProtocolConstants.CurrentProtocolVersion)
                {
                    throw new DfsException(
                        ErrorCode.VersionMismatch,
                        $"Connected node '{response.NodeId}' protocol version {response.ProtocolVersion} does not match expected {ProtocolConstants.CurrentProtocolVersion}.");
                }

                if (response.RequestId != helloReqId)
                {
                    throw new DfsException(
                        ErrorCode.BadRequest,
                        $"Hello response RequestId mismatch: expected '{helloReqId}', got '{response.RequestId}'.");
                }

                if (response.NodeType != NodeType.Metadata)
                {
                    throw new DfsException(
                        ErrorCode.BadRequest,
                        $"Connected node '{response.NodeId}' at {endpoint} is {response.NodeType}, expected Metadata server.");
                }

                _tcpClient = tcpClient;
                _stream = stream;
                _connectedEndpoint = endpointKey;
                _connectedNodeId = response.NodeId;
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                tcpClient?.Dispose();
                throw;
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.VersionMismatch)
            {
                tcpClient?.Dispose();
                failedEndpoints?.Add(endpointKey);
                versionMismatchError ??= ex;
                errors.Add(ex);
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.BadRequest)
            {
                tcpClient?.Dispose();
                failedEndpoints?.Add(endpointKey);
                badRequestError ??= ex;
                errors.Add(ex);
            }
            catch (Exception ex)
            {
                tcpClient?.Dispose();
                failedEndpoints?.Add(endpointKey);
                errors.Add(new InvalidOperationException($"Endpoint '{endpoint}' failed: {ex.Message}", ex));
            }
        }

        if (versionMismatchError is not null)
        {
            throw versionMismatchError;
        }

        if (badRequestError is not null)
        {
            throw badRequestError;
        }

        throw new DfsException(
            ErrorCode.Unavailable,
            $"Could not connect to any metadata server endpoint ({string.Join(", ", endpoints)}).");
    }

    /// <inheritdoc />
    public async Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new DfsException(ErrorCode.BadRequest, "Username cannot be empty.");
        }

        var reqId = Guid.NewGuid().ToString("D");
        return await SendAndReceiveAsync<Login, LoginResponse>(
            reqId,
            MessageType.Login,
            MessageType.LoginResponse,
            _ => new Login(reqId, username, password),
            requiresSession: false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        try
        {
            await SendAndReceiveAsync<Logout, LogoutResponse>(
                requestId, MessageType.Logout, MessageType.LogoutResponse,
                session => new Logout(requestId, session!),
                requiresSession: false, cancellationToken,
                responseWhenSessionMissing: new LogoutResponse(requestId)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed logout still drops the local session. The shared request path
            // disconnects if the socket may contain an incomplete response.
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<ListDir, ListDirResponse>(
            reqId,
            MessageType.ListDir,
            MessageType.ListDirResponse,
            session => new ListDir(reqId, session!, path),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Items;
    }

    /// <inheritdoc />
    public async Task<ItemInfo> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<Stat, StatResponse>(
            reqId,
            MessageType.Stat,
            MessageType.StatResponse,
            session => new Stat(reqId, session!, path),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Item;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<ListVersions, ListVersionsResponse>(
            reqId,
            MessageType.ListVersions,
            MessageType.ListVersionsResponse,
            session => new ListVersions(reqId, session!, path),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Versions;
    }

    /// <inheritdoc />
    public async Task<ItemInfo> CreateFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<CreateFolder, CreateFolderResponse>(
            reqId,
            MessageType.CreateFolder,
            MessageType.CreateFolderResponse,
            session => new CreateFolder(reqId, session!, path),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Item;
    }

    /// <inheritdoc />
    public async Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<Rename, RenameResponse>(
            reqId,
            MessageType.Rename,
            MessageType.RenameResponse,
            session => new Rename(reqId, session!, path, newName),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Item;
    }

    /// <inheritdoc />
    public async Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        var res = await SendAndReceiveAsync<Move, MoveResponse>(
            reqId,
            MessageType.Move,
            MessageType.MoveResponse,
            session => new Move(reqId, session!, path, newParentPath),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
        return res.Item;
    }

    /// <inheritdoc />
    public async Task DeleteItemAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<DeleteItem, DeleteItemResponse>(
            reqId,
            MessageType.DeleteItem,
            MessageType.DeleteItemResponse,
            session => new DeleteItem(reqId, session!, path),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken cancellationToken = default)
    {
        var res = await ClusterStatusDetailsAsync(cancellationToken).ConfigureAwait(false);
        return res.DataServers;
    }

    /// <inheritdoc />
    public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var reqId = Guid.NewGuid().ToString("D");
        return SendAndReceiveAsync<ClusterStatus, ClusterStatusResponse>(
            reqId,
            MessageType.ClusterStatus,
            MessageType.ClusterStatusResponse,
            session => new ClusterStatus(reqId, session!),
            requiresSession: true,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        if (version < 0) throw new ArgumentOutOfRangeException(nameof(version), "Version cannot be negative.");

        var reqId = Guid.NewGuid().ToString("D");
        return SendAndReceiveAsync<ReplicationStatus, ReplicationStatusResponse>(
            reqId,
            MessageType.ReplicationStatus,
            MessageType.ReplicationStatusResponse,
            session => new ReplicationStatus(reqId, session!, fileId, version),
            requiresSession: true,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken cancellationToken = default) =>
        UploadFileAsync(path, content, baseVersion, progress: null, cancellationToken);

    /// <summary>Uploads content with optional transfer progress tracking.</summary>
    public async Task<CommitUploadResponse> UploadFileAsync(
        string path,
        Stream content,
        int baseVersion,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        long totalSize;
        long initialPosition = 0;
        var isSeekable = content.CanSeek;
        SemaphoreSlim? streamReadLock = null;
        Func<long, int, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> readChunkAsync;

        if (isSeekable)
        {
            initialPosition = content.Position;
            totalSize = Math.Max(0L, content.Length - initialPosition);
            streamReadLock = new SemaphoreSlim(1, 1);
            var readLock = streamReadLock;
            readChunkAsync = async (offset, count, ct) =>
            {
                if (count <= 0)
                {
                    return ReadOnlyMemory<byte>.Empty;
                }

                var chunkBuffer = new byte[count];
                await readLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    content.Seek(initialPosition + offset, SeekOrigin.Begin);
                    await content.ReadExactlyAsync(chunkBuffer, ct).ConfigureAwait(false);
                }
                finally
                {
                    readLock.Release();
                }

                return chunkBuffer;
            };
        }
        else
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            var fullContent = buffer.ToArray();
            totalSize = fullContent.Length;
            readChunkAsync = (offset, count, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(
                    count <= 0 ? ReadOnlyMemory<byte>.Empty : new ReadOnlyMemory<byte>(fullContent, (int)offset, count));
        }

        try
        {
            // A broken replication pipeline leaves its planned locations unsuitable for commit.
            // Abort that upload and ask the Metadata leader for a fresh placement after failover detection.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var result = await UploadFileAttemptAsync(
                        path,
                        totalSize,
                        readChunkAsync,
                        baseVersion,
                        progress,
                        cancellationToken).ConfigureAwait(false);

                    if (isSeekable)
                    {
                        content.Seek(initialPosition + totalSize, SeekOrigin.Begin);
                    }

                    return result;
                }
                catch (PipelineWriteUnavailableException) when (attempt < 5 && !cancellationToken.IsCancellationRequested)
                {
                    progress?.Report((0, totalSize));
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
                catch (PipelineWriteUnavailableException ex)
                {
                    throw ex.Cause;
                }
            }
        }
        finally
        {
            streamReadLock?.Dispose();
        }
    }

    private async Task<CommitUploadResponse> UploadFileAttemptAsync(
        string path,
        long totalSize,
        Func<long, int, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> readChunkAsync,
        int baseVersion,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress,
        CancellationToken cancellationToken)
    {
        // Step 1: CreateUpload
        var createReqId = Guid.NewGuid().ToString("D");
        var createResponse = await SendAndReceiveAsync<CreateUpload, CreateUploadResponse>(
            createReqId,
            MessageType.CreateUpload,
            MessageType.CreateUploadResponse,
            session => new CreateUpload(createReqId, session!, path, totalSize, baseVersion),
            requiresSession: true,
            cancellationToken).ConfigureAwait(false);

        var uploadId = createResponse.UploadId;
        var chunkSize = createResponse.ChunkSize;
        var uploadChunks = createResponse.Chunks;
        var replicated = uploadChunks.Any(chunk => chunk.Servers.Count > 1);

        if (uploadChunks.Count == 0)
        {
            progress?.Report((0, 0));
        }

        // Step 2: Transfer chunks in parallel
        var checksums = new ChecksumInfo[uploadChunks.Count];
        long bytesTransferred = 0;
        var uploadProgressLock = new object();

        try
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount),
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(uploadChunks, parallelOptions, async (chunk, ct) =>
            {
                var offset = (long)chunk.Index * chunkSize;
                var count = (int)Math.Min((long)chunkSize, totalSize - offset);
                var chunkData = await readChunkAsync(offset, count, ct).ConfigureAwait(false);
                var expectedSha = Convert.ToHexStringLower(SHA256.HashData(chunkData.Span));

                var checksum = await WriteChunkToDataServerAsync(chunk, chunkData, expectedSha, ct).ConfigureAwait(false);
                checksums[chunk.Index] = checksum;

                lock (uploadProgressLock)
                {
                    bytesTransferred += count;
                    progress?.Report((bytesTransferred, totalSize));
                }
            }).ConfigureAwait(false);
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Unavailable && replicated && !cancellationToken.IsCancellationRequested)
        {
            await TryAbortUploadAsync(uploadId).ConfigureAwait(false);
            throw new PipelineWriteUnavailableException(ex);
        }
        catch
        {
            await TryAbortUploadAsync(uploadId).ConfigureAwait(false);
            throw;
        }

        // Step 3: CommitUpload
        try
        {
            var commitReqId = Guid.NewGuid().ToString("D");
            var commitResponse = await SendAndReceiveAsync<CommitUpload, CommitUploadResponse>(
                commitReqId,
                MessageType.CommitUpload,
                MessageType.CommitUploadResponse,
                session => new CommitUpload(commitReqId, session!, uploadId, new ValueList<ChecksumInfo>(checksums)),
                requiresSession: true,
                cancellationToken).ConfigureAwait(false);

            return commitResponse;
        }
        catch (DfsException ex) when (ex.Code is ErrorCode.Conflict or ErrorCode.AlreadyExists or ErrorCode.BadRequest or ErrorCode.Forbidden)
        {
            await TryAbortUploadAsync(uploadId).ConfigureAwait(false);
            throw;
        }
    }

    private sealed class PipelineWriteUnavailableException(DfsException cause) : Exception
    {
        public DfsException Cause { get; } = cause;
    }

    private async Task TryAbortUploadAsync(string uploadId)
    {
        try
        {
            var abortReqId = Guid.NewGuid().ToString("D");
            await SendAndReceiveAsync<AbortUpload, AbortUploadResponse>(
                abortReqId,
                MessageType.AbortUpload,
                MessageType.AbortUploadResponse,
                session => new AbortUpload(abortReqId, session!, uploadId),
                requiresSession: true,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<ChecksumInfo> WriteChunkToDataServerAsync(
        UploadChunk chunk,
        ReadOnlyMemory<byte> chunkData,
        string expectedSha,
        CancellationToken cancellationToken)
    {
        Exception? lastEx = null;
        // A replicated upload must use the ordered pipeline chosen by Metadata.
        // Retrying a different entry as a standalone write would leave some planned replicas unwritten.
        var candidates = chunk.Servers.Count > 1 ? chunk.Servers.Take(1) : chunk.Servers;
        foreach (var serverEndpoint in candidates)
        {
            try
            {
                using var client = new TcpClient { NoDelay = true };
                var (host, port) = ParseEndpoint(serverEndpoint);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_options.RequestTimeout);

                await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
                    _options.TlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

                var helloReqId = Guid.NewGuid().ToString("D");
                var hello = new Hello(helloReqId, ProtocolConstants.CurrentProtocolVersion, NodeType.Client);
                var helloRes = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
                if (helloRes.NodeType != NodeType.Data)
                {
                    throw new DfsException(ErrorCode.BadRequest, $"Expected Data node, got {helloRes.NodeType}.");
                }

                var writeReqId = Guid.NewGuid().ToString("D");
                var targets = chunk.Servers.Count > 1 ? new ValueList<string>(chunk.Servers.Skip(1)) : null;
                var header = new WriteChunk(writeReqId, chunk.ChunkId, chunk.Token, chunkData.Length, targets);
                await FrameCodec.WriteChunkFrameAsync(stream, MessageType.WriteChunk, header, chunkData, timeoutCts.Token).ConfigureAwait(false);

                var writeRes = await FrameCodec.ReadMessageAsync<WriteChunkResponse>(stream, MessageType.WriteChunkResponse, timeoutCts.Token).ConfigureAwait(false);
                if (writeRes is null)
                    throw new DfsException(ErrorCode.Unavailable, $"Data server '{serverEndpoint}' closed the connection without a WriteChunkResponse.");
                if (writeRes.RequestId != writeReqId)
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned a mismatched requestId.");
                if (writeRes.ChunkId != chunk.ChunkId)
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned a mismatched chunkId.");
                if (writeRes.Size != chunkData.Length)
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned a mismatched size.");
                if (!string.Equals(writeRes.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned a mismatched sha256.");

                return new ChecksumInfo(chunk.ChunkId, chunkData.Length, writeRes.Sha256);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastEx = ex;
            }
        }

        if (lastEx is DfsException dfsEx) throw dfsEx;
        throw new DfsException(ErrorCode.Unavailable, $"Failed to write chunk '{chunk.ChunkId}' to any data server: {lastEx?.Message}");
    }

    /// <inheritdoc />
    public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken cancellationToken = default) =>
        DownloadFileAsync(path, destination, version, progress: null, cancellationToken);

    /// <summary>Downloads a file version with optional transfer progress tracking.</summary>
    public async Task DownloadFileAsync(
        string path,
        Stream destination,
        int version,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(destination);

        // Step 1: Open
        var openResponse = await OpenForDownloadAsync(path, version, cancellationToken).ConfigureAwait(false);

        var totalSize = openResponse.Size;
        var chunks = openResponse.Chunks;

        if (chunks.Count == 0)
        {
            progress?.Report((0, 0));
            return;
        }

        var chunkOffsets = new long[chunks.Count];
        long runningOffset = 0;
        foreach (var orderedChunk in chunks.OrderBy(c => c.Index))
        {
            chunkOffsets[orderedChunk.Index] = runningOffset;
            runningOffset += orderedChunk.Size;
        }

        // Step 2: Download chunks in parallel (stream directly to seekable destinations, auto re-Open up to 1 time on TokenExpired/Unavailable)
        var isSeekable = destination.CanSeek;
        var initialPosition = isSeekable ? destination.Position : 0L;
        byte[][]? chunkBuffers = isSeekable ? null : new byte[chunks.Count][];
        long bytesDownloaded = 0;
        var downloadProgressLock = new object();
        using var destinationWriteLock = isSeekable ? new SemaphoreSlim(1, 1) : null;
        using var refreshLock = new SemaphoreSlim(1, 1);
        OpenResponse? refreshedOpen = null;
        Dictionary<int, OpenChunk>? refreshedChunksByIndex = null;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(chunks, parallelOptions, async (chunk, ct) =>
        {
            var currentOpen = openResponse;
            var currentChunk = chunk;
            var usedRefreshed = false;

            var existingRefreshedMap = Volatile.Read(ref refreshedChunksByIndex);
            var existingRefreshedOpen = Volatile.Read(ref refreshedOpen);
            if (existingRefreshedMap is not null &&
                existingRefreshedOpen is not null &&
                existingRefreshedMap.TryGetValue(chunk.Index, out var preRefreshedChunk))
            {
                currentOpen = existingRefreshedOpen;
                currentChunk = preRefreshedChunk;
                usedRefreshed = true;
            }

            byte[] data;
            try
            {
                data = await ReadChunkFromDataServerAsync(currentOpen.Item.Id, currentOpen.Version, currentChunk, ct).ConfigureAwait(false);
            }
            catch (DfsException ex) when (!usedRefreshed &&
                                          ex.Code is ErrorCode.TokenExpired or ErrorCode.Unavailable &&
                                          !ct.IsCancellationRequested)
            {
                await refreshLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (refreshedOpen is null)
                    {
                        var latestOpen = await OpenForDownloadAsync(path, openResponse.Version, ct).ConfigureAwait(false);
                        var map = latestOpen.Chunks.ToDictionary(c => c.Index);
                        Volatile.Write(ref refreshedOpen, latestOpen);
                        Volatile.Write(ref refreshedChunksByIndex, map);
                    }
                }
                finally
                {
                    refreshLock.Release();
                }

                var latest = Volatile.Read(ref refreshedOpen)!;
                var latestMap = Volatile.Read(ref refreshedChunksByIndex)!;
                if (!latestMap.TryGetValue(chunk.Index, out var refreshedChunk) ||
                    !string.Equals(refreshedChunk.ChunkId, chunk.ChunkId, StringComparison.Ordinal))
                {
                    throw;
                }

                data = await ReadChunkFromDataServerAsync(latest.Item.Id, latest.Version, refreshedChunk, ct).ConfigureAwait(false);
            }

            if (isSeekable)
            {
                await destinationWriteLock!.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    destination.Seek(initialPosition + chunkOffsets[chunk.Index], SeekOrigin.Begin);
                    await destination.WriteAsync(data, ct).ConfigureAwait(false);
                }
                finally
                {
                    destinationWriteLock.Release();
                }
            }
            else
            {
                chunkBuffers![chunk.Index] = data;
            }

            lock (downloadProgressLock)
            {
                bytesDownloaded += data.Length;
                progress?.Report((bytesDownloaded, totalSize));
            }
        }).ConfigureAwait(false);

        // Step 3: Finalize destination
        if (isSeekable)
        {
            destination.Seek(initialPosition + totalSize, SeekOrigin.Begin);
        }
        else
        {
            for (var i = 0; i < chunkBuffers!.Length; i++)
            {
                await destination.WriteAsync(chunkBuffers[i], cancellationToken).ConfigureAwait(false);
            }
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<OpenResponse> OpenForDownloadAsync(string path, int version, CancellationToken cancellationToken)
    {
        var openReqId = Guid.NewGuid().ToString("D");
        return SendAndReceiveAsync<Open, OpenResponse>(
            openReqId,
            MessageType.Open,
            MessageType.OpenResponse,
            session => new Open(openReqId, session!, path, version),
            requiresSession: true,
            cancellationToken);
    }

    private async Task<byte[]> ReadChunkFromDataServerAsync(
        string itemId,
        int version,
        OpenChunk chunk,
        CancellationToken cancellationToken)
    {
        Exception? lastEx = null;
        foreach (var serverEndpoint in chunk.Servers)
        {
            var checksumMismatch = false;
            try
            {
                using var client = new TcpClient { NoDelay = true };
                var (host, port) = ParseEndpoint(serverEndpoint);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_options.RequestTimeout);

                await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
                    _options.TlsCaCertificatePath, timeoutCts.Token).ConfigureAwait(false);

                var helloReqId = Guid.NewGuid().ToString("D");
                var hello = new Hello(helloReqId, ProtocolConstants.CurrentProtocolVersion, NodeType.Client);
                var helloRes = await HandshakeHandler.ClientHandshakeAsync(stream, hello, timeoutCts.Token).ConfigureAwait(false);
                if (helloRes.NodeType != NodeType.Data)
                {
                    throw new DfsException(ErrorCode.BadRequest, $"Expected Data node, got {helloRes.NodeType}.");
                }

                var readReqId = Guid.NewGuid().ToString("D");
                var request = new ReadChunk(readReqId, chunk.ChunkId, chunk.Token);
                await FrameCodec.WriteMessageAsync(stream, MessageType.ReadChunk, request, timeoutCts.Token).ConfigureAwait(false);

                var frame = await FrameCodec.ReadChunkFrameAsync<ReadChunkResponse>(stream, MessageType.ReadChunkResponse, timeoutCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    throw new DfsException(ErrorCode.Unavailable, $"Data server '{serverEndpoint}' closed the connection while reading chunk '{chunk.ChunkId}'.");
                }
                if (frame.Header.RequestId != readReqId || frame.Header.ChunkId != chunk.ChunkId)
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned invalid metadata for chunk '{chunk.ChunkId}'.");
                if (frame.Header.Size != chunk.Size || frame.ChunkBytes.Length != chunk.Size)
                {
                    checksumMismatch = true;
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned an invalid size for chunk '{chunk.ChunkId}'.");
                }

                var bytes = frame.ChunkBytes.ToArray();

                var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.Equals(actualSha, chunk.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(frame.Header.Sha256, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    checksumMismatch = true;
                    throw new DfsException(ErrorCode.Internal, $"Data server '{serverEndpoint}' returned a checksum mismatch for chunk '{chunk.ChunkId}'.");
                }

                return bytes;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastEx = ex;
                if (ex is not DfsException { Code: ErrorCode.TokenInvalid or ErrorCode.TokenExpired or ErrorCode.BadRequest })
                    await TryReportBadReplicaAsync(itemId, version, chunk.ChunkId, serverEndpoint,
                        checksumMismatch ? "ChecksumMismatch" : "Unavailable", cancellationToken).ConfigureAwait(false);
                if (ex is DfsException { Code: ErrorCode.TokenExpired })
                    break;
            }
        }

        if (lastEx is DfsException dfsEx) throw dfsEx;
        throw new DfsException(ErrorCode.Unavailable, $"Failed to read chunk '{chunk.ChunkId}' from any data server: {lastEx?.Message}");
    }

    private async Task TryReportBadReplicaAsync(
        string itemId, int version, string chunkId, string server, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var requestId = Guid.NewGuid().ToString("D");
            await SendAndReceiveAsync<ReportBadReplica, ReportBadReplicaResponse>(
                requestId, MessageType.ReportBadReplica, MessageType.ReportBadReplicaResponse,
                session => new ReportBadReplica(requestId, session!, itemId, version, chunkId, server, reason),
                requiresSession: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Reporting must not prevent a healthy replica from serving the read.
        }
    }

    /// <inheritdoc />
    public async Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateUser, CreateUserResponse>(requestId,
            MessageType.CreateUser, MessageType.CreateUserResponse,
            session => new CreateUser(requestId, session!, username, password), true, cancellationToken).ConfigureAwait(false);
        return response.User;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListUsers, ListUsersResponse>(requestId,
            MessageType.ListUsers, MessageType.ListUsersResponse,
            session => new ListUsers(requestId, session!), true, cancellationToken).ConfigureAwait(false);
        return response.Users;
    }

    /// <inheritdoc />
    public async Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<SetUserDisabled, SetUserDisabledResponse>(requestId,
            MessageType.SetUserDisabled, MessageType.SetUserDisabledResponse,
            session => new SetUserDisabled(requestId, session!, userId, disabled), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ResetPasswordAsync(string userId, string newPassword, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<ResetPassword, ResetPasswordResponse>(requestId,
            MessageType.ResetPassword, MessageType.ResetPasswordResponse,
            session => new ResetPassword(requestId, session!, userId, newPassword), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <inheritdoc />
    public async Task<UserRef> RegisterAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<RegisterUser, RegisterUserResponse>(requestId,
            MessageType.RegisterUser, MessageType.RegisterUserResponse,
            _ => new RegisterUser(requestId, username, password), false, cancellationToken).ConfigureAwait(false);
        return response.User;
    }

    /// <inheritdoc />
    public async Task<long> UpdateWorkspaceQuotaAsync(string userId, long quotaLimitBytes, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<UpdateWorkspaceQuota, UpdateWorkspaceQuotaResponse>(requestId,
            MessageType.UpdateWorkspaceQuota, MessageType.UpdateWorkspaceQuotaResponse,
            session => new UpdateWorkspaceQuota(requestId, session!, userId, quotaLimitBytes), true, cancellationToken).ConfigureAwait(false);
        return response.QuotaLimitBytes;
    }

    public async Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateOrganization, CreateOrganizationResponse>(requestId,
            MessageType.CreateOrganization, MessageType.CreateOrganizationResponse,
            session => new CreateOrganization(requestId, session!, name, slug), true, cancellationToken).ConfigureAwait(false);
        return response.Organization;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListOrganizations, ListOrganizationsResponse>(requestId,
            MessageType.ListOrganizations, MessageType.ListOrganizationsResponse,
            session => new ListOrganizations(requestId, session!), true, cancellationToken).ConfigureAwait(false);
        return response.Organizations;
    }

    /// <inheritdoc />
    public async Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<DeleteOrganization, DeleteOrganizationResponse>(requestId,
            MessageType.DeleteOrganization, MessageType.DeleteOrganizationResponse,
            session => new DeleteOrganization(requestId, session!, organizationId), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<SetOrganizationMember, SetOrganizationMemberResponse>(requestId,
            MessageType.SetOrganizationMember, MessageType.SetOrganizationMemberResponse,
            session => new SetOrganizationMember(requestId, session!, organizationId, userId, member), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateGroup, CreateGroupResponse>(requestId,
            MessageType.CreateGroup, MessageType.CreateGroupResponse,
            session => new CreateGroup(requestId, session!, name), true, cancellationToken).ConfigureAwait(false);
        return response.Group;
    }

    /// <inheritdoc />
    public async Task<GroupInfo> CreateOrganizationGroupAsync(string name, string organizationId, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateGroup, CreateGroupResponse>(requestId,
            MessageType.CreateGroup, MessageType.CreateGroupResponse,
            session => new CreateGroup(requestId, session!, name, organizationId), true, cancellationToken).ConfigureAwait(false);
        return response.Group;
    }

    /// <inheritdoc />
    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<DeleteGroup, DeleteGroupResponse>(requestId,
            MessageType.DeleteGroup, MessageType.DeleteGroupResponse,
            session => new DeleteGroup(requestId, session!, groupId), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListGroups, ListGroupsResponse>(requestId,
            MessageType.ListGroups, MessageType.ListGroupsResponse,
            session => new ListGroups(requestId, session!), true, cancellationToken).ConfigureAwait(false);
        return response.Groups;
    }

    /// <inheritdoc />
    public async Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<SetGroupMember, SetGroupMemberResponse>(requestId,
            MessageType.SetGroupMember, MessageType.SetGroupMemberResponse,
            session => new SetGroupMember(requestId, session!, groupId, userId, member), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(permissions);
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateRole, CreateRoleResponse>(
            requestId, MessageType.CreateRole, MessageType.CreateRoleResponse,
            session => new CreateRole(requestId, session!, name, scope, new ValueList<string>(permissions)),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Role;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListRoles, ListRolesResponse>(
            requestId, MessageType.ListRoles, MessageType.ListRolesResponse,
            session => new ListRoles(requestId, session!),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Roles;
    }

    /// <inheritdoc />
    public async Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(permissions);
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<UpdateRole, UpdateRoleResponse>(
            requestId, MessageType.UpdateRole, MessageType.UpdateRoleResponse,
            session => new UpdateRole(requestId, session!, roleId, new ValueList<string>(permissions)),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Role;
    }

    /// <inheritdoc />
    public async Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<CreateGrant, CreateGrantResponse>(requestId,
            MessageType.CreateGrant, MessageType.CreateGrantResponse,
            session => new CreateGrant(requestId, session!, roleId, subjectType, subjectId, path), true, cancellationToken).ConfigureAwait(false);
        return response.Grant;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListGrants, ListGrantsResponse>(requestId,
            MessageType.ListGrants, MessageType.ListGrantsResponse,
            session => new ListGrants(requestId, session!, path, subjectId), true, cancellationToken).ConfigureAwait(false);
        return response.Grants;
    }

    /// <inheritdoc />
    public async Task RevokeGrantAsync(string grantId, CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await SendAndReceiveAsync<RevokeGrant, RevokeGrantResponse>(requestId,
            MessageType.RevokeGrant, MessageType.RevokeGrantResponse,
            session => new RevokeGrant(requestId, session!, grantId), true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListAudit, ListAuditResponse>(
            requestId, MessageType.ListAudit, MessageType.ListAuditResponse,
            session => new ListAudit(requestId, session!, from, to, userId, limit),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Entries;
    }

    /// <inheritdoc />
    public async Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<GetWorkspaceInfo, GetWorkspaceInfoResponse>(
            requestId, MessageType.GetWorkspaceInfo, MessageType.GetWorkspaceInfoResponse,
            session => new GetWorkspaceInfo(requestId, session!),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Workspace;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        var response = await SendAndReceiveAsync<ListSharedWithMe, ListSharedWithMeResponse>(
            requestId, MessageType.ListSharedWithMe, MessageType.ListSharedWithMeResponse,
            session => new ListSharedWithMe(requestId, session!),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
        return response.Items;
    }

    /// <inheritdoc />
    public async Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var requestId = Guid.NewGuid().ToString("D");
        return await SendAndReceiveAsync<ListShareTargets, ListShareTargetsResponse>(
            requestId, MessageType.ListShareTargets, MessageType.ListShareTargetsResponse,
            session => new ListShareTargets(requestId, session!),
            requiresSession: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureConnectedInternalAsync(CancellationToken cancellationToken)
    {
        if (IsConnected)
        {
            return;
        }

        await ConnectInternalAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnsureLoggedInLocked()
    {
        lock (_sessionLock)
        {
            CheckSessionExpiryLocked();

            if (_sessionExpired)
            {
                throw new DfsException(ErrorCode.Unauthorized, "Session has expired.");
            }

            if (_session is null)
            {
                throw new DfsException(ErrorCode.Unauthorized, "Client is not logged in.");
            }
        }
    }

    private void CheckSessionExpiryLocked()
    {
        if (_session is not null && _sessionExpiresAt.HasValue && _sessionExpiresAt.Value <= DateTime.UtcNow)
        {
            ClearSessionLocked(expired: true);
        }
    }

    private void ClearSessionLocked(bool expired = false)
    {
        _session = null;
        _currentUser = null;
        _systemRoles = null;
        _permissions = null;
        _sessionExpiresAt = null;
        _sessionExpired = expired;
    }

    private async Task<TRes> SendAndReceiveAsync<TReq, TRes>(
        string requestId,
        MessageType requestType,
        MessageType expectedResponseType,
        Func<string?, TReq> requestFactory,
        bool requiresSession,
        CancellationToken cancellationToken,
        TRes? responseWhenSessionMissing = null)
        where TReq : class
        where TRes : class
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(_options.RequestTimeout);
        var token = linkedCts.Token;

        await _streamLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (requiresSession)
            {
                EnsureLoggedInLocked();
            }

            string? session;
            lock (_sessionLock)
            {
                CheckSessionExpiryLocked();
                session = _session;
            }

            if (session is null && responseWhenSessionMissing is not null)
            {
                return responseWhenSessionMissing;
            }

            var request = requestFactory(session);
            var rejectedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            RawFrame rawFrame;
            while (true)
            {
                await EnsureConnectedInternalAsync(token).ConfigureAwait(false);

                try
                {
                    await FrameCodec.WriteMessageAsync(_stream!, requestType, request, token).ConfigureAwait(false);
                }
                catch (Exception ex) when ((ex is IOException or SocketException) && !token.IsCancellationRequested)
                {
                    if (await TryFailoverOnDisconnectAsync(rejectedEndpoints, token).ConfigureAwait(false))
                    {
                        continue;
                    }
                    throw;
                }
                catch
                {
                    DisconnectInternal();
                    throw;
                }

                RawFrame? receivedFrame;
                try
                {
                    receivedFrame = await FrameCodec.ReadRawFrameAsync(_stream!, token).ConfigureAwait(false);
                }
                catch (Exception ex) when ((ex is IOException or SocketException) && !token.IsCancellationRequested)
                {
                    if (await TryFailoverOnDisconnectAsync(rejectedEndpoints, token).ConfigureAwait(false))
                    {
                        continue;
                    }
                    throw;
                }
                catch
                {
                    DisconnectInternal();
                    throw;
                }

                if (receivedFrame is null)
                {
                    if (await TryFailoverOnDisconnectAsync(rejectedEndpoints, token).ConfigureAwait(false))
                    {
                        continue;
                    }
                    throw new DfsException(ErrorCode.Unavailable, "Connection closed by metadata server (EOF).");
                }

                if (receivedFrame.Type != MessageType.Error)
                {
                    rawFrame = receivedFrame;
                    break;
                }

                ErrorResponse error;
                try
                {
                    error = FrameSerialization.DeserializeJson<ErrorResponse>(receivedFrame.Payload);
                }
                catch
                {
                    DisconnectInternal();
                    throw;
                }

                if (error.Code == ErrorCode.NotLeader)
                {
                    rejectedEndpoints.Add(_connectedEndpoint!);
                    if (rejectedEndpoints.Count >= Math.Max(3, _endpoints.Count * 2))
                    {
                        DisconnectInternal();
                        throw new DfsException(error.Code, error.Message, error.Details);
                    }

                    var candidates = new List<string>();
                    if (error.Details is not null &&
                        error.Details.TryGetValue("leader", out var leaderValue) &&
                        leaderValue.ValueKind == JsonValueKind.String)
                    {
                        var leader = leaderValue.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(leader) && !rejectedEndpoints.Contains(leader))
                        {
                            try
                            {
                                ParseEndpoint(leader);
                                candidates.Add(leader);
                            }
                            catch (ArgumentException)
                            {
                                // An invalid hint must not prevent trying configured endpoints.
                            }
                        }
                    }

                    candidates.AddRange(_endpoints.Select(endpoint => endpoint?.Trim() ?? string.Empty)
                        .Where(endpoint => !rejectedEndpoints.Contains(endpoint) &&
                            !candidates.Contains(endpoint, StringComparer.OrdinalIgnoreCase)));
                    DisconnectInternal();
                    if (candidates.Count == 0)
                    {
                        throw new DfsException(error.Code, error.Message, error.Details);
                    }

                    await ConnectInternalAsync(token, candidates, rejectedEndpoints).ConfigureAwait(false);
                    continue;
                }

                if (requiresSession && error.Code == ErrorCode.Unauthorized)
                {
                    lock (_sessionLock)
                    {
                        ClearSessionLocked(expired: true);
                    }
                }

                throw new DfsException(error.Code, error.Message, error.Details);
            }

            if (rawFrame.Type != expectedResponseType)
            {
                DisconnectInternal();
                throw new DfsException(
                    ErrorCode.BadRequest,
                    $"Expected response type {expectedResponseType} (0x{(byte)expectedResponseType:X2}) but received {rawFrame.Type} (0x{(byte)rawFrame.Type:X2}).");
            }

            var respRequestId = ExtractRequestId(rawFrame.Payload);
            if (respRequestId is not null && respRequestId != requestId)
            {
                DisconnectInternal();
                throw new DfsException(
                    ErrorCode.BadRequest,
                    $"RequestId mismatch: expected '{requestId}' but received '{respRequestId}'.");
            }

            TRes response;
            try
            {
                response = FrameSerialization.DeserializeJson<TRes>(rawFrame.Payload);
            }
            catch
            {
                DisconnectInternal();
                throw;
            }

            if (response is LoginResponse loginRes)
            {
                lock (_sessionLock)
                {
                    _session = loginRes.Session;
                    _currentUser = loginRes.User;
                    _systemRoles = loginRes.SystemRoles;
                    _permissions = loginRes.Permissions;
                    _sessionExpiresAt = loginRes.ExpiresAt;
                    _sessionExpired = false;
                }
            }

            return response;
        }
        catch (DfsException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            DisconnectInternal();
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            throw new DfsException(ErrorCode.Unavailable, "Request to metadata server timed out.");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            DisconnectInternal();
            throw new DfsException(ErrorCode.Unavailable, "Network error communicating with metadata server: " + ex.Message);
        }
        finally
        {
            if (requestType == MessageType.Logout)
            {
                lock (_sessionLock)
                {
                    ClearSessionLocked(expired: false);
                }
            }

            ReleaseStreamLockSafe();
        }
    }

    private static string? ExtractRequestId(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("requestId", out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }

                if (doc.RootElement.TryGetProperty("RequestId", out prop) && prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private async Task<bool> TryFailoverOnDisconnectAsync(HashSet<string> rejectedEndpoints, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_connectedEndpoint))
        {
            rejectedEndpoints.Add(_connectedEndpoint);
        }

        var candidates = _endpoints
            .Select(endpoint => endpoint?.Trim() ?? string.Empty)
            .Where(endpoint => !string.IsNullOrEmpty(endpoint) && !rejectedEndpoints.Contains(endpoint))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        DisconnectInternal();
        if (candidates.Count == 0)
        {
            return false;
        }

        await ConnectInternalAsync(cancellationToken, candidates, rejectedEndpoints).ConfigureAwait(false);
        return true;
    }

    private void ReleaseStreamLockSafe()
    {
        try
        {
            _streamLock.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DisconnectInternal()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        var tcp = Interlocked.Exchange(ref _tcpClient, null);
        _connectedEndpoint = null;
        _connectedNodeId = null;

        try
        {
            stream?.Dispose();
        }
        catch
        {
        }

        try
        {
            tcp?.Dispose();
        }
        catch
        {
        }
    }

    private static bool IsSocketConnected(TcpClient? client)
    {
        if (client is null || !client.Connected)
        {
            return false;
        }

        try
        {
            var socket = client.Client;
            if (socket is null || !socket.Connected)
            {
                return false;
            }

            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch
        {
            return false;
        }
    }

    public static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("Endpoint cannot be null or empty.", nameof(endpoint));
        }

        endpoint = endpoint.Trim();

        string host;
        int port;

        if (endpoint.StartsWith('['))
        {
            var closingBracket = endpoint.IndexOf(']');
            if (closingBracket < 0 || closingBracket + 2 >= endpoint.Length || endpoint[closingBracket + 1] != ':')
            {
                throw new ArgumentException($"Invalid IPv6 endpoint format '{endpoint}'.", nameof(endpoint));
            }

            host = endpoint.Substring(1, closingBracket - 1).Trim();
            if (string.IsNullOrEmpty(host))
            {
                throw new ArgumentException($"IPv6 host cannot be empty in endpoint '{endpoint}'.", nameof(endpoint));
            }

            if (!int.TryParse(endpoint.Substring(closingBracket + 2), out port) || port is < 1 or > 65535)
            {
                throw new ArgumentException($"Invalid port in endpoint '{endpoint}'. Port must be between 1 and 65535.", nameof(endpoint));
            }

            return (host, port);
        }

        var colonIdx = endpoint.LastIndexOf(':');
        if (colonIdx <= 0 || colonIdx >= endpoint.Length - 1)
        {
            throw new ArgumentException($"Invalid endpoint format '{endpoint}'. Expected 'host:port'.", nameof(endpoint));
        }

        host = endpoint.Substring(0, colonIdx).Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException($"Host cannot be empty in endpoint '{endpoint}'.", nameof(endpoint));
        }

        if (!int.TryParse(endpoint.Substring(colonIdx + 1), out port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"Invalid port in endpoint '{endpoint}'. Port must be between 1 and 65535.", nameof(endpoint));
        }

        return (host, port);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        Dispose(false);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing)
        {
            DisconnectInternal();
            _streamLock.Dispose();
        }
    }

    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is not null)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        DisconnectInternal();
        _streamLock.Dispose();
    }
}
