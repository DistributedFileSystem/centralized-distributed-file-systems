using System;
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

public sealed class UiAuditEntryItem
{
    private readonly string? _resolvedUsername;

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

    public string SeqText => $"#{Seq}";
    public string FormattedTime => Time.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    public string ResultText => Allowed ? "ALLOWED" : "DENIED";
    public string ResultBadgeBackground => Allowed ? "#DCFCE7" : "#FEE2E2";
    public string ResultBadgeForeground => Allowed ? "#166534" : "#991B1B";

    public UiAuditEntryItem(AuditEntry raw, string? resolvedUsername = null)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
        _resolvedUsername = resolvedUsername;
    }
}
