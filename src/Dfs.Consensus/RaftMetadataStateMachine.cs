using System.Buffers;
using System.Globalization;
using Dfs.Shared.Metadata;
using DotNext.IO;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;

namespace Dfs.Consensus;

/// <summary>
/// DotNext Raft <see cref="IStateMachine"/> that deserializes committed <see cref="CommandCodec"/> entries,
/// applies them deterministically to <see cref="IMetadataStateApplier"/>, and manages SQLite snapshots
/// for log compaction and InstallSnapshot catch-up.
/// </summary>
internal sealed class RaftMetadataStateMachine : IStateMachine
{
    private const string SnapshotPrefix = "snapshot-";
    private const string SnapshotExtension = ".db";

    private readonly IMetadataStateApplier _applier;
    private readonly string _snapshotDirectory;
    private readonly int _snapshotIntervalOps;
    private SqliteRaftSnapshot? _snapshot;
    private int _opsSinceSnapshot;

    public RaftMetadataStateMachine(
        IMetadataStateApplier applier,
        string snapshotDirectory,
        int snapshotIntervalOps = 100)
    {
        _applier = applier ?? throw new ArgumentNullException(nameof(applier));
        if (string.IsNullOrWhiteSpace(snapshotDirectory))
        {
            throw new ArgumentException("Snapshot directory must be non-empty.", nameof(snapshotDirectory));
        }

        _snapshotDirectory = snapshotDirectory;
        _snapshotIntervalOps = snapshotIntervalOps;
        Directory.CreateDirectory(_snapshotDirectory);
    }

    /// <inheritdoc />
    public long Version => 1;

    /// <inheritdoc />
    public ISnapshot? Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Gets the Raft log index of the latest persisted SQLite snapshot, or 0 if none exists.</summary>
    public long LastSnapshotIndex => Snapshot?.Index ?? 0L;

    /// <inheritdoc />
    public async ValueTask<long> ApplyAsync(LogEntry entry, CancellationToken token)
    {
        if (entry.IsSnapshot)
        {
            return await InstallIncomingSnapshotAsync(entry, token).ConfigureAwait(false);
        }

        if (entry.IsConfiguration || entry.Index <= _applier.AppliedSeq())
        {
            return 0L;
        }

        byte[] payload;
        if (entry.TryGetPayload(out var memory))
        {
            if (memory.IsEmpty)
            {
                return 0L;
            }

            payload = memory.ToArray();
        }
        else
        {
            payload = await entry.ToByteArrayAsync(token: token).ConfigureAwait(false);
            if (payload.Length == 0)
            {
                return 0L;
            }
        }

        var command = CommandCodec.Deserialize(payload);
        var rejected = _applier.Validate(command);
        CommandResult result;
        if (rejected is null)
        {
            _applier.Apply(entry.Index, command);
            result = CommandResult.Ok(entry.Index);
        }
        else
        {
            _applier.AdvanceAppliedSeq(entry.Index);
            result = rejected;
        }

        if (entry.Context is TaskCompletionSource<CommandResult> tcs)
        {
            tcs.TrySetResult(result);
        }

        _opsSinceSnapshot++;
        if (_snapshotIntervalOps > 0 && _opsSinceSnapshot >= _snapshotIntervalOps)
        {
            return TakeLocalSnapshot(entry.Index, entry.Term);
        }

        return 0L;
    }

    /// <inheritdoc />
    public ValueTask RestoreAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (!Directory.Exists(_snapshotDirectory))
        {
            return ValueTask.CompletedTask;
        }

        var candidates = new List<(string Path, long Index, long Term)>();
        foreach (var file in Directory.EnumerateFiles(_snapshotDirectory, SnapshotPrefix + "*" + SnapshotExtension))
        {
            var fileName = Path.GetFileName(file);
            if (TryParseSnapshotFileName(fileName, out var index, out var term))
            {
                candidates.Add((file, index, term));
            }
        }

        candidates.Sort(static (a, b) =>
        {
            var cmp = b.Index.CompareTo(a.Index);
            return cmp != 0 ? cmp : b.Term.CompareTo(a.Term);
        });

        foreach (var candidate in candidates)
        {
            if (new FileInfo(candidate.Path).Length == 0)
            {
                continue;
            }

            if (_applier.AppliedSeq() < candidate.Index)
            {
                try
                {
                    _applier.RestoreFromSnapshot(candidate.Path);
                }
                catch (InvalidDataException)
                {
                    continue;
                }
            }

            var timestamp = new DateTimeOffset(File.GetLastWriteTimeUtc(candidate.Path), TimeSpan.Zero);
            Volatile.Write(ref _snapshot, new SqliteRaftSnapshot(candidate.Path, candidate.Index, candidate.Term, timestamp));
            _opsSinceSnapshot = 0;
            break;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReclaimGarbageAsync(long watermark, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (!Directory.Exists(_snapshotDirectory))
        {
            return ValueTask.CompletedTask;
        }

        var activePath = Volatile.Read(ref _snapshot)?.FilePath;
        foreach (var file in Directory.EnumerateFiles(_snapshotDirectory, SnapshotPrefix + "*" + SnapshotExtension))
        {
            if (activePath is not null && string.Equals(file, activePath, StringComparison.Ordinal))
            {
                continue;
            }

            var fileName = Path.GetFileName(file);
            if (TryParseSnapshotFileName(fileName, out var index, out _) && index < watermark)
            {
                TryDeleteFile(file);
            }
        }

        return ValueTask.CompletedTask;
    }

    private async ValueTask<long> InstallIncomingSnapshotAsync(LogEntry entry, CancellationToken token)
    {
        Directory.CreateDirectory(_snapshotDirectory);

        var tmpPath = Path.Combine(
            _snapshotDirectory,
            $"{SnapshotPrefix}{entry.Index}-{entry.Term}.{Guid.NewGuid():N}.tmp");
        var dbPath = BuildSnapshotPath(entry.Index, entry.Term);

        try
        {
            await using (var fs = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                await entry.WriteToAsync(fs, token: token).ConfigureAwait(false);
                await fs.FlushAsync(token).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            _applier.RestoreFromSnapshot(tmpPath);

            File.Move(tmpPath, dbPath, overwrite: true);
            Volatile.Write(ref _snapshot, new SqliteRaftSnapshot(dbPath, entry.Index, entry.Term));
            _opsSinceSnapshot = 0;
            return entry.Index;
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private long TakeLocalSnapshot(long index, long term)
    {
        Directory.CreateDirectory(_snapshotDirectory);

        var tmpPath = Path.Combine(
            _snapshotDirectory,
            $"{SnapshotPrefix}{index}-{term}.{Guid.NewGuid():N}.tmp");
        var dbPath = BuildSnapshotPath(index, term);

        try
        {
            _applier.BackupTo(tmpPath);

            using (var fs = new FileStream(tmpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, dbPath, overwrite: true);
            Volatile.Write(ref _snapshot, new SqliteRaftSnapshot(dbPath, index, term));
            _opsSinceSnapshot = 0;
            return index;
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private string BuildSnapshotPath(long index, long term) =>
        Path.Combine(
            _snapshotDirectory,
            string.Create(CultureInfo.InvariantCulture, $"{SnapshotPrefix}{index}-{term}{SnapshotExtension}"));

    private static bool TryParseSnapshotFileName(string fileName, out long index, out long term)
    {
        index = 0;
        term = 0;

        if (!fileName.StartsWith(SnapshotPrefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(SnapshotExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var body = fileName.AsSpan(SnapshotPrefix.Length, fileName.Length - SnapshotPrefix.Length - SnapshotExtension.Length);
        var dash = body.IndexOf('-');
        if (dash <= 0 || dash >= body.Length - 1)
        {
            return false;
        }

        return long.TryParse(body[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
               index > 0 &&
               long.TryParse(body[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out term) &&
               term >= 0;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
