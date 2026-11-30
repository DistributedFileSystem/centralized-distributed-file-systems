using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Services;

public interface IConflictResolutionService
{
    Task<ConflictServerInfo?> FetchServerInfoAsync(
        string filePath,
        int? hintedCurrentVersion,
        CancellationToken cancellationToken = default);

    Task<CommitUploadResponse> SaveAsCopyAsync(
        string newFilePath,
        Stream content,
        CancellationToken cancellationToken = default);

    Task ReloadLatestAsync(
        string filePath,
        int version,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default);
}
