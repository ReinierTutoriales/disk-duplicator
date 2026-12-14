namespace RepartoCopier.Core;

/// <summary>Shares in-flight reads and completed blocks until their original writer returns
/// the pages. Each recipient uses its own aligned pool for hashing and writing.</summary>
internal sealed class NvmeReadCoordinator(CopyTelemetry telemetry)
{
    private readonly record struct Block(string Path, long Offset, int Length);
    private sealed record Follower(Memory<byte> Buffer, TaskCompletionSource<bool> Ready);
    private readonly object _gate = new();
    private readonly Dictionary<Block, ReadEntry> _reads = new();

    private sealed class ReadEntry
    {
        // Followers and Published are accessed under the coordinator gate.
        internal List<Follower>? Followers;
        internal bool Published;
        private readonly object _copyGate = new();
        private ReadOnlyMemory<byte> _data;

        internal void Publish(ReadOnlyMemory<byte> data)
        {
            _data = data;
            Published = true;
        }

        internal bool TryCopyTo(Memory<byte> destination)
        {
            // Serialize only with retirement of this block, never with disk I/O.
            lock (_copyGate)
            {
                if (_data.IsEmpty)
                    return false;
                _data.CopyTo(destination);
                return true;
            }
        }

        internal void Retire()
        {
            lock (_copyGate)
                _data = default;
        }
    }

    private void Retire(Block key, ReadEntry entry)
    {
        lock (_gate)
            _reads.Remove(key);
        // A reader may already have found the entry. Finish any active memory copy
        // before the pool can recycle the pages, or make a late lookup miss.
        entry.Retire();
    }

    internal async Task<int> ReadAsync(string path, long offset, Memory<byte> buffer,
        Func<Task<int>> readSource, CancellationToken token, SharedFanoutBufferPool.Lease? lease = null)
    {
        token.ThrowIfCancellationRequested();
        var key = new Block(path, offset, buffer.Length);
        TaskCompletionSource<bool>? ready = null;
        ReadEntry entry;
        bool leader;
        lock (_gate)
        {
            if (_reads.TryGetValue(key, out var current))
            {
                leader = false;
                entry = current;
                if (!entry.Published)
                {
                    ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    (entry.Followers ??= []).Add(new Follower(buffer, ready));
                }
            }
            else
            {
                leader = true;
                entry = new ReadEntry();
                _reads.Add(key, entry);
            }
        }

        if (!leader)
        {
            // A pending follower cannot abandon its memory while the leader may write it.
            var complete = ready is null
                ? entry.TryCopyTo(buffer)
                : await ready.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!complete)
                return await readSource().ConfigureAwait(false);
            telemetry.RecordCoalescedSourceBytes(buffer.Length, resident: ready is null);
            return buffer.Length;
        }

        var read = 0;
        try
        {
            read = await readSource().ConfigureAwait(false);
            return read;
        }
        finally
        {
            List<Follower>? followers;
            lock (_gate)
            {
                followers = entry.Followers;
                entry.Followers = null;
                if (read == buffer.Length && lease is not null)
                {
                    lease.BeforeReturn = () => Retire(key, entry);
                    entry.Publish(buffer);
                }
                else
                    _reads.Remove(key);
            }
            if (followers is not null)
            {
                foreach (var follower in followers)
                {
                    if (read == buffer.Length)
                        buffer.CopyTo(follower.Buffer);
                    follower.Ready.SetResult(read == buffer.Length);
                }
            }
        }
    }
}
