using System.Text.Json;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CommandAbortUpload = Dfs.Shared.Commands.AbortUpload;
using CommitUploadRequest = Dfs.Shared.Messages.CommitUpload;
using AbortUploadRequest = Dfs.Shared.Messages.AbortUpload;

namespace Dfs.MetadataServer.Handlers;

/// <summary>
/// Handles CreateUpload, CommitUpload, AbortUpload, and Open protocol requests
/// against <see cref="IMetadataStore"/>.
/// </summary>
public sealed class TransferHandler
{
    private readonly IMetadataStore _store;
    private readonly IAuthorizer? _authorizer;
    private readonly DataTokenSigner _tokenSigner;
    private readonly TimeProvider _timeProvider;
    private readonly int _defaultChunkSize;
    private readonly long _maxFileSize;
    private readonly int _keepVersions;
    private readonly int _replicationFactor;
    private readonly bool _allowSameHostReplicas;
    private readonly ChunkGarbageCollector? _garbageCollector;
    private readonly Action? _onRepairNeeded;
    private readonly Func<IReadOnlyDictionary<string, long>>? _getInFlightReservedBytesByServer;

    /// <summary>
    /// Initializes a new instance of <see cref="TransferHandler"/>.
    /// </summary>
    public TransferHandler(
        IMetadataStore store,
        DataTokenSigner tokenSigner,
        IAuthorizer? authorizer = null,
        TimeProvider? timeProvider = null,
        int defaultChunkSize = 4 * 1024 * 1024,
        long maxFileSize = 2L * 1024 * 1024 * 1024,
        int keepVersions = 5,
        ChunkGarbageCollector? garbageCollector = null,
        int replicationFactor = Dfs.MetadataServer.Config.MetadataServerConfig.DefaultReplicationFactor,
        bool allowSameHostReplicas = Dfs.MetadataServer.Config.MetadataServerConfig.DefaultAllowSameHostReplicas,
        Action? onRepairNeeded = null,
        Func<IReadOnlyDictionary<string, long>>? getInFlightReservedBytesByServer = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tokenSigner = tokenSigner ?? throw new ArgumentNullException(nameof(tokenSigner));
        _authorizer = authorizer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultChunkSize = defaultChunkSize;
        _maxFileSize = maxFileSize;
        _keepVersions = keepVersions;
        if (replicationFactor < 1) throw new ArgumentOutOfRangeException(nameof(replicationFactor));
        _replicationFactor = replicationFactor;
        _allowSameHostReplicas = allowSameHostReplicas;
        _garbageCollector = garbageCollector;
        _onRepairNeeded = onRepairNeeded;
        _getInFlightReservedBytesByServer = getInFlightReservedBytesByServer;
    }

    /// <summary>Returns true when the message type is handled by this handler.</summary>
    public static bool CanHandle(MessageType type) => type is
        MessageType.CreateUpload or
        MessageType.CommitUpload or
        MessageType.AbortUpload or
        MessageType.Open or
        MessageType.ReportBadReplica or
        MessageType.ReplicationStatus;

    /// <summary>Dispatches a transfer frame and returns the encoded response.</summary>
    public async Task<RawFrame> HandleAsync(RawFrame frame, CancellationToken cancellationToken = default)
    {
        switch (frame.Type)
        {
            case MessageType.CreateUpload:
            {
                var req = FrameSerialization.DeserializeJson<CreateUpload>(frame.Payload);
                var res = await CreateUploadAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.CreateUploadResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.CommitUpload:
            {
                var req = FrameSerialization.DeserializeJson<CommitUploadRequest>(frame.Payload);
                var res = await CommitUploadAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.CommitUploadResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.AbortUpload:
            {
                var req = FrameSerialization.DeserializeJson<AbortUploadRequest>(frame.Payload);
                var res = await AbortUploadAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.AbortUploadResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.Open:
            {
                var req = FrameSerialization.DeserializeJson<Open>(frame.Payload);
                var res = await OpenAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.OpenResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.ReportBadReplica:
            {
                var req = FrameSerialization.DeserializeJson<ReportBadReplica>(frame.Payload);
                var res = await ReportBadReplicaAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.ReportBadReplicaResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.ReplicationStatus:
            {
                var req = FrameSerialization.DeserializeJson<ReplicationStatus>(frame.Payload);
                var res = await GetReplicationStatusAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.ReplicationStatusResponse, FrameSerialization.SerializeJson(res));
            }
            default:
                throw new DfsException(ErrorCode.BadRequest, $"Unsupported transfer message type {frame.Type}.");
        }
    }

    /// <summary>Records a client's failed replica read on the Metadata leader.</summary>
    public async Task<ReportBadReplicaResponse> ReportBadReplicaAsync(ReportBadReplica request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.ItemId) || request.Version < 1 ||
            string.IsNullOrWhiteSpace(request.ChunkId) || string.IsNullOrWhiteSpace(request.Server) ||
            request.Reason is not ("Unavailable" or "ChecksumMismatch"))
            throw new DfsException(ErrorCode.BadRequest, "Invalid replica report.");

        var item = await _store.FindItemByIdAsync(request.ItemId, cancellationToken).ConfigureAwait(false);
        if (item is null || item.Kind != ItemKind.File)
            throw new DfsException(ErrorCode.NotFound, "Reported file does not exist.");
        await AuthorizeAsync(userId, Permission.FileRead, item.Id, cancellationToken).ConfigureAwait(false);
        var chunks = await _store.GetVersionChunksAsync(item.Id, request.Version, cancellationToken).ConfigureAwait(false);
        if (!chunks.Any(chunk => chunk.ChunkId == request.ChunkId && chunk.Servers.Contains(request.Server)))
            throw new DfsException(ErrorCode.BadRequest, "Reported replica is not part of the file version.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var result = await _store.SubmitAsync(new RecordAudit(userId, nameof(MessageType.ReportBadReplica),
            $"{request.ChunkId}@{request.Server}:{request.Reason}", true,
            now), cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? "Failed to record replica report.", result.Details);

        if (string.Equals(request.Reason, "ChecksumMismatch", StringComparison.Ordinal))
        {
            var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
            var badNode = allServers.FirstOrDefault(s =>
                string.Equals(s.Address, request.Server, StringComparison.OrdinalIgnoreCase));
            var aliveAddresses = new HashSet<string>(
                allServers.Where(s => s.Status == DataServerStatus.Alive).Select(s => s.Address),
                StringComparer.OrdinalIgnoreCase);
            var reportedChunk = chunks.First(c => c.ChunkId == request.ChunkId);
            var hasOtherAliveReplica = reportedChunk.Servers.Any(addr =>
                !string.Equals(addr, request.Server, StringComparison.OrdinalIgnoreCase) &&
                aliveAddresses.Contains(addr));

            if (badNode is not null && hasOtherAliveReplica)
            {
                var removeResult = await _store.SubmitAsync(
                    new RemoveChunkLocation(badNode.NodeId, request.ChunkId, now),
                    cancellationToken).ConfigureAwait(false);
                if (removeResult.Success)
                {
                    _garbageCollector?.Enqueue(request.Server, request.ChunkId);
                    _onRepairNeeded?.Invoke();
                }
            }
        }

        return new ReportBadReplicaResponse(request.RequestId);
    }

    /// <summary>Handles CreateUpload: allocates chunks on alive data servers and returns write tokens.</summary>
    public async Task<CreateUploadResponse> CreateUploadAsync(CreateUpload request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);

        if (!NamespacePath.TryParseAbsolute(request.Path, out var segments) || segments.Length == 0)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid file path '{request.Path}'.");
        }

        if (request.Size < 0)
        {
            throw new DfsException(ErrorCode.BadRequest, "Size cannot be negative.");
        }

        if (request.Size > _maxFileSize)
        {
            throw new DfsException(ErrorCode.BadRequest, $"File size exceeds limit of {_maxFileSize} bytes.");
        }

        if (request.BaseVersion < 0)
        {
            throw new DfsException(ErrorCode.BadRequest, "BaseVersion cannot be negative.");
        }

        var normalizedPath = "/" + string.Join('/', segments);
        var existingItem = await _store.FindItemByPathAsync(normalizedPath, cancellationToken).ConfigureAwait(false);

        string itemId;
        string parentId;
        string fileName = segments[^1];

        if (existingItem is not null)
        {
            await AuthorizeAsync(userId, Permission.FileWrite, existingItem.Id, cancellationToken).ConfigureAwait(false);

            if (existingItem.Kind != ItemKind.File)
            {
                throw new DfsException(ErrorCode.BadRequest, $"Path '{normalizedPath}' is a folder.");
            }

            if (existingItem.CurrentVersion != request.BaseVersion)
            {
                throw new DfsException(ErrorCode.Conflict, $"BaseVersion {request.BaseVersion} does not match current version {existingItem.CurrentVersion}.", VersionDetails(existingItem.CurrentVersion));
            }

            itemId = existingItem.Id;

            var parentPath = segments.Length == 1 ? "/" : "/" + string.Join('/', segments[..^1]);
            parentId = parentPath == "/" ? SqliteMetadataState.RootId : (await _store.FindItemByPathAsync(parentPath, cancellationToken).ConfigureAwait(false))?.Id ?? SqliteMetadataState.RootId;
        }
        else
        {
            var parentPath = segments.Length == 1 ? "/" : "/" + string.Join('/', segments[..^1]);
            var parent = await AuthorizationPathResolver.ResolveParentForCreateAuthorizedAsync(
                _store, _authorizer!, userId, parentPath, Permission.ItemCreate, cancellationToken).ConfigureAwait(false);
            parentId = parent?.Id ?? SqliteMetadataState.RootId;

            if (request.BaseVersion != 0)
            {
                throw new DfsException(ErrorCode.Conflict, "BaseVersion must be 0 for a new file.", VersionDetails(0));
            }

            itemId = Guid.NewGuid().ToString("D");
        }

        if (parentId != SqliteMetadataState.RootId)
        {
            var ws = await _store.FindWorkspaceByItemIdAsync(parentId, cancellationToken).ConfigureAwait(false);
            if (ws is not null)
            {
                var pendingBytes = await _store.GetWorkspacePendingBytesAsync(ws.UserId, cancellationToken).ConfigureAwait(false);
                if (ws.QuotaLimitBytes - ws.UsedBytes - pendingBytes < request.Size)
                {
                    throw new DfsException(
                        ErrorCode.QuotaExceeded,
                        $"Workspace storage quota exceeded ({ws.UsedBytes + pendingBytes + request.Size} > {ws.QuotaLimitBytes} bytes).");
                }
            }
        }

        // Data Server Allocation ("Chọn Data Server theo chỗ trống", tối đa 1 bản sao / laptop)
        var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
        var aliveServers = ChunkPlacement.GetAliveServers(allServers);
        if (ChunkPlacement.CountDistinctDomains(aliveServers, _allowSameHostReplicas) < _replicationFactor)
        {
            throw new DfsException(
                ErrorCode.Unavailable,
                $"Replication factor {_replicationFactor} requires {_replicationFactor} alive data servers on distinct hosts.");
        }

        var chunkCount = request.Size == 0 ? 0 : (int)Math.Ceiling((double)request.Size / _defaultChunkSize);
        var serverFreeMap = aliveServers.ToDictionary(s => s.Address, s => s.FreeBytes, StringComparer.OrdinalIgnoreCase);
        var reservedByServer = _getInFlightReservedBytesByServer?.Invoke()
            ?? (_store is Dfs.MetadataServer.Store.MetadataStore concreteStore ? concreteStore.GetInFlightReservedBytesByServer() : null);
        if (reservedByServer is not null)
        {
            foreach (var (serverAddress, reservedBytes) in reservedByServer)
            {
                if (serverFreeMap.TryGetValue(serverAddress, out var free))
                {
                    serverFreeMap[serverAddress] = Math.Max(0L, free - reservedBytes);
                }
            }
        }

        var plannedChunks = new List<PlannedChunk>(chunkCount);
        var uploadChunks = new List<UploadChunk>(chunkCount);

        for (var i = 0; i < chunkCount; i++)
        {
            var chunkBytes = (int)Math.Min((long)_defaultChunkSize, request.Size - (long)i * _defaultChunkSize);
            var selectedServers = ChunkPlacement.SelectReplicas(
                aliveServers,
                serverFreeMap,
                chunkBytes,
                _replicationFactor,
                _allowSameHostReplicas);
            if (selectedServers.Length < _replicationFactor)
            {
                throw new DfsException(ErrorCode.Unavailable, "Insufficient storage capacity on distinct hosts for replication.");
            }

            foreach (var server in selectedServers)
                serverFreeMap[server] -= chunkBytes;

            var chunkId = $"c-{Guid.NewGuid():N}";
            var token = _tokenSigner.Sign(userId, chunkId, "w");
            var serversList = new ValueList<string>(selectedServers);

            plannedChunks.Add(new PlannedChunk(i, chunkId, serversList));
            uploadChunks.Add(new UploadChunk(i, chunkId, serversList, token));
        }

        var uploadId = $"up-{Guid.NewGuid():N}";
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var cmd = new CommandBeginUpload(
            uploadId,
            itemId,
            parentId,
            fileName,
            userId,
            request.Size,
            request.BaseVersion,
            _defaultChunkSize,
            new ValueList<PlannedChunk>(plannedChunks),
            now);

        var result = await _store.SubmitAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new DfsException(result.Error ?? ErrorCode.BadRequest, result.Message ?? "Failed to begin upload.", result.Details);
        }

        return new CreateUploadResponse(request.RequestId, uploadId, _defaultChunkSize, new ValueList<UploadChunk>(uploadChunks));
    }

    /// <summary>Handles CommitUpload: verifies checksums, updates file version, and stores chunk metadata.</summary>
    public async Task<CommitUploadResponse> CommitUploadAsync(CommitUploadRequest request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.UploadId))
        {
            throw new DfsException(ErrorCode.BadRequest, "UploadId is required.");
        }

        var upload = await _store.FindUploadAsync(request.UploadId, cancellationToken).ConfigureAwait(false);
        if (upload is null)
        {
            throw new DfsException(ErrorCode.NotFound, $"Upload '{request.UploadId}' not found.");
        }

        var existingItem = await _store.FindItemByIdAsync(upload.ItemId, cancellationToken).ConfigureAwait(false);
        if (existingItem is not null)
        {
            await AuthorizeAsync(userId, Permission.FileWrite, existingItem.Id, cancellationToken).ConfigureAwait(false);
            if (existingItem.CurrentVersion != upload.BaseVersion)
            {
                throw new DfsException(ErrorCode.Conflict, $"File version has changed to {existingItem.CurrentVersion}.", VersionDetails(existingItem.CurrentVersion));
            }
        }
        else
        {
            if (upload.BaseVersion != 0)
            {
                throw new DfsException(ErrorCode.Conflict, "File does not exist.", VersionDetails(0));
            }

            if (upload.ParentId != SqliteMetadataState.RootId)
            {
                var parent = await _store.FindItemByIdAsync(upload.ParentId, cancellationToken).ConfigureAwait(false);
                if (parent is null)
                {
                    throw new DfsException(ErrorCode.NotFound, "Parent folder no longer exists.");
                }
            }
            await AuthorizeAsync(userId, Permission.ItemCreate, upload.ParentId, cancellationToken).ConfigureAwait(false);
        }

        List<ChunkRecord>? prunableChunks = null;
        var maxPruneVersion = _keepVersions > 0 ? (upload.BaseVersion + 1) - _keepVersions : 0;
        if (_garbageCollector is not null && existingItem is not null && maxPruneVersion >= 1)
        {
            var versions = await _store.ListVersionsAsync(upload.ItemId, cancellationToken).ConfigureAwait(false);
            foreach (var ver in versions)
            {
                if (ver.Version <= maxPruneVersion)
                {
                    var chunks = await _store.GetVersionChunksAsync(upload.ItemId, ver.Version, cancellationToken).ConfigureAwait(false);
                    if (chunks.Count > 0)
                    {
                        prunableChunks ??= new List<ChunkRecord>();
                        prunableChunks.AddRange(chunks);
                    }
                }
            }
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cmd = new CommandCommitUpload(request.UploadId, request.Checksums, KeepVersions: _keepVersions, now);

        var result = await _store.SubmitAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new DfsException(result.Error ?? ErrorCode.BadRequest, result.Message ?? "Failed to commit upload.", result.Details);
        }

        if (prunableChunks is { Count: > 0 })
        {
            _garbageCollector!.EnqueueChunks(prunableChunks);
        }

        var item = await _store.FindItemByIdAsync(upload.ItemId, cancellationToken).ConfigureAwait(false)
            ?? throw new DfsException(ErrorCode.Internal, "Committed file could not be retrieved.");

        return new CommitUploadResponse(request.RequestId, item, item.CurrentVersion);
    }

    /// <summary>Handles AbortUpload: drops in-flight upload record.</summary>
    public async Task<AbortUploadResponse> AbortUploadAsync(AbortUploadRequest request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.UploadId))
        {
            throw new DfsException(ErrorCode.BadRequest, "UploadId is required.");
        }

        var upload = await _store.FindUploadAsync(request.UploadId, cancellationToken).ConfigureAwait(false);
        if (upload is null)
        {
            throw new DfsException(ErrorCode.NotFound, $"Upload '{request.UploadId}' not found.");
        }

        if (upload.CreatedBy != userId)
        {
            await AuthorizeAsync(userId, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cmd = new CommandAbortUpload(request.UploadId, now);

        var result = await _store.SubmitAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new DfsException(result.Error ?? ErrorCode.BadRequest, result.Message ?? "Failed to abort upload.", result.Details);
        }

        _garbageCollector?.EnqueuePlannedChunks(upload.Chunks);

        return new AbortUploadResponse(request.RequestId);
    }

    /// <summary>Handles Open: returns chunk locations with signed read tokens.</summary>
    public async Task<OpenResponse> OpenAsync(Open request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);

        if (!NamespacePath.TryParseAbsolute(request.Path, out var segments) || segments.Length == 0)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid file path '{request.Path}'.");
        }

        var normalizedPath = "/" + string.Join('/', segments);
        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer!, userId, segments, Permission.FileRead, Permission.ItemList, cancellationToken).ConfigureAwait(false);

        if (item.Kind != ItemKind.File)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Path '{normalizedPath}' is not a file.");
        }

        if (request.Version < 0)
        {
            throw new DfsException(ErrorCode.BadRequest, "Version cannot be negative.");
        }

        var targetVersion = request.Version == 0 ? item.CurrentVersion : request.Version;
        if (targetVersion <= 0 || targetVersion > item.CurrentVersion)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} not found for file '{normalizedPath}'.");
        }

        var versions = await _store.ListVersionsAsync(item.Id, cancellationToken).ConfigureAwait(false);
        var targetVerInfo = versions.FirstOrDefault(v => v.Version == targetVersion);
        if (targetVerInfo is null)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} not found for file '{normalizedPath}'.");
        }

        var chunkRecords = await _store.GetVersionChunksAsync(item.Id, targetVersion, cancellationToken).ConfigureAwait(false);
        if (chunkRecords.Count == 0 && targetVerInfo.Size > 0)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} chunks not found for file '{normalizedPath}'.");
        }

        var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
        var aliveAddresses = allServers
            .Where(s => s.Status == DataServerStatus.Alive)
            .Select(s => s.Address)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var openChunks = new List<OpenChunk>(chunkRecords.Count);
        long totalSize = 0;

        foreach (var chunk in chunkRecords)
        {
            var aliveForChunk = chunk.Servers.Where(addr => aliveAddresses.Contains(addr)).ToList();
            if (aliveForChunk.Count == 0)
            {
                throw new DfsException(ErrorCode.Unavailable, $"All data servers holding chunk '{chunk.ChunkId}' are dead.");
            }

            var token = _tokenSigner.Sign(userId, chunk.ChunkId, "r");
            openChunks.Add(new OpenChunk(chunk.Index, chunk.ChunkId, chunk.Size, chunk.Sha256, new ValueList<string>(aliveForChunk), token));
            totalSize += chunk.Size;
        }

        return new OpenResponse(request.RequestId, item, targetVersion, targetVerInfo.Size, _defaultChunkSize, new ValueList<OpenChunk>(openChunks));
    }

    /// <summary>Handles ReplicationStatus: aggregates per-chunk replica health for a file version without mutating metadata.</summary>
    public async Task<ReplicationStatusResponse> GetReplicationStatusAsync(ReplicationStatus request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.FileId))
        {
            throw new DfsException(ErrorCode.BadRequest, "FileId must not be empty.");
        }

        if (request.Version < 0)
        {
            throw new DfsException(ErrorCode.BadRequest, "Version cannot be negative.");
        }

        if (string.Equals(request.FileId, "*", StringComparison.Ordinal))
        {
            return await GetClusterReplicationStatusAsync(request, userId, cancellationToken).ConfigureAwait(false);
        }

        var item = await _store.FindItemByIdAsync(request.FileId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            var isAdmin = await AuthorizationPathResolver.IsSystemAdminAsync(_store, userId, cancellationToken).ConfigureAwait(false);
            if (!isAdmin)
            {
                throw new DfsException(ErrorCode.Forbidden, "Access denied.");
            }
            throw new DfsException(ErrorCode.NotFound, $"File '{request.FileId}' not found.");
        }

        var canInspectCluster = _authorizer is not null &&
            (await _authorizer.AuthorizeAsync(userId, Permission.ClusterView, null, cancellationToken).ConfigureAwait(false)).Allowed;
        if (!canInspectCluster)
        {
            await AuthorizeAsync(userId, Permission.FileRead, item.Id, cancellationToken).ConfigureAwait(false);
        }

        if (item.Kind != ItemKind.File)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Item '{item.Path}' is not a file.");
        }

        var targetVersion = request.Version == 0 ? item.CurrentVersion : request.Version;
        if (targetVersion <= 0 || targetVersion > item.CurrentVersion)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} not found for file '{item.Path}'.");
        }

        var versions = await _store.ListVersionsAsync(item.Id, cancellationToken).ConfigureAwait(false);
        var targetVerInfo = versions.FirstOrDefault(v => v.Version == targetVersion);
        if (targetVerInfo is null)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} not found for file '{item.Path}'.");
        }

        var chunkLocations = await _store.GetVersionChunkLocationsAsync(item.Id, targetVersion, cancellationToken).ConfigureAwait(false);
        if (chunkLocations.Count == 0 && targetVerInfo.Size > 0)
        {
            throw new DfsException(ErrorCode.NotFound, $"Version {targetVersion} chunks not found for file '{item.Path}'.");
        }

        var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
        var serversById = allServers.ToDictionary(s => s.NodeId, StringComparer.Ordinal);

        var chunkStatuses = new List<ChunkReplicationStatus>(chunkLocations.Count);
        var healthyCount = 0;
        var underReplicatedCount = 0;
        var unavailableCount = 0;
        var overReplicatedCount = 0;

        foreach (var chunk in chunkLocations)
        {
            var chunkStatus = BuildChunkReplicationStatus(chunk, serversById);
            chunkStatuses.Add(chunkStatus);

            switch (chunkStatus.Status)
            {
                case ReplicationHealth.Healthy:
                    healthyCount++;
                    break;
                case ReplicationHealth.UnderReplicated:
                    underReplicatedCount++;
                    break;
                case ReplicationHealth.Unavailable:
                    unavailableCount++;
                    break;
                case ReplicationHealth.OverReplicated:
                    overReplicatedCount++;
                    break;
            }
        }

        var overallStatus = unavailableCount > 0
            ? ReplicationHealth.Unavailable
            : underReplicatedCount > 0
                ? ReplicationHealth.UnderReplicated
                : overReplicatedCount > 0
                    ? ReplicationHealth.OverReplicated
                    : ReplicationHealth.Healthy;

        return new ReplicationStatusResponse(
            request.RequestId,
            item,
            targetVersion,
            _replicationFactor,
            _allowSameHostReplicas,
            overallStatus,
            healthyCount,
            underReplicatedCount,
            unavailableCount,
            overReplicatedCount,
            new ValueList<ChunkReplicationStatus>(chunkStatuses));
    }

    private async Task<ReplicationStatusResponse> GetClusterReplicationStatusAsync(
        ReplicationStatus request,
        string userId,
        CancellationToken cancellationToken)
    {
        await AuthorizeAsync(userId, Permission.ClusterView, null, cancellationToken).ConfigureAwait(false);

        var allServers = await _store.ListDataServersAsync(cancellationToken).ConfigureAwait(false);
        var serversById = allServers.ToDictionary(s => s.NodeId, StringComparer.Ordinal);

        var visitedFolders = new HashSet<string>(StringComparer.Ordinal);
        var folderQueue = new Queue<string>();
        folderQueue.Enqueue(SqliteMetadataState.RootId);

        var files = new List<ItemInfo>();
        while (folderQueue.Count > 0)
        {
            var folderId = folderQueue.Dequeue();
            if (!visitedFolders.Add(folderId))
                continue;

            var children = await _store.ListChildrenAsync(folderId, cancellationToken).ConfigureAwait(false);
            foreach (var child in children)
            {
                if (child.Kind == ItemKind.Folder)
                {
                    folderQueue.Enqueue(child.Id);
                }
                else if (child.Kind == ItemKind.File)
                {
                    files.Add(child);
                }
            }
        }

        var chunkStatuses = new List<ChunkReplicationStatus>();
        var healthyCount = 0;
        var underReplicatedCount = 0;
        var unavailableCount = 0;
        var overReplicatedCount = 0;

        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var versions = await _store.ListVersionsAsync(file.Id, cancellationToken).ConfigureAwait(false);
            var versionNumbers = versions.Count > 0
                ? versions.Select(v => v.Version).Distinct().OrderByDescending(v => v).ToList()
                : (file.CurrentVersion > 0 ? [file.CurrentVersion] : new List<int>());

            foreach (var versionNumber in versionNumbers)
            {
                var chunkLocations = await _store.GetVersionChunkLocationsAsync(file.Id, versionNumber, cancellationToken).ConfigureAwait(false);
                foreach (var chunk in chunkLocations)
                {
                    var chunkStatus = BuildChunkReplicationStatus(chunk, serversById) with
                    {
                        FilePath = file.Path,
                        FileVersion = versionNumber,
                        FileId = file.Id
                    };
                    chunkStatuses.Add(chunkStatus);

                    switch (chunkStatus.Status)
                    {
                        case ReplicationHealth.Healthy:
                            healthyCount++;
                            break;
                        case ReplicationHealth.UnderReplicated:
                            underReplicatedCount++;
                            break;
                        case ReplicationHealth.Unavailable:
                            unavailableCount++;
                            break;
                        case ReplicationHealth.OverReplicated:
                            overReplicatedCount++;
                            break;
                    }
                }
            }
        }

        var overallStatus = unavailableCount > 0
            ? ReplicationHealth.Unavailable
            : underReplicatedCount > 0
                ? ReplicationHealth.UnderReplicated
                : overReplicatedCount > 0
                    ? ReplicationHealth.OverReplicated
                    : ReplicationHealth.Healthy;

        var syntheticRoot = new ItemInfo("*", "/", "*", ItemKind.Folder, 0, userId, 0, DateTime.UtcNow);
        return new ReplicationStatusResponse(
            request.RequestId,
            syntheticRoot,
            0,
            _replicationFactor,
            _allowSameHostReplicas,
            overallStatus,
            healthyCount,
            underReplicatedCount,
            unavailableCount,
            overReplicatedCount,
            new ValueList<ChunkReplicationStatus>(chunkStatuses));
    }

    private ChunkReplicationStatus BuildChunkReplicationStatus(
        ChunkLocationRecord chunk,
        IReadOnlyDictionary<string, DataServerInfo> serversById)
    {
        var replicas = new List<ChunkReplicaInfo>(chunk.ServerIds.Count);
        foreach (var serverId in chunk.ServerIds)
        {
            if (serversById.TryGetValue(serverId, out var server))
            {
                var host = ChunkPlacement.ExtractHost(server.Address);
                var domain = ChunkPlacement.GetPlacementDomain(server.Address, _allowSameHostReplicas);
                replicas.Add(new ChunkReplicaInfo(
                    server.NodeId,
                    server.Address,
                    server.Status,
                    string.IsNullOrEmpty(host) ? null : host,
                    string.IsNullOrEmpty(domain) ? null : domain,
                    ServerRegistered: true));
            }
            else
            {
                replicas.Add(new ChunkReplicaInfo(
                    serverId,
                    Address: null,
                    Status: null,
                    Host: null,
                    PlacementDomain: null,
                    ServerRegistered: false));
            }
        }

        var aliveReplicas = 0;
        var distinctAliveHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinctAliveDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var replica in replicas)
        {
            if (replica.Status != DataServerStatus.Alive)
            {
                continue;
            }

            aliveReplicas++;
            if (!string.IsNullOrEmpty(replica.Host))
            {
                distinctAliveHosts.Add(replica.Host);
            }
            if (!string.IsNullOrEmpty(replica.PlacementDomain))
            {
                distinctAliveDomains.Add(replica.PlacementDomain);
            }
        }

        var placementSatisfied = aliveReplicas > 0 && (_allowSameHostReplicas
            ? aliveReplicas >= _replicationFactor && distinctAliveDomains.Count >= _replicationFactor
            : distinctAliveHosts.Count >= _replicationFactor);

        var status = aliveReplicas == 0
            ? ReplicationHealth.Unavailable
            : !placementSatisfied
                ? ReplicationHealth.UnderReplicated
                : aliveReplicas > _replicationFactor
                    ? ReplicationHealth.OverReplicated
                    : ReplicationHealth.Healthy;

        return new ChunkReplicationStatus(
            chunk.Index,
            chunk.ChunkId,
            chunk.Size,
            _replicationFactor,
            replicas.Count,
            aliveReplicas,
            distinctAliveHosts.Count,
            placementSatisfied,
            status,
            new ValueList<ChunkReplicaInfo>(replicas));
    }

    private async Task<string> ResolveUserAsync(string? requestId, string? session, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new DfsException(ErrorCode.BadRequest, "RequestId is required.");
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new DfsException(ErrorCode.Unauthorized, "Session token is required.");
        }

        var record = await _store.FindSessionAsync(session, cancellationToken).ConfigureAwait(false);
        if (record is null || record.ExpiresAt <= _timeProvider.GetUtcNow().UtcDateTime)
        {
            throw new DfsException(ErrorCode.Unauthorized, "Invalid or expired session.");
        }

        var user = await _store.FindUserByIdAsync(record.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.Disabled)
        {
            throw new DfsException(ErrorCode.Unauthorized, "User does not exist or has been disabled.");
        }

        return record.UserId;
    }

    private async Task AuthorizeAsync(string userId, string permission, string? itemId, CancellationToken cancellationToken)
    {
        if (_authorizer is null) return;

        var result = await _authorizer.AuthorizeAsync(userId, permission, itemId, cancellationToken).ConfigureAwait(false);
        if (!result.Allowed)
        {
            throw new DfsException(ErrorCode.Forbidden, result.Reason);
        }
    }

    private static Dictionary<string, JsonElement> VersionDetails(int currentVersion)
    {
        using var doc = JsonDocument.Parse($"{{\"currentVersion\":{currentVersion}}}");
        return new Dictionary<string, JsonElement>
        {
            ["currentVersion"] = doc.RootElement.GetProperty("currentVersion").Clone()
        };
    }
}
