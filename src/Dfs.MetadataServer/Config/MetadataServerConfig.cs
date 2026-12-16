namespace Dfs.MetadataServer.Config;

/// <summary>
/// Configuration for the Metadata Server loaded from environment variables
/// as specified in docs/deployment.md.
/// </summary>
public sealed record MetadataServerConfig(
    string NodeRole,
    string NodeId,
    int ListenPort,
    string AdvertiseHost,
    IReadOnlyList<string> MetadataEndpoints,
    string DataDir,
    string TokenKey,
    string AdminUser,
    string AdminPassword,
    int KeepVersions = MetadataServerConfig.DefaultKeepVersions,
    int SnapshotIntervalOps = MetadataServerConfig.DefaultSnapshotIntervalOps,
    int RaftPort = 0,
    IReadOnlyList<string>? RaftPeers = null,
    int UploadTimeoutMinutes = MetadataServerConfig.DefaultUploadTimeoutMinutes,
    int ReplicationFactor = MetadataServerConfig.DefaultReplicationFactor,
    bool AllowSameHostReplicas = MetadataServerConfig.DefaultAllowSameHostReplicas,
    string? TlsCertificatePath = null,
    string? TlsCertificatePassword = null,
    string? TlsCaCertificatePath = null,
    bool RequireTls = false,
    int RaftLowerElectionTimeoutMs = MetadataServerConfig.DefaultRaftLowerElectionTimeoutMs,
    int RaftUpperElectionTimeoutMs = MetadataServerConfig.DefaultRaftUpperElectionTimeoutMs)
{
    /// <summary>Default port for the Metadata Server.</summary>
    public const int DefaultPort = 7000;

    /// <summary>Default maximum number of retained file versions.</summary>
    public const int DefaultKeepVersions = 5;

    /// <summary>Default number of applied operations between automatic snapshots (0 disables).</summary>
    public const int DefaultSnapshotIntervalOps = 100;

    /// <summary>Default upload expiration timeout in minutes for garbage collection.</summary>
    public const int DefaultUploadTimeoutMinutes = 60;

    /// <summary>Default number of distinct Data Servers per chunk.</summary>
    public const int DefaultReplicationFactor = 1;

    /// <summary>Default policy disallowing placing multiple replicas of the same chunk on the same host.</summary>
    public const bool DefaultAllowSameHostReplicas = false;

    /// <summary>Default lower Raft election timeout in milliseconds.</summary>
    public const int DefaultRaftLowerElectionTimeoutMs = 150;

    /// <summary>Default upper Raft election timeout in milliseconds.</summary>
    public const int DefaultRaftUpperElectionTimeoutMs = 300;

    /// <summary>Path to the SQLite database file inside <see cref="DataDir"/>.</summary>
    public string DatabasePath => Path.Combine(DataDir, "metadata.db");

    /// <summary>Path to the append-only op log file inside <see cref="DataDir"/>.</summary>
    public string OpLogPath => Path.Combine(DataDir, "oplog.jsonl");

    /// <summary>Path to the snapshot directory inside <see cref="DataDir"/>.</summary>
    public string SnapshotDir => Path.Combine(DataDir, "snapshots");

    /// <summary>Path to the Raft write-ahead log directory inside <see cref="DataDir"/>.</summary>
    public string RaftWalDir => Path.Combine(DataDir, "raft-wal");

    /// <summary>
    /// Loads configuration from environment variables with sensible defaults.
    /// </summary>
    public static MetadataServerConfig FromEnvironment()
    {
        var nodeRole = Environment.GetEnvironmentVariable("NODE_ROLE");
        if (string.IsNullOrWhiteSpace(nodeRole)) nodeRole = "metadata";

        var nodeId = Environment.GetEnvironmentVariable("NODE_ID");
        if (string.IsNullOrWhiteSpace(nodeId)) nodeId = "m1";

        var portStr = Environment.GetEnvironmentVariable("LISTEN_PORT");
        var listenPort = int.TryParse(portStr, out var p) && p is >= 0 and <= 65535 ? p : DefaultPort;

        var advertiseHost = Environment.GetEnvironmentVariable("ADVERTISE_HOST");
        if (string.IsNullOrWhiteSpace(advertiseHost)) advertiseHost = "127.0.0.1";

        var endpointsStr = Environment.GetEnvironmentVariable("METADATA_ENDPOINTS");
        var metadataEndpoints = string.IsNullOrWhiteSpace(endpointsStr)
            ? new[] { $"{advertiseHost}:{listenPort}" }
            : endpointsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var dataDir = Environment.GetEnvironmentVariable("DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir)) dataDir = "data";

        var tokenKey = Environment.GetEnvironmentVariable("TOKEN_KEY") ?? string.Empty;
        var adminUser = Environment.GetEnvironmentVariable("ADMIN_USER");
        if (string.IsNullOrWhiteSpace(adminUser)) adminUser = "admin";

        var adminPassword = Environment.GetEnvironmentVariable("ADMIN_PASSWORD") ?? string.Empty;

        var keepVersionsStr = Environment.GetEnvironmentVariable("KEEP_VERSIONS");
        var keepVersions = int.TryParse(keepVersionsStr, out var kv) && kv > 0 ? kv : DefaultKeepVersions;

        var snapshotIntervalStr = Environment.GetEnvironmentVariable("SNAPSHOT_INTERVAL_OPS");
        var snapshotIntervalOps = int.TryParse(snapshotIntervalStr, out var si) && si >= 0
            ? si
            : DefaultSnapshotIntervalOps;

        var raftPortStr = Environment.GetEnvironmentVariable("RAFT_PORT");
        var raftPort = int.TryParse(raftPortStr, out var rp) && rp is > 0 and <= 65535 ? rp : 0;

        var raftPeersStr = Environment.GetEnvironmentVariable("RAFT_PEERS");
        var raftPeers = string.IsNullOrWhiteSpace(raftPeersStr)
            ? Array.Empty<string>()
            : raftPeersStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var uploadTimeoutStr = Environment.GetEnvironmentVariable("UPLOAD_TIMEOUT_MINUTES");
        var uploadTimeoutMinutes = int.TryParse(uploadTimeoutStr, out var ut) && ut >= 0
            ? ut
            : DefaultUploadTimeoutMinutes;

        var replicationFactorStr = Environment.GetEnvironmentVariable("REPLICATION_FACTOR");
        var replicationFactor = int.TryParse(replicationFactorStr, out var rf) && rf > 0
            ? rf
            : DefaultReplicationFactor;

        var allowSameHostStr = Environment.GetEnvironmentVariable("ALLOW_SAME_HOST_REPLICAS");
        var allowSameHostReplicas = bool.TryParse(allowSameHostStr, out var allowSameHost)
            ? allowSameHost
            : DefaultAllowSameHostReplicas;

        var raftLowerStr = Environment.GetEnvironmentVariable("RAFT_LOWER_ELECTION_TIMEOUT_MS");
        var raftLowerMs = int.TryParse(raftLowerStr, out var rl) && rl > 0
            ? rl
            : DefaultRaftLowerElectionTimeoutMs;

        var raftUpperStr = Environment.GetEnvironmentVariable("RAFT_UPPER_ELECTION_TIMEOUT_MS");
        var raftUpperMs = int.TryParse(raftUpperStr, out var ru) && ru > raftLowerMs
            ? ru
            : Math.Max(DefaultRaftUpperElectionTimeoutMs, raftLowerMs * 2);

        return new MetadataServerConfig(
            nodeRole,
            nodeId,
            listenPort,
            advertiseHost,
            metadataEndpoints,
            dataDir,
            tokenKey,
            adminUser,
            adminPassword,
            keepVersions,
            snapshotIntervalOps,
            raftPort,
            raftPeers,
            uploadTimeoutMinutes,
            replicationFactor,
            allowSameHostReplicas,
            Environment.GetEnvironmentVariable("TLS_CERT_PATH"),
            Environment.GetEnvironmentVariable("TLS_CERT_PASSWORD"),
            Environment.GetEnvironmentVariable("TLS_CA_CERT_PATH"),
            ReadRequireTls(),
            raftLowerMs,
            raftUpperMs);
    }

    private static bool ReadRequireTls()
    {
        var value = Environment.GetEnvironmentVariable("REQUIRE_TLS");
        if (string.IsNullOrWhiteSpace(value)) return false;
        return bool.TryParse(value, out var enabled)
            ? enabled : throw new ArgumentException("REQUIRE_TLS must be true or false.");
    }
}
