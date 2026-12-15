using System.Collections.Generic;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public enum ReplicationFilterMode
{
    All,
    Healthy,
    MissingReplicas
}

public sealed class UiReplicationReplicaItem
{
    public ChunkReplicaInfo Raw { get; }
    public string NodeId => Raw.NodeId;
    public string AddressText => string.IsNullOrWhiteSpace(Raw.Address) ? "(Chưa đăng ký)" : Raw.Address;
    public string HostText => string.IsNullOrWhiteSpace(Raw.Host) ? "-" : Raw.Host;
    public string PlacementDomainText => string.IsNullOrWhiteSpace(Raw.PlacementDomain) ? "-" : Raw.PlacementDomain;
    public bool ServerRegistered => Raw.ServerRegistered;
    public DataServerStatus? ServerStatus => Raw.Status;

    public bool IsUnregistered => !Raw.ServerRegistered;
    public bool IsAlive => Raw.ServerRegistered && Raw.Status == DataServerStatus.Alive;
    public bool IsDead => Raw.ServerRegistered && Raw.Status != DataServerStatus.Alive;

    public string StatusLabel =>
        IsUnregistered ? "UNREGISTERED" :
        IsAlive ? "ALIVE" : "DEAD";

    public string DisplayStatusLabel =>
        IsUnregistered ? "Chưa đăng ký" :
        IsAlive ? "Đang chạy" : "Mất kết nối";

    public string BadgeBackground =>
        IsUnregistered ? "#F1F5F9" :
        IsAlive ? "#DCFCE7" : "#FEE2E2";

    public string BadgeForeground =>
        IsUnregistered ? "#475569" :
        IsAlive ? "#166534" : "#991B1B";

    public UiReplicationReplicaItem(ChunkReplicaInfo raw)
    {
        Raw = raw;
    }
}

public sealed class UiReplicationChunkItem
{
    public ChunkReplicationStatus Raw { get; }
    public int Index => Raw.Index;
    public string ChunkId => Raw.ChunkId;
    public long Size => Raw.Size;
    public string FormattedSize => FormatBytes(Raw.Size);
    public int TargetReplicas => Raw.TargetReplicas;
    public int TotalReplicas => Raw.TotalReplicas;
    public int AliveReplicas => Raw.AliveReplicas;
    public int DistinctAliveHosts => Raw.DistinctAliveHosts;
    public bool PlacementSatisfied => Raw.PlacementSatisfied;
    public ReplicationHealth Status => Raw.Status;
    public IReadOnlyList<UiReplicationReplicaItem> Replicas { get; }

    public string ReplicaCountText => $"{AliveReplicas} / {TargetReplicas}";
    public string TotalReplicasText => $"{TotalReplicas} tổng";
    public string DistinctHostsText => $"{DistinctAliveHosts} host";
    public string DisplayDistinctHostsText => $"{DistinctAliveHosts} máy";
    public string PlacementText => PlacementSatisfied ? "Đạt placement" : "Chưa đạt placement";
    public string DisplayPlacementText => PlacementSatisfied ? "Phân bố an toàn" : "Chưa đủ phân bố";
    public string PlacementBackground => PlacementSatisfied ? "#ECFDF5" : "#FFFBEB";
    public string PlacementForeground => PlacementSatisfied ? "#065F46" : "#92400E";

    public string HealthLabel => Status switch
    {
        ReplicationHealth.Healthy => "HEALTHY",
        ReplicationHealth.UnderReplicated => "UNDER-REPLICATED",
        ReplicationHealth.Unavailable => "UNAVAILABLE",
        ReplicationHealth.OverReplicated => "OVER-REPLICATED",
        _ => Status.ToString().ToUpperInvariant()
    };

    public string DisplayHealthLabel => Status switch
    {
        ReplicationHealth.Healthy => "AN TOÀN",
        ReplicationHealth.UnderReplicated => "THIẾU BẢN SAO",
        ReplicationHealth.Unavailable => "KHÔNG KHẢ DỤNG",
        ReplicationHealth.OverReplicated => "DƯ BẢN SAO",
        _ => Status.ToString().ToUpperInvariant()
    };

    public string HealthBadgeBackground => Status switch
    {
        ReplicationHealth.Healthy => "#DCFCE7",
        ReplicationHealth.UnderReplicated => "#FEF3C7",
        ReplicationHealth.Unavailable => "#FEE2E2",
        ReplicationHealth.OverReplicated => "#E0F2FE",
        _ => "#F1F5F9"
    };

    public string HealthBadgeForeground => Status switch
    {
        ReplicationHealth.Healthy => "#166534",
        ReplicationHealth.UnderReplicated => "#92400E",
        ReplicationHealth.Unavailable => "#991B1B",
        ReplicationHealth.OverReplicated => "#0369A1",
        _ => "#475569"
    };

    public UiReplicationChunkItem(ChunkReplicationStatus raw)
    {
        Raw = raw;
        var list = new List<UiReplicationReplicaItem>(raw.Replicas.Count);
        foreach (var replica in raw.Replicas)
        {
            list.Add(new UiReplicationReplicaItem(replica));
        }
        Replicas = list;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
