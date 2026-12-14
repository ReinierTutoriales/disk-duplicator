using System.Runtime.InteropServices;

namespace RepartoCopier.Core;

/// <summary>
/// Fixed contiguous FAN-OUT data pool modeled after ExtremeCopy's CXCFileDataBuffer:
/// one long-lived pinned chunk, page-granular suballocation, and one reference count
/// per page so memory is reusable only after every destination releases it.
/// </summary>
internal sealed class SharedFanoutBufferPool : IDisposable
{
    internal const int DefaultCapacityBytes = 256 * 1024 * 1024;
    private const int MaxSupportedAlignment = 64 * 1024;

    private readonly object _gate = new();
    private byte[]? _buffer;
    private readonly ushort[] _pageReferences;
    private readonly int _baseOffset;
    private readonly int _pageSize;
    private readonly int _capacityBytes;
    private readonly CopyTelemetry? _telemetry;
    private int _cursorPage;
    private int _usedPages;
    private bool _disposed;
    private bool _virtualLocked;
    private bool _workingSetRaised;
    private static readonly object WorkingSetGate = new();
    private TaskCompletionSource _spaceAvailable = NewSignal();

    internal SharedFanoutBufferPool(int capacityBytes = DefaultCapacityBytes, CopyTelemetry? telemetry = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        _pageSize = Math.Max(4096, Environment.SystemPageSize);
        if ((_pageSize & (_pageSize - 1)) != 0)
            throw new PlatformNotSupportedException("El tamaño de página del sistema debe ser potencia de dos.");

        _telemetry = telemetry;
        _capacityBytes = AlignDown(capacityBytes, _pageSize);
        if (_capacityBytes < _pageSize)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));

        _buffer = GC.AllocateUninitializedArray<byte>(
            checked(_capacityBytes + MaxSupportedAlignment),
            pinned: true);

        var raw = Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0).ToInt64();
        var mask = MaxSupportedAlignment - 1L;
        var aligned = (raw + mask) & ~mask;
        _baseOffset = checked((int)(aligned - raw));
        _pageReferences = new ushort[_capacityBytes / _pageSize];

        if (OperatingSystem.IsWindows())
        {
            // VirtualLock can only lock what fits in the process's minimum working set (a few hundred KiB by
            // default), so without raising it first the lock of a 256 MiB pool always failed silently. The
            // minimum is raised by exactly this pool and only when the machine has ample memory for it.
            _workingSetRaised = TryAdjustWorkingSet(_capacityBytes);
            var pointer = Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, _baseOffset);
            _virtualLocked = NativeMethods.VirtualLock(pointer, (nuint)_capacityBytes);
            if (!_virtualLocked && _workingSetRaised)
                _workingSetRaised = !TryAdjustWorkingSet(-_capacityBytes);
        }
    }

    private static bool TryAdjustWorkingSet(long deltaBytes)
    {
        if (deltaBytes > 0 && GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < 16 * deltaBytes)
            return false;
        lock (WorkingSetGate)
        {
            var process = NativeMethods.GetCurrentProcess();
            if (!NativeMethods.GetProcessWorkingSetSize(process, out var minimum, out var maximum))
                return false;
            var newMinimum = (long)minimum + deltaBytes;
            var newMaximum = (long)maximum + deltaBytes;
            if (newMinimum <= 0 || newMaximum < newMinimum)
                return false;
            return NativeMethods.SetProcessWorkingSetSize(process, (nuint)newMinimum, (nuint)newMaximum);
        }
    }

    internal int CapacityBytes => _capacityBytes;
    internal int PageSize => _pageSize;
    internal bool IsVirtualLocked => _virtualLocked;

    internal int UsedBytes
    {
        get
        {
            lock (_gate)
                return checked(_usedPages * _pageSize);
        }
    }

    internal int RemainingBytes => _capacityBytes - UsedBytes;

    internal async ValueTask<Lease> RentAsync(
        int requestedBytes,
        int alignment,
        int references,
        CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(alignment);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(references);
        if (references > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(references));
        if ((alignment & (alignment - 1)) != 0 || alignment > MaxSupportedAlignment)
            throw new ArgumentOutOfRangeException(nameof(alignment));
        if (requestedBytes > _capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(requestedBytes));

        var pageCount = checked((requestedBytes + _pageSize - 1) / _pageSize);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (TryAllocateLocked(pageCount, alignment, checked((ushort)references), out var pageIndex))
                {
                    var storage = _buffer ?? throw new ObjectDisposedException(nameof(SharedFanoutBufferPool));
                    var offset = checked(_baseOffset + pageIndex * _pageSize);
                    var pointer = Marshal.UnsafeAddrOfPinnedArrayElement(storage, offset);
                    var buffer = SourceBufferLease.BorrowPinned(storage, offset, requestedBytes, pointer);
                    return new Lease(this, buffer, pageIndex, pageCount, references);
                }
                wait = _spaceAvailable.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private bool TryAllocateLocked(
        int pageCount,
        int alignment,
        ushort references,
        out int pageIndex)
    {
        if (pageCount > _pageReferences.Length - _usedPages)
        {
            pageIndex = -1;
            return false;
        }

        if (TryFindRunLocked(_cursorPage, _pageReferences.Length, pageCount, alignment, out pageIndex) ||
            (_cursorPage > 0 && TryFindRunLocked(0, _pageReferences.Length, pageCount, alignment, out pageIndex)))
        {
            for (var page = pageIndex; page < pageIndex + pageCount; page++)
            {
                if (_pageReferences[page] != 0)
                    throw new InvalidOperationException("El allocator FAN-OUT intentó reutilizar una página todavía referenciada.");
                _pageReferences[page] = references;
            }
            _usedPages += pageCount;
            _telemetry?.RecordBufferRent(pageCount * _pageSize, _usedPages * _pageSize, _capacityBytes);
            _cursorPage = (pageIndex + pageCount) % _pageReferences.Length;
            return true;
        }

        pageIndex = -1;
        return false;
    }

    private bool TryFindRunLocked(
        int begin,
        int end,
        int pageCount,
        int alignment,
        out int pageIndex)
    {
        var storage = _buffer ?? throw new ObjectDisposedException(nameof(SharedFanoutBufferPool));
        var index = begin;
        while (index + pageCount <= end)
        {
            while (index < end && _pageReferences[index] != 0)
                index++;
            if (index + pageCount > end)
                break;

            var pointer = Marshal.UnsafeAddrOfPinnedArrayElement(
                storage,
                checked(_baseOffset + index * _pageSize));
            if (pointer.ToInt64() % alignment != 0)
            {
                index++;
                continue;
            }

            var run = 0;
            while (run < pageCount && _pageReferences[index + run] == 0)
                run++;
            if (run == pageCount)
            {
                pageIndex = index;
                return true;
            }
            index += Math.Max(1, run + 1);
        }

        pageIndex = -1;
        return false;
    }

    private void ReleasePages(int pageIndex, int pageCount)
    {
        TaskCompletionSource? signal = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            var releasedAny = false;
            for (var page = pageIndex; page < pageIndex + pageCount; page++)
            {
                var current = _pageReferences[page];
                if (current == 0)
                    throw new InvalidOperationException("Se intentó liberar una página FAN-OUT sin referencias.");
                current--;
                _pageReferences[page] = current;
                if (current == 0)
                {
                    _usedPages--;
                    releasedAny = true;
                }
            }

            if (_usedPages < 0)
                throw new InvalidOperationException("La contabilidad del pool FAN-OUT quedó negativa.");

            if (releasedAny)
            {
                _telemetry?.RecordBufferRelease(pageCount * _pageSize);
                signal = _spaceAvailable;
                _spaceAvailable = NewSignal();
            }
        }
        signal?.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static int AlignDown(int value, int alignment) => value - value % alignment;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        TaskCompletionSource? signal;
        byte[]? storage;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_usedPages != 0)
                throw new InvalidOperationException("No se puede liberar el pool FAN-OUT mientras existan páginas referenciadas.");
            _disposed = true;
            storage = _buffer;
            // COPY's async scope may retain this disposed object during VERIFY.
            // Let GC reclaim the pinned storage even while the pool stays alive.
            _buffer = null;
            signal = _spaceAvailable;
            _spaceAvailable = NewSignal();
        }

        signal.TrySetException(new ObjectDisposedException(nameof(SharedFanoutBufferPool)));
        if (_virtualLocked && OperatingSystem.IsWindows())
        {
            var pointer = Marshal.UnsafeAddrOfPinnedArrayElement(storage!, _baseOffset);
            NativeMethods.VirtualUnlock(pointer, (nuint)_capacityBytes);
            _virtualLocked = false;
        }
        if (_workingSetRaised && OperatingSystem.IsWindows())
        {
            TryAdjustWorkingSet(-_capacityBytes);
            _workingSetRaised = false;
        }
        GC.KeepAlive(storage);
    }

    internal sealed class Lease : IDisposable
    {
        private SharedFanoutBufferPool? _owner;
        private SourceBufferLease? _buffer;
        private readonly int _pageIndex;
        private readonly int _pageCount;
        private int _remainingReferences;

        internal Lease(
            SharedFanoutBufferPool owner,
            SourceBufferLease buffer,
            int pageIndex,
            int pageCount,
            int references)
        {
            _owner = owner;
            _buffer = buffer;
            _pageIndex = pageIndex;
            _pageCount = pageCount;
            _remainingReferences = references;
        }

        internal int RemainingReferences => Math.Max(0, Volatile.Read(ref _remainingReferences));
        internal SourceBufferLease Buffer =>
            _buffer ?? throw new ObjectDisposedException(nameof(Lease));
        internal Memory<byte> Memory => Buffer.Memory;
        internal bool IsAlignedFor(int alignment) => Buffer.IsAlignedFor(alignment);

        internal bool ReleaseReference()
        {
            var remaining = Interlocked.Decrement(ref _remainingReferences);
            if (remaining < 0)
                throw new InvalidOperationException("La página FAN-OUT fue liberada más veces que sus referencias asignadas.");

            var owner = Volatile.Read(ref _owner)
                ?? throw new ObjectDisposedException(nameof(Lease));
            owner.ReleasePages(_pageIndex, _pageCount);
            if (remaining != 0)
                return false;

            Interlocked.Exchange(ref _buffer, null)?.Dispose();
            Interlocked.Exchange(ref _owner, null);
            return true;
        }

        public void Dispose()
        {
            while (Volatile.Read(ref _remainingReferences) > 0)
                ReleaseReference();
        }
    }

    private static class NativeMethods
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool VirtualLock(IntPtr address, nuint size);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool VirtualUnlock(IntPtr address, nuint size);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetProcessWorkingSetSize(IntPtr process, out nuint minimum, out nuint maximum);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetProcessWorkingSetSize(IntPtr process, nuint minimum, nuint maximum);
    }
}
