using System;
using System.Collections.Generic;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public enum RepairOverallState
{
    Healthy,
    DegradedMonitoring,
    Stalled,
    PermissionLimited,
    Error
}

public enum RepairFilterMode
{
    All,
    UnderReplicated,
    Unavailable,
    OverReplicated,
    Restored,
    Healthy,
    Everything
}

public sealed record RepairSessionProgress(
    int InitialAffectedCount,
    int SessionRestoredCount,
    int RemainingUnderReplicatedCount,
    double ProgressPercent,
    string ProgressText);

public sealed class UiRepairChunkItem
{
    public string ChunkId { get; }
    public string FilePath { get; }
    public string VersionDisplay { get; }
    public long Size { get; }
    public string FormattedSize { get; }
    public int TargetReplicas { get; }
    public int AliveReplicas { get; }
    public int InitialAliveReplicas { get; }
    public ReplicationHealth Health { get; }
    public bool IsRestoredInSession { get; }
    public IReadOnlyList<string> AliveReplicaNodeIds { get; }
    public IReadOnlyList<string> DeadOrUnregisteredNodeIds { get; }
    public string? PrimaryFileId { get; }
    public int PrimaryVersion { get; }
    public string? PrimaryFileName { get; }
    public bool CanInspectFileReplication => !string.IsNullOrWhiteSpace(PrimaryFileId);

    public string ReplicaCountText => IsRestoredInSession && InitialAliveReplicas < AliveReplicas
        ? $"{InitialAliveReplicas} → {AliveReplicas} / {TargetReplicas}"
        : $"{AliveReplicas} / {TargetReplicas}";

    public string ReplicaNodesText
    {
        get
        {
            var parts = new List<string>(2);
            if (AliveReplicaNodeIds.Count > 0)
                parts.Add($"Alive: {string.Join(", ", AliveReplicaNodeIds)}");
            if (DeadOrUnregisteredNodeIds.Count > 0)
                parts.Add($"Dead/Mất: {string.Join(", ", DeadOrUnregisteredNodeIds)}");
            return parts.Count > 0 ? string.Join(" | ", parts) : "(Không có replica)";
        }
    }

    public string SessionBadgeText => IsRestoredInSession ? "PHỤC HỒI (PHIÊN)" : "";

    public string HealthLabel => Health switch
    {
        ReplicationHealth.Healthy => "HEALTHY",
        ReplicationHealth.UnderReplicated => "UNDER-REPLICATED",
        ReplicationHealth.Unavailable => "UNAVAILABLE",
        ReplicationHealth.OverReplicated => "OVER-REPLICATED",
        _ => Health.ToString().ToUpperInvariant()
    };

    public string DisplayHealthLabel => Health switch
    {
        ReplicationHealth.Healthy => "KHỎE MẠNH",
        ReplicationHealth.UnderReplicated => "THIẾU BẢN SAO",
        ReplicationHealth.Unavailable => "KHÔNG KHẢ DỤNG",
        ReplicationHealth.OverReplicated => "BẢN SAO THỪA",
        _ => Health.ToString().ToUpperInvariant()
    };

    public bool HasAliveReplicas => AliveReplicaNodeIds.Count > 0;
    public bool HasDeadOrUnregisteredReplicas => DeadOrUnregisteredNodeIds.Count > 0;
    public bool HasNoReplicas => AliveReplicaNodeIds.Count == 0 && DeadOrUnregisteredNodeIds.Count == 0;

    public string HealthBadgeBackground => Health switch
    {
        ReplicationHealth.Healthy => "#DCFCE7",
        ReplicationHealth.UnderReplicated => "#FEF3C7",
        ReplicationHealth.Unavailable => "#FEE2E2",
        ReplicationHealth.OverReplicated => "#E0F2FE",
        _ => "#F1F5F9"
    };

    public string HealthBadgeForeground => Health switch
    {
        ReplicationHealth.Healthy => "#166534",
        ReplicationHealth.UnderReplicated => "#92400E",
        ReplicationHealth.Unavailable => "#991B1B",
        ReplicationHealth.OverReplicated => "#0369A1",
        _ => "#475569"
    };

    public UiRepairChunkItem(
        string chunkId,
        string filePath,
        string versionDisplay,
        long size,
        int targetReplicas,
        int aliveReplicas,
        int initialAliveReplicas,
        ReplicationHealth health,
        bool isRestoredInSession,
        IReadOnlyList<string> aliveReplicaNodeIds,
        IReadOnlyList<string> deadOrUnregisteredNodeIds,
        string? primaryFileId = null,
        int primaryVersion = 0,
        string? primaryFileName = null)
    {
        ChunkId = chunkId;
        FilePath = filePath;
        VersionDisplay = versionDisplay;
        Size = size;
        FormattedSize = UiReplicationChunkItem.FormatBytes(size);
        TargetReplicas = targetReplicas;
        AliveReplicas = aliveReplicas;
        InitialAliveReplicas = initialAliveReplicas;
        Health = health;
        IsRestoredInSession = isRestoredInSession;
        AliveReplicaNodeIds = aliveReplicaNodeIds;
        DeadOrUnregisteredNodeIds = deadOrUnregisteredNodeIds;
        PrimaryFileId = primaryFileId;
        PrimaryVersion = primaryVersion;
        PrimaryFileName = primaryFileName;
    }
}

public sealed record RepairOverviewSnapshot(
    RepairOverallState State,
    int UnderReplicatedChunks,
    int UnavailableChunks,
    int OverReplicatedChunks,
    int HealthyChunks,
    int TotalUniqueChunks,
    int DeadDataServersCount,
    int AliveDataServersCount,
    int? ReplicationFactor,
    RepairSessionProgress Progress,
    IReadOnlyList<UiRepairChunkItem> Chunks,
    IReadOnlyList<string> DeadServerIds,
    DateTime? LastUpdatedLocal,
    string StatusMessage);
