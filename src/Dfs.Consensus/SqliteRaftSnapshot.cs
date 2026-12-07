using DotNext.IO;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;

namespace Dfs.Consensus;

/// <summary>
/// File-backed DotNext Raft <see cref="ISnapshot"/> streaming a point-in-time SQLite database file.
/// </summary>
internal sealed class SqliteRaftSnapshot : ISnapshot
{
    private readonly string _filePath;
    private readonly long _length;

    public SqliteRaftSnapshot(string filePath, long index, long term, DateTimeOffset? timestamp = null)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _length = new FileInfo(_filePath).Length;
        Index = index;
        Term = term;
        Timestamp = timestamp ?? DateTimeOffset.UtcNow;
    }

    internal string FilePath => _filePath;

    /// <inheritdoc />
    public long Index { get; }

    /// <inheritdoc />
    public long Term { get; }

    /// <inheritdoc />
    public bool IsSnapshot => true;

    /// <inheritdoc />
    public DateTimeOffset Timestamp { get; }

    /// <inheritdoc />
    public bool IsReusable => true;

    /// <inheritdoc />
    public long? Length => _length;

    /// <inheritdoc />
    public int? CommandId => null;

    /// <inheritdoc />
    public async ValueTask WriteToAsync<TWriter>(TWriter writer, CancellationToken token)
        where TWriter : notnull, IAsyncBinaryWriter
    {
        await using var stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 65536,
            useAsync: true);

        await writer.CopyFromAsync(stream, token: token).ConfigureAwait(false);
    }
}
