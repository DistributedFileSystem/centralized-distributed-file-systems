using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Dfs.DataServer.Config;
using Dfs.DataServer.Storage;
using Dfs.Shared.Diagnostics;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.DataServer.Hosting;

/// <summary>
/// Background client running on the Data Server that connects to the active Metadata Server leader,
/// performs registration using the advertise address, follows <see cref="ErrorCode.NotLeader"/> redirects,
/// and periodically emits heartbeats and chunk reports.
/// </summary>
public sealed class HeartbeatClient : IAsyncDisposable
{
    private readonly DataServerConfig _config;
    private readonly IChunkStorage _storage;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _reconnectDelay;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _chunkReportInterval;
    private readonly DataTokenVerifier _tokenHelper;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private string? _preferredEndpoint;

    /// <summary>True if the Data Server is currently connected and registered with Metadata Server.</summary>
    public bool IsRegistered { get; private set; }

    /// <summary>Current active Metadata Server endpoint, or null if disconnected.</summary>
    public string? CurrentEndpoint { get; private set; }

    /// <summary>
    /// Initializes a new instance of <see cref="HeartbeatClient"/>.
    /// </summary>
    public HeartbeatClient(
        DataServerConfig config,
        IChunkStorage storage,
        TimeProvider? timeProvider = null,
        TimeSpan? reconnectDelay = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? chunkReportInterval = null)
    {
        _config = config;
        _storage = storage;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reconnectDelay = reconnectDelay ?? TimeSpan.FromSeconds(1);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
        _chunkReportInterval = chunkReportInterval ?? TimeSpan.FromSeconds(
            config.ChunkReportIntervalSeconds > 0
                ? config.ChunkReportIntervalSeconds
                : DataServerConfig.DefaultChunkReportIntervalSeconds);
        _tokenHelper = new DataTokenVerifier(config.TokenKey, _timeProvider);
    }

    /// <summary>
    /// Starts the registration and periodic heartbeat loop.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_loopTask is not null)
        {
            throw new InvalidOperationException("HeartbeatClient is already running.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the heartbeat loop and disconnects.
    /// </summary>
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

        IsRegistered = false;
        CurrentEndpoint = null;
        _loopTask = null;
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var maxRedirects = Math.Max(3, _config.MetadataEndpoints.Count * 2);

        while (!cancellationToken.IsCancellationRequested)
        {
            var failedInSweep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var redirects = 0;

            void OnRegistered()
            {
                failedInSweep.Clear();
                redirects = 0;
            }

            foreach (var candidate in GetCandidateEndpoints())
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (failedInSweep.Contains(candidate)) continue;

                string? nextEndpoint = candidate;
                var redirectLimitReached = false;

                while (nextEndpoint is not null && !cancellationToken.IsCancellationRequested)
                {
                    var currentEndpoint = nextEndpoint;
                    try
                    {
                        await RunSessionAsync(currentEndpoint, OnRegistered, cancellationToken).ConfigureAwait(false);
                        nextEndpoint = null;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (DfsException ex) when (ex.Code == ErrorCode.NotLeader)
                    {
                        ResetConnectionState(currentEndpoint);
                        failedInSweep.Add(currentEndpoint);

                        var leader = ExtractLeaderEndpoint(ex);
                        Log($"NotLeader from {currentEndpoint}; redirecting to {leader ?? "next candidate"}");
                        if (leader is not null &&
                            !failedInSweep.Contains(leader) &&
                            !string.Equals(leader, currentEndpoint, StringComparison.OrdinalIgnoreCase))
                        {
                            if (redirects >= maxRedirects)
                            {
                                redirectLimitReached = true;
                                break;
                            }

                            redirects++;
                            _preferredEndpoint = leader;
                            nextEndpoint = leader;
                            continue;
                        }

                        nextEndpoint = null;
                    }
                    catch (Exception ex)
                    {
                        Log($"Connection to {currentEndpoint} failed: {ex.Message}");
                        ResetConnectionState(currentEndpoint);
                        failedInSweep.Add(currentEndpoint);
                        nextEndpoint = null;
                    }
                }

                if (redirectLimitReached)
                {
                    break;
                }
            }

            IsRegistered = false;
            CurrentEndpoint = null;

            if (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_reconnectDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private IReadOnlyList<string> GetCandidateEndpoints()
    {
        var candidates = new List<string>(_config.MetadataEndpoints.Count + 1);
        if (!string.IsNullOrWhiteSpace(_preferredEndpoint))
        {
            candidates.Add(_preferredEndpoint);
        }

        foreach (var endpoint in _config.MetadataEndpoints)
        {
            if (!candidates.Contains(endpoint, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(endpoint);
            }
        }

        return candidates;
    }

    private void ResetConnectionState(string? failedEndpoint)
    {
        IsRegistered = false;
        CurrentEndpoint = null;
        if (failedEndpoint is not null &&
            string.Equals(_preferredEndpoint, failedEndpoint, StringComparison.OrdinalIgnoreCase))
        {
            _preferredEndpoint = null;
        }
    }

    private void Log(string message)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [Heartbeat:{_config.NodeId}] {message}");
        if (!message.StartsWith("Heartbeat OK", StringComparison.Ordinal))
        {
            var level = message.Contains("error", StringComparison.OrdinalIgnoreCase) || message.Contains("fail", StringComparison.OrdinalIgnoreCase)
                ? "WARN"
                : "INFO";
            if (level == "WARN") NodeMetricsCollector.Shared.IncrementError();
            NodeMetricsCollector.Shared.RecordLog(level, message);
        }
    }

    private async Task RunSessionAsync(string endpoint, Action onRegistered, CancellationToken cancellationToken)
    {
        var (host, port) = ParseEndpoint(endpoint);
        Log($"Connecting to metadata {endpoint}...");

        using var client = new TcpClient { NoDelay = true };
        using var connectCts = CreateTimeoutCts(cancellationToken);
        await client.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
        await using var stream = await TlsTransport.OpenClientAsync(client.GetStream(), host,
            _config.TlsCaCertificatePath, connectCts.Token).ConfigureAwait(false);

        // 1. Hello handshake
        var hello = new Hello(
            Guid.NewGuid().ToString("D"),
            ProtocolConstants.CurrentProtocolVersion,
            NodeType.Data);

        var helloResponse = await HandshakeHandler.ClientHandshakeAsync(stream, hello, connectCts.Token).ConfigureAwait(false);
        if (helloResponse.ProtocolVersion != ProtocolConstants.CurrentProtocolVersion)
        {
            throw new DfsException(ErrorCode.VersionMismatch, "Protocol version mismatch during data handshake.");
        }

        // 2. Register
        var registerResponse = await RegisterAsync(stream, connectCts.Token).ConfigureAwait(false);

        _preferredEndpoint = endpoint;
        CurrentEndpoint = endpoint;
        IsRegistered = true;
        onRegistered();
        Log($"Registered with {endpoint} as {_config.NodeId} ({_config.AdvertiseAddress}), heartbeat every {registerResponse.HeartbeatIntervalSeconds}s");

        await SendChunkReportAsync(stream, cancellationToken).ConfigureAwait(false);
        var lastChunkReport = _timeProvider.GetUtcNow();

        var intervalSeconds = registerResponse.HeartbeatIntervalSeconds > 0
            ? registerResponse.HeartbeatIntervalSeconds
            : 3;
        var interval = TimeSpan.FromSeconds(intervalSeconds);

        // 3. Periodic heartbeat + periodic chunk report reconciliation
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(interval, _timeProvider, cancellationToken).ConfigureAwait(false);

            var currentFree = await _storage.GetFreeBytesAsync(cancellationToken).ConfigureAwait(false);
            var chunkCount = await _storage.GetChunkCountAsync(cancellationToken).ConfigureAwait(false);

            var heartbeat = new Heartbeat(
                Guid.NewGuid().ToString("D"),
                _config.NodeId,
                currentFree,
                chunkCount,
                _tokenHelper.CreateNodeToken(_config.NodeId),
                NodeMetricsCollector.Shared.Capture());

            using var hbCts = CreateTimeoutCts(cancellationToken);
            try
            {
                await FrameCodec.WriteMessageAsync(stream, MessageType.Heartbeat, heartbeat, hbCts.Token).ConfigureAwait(false);
                var heartbeatResponse = await FrameCodec.ReadMessageAsync<HeartbeatResponse>(stream, MessageType.HeartbeatResponse, hbCts.Token).ConfigureAwait(false);
                if (heartbeatResponse is null)
                {
                    throw new DfsException(ErrorCode.Unavailable, "Connection closed while awaiting HeartbeatResponse.");
                }
                Log($"Heartbeat OK -> {endpoint} (chunks={chunkCount}, free={currentFree})");

                if (_chunkReportInterval > TimeSpan.Zero &&
                    _timeProvider.GetUtcNow() - lastChunkReport >= _chunkReportInterval)
                {
                    await SendChunkReportAsync(stream, cancellationToken).ConfigureAwait(false);
                    lastChunkReport = _timeProvider.GetUtcNow();
                    Log($"Periodic ChunkReport OK -> {endpoint}");
                }
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.NotFound)
            {
                // Metadata Server forgot our registration (e.g. restarted); re-register and reconcile chunks
                IsRegistered = false;
                var reRegisterResponse = await RegisterAsync(stream, hbCts.Token).ConfigureAwait(false);
                IsRegistered = true;
                var updatedIntervalSeconds = reRegisterResponse.HeartbeatIntervalSeconds > 0
                    ? reRegisterResponse.HeartbeatIntervalSeconds
                    : 3;
                interval = TimeSpan.FromSeconds(updatedIntervalSeconds);
                await SendChunkReportAsync(stream, cancellationToken).ConfigureAwait(false);
                lastChunkReport = _timeProvider.GetUtcNow();
            }
        }
    }

    private async Task SendChunkReportAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reportCts = CreateTimeoutCts(cancellationToken);
        var storedChunks = await _storage.ListChunksAsync(reportCts.Token).ConfigureAwait(false);
        var reported = storedChunks
            .Select(c => new ChunkInfo(c.ChunkId, c.Size, c.Sha256))
            .ToList();

        var report = new ChunkReport(
            Guid.NewGuid().ToString("D"),
            _config.NodeId,
            new ValueList<ChunkInfo>(reported),
            _tokenHelper.CreateNodeToken(_config.NodeId));

        await FrameCodec.WriteMessageAsync(stream, MessageType.ChunkReport, report, reportCts.Token).ConfigureAwait(false);
        var response = await FrameCodec.ReadMessageAsync<ChunkReportResponse>(stream, MessageType.ChunkReportResponse, reportCts.Token).ConfigureAwait(false)
            ?? throw new DfsException(ErrorCode.Unavailable, "Connection closed while awaiting ChunkReportResponse.");

        if (response.UnknownChunkIds.Count > 0)
        {
            await _storage.DeleteChunksAsync(response.UnknownChunkIds, reportCts.Token).ConfigureAwait(false);
        }
    }

    private async Task<RegisterResponse> RegisterAsync(Stream stream, CancellationToken cancellationToken)
    {
        var capacity = await _storage.GetCapacityBytesAsync(cancellationToken).ConfigureAwait(false);
        var free = await _storage.GetFreeBytesAsync(cancellationToken).ConfigureAwait(false);

        var register = new Register(
            Guid.NewGuid().ToString("D"),
            _config.NodeId,
            _config.AdvertiseAddress,
            capacity,
            free,
            _tokenHelper.CreateNodeToken(_config.NodeId));

        await FrameCodec.WriteMessageAsync(stream, MessageType.Register, register, cancellationToken).ConfigureAwait(false);
        return await FrameCodec.ReadMessageAsync<RegisterResponse>(stream, MessageType.RegisterResponse, cancellationToken).ConfigureAwait(false)
            ?? throw new DfsException(ErrorCode.Internal, "Connection closed while awaiting RegisterResponse.");
    }

    private CancellationTokenSource CreateTimeoutCts(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_requestTimeout > TimeSpan.Zero && _requestTimeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(_requestTimeout);
        }
        return cts;
    }

    private static string? ExtractLeaderEndpoint(DfsException ex)
    {
        if (ex.Details is null ||
            !ex.Details.TryGetValue("leader", out var leaderElem) ||
            leaderElem.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var leader = leaderElem.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(leader))
        {
            return null;
        }

        try
        {
            _ = ParseEndpoint(leader);
            return leader;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var colonIndex = endpoint.LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex == endpoint.Length - 1)
        {
            throw new ArgumentException($"Invalid endpoint format: {endpoint}", nameof(endpoint));
        }

        var host = endpoint[..colonIndex].TrimStart('[').TrimEnd(']');
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"Invalid host in endpoint: {endpoint}", nameof(endpoint));
        }

        var portStr = endpoint[(colonIndex + 1)..];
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
    }
}
