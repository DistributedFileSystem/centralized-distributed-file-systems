using System;
using System.IO;

namespace Dfs.Client.Desktop.Models;

public enum ConflictResolutionChoice
{
    SaveAsCopy,
    ReloadLatest
}

public sealed class ConflictContext
{
    public string FilePath { get; init; } = "";
    public int BaseVersion { get; init; }
    public DateTime? BaseFetchedAt { get; init; }
    public long LocalSizeBytes { get; init; }
    public DateTime? LocalModifiedAt { get; init; }
    public string? LocalSha256 { get; init; }

    public int ServerVersion { get; init; }
    public long? ServerSizeBytes { get; init; }
    public string? ServerModifiedBy { get; init; }
    public DateTime? ServerModifiedAt { get; init; }
    public string? ServerSha256 { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Optional provider for local file content when retrying upload as a copy.
    /// </summary>
    public Func<Stream>? OpenLocalContent { get; init; }

    /// <summary>
    /// Optional provider for local destination stream when reloading the server version.
    /// </summary>
    public Func<Stream>? OpenLocalDestination { get; init; }
}

public sealed record ConflictServerInfo(
    int CurrentVersion,
    long? SizeBytes,
    string? ModifiedBy,
    DateTime? ModifiedAt);

public sealed record ConflictResolutionResult(
    ConflictResolutionChoice? Choice,
    string? ResolvedPath = null,
    int? NewVersion = null);
