using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace RepartoCopier.Core.Tests;

[TestClass]
public sealed class SharedFanoutBufferPoolTests
{
    [TestMethod]
    public async Task ConcurrentReleasesRecycleTheWholeBlockExactlyOnce()
    {
        var page = Environment.SystemPageSize;
        using var pool = new SharedFanoutBufferPool(2 * page);
        for (var round = 0; round < 64; round++)
        {
            using var lease = await pool.RentAsync(2 * page, page, 8, CancellationToken.None);
            var waiting = pool.RentAsync(2 * page, page, 1, CancellationToken.None).AsTask();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releases = Enumerable.Range(0, 7).Select(async _ =>
            {
                await start.Task;
                return lease.ReleaseReference();
            }).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(releases);
            Assert.IsFalse(results.Any(last => last));
            Assert.IsFalse(waiting.IsCompleted);
            Assert.AreEqual(2 * page, pool.UsedBytes);
            Assert.IsTrue(lease.ReleaseReference());
            using var recycled = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(0, pool.UsedBytes);
    }

    [TestMethod]
    public async Task ConcurrentLastReferencesReturnAllPages()
    {
        var page = Environment.SystemPageSize;
        using var pool = new SharedFanoutBufferPool(page);
        for (var round = 0; round < 512; round++)
        {
            using var lease = await pool.RentAsync(page, page, 4, CancellationToken.None);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releases = Enumerable.Range(0, 4).Select(async _ =>
            {
                await start.Task;
                return lease.ReleaseReference();
            }).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(releases);
            Assert.AreEqual(1, results.Count(last => last));
            Assert.AreEqual(0, pool.UsedBytes);
        }
    }

    [TestMethod]
    public async Task FreeRunCrossingSearchCursorCanBeRentedWithoutWaiting()
    {
        var page = Math.Max(4096, Environment.SystemPageSize);
        using var pool = new SharedFanoutBufferPool(2 * page);
        var first = await pool.RentAsync(page, page, 1, CancellationToken.None);
        first.ReleaseReference(); // Cursor is in the middle of an entirely free pool.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var whole = await pool.RentAsync(2 * page, page, 1, timeout.Token);
        Assert.AreEqual(pool.CapacityBytes, pool.UsedBytes);
    }

    [TestMethod]
    public void DisposedPoolDoesNotRetainPinnedStorageWhileOwnerRemainsAlive()
    {
        using var pool = new SharedFanoutBufferPool(8 * Environment.SystemPageSize);
        var storage = CaptureStorage(pool);
        pool.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(storage.IsAlive, "The disposed COPY pool must not retain its backing array during VERIFY.");
        GC.KeepAlive(pool);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureStorage(SharedFanoutBufferPool pool) =>
        new(typeof(SharedFanoutBufferPool).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pool)!);

    [TestMethod]
    public async Task DisposalRejectsOutstandingReferencesAndRentAfterRelease()
    {
        using var pool = new SharedFanoutBufferPool(2 * Environment.SystemPageSize);
        var lease = await pool.RentAsync(Environment.SystemPageSize, Environment.SystemPageSize, 1, CancellationToken.None);
        Assert.ThrowsExactly<InvalidOperationException>(() => pool.Dispose());
        Assert.IsTrue(lease.ReleaseReference());
        pool.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await pool.RentAsync(Environment.SystemPageSize, Environment.SystemPageSize, 1, CancellationToken.None));
    }

    [TestMethod]
    public async Task PagesRecycleOnlyAfterEveryDestinationReleases()
    {
        using var pool = new SharedFanoutBufferPool(4 * Environment.SystemPageSize);
        var bytes = 2 * Environment.SystemPageSize;
        var lease = await pool.RentAsync(bytes, Environment.SystemPageSize, 3, CancellationToken.None);
        Assert.AreEqual(bytes, pool.UsedBytes);
        Assert.AreEqual(3, lease.RemainingReferences);

        Assert.IsFalse(lease.ReleaseReference());
        Assert.AreEqual(bytes, pool.UsedBytes);
        Assert.IsFalse(lease.ReleaseReference());
        Assert.AreEqual(bytes, pool.UsedBytes);
        Assert.IsTrue(lease.ReleaseReference());
        Assert.AreEqual(0, pool.UsedBytes);
    }

    [TestMethod]
    public async Task FullPoolBackpressuresUntilReferencedPagesReturn()
    {
        var page = Environment.SystemPageSize;
        using var pool = new SharedFanoutBufferPool(2 * page);
        var first = await pool.RentAsync(2 * page, page, 1, CancellationToken.None);
        var blocked = pool.RentAsync(page, page, 1, CancellationToken.None).AsTask();
        Assert.IsFalse(blocked.IsCompleted);

        Assert.IsTrue(first.ReleaseReference());
        var second = await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(page, pool.UsedBytes);
        Assert.IsTrue(second.ReleaseReference());
        Assert.AreEqual(0, pool.UsedBytes);
    }

    [TestMethod]
    public async Task FastDestinationCannotFreeTheSourceWindowWhileSlowDestinationStillOwnsBlocks()
    {
        var page = Environment.SystemPageSize;
        using var pool = new SharedFanoutBufferPool(4 * page);
        var first = await pool.RentAsync(2 * page, page, 2, CancellationToken.None);
        var second = await pool.RentAsync(2 * page, page, 2, CancellationToken.None);

        Assert.IsFalse(first.ReleaseReference()); // Fast destination finished block one.
        Assert.IsFalse(second.ReleaseReference()); // Fast destination finished block two.
        Assert.AreEqual(pool.CapacityBytes, pool.UsedBytes);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var nextSourceRead = pool.RentAsync(2 * page, page, 2, timeout.Token).AsTask();
        Assert.IsFalse(nextSourceRead.IsCompleted, "One slow branch retains the entire shared window.");

        Assert.IsTrue(first.ReleaseReference()); // Slow destination finally finishes one block.
        var third = await nextSourceRead.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(third.ReleaseReference());
        Assert.IsTrue(third.ReleaseReference());
        Assert.IsTrue(second.ReleaseReference());
        Assert.AreEqual(0, pool.UsedBytes);
    }

    [TestMethod]
    public async Task LeasesArePinnedAndRespectDirectIoAlignment()
    {
        var page = Environment.SystemPageSize;
        using var pool = new SharedFanoutBufferPool(8 * page);
        var alignment = Math.Min(64 * 1024, Math.Max(page, 4096));
        var lease = await pool.RentAsync(page, alignment, 1, CancellationToken.None);
        Assert.IsTrue(lease.Buffer.IsPinned);
        Assert.IsTrue(lease.IsAlignedFor(alignment));
        Assert.IsTrue(lease.ReleaseReference());
    }
}
