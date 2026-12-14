namespace RepartoCopier.Core;

/// <summary>Combines only overlapping requests. Each reader has already rented its own
/// aligned pages, so no writer can retain another reader's pool.</summary>
internal sealed class NvmeReadCoordinator(CopyTelemetry telemetry)
{
    private readonly record struct Block(string Path, long Offset, int Length);
    private sealed record Follower(Memory<byte> Buffer, TaskCompletionSource<bool> Ready);
    private readonly object _gate = new();
    private readonly Dictionary<Block, List<Follower>> _pending = new();

    internal async Task<int> ReadAsync(string path, long offset, Memory<byte> buffer,
        Func<Task<int>> readSource, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = new Block(path, offset, buffer.Length);
        TaskCompletionSource<bool>? ready = null;
        List<Follower> followers;
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var current))
            {
                followers = current;
                ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                followers.Add(new Follower(buffer, ready));
            }
            else
            {
                followers = [];
                _pending.Add(key, followers);
            }
        }

        if (ready is not null)
        {
            // Never abandon the rented memory while another reader can still write it.
            var complete = await ready.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!complete)
                return await readSource().ConfigureAwait(false);
            telemetry.RecordCoalescedSourceBytes(buffer.Length);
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
            // Detach before copying. Later arrivals start their own I/O immediately.
            lock (_gate)
                _pending.Remove(key);
            foreach (var follower in followers)
            {
                if (read == buffer.Length)
                    buffer.CopyTo(follower.Buffer);
                follower.Ready.SetResult(read == buffer.Length);
            }
        }
    }
}
