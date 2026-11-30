using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Services;

public sealed class DfsConflictResolutionService : IConflictResolutionService
{
    private readonly IDfsClient _client;

    public DfsConflictResolutionService(IDfsClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<ConflictServerInfo?> FetchServerInfoAsync(
        string filePath,
        int? hintedCurrentVersion,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        ItemInfo? stat = null;
        try
        {
            stat = await _client.StatAsync(filePath, cancellationToken);
        }
        catch
        {
            // Ignore stat failure and try ListVersions or hinted version.
        }

        VersionInfo? latestVersion = null;
        try
        {
            var versions = await _client.ListVersionsAsync(filePath, cancellationToken);
            latestVersion = versions.OrderByDescending(v => v.Version).FirstOrDefault();
        }
        catch
        {
            // Ignore ListVersions failure if not supported or unauthorized.
        }

        var currentVersion = latestVersion?.Version ?? stat?.CurrentVersion ?? hintedCurrentVersion ?? 0;
        if (currentVersion <= 0 && stat == null && latestVersion == null)
        {
            return null;
        }

        return new ConflictServerInfo(
            CurrentVersion: currentVersion,
            SizeBytes: latestVersion?.Size ?? stat?.Size,
            ModifiedBy: latestVersion?.CreatedBy ?? stat?.OwnerId,
            ModifiedAt: latestVersion?.CreatedAt ?? stat?.ModifiedAt);
    }

    public Task<CommitUploadResponse> SaveAsCopyAsync(
        string newFilePath,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newFilePath);
        ArgumentNullException.ThrowIfNull(content);

        if (content.CanSeek)
        {
            content.Position = 0;
        }

        return _client.UploadFileAsync(newFilePath, content, baseVersion: 0, cancellationToken);
    }

    public async Task ReloadLatestAsync(
        string filePath,
        int version,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(openDestination);

        // Download into a temporary staging file first so the local file is never truncated if download fails.
        var tempPath = Path.Combine(Path.GetTempPath(), $"dfs-reload-{Guid.NewGuid():N}.tmp");
        await using var staging = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        await _client.DownloadFileAsync(filePath, staging, version, cancellationToken);

        staging.Position = 0;
        await using var destination = openDestination();
        await staging.CopyToAsync(destination, cancellationToken);
        await destination.FlushAsync(cancellationToken);
    }
}
