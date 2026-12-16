using System.Globalization;
using System.Security.Cryptography;
using Dfs.Shared.Messages;
using Microsoft.Data.Sqlite;

namespace Dfs.DataServer.Storage;

/// <summary>
/// Manages chunk files on disk and records chunk metadata in local SQLite index (DATA_DIR/index.db)
/// according to docs/data-model.md.
/// </summary>
public sealed class ChunkStorage : IChunkStorage, IDisposable
{
    private readonly string _dataDir;
    private readonly long _configuredCapacity;
    private readonly double _reservedHeadroomPercent;
    private readonly SqliteConnection _db;
    private readonly object _dbLock = new();

    /// <inheritdoc />
    public string ChunksDir => Path.Combine(_dataDir, "chunks");

    /// <summary>Path to the local index SQLite database.</summary>
    public string IndexPath => Path.Combine(_dataDir, "index.db");

    /// <summary>
    /// Initializes a new instance of <see cref="ChunkStorage"/>.
    /// </summary>
    /// <param name="dataDir">Base directory for chunks and index.</param>
    /// <param name="configuredCapacity">Optional explicit capacity override.</param>
    /// <param name="reservedHeadroomPercent">Optional percentage of total capacity reserved as safety headroom in [0, 100).</param>
    public ChunkStorage(string dataDir, long configuredCapacity = 0, double reservedHeadroomPercent = 0.0)
    {
        if (double.IsNaN(reservedHeadroomPercent) || reservedHeadroomPercent < 0.0 || reservedHeadroomPercent >= 100.0)
            throw new ArgumentOutOfRangeException(nameof(reservedHeadroomPercent), "ReservedHeadroomPercent must be in [0, 100).");

        _dataDir = Path.GetFullPath(dataDir);
        _configuredCapacity = configuredCapacity;
        _reservedHeadroomPercent = reservedHeadroomPercent;

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(ChunksDir);

        CleanupOrphanedTempFiles();

        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = IndexPath,
            Pooling = false
        }.ToString());
        _db.Open();

        InitializeIndex();
    }

    private void CleanupOrphanedTempFiles()
    {
        try
        {
            if (!Directory.Exists(ChunksDir)) return;

            foreach (var tempFile in Directory.EnumerateFiles(ChunksDir, "*.tmp.*", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(tempFile);
                }
                catch
                {
                    // Ignore transient lock during startup cleanup
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures on startup
        }
    }

    private void InitializeIndex()
    {
        lock (_dbLock)
        {
            using (var pragmaCmd = _db.CreateCommand())
            {
                pragmaCmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=FULL;
                    PRAGMA busy_timeout=5000;
                    """;
                pragmaCmd.ExecuteNonQuery();
            }

            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS chunks (
                    chunk_id TEXT PRIMARY KEY,
                    size INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Validates that a chunk id is non-empty, contains only valid characters, and does not perform path traversal.</summary>
    public static void ValidateChunkId(string chunkId)
    {
        if (string.IsNullOrWhiteSpace(chunkId))
            throw new DfsException(ErrorCode.BadRequest, "ChunkId must not be empty.");

        if (chunkId.Contains('/') || chunkId.Contains('\\') || chunkId.Contains(".."))
            throw new DfsException(ErrorCode.BadRequest, $"Invalid chunkId '{chunkId}': path traversal characters are forbidden.");

        foreach (var ch in chunkId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.'))
            {
                throw new DfsException(ErrorCode.BadRequest, $"Invalid character '{ch}' in chunkId '{chunkId}'.");
            }
        }
    }

    /// <summary>Resolves the chunk file path based on its first 2 characters.</summary>
    public string GetChunkFilePath(string chunkId)
    {
        ValidateChunkId(chunkId);
        var prefix = chunkId.Length >= 2 ? chunkId[..2] : "__";
        var chunksFullPath = Path.GetFullPath(ChunksDir);
        var finalPath = Path.GetFullPath(Path.Combine(chunksFullPath, prefix, $"{chunkId}.chunk"));

        var normalizedChunksPrefix = chunksFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? chunksFullPath
            : chunksFullPath + Path.DirectorySeparatorChar;

        if (!finalPath.StartsWith(normalizedChunksPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Chunk path for '{chunkId}' escapes chunks directory.");
        }

        return finalPath;
    }

    /// <inheritdoc />
    public async Task<WriteChunkResult> WriteChunkAsync(string chunkId, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        ValidateChunkId(chunkId);

        var finalPath = GetChunkFilePath(chunkId);
        var dir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(dir, $"{chunkId}.tmp.{Guid.NewGuid():N}");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(data.Span));

        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await fs.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture);
            lock (_dbLock)
            {
                var existedBefore = File.Exists(finalPath);
                File.Move(tempPath, finalPath, overwrite: true);

                try
                {
                    using var cmd = _db.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO chunks (chunk_id, size, sha256, created_at)
                        VALUES ($id, $size, $sha, $at)
                        ON CONFLICT(chunk_id) DO UPDATE SET
                            size = $size,
                            sha256 = $sha,
                            created_at = $at
                        """;
                    cmd.Parameters.AddWithValue("$id", chunkId);
                    cmd.Parameters.AddWithValue("$size", data.Length);
                    cmd.Parameters.AddWithValue("$sha", sha256);
                    cmd.Parameters.AddWithValue("$at", now);
                    cmd.ExecuteNonQuery();
                }
                catch
                {
                    if (!existedBefore && File.Exists(finalPath))
                    {
                        try { File.Delete(finalPath); } catch { /* ignore rollback failure */ }
                    }
                    throw;
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }

        return new WriteChunkResult(data.Length, sha256);
    }

    /// <inheritdoc />
    public async Task<ReadChunkResult> ReadChunkAsync(string chunkId, CancellationToken cancellationToken = default)
    {
        ValidateChunkId(chunkId);

        var finalPath = GetChunkFilePath(chunkId);
        if (!File.Exists(finalPath))
            throw new DfsException(ErrorCode.NotFound, $"Chunk '{chunkId}' not found.");

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(finalPath, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            throw new DfsException(ErrorCode.NotFound, $"Chunk '{chunkId}' not found.");
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        string? recordedSha256;
        lock (_dbLock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT sha256 FROM chunks WHERE chunk_id = $id";
            cmd.Parameters.AddWithValue("$id", chunkId);
            recordedSha256 = cmd.ExecuteScalar() as string;
        }

        if (!string.IsNullOrEmpty(recordedSha256) &&
            !string.Equals(sha256, recordedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new DfsException(
                ErrorCode.Internal,
                $"Chunk '{chunkId}' integrity check failed (bit-rot detected): expected SHA-256 '{recordedSha256}', computed '{sha256}'.");
        }

        return new ReadChunkResult(bytes, bytes.Length, sha256);
    }

    /// <inheritdoc />
    public Task<int> DeleteChunksAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        if (chunkIds is null)
            throw new DfsException(ErrorCode.BadRequest, "ChunkIds must not be null.");

        var deleted = 0;
        foreach (var chunkId in chunkIds)
        {
            ValidateChunkId(chunkId);

            var finalPath = GetChunkFilePath(chunkId);
            lock (_dbLock)
            {
                if (File.Exists(finalPath))
                {
                    try
                    {
                        File.Delete(finalPath);
                        deleted++;
                    }
                    catch (IOException)
                    {
                        // Ignore transient file IO issue during delete
                    }
                }

                if (!File.Exists(finalPath))
                {
                    using var cmd = _db.CreateCommand();
                    cmd.CommandText = "DELETE FROM chunks WHERE chunk_id = $id";
                    cmd.Parameters.AddWithValue("$id", chunkId);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        return Task.FromResult(deleted);
    }

    /// <inheritdoc />
    public Task<int> GetChunkCountAsync(CancellationToken cancellationToken = default)
    {
        lock (_dbLock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM chunks";
            var count = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            return Task.FromResult(count);
        }
    }

    /// <inheritdoc />
    public Task<long> GetFreeBytesAsync(CancellationToken cancellationToken = default)
    {
        long driveFree = 0;
        long driveTotal = 0;
        var driveInfoOk = false;

        try
        {
            var root = Path.GetPathRoot(_dataDir);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                driveFree = drive.AvailableFreeSpace;
                driveTotal = drive.TotalSize;
                driveInfoOk = true;
            }
            else
            {
                Console.Error.WriteLine($"[ChunkStorage] Could not determine path root for '{_dataDir}'.");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ChunkStorage] Failed to query DriveInfo for '{_dataDir}': {ex.Message}");
        }

        if (!driveInfoOk && _configuredCapacity <= 0)
        {
            return Task.FromResult(0L);
        }

        var inFlightTempBytes = GetInFlightTempBytes();
        var indexBytes = GetIndexFilesBytes();
        var totalBasis = _configuredCapacity > 0 ? _configuredCapacity : driveTotal;
        var reservedBytes = _reservedHeadroomPercent > 0.0
            ? (long)(totalBasis * _reservedHeadroomPercent / 100.0)
            : 0L;

        long free;
        if (_configuredCapacity > 0)
        {
            long usedBytes;
            lock (_dbLock)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(SUM(size), 0) FROM chunks";
                usedBytes = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }

            var configuredOverhead = _reservedHeadroomPercent > 0.0
                ? inFlightTempBytes + indexBytes + reservedBytes
                : inFlightTempBytes;
            var remainingConfigured = Math.Max(0L, _configuredCapacity - usedBytes - configuredOverhead);

            if (driveInfoOk)
            {
                var effectiveDriveFree = Math.Max(0L, driveFree - reservedBytes - inFlightTempBytes - indexBytes);
                free = Math.Min(effectiveDriveFree, remainingConfigured);
            }
            else
            {
                free = remainingConfigured;
            }
        }
        else
        {
            free = Math.Max(0L, driveFree - reservedBytes - inFlightTempBytes - indexBytes);
        }

        return Task.FromResult(free);
    }

    /// <inheritdoc />
    public Task<long> GetCapacityBytesAsync(CancellationToken cancellationToken = default)
    {
        if (_configuredCapacity > 0)
        {
            return Task.FromResult(_configuredCapacity);
        }

        try
        {
            var root = Path.GetPathRoot(_dataDir);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                return Task.FromResult(drive.TotalSize);
            }
            Console.Error.WriteLine($"[ChunkStorage] Could not determine path root for '{_dataDir}'.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ChunkStorage] Failed to query DriveInfo capacity for '{_dataDir}': {ex.Message}");
        }

        return Task.FromResult(0L);
    }

    private long GetInFlightTempBytes()
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(ChunksDir)) return 0;

            foreach (var tempFile in Directory.EnumerateFiles(ChunksDir, "*.tmp.*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(tempFile).Length;
                }
                catch
                {
                    // Ignore files removed concurrently
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures
        }
        return total;
    }

    private long GetIndexFilesBytes()
    {
        long total = 0;
        ReadOnlySpan<string> paths = [IndexPath, IndexPath + "-wal", IndexPath + "-shm"];
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                }
            }
            catch
            {
                // Ignore transient file access errors
            }
        }
        return total;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredChunkInfo>> ListChunksAsync(CancellationToken cancellationToken = default)
    {
        lock (_dbLock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT chunk_id, size, sha256 FROM chunks ORDER BY chunk_id";
            using var reader = cmd.ExecuteReader();
            var list = new List<StoredChunkInfo>();
            while (reader.Read())
            {
                list.Add(new StoredChunkInfo(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
            }
            return Task.FromResult<IReadOnlyList<StoredChunkInfo>>(list);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_dbLock)
        {
            _db.Dispose();
        }
    }
}
