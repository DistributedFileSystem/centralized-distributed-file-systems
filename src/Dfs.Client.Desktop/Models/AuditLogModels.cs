using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public sealed record UiAuditUserOption(string? UserId, string DisplayLabel)
{
    public override string ToString() => DisplayLabel;
}

public sealed record UiAuditActionFilterOption(string Key, string DisplayLabel)
{
    public override string ToString() => DisplayLabel;
}

public sealed record UiAuditChunkDetail(
    string ChunkLabel,
    string DataNodes,
    string SizeText,
    string Sha256Short,
    string Sha256Full);

public sealed class UiAuditEntryItem
{
    private readonly string? _resolvedUsername;
    private readonly List<UiAuditChunkDetail> _chunkDetails = [];

    public AuditEntry Raw { get; }

    public long Seq => Raw.Seq;
    public DateTime Time => Raw.Time;
    public string UserId => Raw.UserId;
    public string UserDisplay => string.IsNullOrWhiteSpace(_resolvedUsername) ? UserId : _resolvedUsername;
    public string UserTooltip => string.IsNullOrWhiteSpace(_resolvedUsername) ? UserId : $"{_resolvedUsername} ({UserId})";
    public string Action => Raw.Action;
    public string ActionDisplay => string.Equals(Raw.Action, "Open", StringComparison.OrdinalIgnoreCase) ? "Download" : Raw.Action;
    public string ActionTooltip => string.Equals(Raw.Action, "Open", StringComparison.OrdinalIgnoreCase) ? "Download (Open)" : Raw.Action;
    public string Target => Raw.Target;
    public bool Allowed => Raw.Allowed;

    public string SeqText => $"#{Seq}";
    public string FormattedTime => Time.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    public string ResultText => Allowed ? "ALLOWED" : "DENIED";
    public string ResultBadgeBackground => Allowed ? "#DCFCE7" : "#FEE2E2";
    public string ResultBadgeForeground => Allowed ? "#166534" : "#991B1B";

    public string LeaderNode { get; } = "—";
    public string DataNodesSummary { get; } = "—";
    public string FileMetaSummary { get; } = "—";
    public string ReasonText { get; } = "";
    public bool HasReason => !string.IsNullOrWhiteSpace(ReasonText);
    public bool HasFileMeta => FileMetaSummary != "—";
    public bool HasDataNodes => DataNodesSummary != "—";
    public IReadOnlyList<UiAuditChunkDetail> ChunkDetails => _chunkDetails;
    public bool HasChunkDetails => _chunkDetails.Count > 0;
    public string PrettyDetailsJson { get; } = "";
    public bool HasPrettyDetailsJson => !string.IsNullOrWhiteSpace(PrettyDetailsJson);

    public bool MatchesActionFilter(string? filterKey) => filterKey switch
    {
        null or "" or "all" => true,
        "download" => string.Equals(Action, "Open", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Action, "Download", StringComparison.OrdinalIgnoreCase),
        "upload" => Action is "CreateUpload" or "CommitUpload" or "AbortUpload",
        "file" => Action is "CreateFolder" or "Rename" or "Move" or "DeleteItem" or "ListDir",
        "auth" => Action is "Login" or "Logout" or "RegisterUser",
        "admin" => Action is not ("Open" or "Download" or "CreateUpload" or "CommitUpload" or "AbortUpload"
            or "CreateFolder" or "Rename" or "Move" or "DeleteItem" or "ListDir"
            or "Login" or "Logout" or "RegisterUser"),
        _ => string.Equals(Action, filterKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ActionDisplay, filterKey, StringComparison.OrdinalIgnoreCase)
    };

    public UiAuditEntryItem(AuditEntry raw, string? resolvedUsername = null)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
        _resolvedUsername = resolvedUsername;

        if (string.IsNullOrWhiteSpace(raw.Details))
            return;

        try
        {
            using var doc = JsonDocument.Parse(raw.Details);
            var root = doc.RootElement;
            PrettyDetailsJson = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });

            if (root.TryGetProperty("leaderNodeId", out var leader) && leader.ValueKind == JsonValueKind.String)
                LeaderNode = leader.GetString() ?? "—";

            if (root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                var errCode = root.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String
                    ? $"[{ec.GetString()}] "
                    : "";
                ReasonText = $"{errCode}{reason.GetString()}";
            }

            if (root.TryGetProperty("dataNodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                var list = nodes.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()!)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();
                if (list.Count > 0)
                    DataNodesSummary = string.Join(", ", list);
            }

            var metaParts = new List<string>();
            if (root.TryGetProperty("fileSize", out var fs) && fs.ValueKind == JsonValueKind.Number && fs.TryGetInt64(out var sizeBytes))
                metaParts.Add(FormatBytes(sizeBytes));
            if (root.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Number && ver.TryGetInt32(out var v) && v > 0)
                metaParts.Add($"v{v}");
            if (root.TryGetProperty("chunkCount", out var cc) && cc.ValueKind == JsonValueKind.Number && cc.TryGetInt32(out var count))
                metaParts.Add($"{count} chunk");
            if (metaParts.Count > 0)
                FileMetaSummary = string.Join(" · ", metaParts);

            if (root.TryGetProperty("chunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
            {
                foreach (var ch in chunks.EnumerateArray())
                {
                    var idx = ch.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var i) ? i : 0;
                    var cid = ch.TryGetProperty("chunkId", out var idEl) ? idEl.GetString() ?? "" : "";
                    var shortId = cid.Length > 14 ? cid[..14] + "…" : cid;
                    var cSize = ch.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sz) ? FormatBytes(sz) : "—";
                    var sha = ch.TryGetProperty("sha256", out var shEl) ? shEl.GetString() ?? "" : "";
                    var shaShort = sha.Length > 12 ? $"{sha[..6]}…{sha[^4..]}" : (string.IsNullOrWhiteSpace(sha) ? "—" : sha);
                    var srvs = ch.TryGetProperty("servers", out var svEl) && svEl.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", svEl.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()))
                        : "—";
                    _chunkDetails.Add(new UiAuditChunkDetail($"#{idx} · {shortId}", srvs, cSize, shaShort, sha));
                }
            }
        }
        catch
        {
            PrettyDetailsJson = raw.Details;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0).ToString("0.##", CultureInfo.InvariantCulture)} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{(bytes / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture)} MB";
        return $"{(bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture)} GB";
    }
}
