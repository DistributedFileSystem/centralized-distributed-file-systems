using System.Net;

namespace Dfs.Consensus;

/// <summary>
/// Describes one peer node in the Metadata Raft cluster.
/// </summary>
public sealed record RaftPeerConfig(
    string NodeId,
    EndPoint RaftEndPoint,
    string ClientAddress);

/// <summary>
/// Configuration options for <see cref="RaftMetadataStore"/>.
/// </summary>
public sealed record RaftClusterOptions(
    string NodeId,
    IPEndPoint ListenEndPoint,
    EndPoint PublicRaftEndPoint,
    string ClientAddress,
    IReadOnlyList<RaftPeerConfig> Peers,
    string WalDirectory,
    int LowerElectionTimeoutMs = 150,
    int UpperElectionTimeoutMs = 300,
    double HeartbeatThreshold = 0.5,
    string? SnapshotDirectory = null,
    int SnapshotIntervalOps = 100,
    TimeSpan? OperationTimeout = null);
