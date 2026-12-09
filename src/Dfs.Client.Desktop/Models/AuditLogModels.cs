using System;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public sealed record UiAuditUserOption(string? UserId, string DisplayLabel)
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
    public string Target => Raw.Target;
    public bool Allowed => Raw.Allowed;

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
