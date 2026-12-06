using System.Buffers;
using Dfs.Shared.Metadata;
using DotNext.IO;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;

namespace Dfs.Consensus;

/// <summary>
/// DotNext Raft <see cref="IStateMachine"/> that deserializes committed <see cref="CommandCodec"/> entries
/// and applies them deterministically to <see cref="IMetadataStateApplier"/>.
/// </summary>
internal sealed class RaftMetadataStateMachine : IStateMachine
{
    private readonly IMetadataStateApplier _applier;

    public RaftMetadataStateMachine(IMetadataStateApplier applier)
    {
        _applier = applier ?? throw new ArgumentNullException(nameof(applier));
    }

    /// <inheritdoc />
    public long Version => 1;

    /// <inheritdoc />
    public ISnapshot? Snapshot => null;

    /// <inheritdoc />
    public async ValueTask<long> ApplyAsync(LogEntry entry, CancellationToken token)
    {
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

        return 0L;
    }

    /// <inheritdoc />
    public ValueTask RestoreAsync(CancellationToken token) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask ReclaimGarbageAsync(long watermark, CancellationToken token) => ValueTask.CompletedTask;
}
