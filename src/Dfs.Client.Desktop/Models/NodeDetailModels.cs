using System;
using System.Collections.Generic;
using System.Linq;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public sealed class UiHeartbeatBar
{
    public double BarHeight { get; init; }
    public string BarBrush { get; init; } = "#10B981";
    public string Tooltip { get; init; } = "";
}

public sealed class UiNodeDetailModel
{
    public string NodeId { get; init; } = "";
    public string Address { get; init; } = "";
    public string NodeKindText { get; init; } = "";
    public string StatusText { get; init; } = "";
    public string StatusBackground { get; init; } = "#DCFCE7";
    public string StatusForeground { get; init; } = "#166534";
    public bool IsOffline { get; init; }
    public string StaleBannerText { get; init; } = "";
    public bool ShowStaleBanner => !string.IsNullOrWhiteSpace(StaleBannerText);

    public bool HasTelemetry { get; init; }
    public string NoTelemetryNote { get; init; } = "";
    public bool ShowNoTelemetryNote => !HasTelemetry && !string.IsNullOrWhiteSpace(NoTelemetryNote);

    public double CpuPercent { get; init; }
    public string CpuText { get; init; } = "--";
    public string CpuBarBrush => CpuPercent >= 85 ? "#DC2626" : CpuPercent >= 65 ? "#D97706" : "#0284C7";
    public bool IsCpuAlert => HasTelemetry && CpuPercent >= 85;

    public double RamPercent { get; init; }
    public string RamText { get; init; } = "--";
    public string RamBarBrush => RamPercent >= 85 ? "#DC2626" : RamPercent >= 70 ? "#D97706" : "#0284C7";
    public bool IsRamAlert => HasTelemetry && RamPercent >= 85;

    public bool ShowDisk { get; init; }
    public double DiskPercent { get; init; }
    public string DiskText { get; init; } = "--";
    public string DiskBarBrush => DiskPercent >= 90 ? "#DC2626" : DiskPercent >= 75 ? "#D97706" : "#0284C7";
    public bool IsDiskAlert => ShowDisk && DiskPercent >= 90;

    public string NetRxText { get; init; } = "--";
    public string NetTxText { get; init; } = "--";
    public string UptimeText { get; init; } = "--";
    public string ActiveRequestsText { get; init; } = "0";
    public string ErrorCountText { get; init; } = "0";
    public bool HasErrors { get; init; }

    public bool ShowRaftSection { get; init; }
    public string RaftRoleText { get; init; } = "";
    public string RaftTermText { get; init; } = "";
    public string RaftAppliedSeqText { get; init; } = "";
    public string RaftLagText { get; init; } = "";
    public string RaftLagBrush { get; init; } = "#166534";

    public string ChunkCountText { get; init; } = "";
    public bool ShowChunkCount => !string.IsNullOrWhiteSpace(ChunkCountText);

    public List<UiHeartbeatBar> HeartbeatBars { get; init; } = [];
    public bool HasHeartbeatBars => HeartbeatBars.Count > 0;
    public string HeartbeatSummaryText { get; init; } = "";

    public string LogsText { get; init; } = "";
    public bool HasLogs => !string.IsNullOrWhiteSpace(LogsText);

    public static UiNodeDetailModel FromDataServer(UiDataServerItem ds)
    {
        var raw = ds.Raw;
        var tel = raw.Telemetry;
        var isOffline = !ds.IsAlive;

        var usedDisk = Math.Max(0, raw.CapacityBytes - raw.FreeBytes);
        var diskPct = raw.CapacityBytes > 0 ? Math.Clamp(usedDisk * 100.0 / raw.CapacityBytes, 0.0, 100.0) : 0.0;

        var staleBanner = "";
        if (isOffline)
        {
            var lastSeen = (tel?.CapturedAt ?? raw.LastHeartbeat).ToLocalTime();
            staleBanner = $"Mất tín hiệu lúc {lastSeen:HH:mm:ss} — hiển thị số liệu cuối cùng trước khi ngắt kết nối.";
        }

        var (bars, hbSummary) = BuildHeartbeatBars(raw.HeartbeatHistory, isDataNode: true);

        return new UiNodeDetailModel
        {
            NodeId = ds.NodeId,
            Address = ds.Address,
            NodeKindText = "Data Server (Storage Node)",
            StatusText = ds.StatusText,
            StatusBackground = ds.StatusBadgeBackground,
            StatusForeground = ds.IsAlive ? "#166534" : "#991B1B",
            IsOffline = isOffline,
            StaleBannerText = staleBanner,
            HasTelemetry = tel is not null,
            NoTelemetryNote = tel is null
                ? "Chưa nhận được gói telemetry từ DataNode này (chờ nhịp tim kế tiếp hoặc rebuild container DataServer)."
                : "",
            CpuPercent = tel?.CpuPercent ?? 0,
            CpuText = tel is not null ? $"{tel.CpuPercent:0.0}%" : "--",
            RamPercent = tel is not null && tel.RamTotalBytes > 0
                ? Math.Clamp(tel.RamUsedBytes * 100.0 / tel.RamTotalBytes, 0.0, 100.0)
                : 0,
            RamText = tel is not null
                ? $"{FormatBytes(tel.RamUsedBytes)} / {FormatBytes(tel.RamTotalBytes)}"
                : "--",
            ShowDisk = true,
            DiskPercent = diskPct,
            DiskText = raw.CapacityBytes > 0
                ? $"{FormatBytes(usedDisk)} / {FormatBytes(raw.CapacityBytes)} ({diskPct:0.0}%)"
                : "--",
            NetRxText = tel is not null ? $"↓ {FormatRate(tel.NetRxBytesPerSec)}" : "--",
            NetTxText = tel is not null ? $"↑ {FormatRate(tel.NetTxBytesPerSec)}" : "--",
            UptimeText = tel is not null ? FormatUptime(tel.UptimeSeconds) : "--",
            ActiveRequestsText = tel is not null ? tel.ActiveRequests.ToString() : "--",
            ErrorCountText = tel is not null ? tel.ErrorCount.ToString("N0") : "--",
            HasErrors = tel is not null && tel.ErrorCount > 0,
            ChunkCountText = $"{raw.ChunkCount:N0} chunks",
            HeartbeatBars = bars,
            HeartbeatSummaryText = hbSummary,
            LogsText = tel is not null && tel.RecentLogs.Count > 0
                ? string.Join(Environment.NewLine, tel.RecentLogs)
                : ""
        };
    }

    public static UiNodeDetailModel FromMetadataNode(UiMetadataNodeItem mn, long leaderAppliedSeq)
    {
        var raw = mn.Raw;
        var tel = raw.Telemetry;
        var isOffline = mn.IsDown;

        var lag = isOffline || leaderAppliedSeq <= 0
            ? -1L
            : Math.Max(0L, leaderAppliedSeq - raw.AppliedSeq);

        var lagText = isOffline
            ? "Mất kết nối"
            : lag == 0
                ? "0 (Đồng bộ)"
                : lag > 0
                    ? $"Trễ {lag:N0} lệnh"
                    : "—";
        var lagBrush = isOffline
            ? "#DC2626"
            : lag == 0
                ? "#166534"
                : "#D97706";

        var staleBanner = isOffline
            ? "Node Metadata đang DOWN — không phản hồi Raft heartbeat."
            : "";

        var (bars, hbSummary) = BuildHeartbeatBars(raw.HeartbeatHistory, isDataNode: false);

        return new UiNodeDetailModel
        {
            NodeId = mn.NodeId,
            Address = mn.Address,
            NodeKindText = "Metadata Server (Raft Node)",
            StatusText = $"{mn.RoleText} · {mn.HealthText}",
            StatusBackground = mn.HealthBadgeBackground,
            StatusForeground = mn.HealthBadgeForeground,
            IsOffline = isOffline,
            StaleBannerText = staleBanner,
            HasTelemetry = tel is not null,
            NoTelemetryNote = tel is null
                ? (mn.IsLeader
                    ? "Đang chờ cập nhật telemetry từ Metadata Leader."
                    : "Follower không đẩy CPU/RAM trực tiếp về Leader; đang giám sát qua trạng thái Raft (Term, AppliedSeq, Lag & nhịp sống).")
                : "",
            CpuPercent = tel?.CpuPercent ?? 0,
            CpuText = tel is not null ? $"{tel.CpuPercent:0.0}%" : "--",
            RamPercent = tel is not null && tel.RamTotalBytes > 0
                ? Math.Clamp(tel.RamUsedBytes * 100.0 / tel.RamTotalBytes, 0.0, 100.0)
                : 0,
            RamText = tel is not null
                ? $"{FormatBytes(tel.RamUsedBytes)} / {FormatBytes(tel.RamTotalBytes)}"
                : "--",
            ShowDisk = false,
            NetRxText = tel is not null ? $"↓ {FormatRate(tel.NetRxBytesPerSec)}" : "--",
            NetTxText = tel is not null ? $"↑ {FormatRate(tel.NetTxBytesPerSec)}" : "--",
            UptimeText = tel is not null ? FormatUptime(tel.UptimeSeconds) : "--",
            ActiveRequestsText = tel is not null ? tel.ActiveRequests.ToString() : "--",
            ErrorCountText = tel is not null ? tel.ErrorCount.ToString("N0") : "--",
            HasErrors = tel is not null && tel.ErrorCount > 0,
            ShowRaftSection = true,
            RaftRoleText = mn.RoleText,
            RaftTermText = mn.TermText,
            RaftAppliedSeqText = mn.SyncText,
            RaftLagText = lagText,
            RaftLagBrush = lagBrush,
            HeartbeatBars = bars,
            HeartbeatSummaryText = hbSummary,
            LogsText = tel is not null && tel.RecentLogs.Count > 0
                ? string.Join(Environment.NewLine, tel.RecentLogs)
                : ""
        };
    }

    private static (List<UiHeartbeatBar> Bars, string Summary) BuildHeartbeatBars(ValueList<HeartbeatSample>? history, bool isDataNode)
    {
        if (history is null || history.Count == 0)
        {
            return ([], "Chưa có dữ liệu nhịp tim.");
        }

        var bars = new List<UiHeartbeatBar>(history.Count);
        var aliveCount = 0;
        foreach (var s in history)
        {
            if (s.Alive) aliveCount++;
            double height;
            string brush;
            if (!s.Alive)
            {
                height = 10;
                brush = "#EF4444";
            }
            else if (isDataNode && s.IntervalSeconds > 5.0)
            {
                height = Math.Clamp(22 + s.IntervalSeconds * 2.5, 22, 46);
                brush = "#F59E0B";
            }
            else
            {
                height = Math.Clamp(26 + (s.IntervalSeconds / 6.0) * 16.0, 24, 44);
                brush = "#10B981";
            }

            var localTime = s.Timestamp.ToLocalTime().ToString("HH:mm:ss");
            var state = s.Alive ? "ALIVE" : "MẤT NHỊP";
            var tip = isDataNode
                ? $"{localTime} · chu kỳ {s.IntervalSeconds:0.1}s · {state}"
                : $"{localTime} · {state}";

            bars.Add(new UiHeartbeatBar
            {
                BarHeight = height,
                BarBrush = brush,
                Tooltip = tip
            });
        }

        var pct = Math.Round(aliveCount * 100.0 / history.Count, 1);
        var summary = $"{history.Count} mẫu gần nhất · Ổn định {pct:0.#}% ({aliveCount}/{history.Count} ALIVE)";
        return (bars, summary);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return idx == 0 ? $"{value:0} {units[idx]}" : $"{value:0.##} {units[idx]}";
    }

    private static string FormatRate(long bytesPerSec) => $"{FormatBytes(bytesPerSec)}/s";

    private static string FormatUptime(long seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalDays >= 1) return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
        if (ts.TotalHours >= 1) return $"{ts.Hours}h {ts.Minutes}m {ts.Seconds}s";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m {ts.Seconds}s";
        return $"{ts.Seconds}s";
    }
}