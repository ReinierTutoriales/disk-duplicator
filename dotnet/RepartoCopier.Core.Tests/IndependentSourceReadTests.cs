using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepartoCopier.Core;

namespace RepartoCopier.Core.Tests;

[TestClass]
public sealed class IndependentSourceReadTests
{
    [TestMethod]
    public async Task CombinedPeakCountsOnlySimultaneousPagesAndWaitsForTheLastReference()
    {
        var telemetry = new CopyTelemetry();
        var page = Environment.SystemPageSize;
        using var first = new SharedFanoutBufferPool(4 * page, telemetry);
        using var second = new SharedFanoutBufferPool(4 * page, telemetry);
        using var held = await first.RentAsync(page + 1, page, 2, CancellationToken.None);
        held.ReleaseReference();
        using (await second.RentAsync(page, page, 1, CancellationToken.None))
            Assert.AreEqual(3L * page, telemetry.Snapshot().PeakCombinedBufferedBytes);
        held.ReleaseReference();
        using var later = await second.RentAsync(3 * page, page, 1, CancellationToken.None);
        Assert.AreEqual(3L * page, telemetry.Snapshot().PeakCombinedBufferedBytes);
    }

    [TestMethod]
    public async Task PoolsCannotBeHeldByAnotherDestination()
    {
        Assert.AreEqual(128 * 1024 * 1024, CopyEngine.IndependentPoolCapacity(2));
        Assert.AreEqual(64 * 1024 * 1024, CopyEngine.IndependentPoolCapacity(4));
        Assert.AreEqual(16 * 1024 * 1024, CopyEngine.IndependentPoolCapacity(16));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CopyEngine.IndependentPoolCapacity(17));
        using var slow = new SharedFanoutBufferPool(16 * 1024 * 1024);
        using var fast = new SharedFanoutBufferPool(16 * 1024 * 1024);
        using var held = await slow.RentAsync(16 * 1024 * 1024, 4096, 1, CancellationToken.None);
        using var independent = await fast.RentAsync(8 * 1024 * 1024, 4096, 1, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(16 * 1024 * 1024, slow.UsedBytes);
        Assert.AreEqual(8 * 1024 * 1024, fast.UsedBytes);
    }

    [TestMethod]
    public async Task TwoIndependentProducersCommitIdenticalBytesWithSeparateHashes()
    {
        // A local NVMe source: one reader and one pool per destination, each reading the whole source.
        var payload = Payload(9 * 1024 * 1024 + 37, 250);
        var (job, destinations, cleanup) = await RunWithSourceAsync(payload,
            device => device with { MediaKind = StorageMediaKind.SolidState, BusType = "NVMe", IsNetwork = false });
        if (job is null) return;
        await using (job)
        {
            try
            {
                foreach (var destination in destinations)
                    CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(Path.Combine(destination, "Source", "payload.bin")));
                Assert.IsTrue(job.Snapshot().All(snapshot => snapshot.Phase == DestinationPhase.Done));
                Assert.AreEqual(true, job.IndependentSourceReads);
                // Each destination records its own completion when its reader and writer finish.
                Assert.IsTrue(job.Snapshot().All(snapshot => snapshot.CopyFinishedAt is not null));
                Assert.IsTrue(job.DiagnosticsSnapshot().PeakCombinedBufferedBytes > 0);
                Assert.AreEqual(2L * payload.Length, job.DiagnosticsSnapshot().SourceHashBytes);
                Assert.AreEqual(2L * payload.Length, job.DiagnosticsSnapshot().SourceReadBytes);
            }
            finally { cleanup(); }
        }
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(8)]
    public async Task FastDestinationCommitsWhileSlowReaderStillOwnsItsFullPool(int count)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Requires the Windows storage implementation.");

        // More than one reader's pool: the blocked writer cannot let its producer finish reading.
        var payload = Payload(CopyEngine.IndependentPoolCapacity(count) + 1, 253);
        var (job, destinations, cleanup) = await RunWithSourceAsync(payload,
            device => device with { PhysicalDeviceNumber = 0, MediaKind = StorageMediaKind.SolidState,
                BusType = "NVMe", IsNetwork = false },
            whileSlowDeviceBlocked: async (running, roots, internalDisk) =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                async Task CheckFinishedAsync(int slot)
                {
                    while (running.Snapshot()[slot].Phase != DestinationPhase.Done)
                    {
                        Assert.IsFalse(running.Completion.IsCompleted, "Job ended before the fast destination finished.");
                        await Task.Delay(25, timeout.Token);
                    }

                    // Done must allow a new job to own this destination while the USB stays busy.
                    using var reopened = DestinationStateLease.Acquire(roots[slot]);
                    var bytes = await File.ReadAllBytesAsync(Path.Combine(roots[slot], "payload.bin"));
                    Assert.IsTrue(payload.AsSpan().SequenceEqual(bytes));
                }

                await CheckFinishedAsync(0);
                if (internalDisk is not null)
                {
                    await CheckFinishedAsync(2);
                    Assert.IsNull(running.Snapshot()[3].CopyFinishedAt);
                    Assert.ThrowsExactly<IOException>(() => DestinationStateLease.Acquire(roots[3]));
                    internalDisk.Dispose();
                }
                for (var slot = internalDisk is null ? 2 : 3; slot < count; slot++)
                    await CheckFinishedAsync(slot);

                Assert.AreEqual(true, running.IndependentSourceReads);
                Assert.IsFalse(running.Completion.IsCompleted);
                Assert.IsNull(running.Snapshot()[1].CopyFinishedAt);
                Assert.ThrowsExactly<IOException>(() => DestinationStateLease.Acquire(roots[1]));
            }, destinationCount: count, nvmeDestinations: count == 3);
        if (job is null) return;
        await using (job)
        {
            try
            {
                Assert.IsTrue(job.Snapshot().All(snapshot => snapshot.Phase == DestinationPhase.Done));
                var metrics = job.DiagnosticsSnapshot();
                Assert.AreEqual((long)count * payload.Length, metrics.SourceHashBytes);
                Assert.AreEqual(metrics.SourceHashBytes, metrics.SourceReadBytes + metrics.CoalescedSourceBytes);
                var slow = await File.ReadAllBytesAsync(Path.Combine(destinations[1], "Source", "payload.bin"));
                Assert.IsTrue(payload.AsSpan().SequenceEqual(slow));
            }
            finally { cleanup(); }
        }
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task SingleStreamSourceIsReadOnceWithReadAheadForEveryDestination(int count)
    {
        // A USB hard disk: splitting it between readers divides its rate, so one shared reader feeds every
        // destination and keeps the next block in flight. Several blocks plus an unaligned tail.
        var payload = Payload(3 * 8 * 1024 * 1024 + 4096 + 37, 251);
        var (job, destinations, cleanup) = await RunWithSourceAsync(payload,
            device => device with { PhysicalDeviceNumber = 0, MediaKind = StorageMediaKind.Rotational,
                BusType = "USB", IsNetwork = false }, destinationCount: count, nvmeDestinations: count == 3);
        if (job is null) return;
        await using (job)
        {
            try
            {
                foreach (var destination in destinations)
                    CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(Path.Combine(destination, "Source", "payload.bin")));
                Assert.IsTrue(job.Snapshot().All(snapshot => snapshot.Phase == DestinationPhase.Done));
                Assert.AreEqual(false, job.IndependentSourceReads);
                Assert.AreEqual((long)payload.Length, job.DiagnosticsSnapshot().SourceReadBytes);
                Assert.AreEqual((long)payload.Length, job.DiagnosticsSnapshot().SourceHashBytes);
                Assert.AreEqual((long)count * payload.Length, job.DiagnosticsSnapshot().WrittenBytes);
            }
            finally { cleanup(); }
        }
    }

    [TestMethod]
    public async Task SourceChangedWithIndependentReadersFailsEveryDestinationInsteadOfCancelling()
    {
        // The first reader to see the change cancels the others, so a sibling reader may end cancelled. The
        // job must still report the changed source as a failure of every destination, never as a cancel.
        var payload = Payload(9 * 1024 * 1024 + 37, 252);
        var (job, _, cleanup) = await RunWithSourceAsync(payload,
            device => device with { MediaKind = StorageMediaKind.SolidState, BusType = "NVMe", IsNetwork = false },
            afterPreflight: path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
                stream.SetLength(payload.Length / 2);
            });
        if (job is null) return;
        await using (job)
        {
            try
            {
                Assert.AreEqual(true, job.IndependentSourceReads);
                var snapshots = job.Snapshot();
                foreach (var snapshot in snapshots)
                    Assert.AreEqual(DestinationPhase.Failed, snapshot.Phase, snapshot.Error);
                Assert.IsTrue(snapshots.Any(snapshot => snapshot.Error?.Contains("origen cambió", StringComparison.Ordinal) == true),
                    string.Join(" | ", snapshots.Select(snapshot => snapshot.Error)));
            }
            finally { cleanup(); }
        }
    }

    private static byte[] Payload(int length, int seed)
    {
        var payload = new byte[length];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    // Real preflight, paths, writers, hashing and file-system I/O; device profiles are simulated
    // because the CI runner has no mixed physical disk array.
    private static async Task<(CopyJob? Job, string[] Destinations, Action Cleanup)> RunWithSourceAsync(
        byte[] payload, Func<StorageDeviceInfo, StorageDeviceInfo> classify, Action<string>? afterPreflight = null,
        Func<CopyJob, string[], DeviceScheduler.IoLease?, Task>? whileSlowDeviceBlocked = null, int destinationCount = 2,
        bool nvmeDestinations = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Requires the Windows storage implementation.");
            return (null, [], () => { });
        }
        var root = Path.Combine(Path.GetTempPath(), $"RepartoCopier-independent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        void Cleanup() { try { Directory.Delete(root, recursive: true); } catch { } }
        CopyJob? job = null;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "Source")).FullName;
            var destinations = Enumerable.Range(0, destinationCount).Select(index =>
                Directory.CreateDirectory(Path.Combine(root, $"Destination-{index}")).FullName).ToArray();
            await File.WriteAllBytesAsync(Path.Combine(source, "payload.bin"), payload);
            var plan = CopyPlan.Create(source, destinations, ExistingFilePolicy.ReplaceAll, keepGoing: false);
            var prepared = typeof(CopyEngine).GetMethod("Preflight", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [plan, CancellationToken.None])!;
            var sourceProperty = prepared.GetType().GetProperty("SourceDevice")!;
            sourceProperty.SetValue(prepared, classify((StorageDeviceInfo)sourceProperty.GetValue(prepared)!));
            afterPreflight?.Invoke(Path.Combine(source, "payload.bin"));
            var effective = (string[])prepared.GetType().GetProperty("DestinationRoots")!.GetValue(prepared)!;
            var progress = effective.Select(path => new DestinationProgress(path, (ulong)payload.Length, 1)).ToArray();
            job = new CopyJob(progress);
            StorageDeviceInfo[]? devices = null;
            if (whileSlowDeviceBlocked is not null || nvmeDestinations)
            {
                devices = (StorageDeviceInfo[])prepared.GetType().GetProperty("DestinationDevices")!.GetValue(prepared)!;
                for (int i = 0; i < devices.Length; i++)
                {
                    var (bus, media) = (nvmeDestinations ? 0 : i % 4) switch
                    {
                        0 => ("NVMe", StorageMediaKind.SolidState),
                        1 => ("USB", StorageMediaKind.Rotational),
                        2 => ("SATA", StorageMediaKind.SolidState),
                        _ => ("SATA", StorageMediaKind.Rotational),
                    };
                    devices[i] = devices[i] with
                    {
                        PhysicalDeviceNumber = (uint)i + 1, BusType = bus, MediaKind = media,
                        SharesPhysicalDevice = false, IsNetwork = false,
                    };
                }
            }
            if (whileSlowDeviceBlocked is not null)
                job.SetPaused(true);
            var run = (Task)typeof(CopyEngine).GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [prepared, progress, new CopyOptions(), job])!;
            job.Attach(run);
            if (whileSlowDeviceBlocked is not null)
            {
                // RunAsync attaches the real schedulers before its first copy-phase await.
                var schedulers = (IReadOnlyCollection<DeviceScheduler>)typeof(CopyTelemetry)
                    .GetField("_deviceSchedulers", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(job.Telemetry)!;
                var slow = schedulers.Single(item => item.DeviceId == devices![1].PhysicalDeviceId);
                using (await slow.AcquireIoAsync(1, job.Token))
                {
                    // In the four-drive scenario hold both HDDs, then resume SATA before USB.
                    using var internalDisk = destinationCount == 4
                        ? await schedulers.Single(item => item.DeviceId == devices![3].PhysicalDeviceId)
                            .AcquireIoAsync(1, job.Token)
                        : null;
                    job.SetPaused(false);
                    await whileSlowDeviceBlocked(job, effective, internalDisk);
                }
            }
            await job.Completion.WaitAsync(TimeSpan.FromSeconds(120));
            return (job, destinations, Cleanup);
        }
        catch
        {
            // A failed or timed-out run must not leave a job running or its temporary files behind.
            if (job is not null) await job.DisposeAsync();
            Cleanup();
            throw;
        }
    }

    [TestMethod]
    public void IndependentReadsAreUsedOnlyForSourcesThatServeParallelStreams()
    {
        var nvme = Device("C:\\", 0, "NVMe", StorageMediaKind.SolidState);
        var options = new CopyOptions();
        Assert.IsTrue(options.IndependentSourceReads, "Independent reads stay the default where they apply.");
        Assert.IsTrue(CopyEngine.UseIndependentSourceReads(options, nvme, 2));
        Assert.IsTrue(CopyEngine.UseIndependentSourceReads(options, nvme, 16));

        // Single-stream sources and out-of-range destination counts use the shared reader, never an error.
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options with { IndependentSourceReads = false }, nvme, 2));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, nvme, 1));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, nvme, 17));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, Device("D:\\", 1, "SATA", StorageMediaKind.SolidState), 3));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, Device("E:\\", 2, "SATA", StorageMediaKind.Rotational), 3));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, Device("F:\\", 3, "USB", StorageMediaKind.Rotational), 3));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, Device("G:\\", 4, "USB", StorageMediaKind.SolidState), 3));
        // An NVMe drive whose seek-penalty query does not answer is still an NVMe SSD; only a rotational
        // answer would demote it.
        Assert.IsTrue(CopyEngine.UseIndependentSourceReads(options, Device("H:\\", 5, "NVMe", StorageMediaKind.Unknown), 3));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, Device("I:\\", 6, "NVMe", StorageMediaKind.Rotational), 3));
        Assert.IsFalse(CopyEngine.UseIndependentSourceReads(options, nvme with { IsNetwork = true }, 3));
    }

    private static StorageDeviceInfo Device(string root, uint number, string bus, StorageMediaKind media) =>
        new(root, root, number, 1, bus, media, false, 512, 4096, true, null);
}
