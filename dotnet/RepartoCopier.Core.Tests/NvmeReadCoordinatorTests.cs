using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepartoCopier.Core;

namespace RepartoCopier.Core.Tests;

[TestClass]
public sealed class NvmeReadCoordinatorTests
{
    [TestMethod]
    public async Task FourMatchingRequestsUseOneReadAndLateReadersProceedIndependently()
    {
        var telemetry = new CopyTelemetry();
        var coordinator = new NvmeReadCoordinator(telemetry);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffers = Enumerable.Range(0, 4).Select(_ => new byte[4096]).ToArray();
        var reads = 0;
        async Task<int> Read(byte[] bytes)
        {
            Interlocked.Increment(ref reads);
            await gate.Task;
            Array.Fill(bytes, (byte)42);
            return bytes.Length;
        }

        var pending = buffers.Select(bytes => coordinator.ReadAsync("a", 0, bytes,
            () => Read(bytes), CancellationToken.None)).ToArray();
        gate.SetResult();
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, reads);
        Assert.AreEqual(3L * 4096, telemetry.Snapshot().CoalescedSourceBytes);
        foreach (var bytes in buffers)
            Assert.IsTrue(bytes.All(value => value == 42));
        await coordinator.ReadAsync("a", 0, buffers[0], () => Read(buffers[0]), CancellationToken.None);
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    public async Task OtherOffsetsFilesAndLengthsProceedWhileOneRequestIsBlocked()
    {
        var coordinator = new NvmeReadCoordinator(new CopyTelemetry());
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = coordinator.ReadAsync("a", 0, new byte[8], () => gate.Task, CancellationToken.None);
        try
        {
            foreach (var (path, offset, length) in new[] { ("b", 0, 8), ("a", 8, 8), ("a", 0, 4) })
            {
                var read = coordinator.ReadAsync(path, offset, new byte[length],
                    () => Task.FromResult(length), CancellationToken.None);
                Assert.AreEqual(length, await read.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            gate.SetResult(8);
            await pending;
        }
    }

    [TestMethod]
    public async Task ShortReadRetriesLocallyAndCancellationProtectsBorrowedMemory()
    {
        var coordinator = new NvmeReadCoordinator(new CopyTelemetry());
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.ReadAsync("a", 0, new byte[8], () => gate.Task, CancellationToken.None);
        var retry = coordinator.ReadAsync("a", 0, new byte[8], () => Task.FromResult(8), CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var cancelled = coordinator.ReadAsync("a", 0, new byte[8], () => Task.FromResult(8), cancel.Token);
        cancel.Cancel();
        Assert.IsFalse(cancelled.IsCompleted);
        gate.SetResult(3);
        Assert.AreEqual(3, await first);
        Assert.AreEqual(8, await retry);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled);
    }
}
