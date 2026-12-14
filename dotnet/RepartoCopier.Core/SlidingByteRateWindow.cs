using System.Diagnostics;

namespace RepartoCopier.Core;

/// <summary>
/// Thread-safe sliding throughput window. Stores cumulative byte samples and
/// derives rates from actual recent progress, not an EWMA or instantaneous burst.
/// One implementation is shared by global diagnostics and each destination.
/// </summary>
internal sealed class SlidingByteRateWindow
{
    private static readonly TimeSpan Retention = TimeSpan.FromSeconds(12);
    private readonly object _gate = new();
    private readonly Queue<Sample> _samples = new();
    private long _totalBytes;
    private int _lastBytes;

    internal void Record(int bytes) => Record(bytes, Stopwatch.GetTimestamp());

    internal void Record(int bytes, long timestamp)
    {
        if (bytes <= 0)
            return;
        lock (_gate)
        {
            _totalBytes = checked(_totalBytes + bytes);
            _lastBytes = bytes;
            _samples.Enqueue(new Sample(timestamp, _totalBytes));
            TrimLocked(timestamp);
        }
    }

    internal SlidingByteRateSnapshot Snapshot() => Snapshot(Stopwatch.GetTimestamp());

    internal SlidingByteRateSnapshot Snapshot(long now)
    {
        lock (_gate)
        {
            TrimLocked(now);
            var five = now - 5 * Stopwatch.Frequency;
            var ten = now - 10 * Stopwatch.Frequency;
            Sample? tenBaseline = null;
            Sample? fiveBaseline = null;
            foreach (var sample in _samples)
            {
                if (sample.Timestamp < ten)
                    continue;
                tenBaseline ??= sample;
                if (sample.Timestamp >= five)
                {
                    fiveBaseline = sample;
                    break;
                }
            }

            return new SlidingByteRateSnapshot(
                RateLocked(fiveBaseline, five, now),
                RateLocked(tenBaseline, ten, now));
        }
    }

    private double RateLocked(Sample? baseline, long cutoff, long now)
    {
        if (baseline is not { } first)
            return 0;

        // A single write after a quiet interval has no second sample to subtract from.
        // Count that write over the full window, keeping the first-ever sample as the initial baseline.
        if (first.TotalBytes == _totalBytes && _totalBytes > _lastBytes && first.Timestamp > cutoff)
            return _lastBytes / Stopwatch.GetElapsedTime(cutoff, now).TotalSeconds;

        var elapsed = Stopwatch.GetElapsedTime(first.Timestamp, now).TotalSeconds;
        return elapsed > 0 ? (_totalBytes - first.TotalBytes) / elapsed : 0;
    }

    private void TrimLocked(long now)
    {
        var cutoff = now - (long)(Retention.TotalSeconds * Stopwatch.Frequency);
        while (_samples.Count > 1 && _samples.Peek().Timestamp < cutoff)
            _samples.Dequeue();
    }

    private readonly record struct Sample(long Timestamp, long TotalBytes);
}

internal readonly record struct SlidingByteRateSnapshot(
    double FiveSecondsBytesPerSecond,
    double TenSecondsBytesPerSecond);