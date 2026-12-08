using System.Diagnostics;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace PS2IsoManager.Services;

/// <summary>
/// Multi-stream LRU RAM read-ahead cache with a serialized background prefetch worker
/// for read-only UDPFS ISO/ZSO handles.
/// Eliminates synchronous 5400 RPM HDD seek stalls (15–340 ms) on high-bitrate interleaved
/// PS2 FMV streams (e.g. God of War PART1.PAK) while strictly capping total RAM at 32 MiB
/// and avoiding disk head thrashing via a single serialized I/O gate.
/// </summary>
public sealed class UdpfsReadAheadCache : IDisposable
{
    public const int BlockSize = 512 * 1024; // 512 KiB aligned blocks
    public const int DefaultMaxSlots = 64;   // 64 * 512 KiB = 32 MiB fixed RAM ceiling
    public const int PrefetchAheadBlocks = 2; // Prefetch +1 MiB ahead of every active stream

    private readonly record struct BlockKey(int HandleId, long BlockIndex);

    private sealed class HandleEntry
    {
        public int HandleId { get; init; }
        public SafeFileHandle FileHandle { get; init; } = null!;
        public long FileLength { get; init; }
        public bool Closed { get; set; }
    }

    private sealed class CacheSlot
    {
        public bool Valid;
        public BlockKey Key;
        public int ValidLength;
        public long LastUsedSeq;
        public byte[] Data = null!;
    }

    private readonly int _maxSlots;
    private readonly object _cacheLock = new();
    private readonly object _diskGate = new();
    private readonly Dictionary<int, HandleEntry> _handles = new();
    private readonly Dictionary<BlockKey, int> _index = new();
    private readonly CacheSlot[] _slots;
    private readonly Queue<BlockKey> _prefetchQueue = new();
    private readonly HashSet<BlockKey> _prefetchQueued = new();
    private readonly AutoResetEvent _prefetchWake = new(false);
    private readonly Thread _prefetchThread;

    // Pre-allocated I/O scratch buffer swapped with victim slots under _diskGate + _cacheLock (zero GC, zero 512 KiB copy)
    private byte[] _ioScratchBuf = new byte[BlockSize];

    private long _lruClock;
    private long _cacheHits;
    private long _cacheMisses;
    private long _maxDiskReadUs;
    private int _urgentMissWaiting;
    private volatile bool _disposed;

    public UdpfsReadAheadCache(int maxSlots = DefaultMaxSlots)
    {
        if (maxSlots < 4)
            throw new ArgumentOutOfRangeException(nameof(maxSlots), "Cache requires at least 4 slots.");

        _maxSlots = maxSlots;
        _slots = new CacheSlot[_maxSlots];
        for (int i = 0; i < _maxSlots; i++)
            _slots[i] = new CacheSlot();

        _prefetchThread = new Thread(PrefetchLoop)
        {
            Name = "UDPFS-ReadAhead",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _prefetchThread.Start();
    }

    public long CacheHits => Interlocked.Read(ref _cacheHits);
    public long CacheMisses => Interlocked.Read(ref _cacheMisses);
    public long MaxDiskReadMicroseconds => Interlocked.Read(ref _maxDiskReadUs);

    public void ResetStats()
    {
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _cacheMisses, 0);
        Interlocked.Exchange(ref _maxDiskReadUs, 0);
    }

    public void RegisterReadOnlyHandle(int handleId, string fullPath, long fileLength)
    {
        if (_disposed)
            return;

        // Dedicated positional handle (FileOptions.None so Windows Cache Manager does not evict
        // pages behind an interleaved stream cursor as SequentialScan does, and handle.Stream.Position
        // remains untouched for HandleRead/HandleLseek).
        SafeFileHandle safeHandle = File.OpenHandle(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            FileOptions.None);

        var entry = new HandleEntry
        {
            HandleId = handleId,
            FileHandle = safeHandle,
            FileLength = fileLength
        };

        HandleEntry? previous = null;
        lock (_cacheLock)
        {
            if (_handles.TryGetValue(handleId, out previous))
            {
                previous.Closed = true;
                InvalidateHandleSlotsLocked(handleId);
            }
            _handles[handleId] = entry;
        }

        if (previous != null)
        {
            lock (_diskGate)
            {
                previous.FileHandle.Dispose();
            }
        }
    }

    public void UnregisterHandle(int handleId)
    {
        HandleEntry? removed;
        lock (_cacheLock)
        {
            if (!_handles.Remove(handleId, out removed))
                return;
            removed.Closed = true;
            InvalidateHandleSlotsLocked(handleId);
        }

        // Wait for any active disk read on this handle to finish before disposing the SafeFileHandle
        lock (_diskGate)
        {
            removed.FileHandle.Dispose();
        }
    }

    public bool TryGetFileLength(int handleId, out long fileLength)
    {
        lock (_cacheLock)
        {
            if (_handles.TryGetValue(handleId, out HandleEntry? entry) && !entry.Closed)
            {
                fileLength = entry.FileLength;
                return true;
            }
        }

        fileLength = 0;
        return false;
    }

    /// <summary>
    /// Reads up to <paramref name="destination"/>.Length bytes from <paramref name="byteOffset"/>
    /// of a registered read-only handle, serving RAM cache hits in microseconds and triggering
    /// asynchronous sequential read-ahead on the background worker thread.
    /// </summary>
    public int Read(int handleId, long byteOffset, Span<byte> destination)
    {
        if (destination.IsEmpty || byteOffset < 0 || _disposed)
            return 0;

        HandleEntry? entry;
        lock (_cacheLock)
        {
            if (!_handles.TryGetValue(handleId, out entry) || entry.Closed)
                return -1;
        }

        long fileLen = entry.FileLength;
        if (byteOffset >= fileLen)
            return 0;

        int toRead = (int)Math.Min(destination.Length, fileLen - byteOffset);
        int copied = 0;

        while (copied < toRead)
        {
            long curOffset = byteOffset + copied;
            long blockIdx = curOffset / BlockSize;
            int blockOffset = (int)(curOffset % BlockSize);
            int wantFromBlock = Math.Min(toRead - copied, BlockSize - blockOffset);
            var key = new BlockKey(handleId, blockIdx);

            // 1. Fast RAM cache lookup
            int got = TryCopyFromCache(key, blockOffset, destination.Slice(copied, wantFromBlock), out bool hit);
            if (hit)
            {
                Interlocked.Increment(ref _cacheHits);
                EnqueuePrefetchAhead(handleId, blockIdx, fileLen);
                if (got <= 0)
                    break;
                copied += got;
                continue;
            }

            // 2. Cache miss -> serialize on _diskGate so we never thrash the HDD head
            Interlocked.Increment(ref _urgentMissWaiting);
            try
            {
                lock (_diskGate)
                {
                    // Re-check cache in case the background prefetch thread just loaded this exact block
                    got = TryCopyFromCache(key, blockOffset, destination.Slice(copied, wantFromBlock), out hit);
                    if (hit)
                    {
                        Interlocked.Increment(ref _cacheHits);
                        EnqueuePrefetchAhead(handleId, blockIdx, fileLen);
                        if (got <= 0)
                            break;
                        copied += got;
                        continue;
                    }

                    if (entry.Closed || _disposed)
                        return copied > 0 ? copied : -1;

                    int blockValidLen = ReadBlockIntoScratch(entry, blockIdx, recordLatency: true);
                    InsertScratchIntoCache(key, blockValidLen);
                    Interlocked.Increment(ref _cacheMisses);

                    if (blockOffset >= blockValidLen)
                        break;

                    int avail = Math.Min(wantFromBlock, blockValidLen - blockOffset);
                    // Copy from the slot we just inserted (brief lock)
                    int copiedNow = TryCopyFromCache(key, blockOffset, destination.Slice(copied, avail), out _);
                    if (copiedNow <= 0)
                        break;
                    copied += copiedNow;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _urgentMissWaiting);
            }

            EnqueuePrefetchAhead(handleId, blockIdx, fileLen);
        }

        return copied;
    }

    private int TryCopyFromCache(BlockKey key, int blockOffset, Span<byte> dst, out bool hit)
    {
        lock (_cacheLock)
        {
            if (_index.TryGetValue(key, out int slotIdx))
            {
                CacheSlot slot = _slots[slotIdx];
                slot.LastUsedSeq = ++_lruClock;
                hit = true;
                if (blockOffset >= slot.ValidLength)
                    return 0;

                int count = Math.Min(dst.Length, slot.ValidLength - blockOffset);
                slot.Data.AsSpan(blockOffset, count).CopyTo(dst);
                return count;
            }
        }

        hit = false;
        return 0;
    }

    private int ReadBlockIntoScratch(HandleEntry entry, long blockIdx, bool recordLatency)
    {
        long blockStart = blockIdx * BlockSize;
        if (blockStart >= entry.FileLength)
            return 0;

        int want = (int)Math.Min(BlockSize, entry.FileLength - blockStart);
        int totalRead = 0;
        long startTs = recordLatency ? Stopwatch.GetTimestamp() : 0;

        while (totalRead < want)
        {
            int n = RandomAccess.Read(
                entry.FileHandle,
                _ioScratchBuf.AsSpan(totalRead, want - totalRead),
                blockStart + totalRead);
            if (n <= 0)
                break;
            totalRead += n;
        }

        if (recordLatency && totalRead > 0)
        {
            long elapsedUs = (Stopwatch.GetTimestamp() - startTs) * 1_000_000L / Stopwatch.Frequency;
            UpdateMax(ref _maxDiskReadUs, elapsedUs);
        }

        return totalRead;
    }

    private void InsertScratchIntoCache(BlockKey key, int validLen)
    {
        lock (_cacheLock)
        {
            // Do not insert if handle was closed while reading
            if (!_handles.TryGetValue(key.HandleId, out HandleEntry? h) || h.Closed)
                return;

            // If key already exists, update in place
            if (_index.TryGetValue(key, out int existingIdx))
            {
                CacheSlot existing = _slots[existingIdx];
                (existing.Data, _ioScratchBuf) = (_ioScratchBuf, existing.Data);
                existing.ValidLength = validLen;
                existing.LastUsedSeq = ++_lruClock;
                return;
            }

            // Find an invalid slot first; otherwise evict LRU
            int victimIdx = -1;
            long oldestSeq = long.MaxValue;
            for (int i = 0; i < _maxSlots; i++)
            {
                if (!_slots[i].Valid)
                {
                    victimIdx = i;
                    break;
                }
                if (_slots[i].LastUsedSeq < oldestSeq)
                {
                    oldestSeq = _slots[i].LastUsedSeq;
                    victimIdx = i;
                }
            }

            CacheSlot victim = _slots[victimIdx];
            if (victim.Valid)
                _index.Remove(victim.Key);

            // Lazy-allocate slot buffer only on first use; swap with _ioScratchBuf for zero-copy insert
            byte[] nextScratch = victim.Data ?? new byte[BlockSize];
            victim.Data = _ioScratchBuf;
            _ioScratchBuf = nextScratch;
            victim.Key = key;
            victim.ValidLength = validLen;
            victim.Valid = true;
            victim.LastUsedSeq = ++_lruClock;
            _index[key] = victimIdx;
        }
    }

    private void EnqueuePrefetchAhead(int handleId, long currentBlockIdx, long fileLen)
    {
        bool queuedAny = false;
        lock (_cacheLock)
        {
            if (_disposed || !_handles.ContainsKey(handleId))
                return;

            for (int step = 1; step <= PrefetchAheadBlocks; step++)
            {
                long nextBlock = currentBlockIdx + step;
                if (nextBlock * BlockSize >= fileLen)
                    break;

                var nextKey = new BlockKey(handleId, nextBlock);
                if (_index.ContainsKey(nextKey) || !_prefetchQueued.Add(nextKey))
                    continue;

                // Keep prefetch queue bounded so rapid random seeks don't pile up stale work
                if (_prefetchQueue.Count >= 16)
                {
                    BlockKey stale = _prefetchQueue.Dequeue();
                    _prefetchQueued.Remove(stale);
                }

                _prefetchQueue.Enqueue(nextKey);
                queuedAny = true;
            }
        }

        if (queuedAny)
            _prefetchWake.Set();
    }

    private void PrefetchLoop()
    {
        WindowsBackgroundExecutionGuard.ApplyToCurrentServerThread();
        try
        {
            while (!_disposed)
            {
                BlockKey key = default;
                HandleEntry? entry;

                lock (_cacheLock)
                {
                    if (_prefetchQueue.Count == 0)
                        entry = null;
                    else
                    {
                        key = _prefetchQueue.Dequeue();
                        _prefetchQueued.Remove(key);
                        if (_index.ContainsKey(key) || !_handles.TryGetValue(key.HandleId, out entry) || entry.Closed)
                            continue;
                    }
                }

                if (entry == null)
                {
                    _prefetchWake.WaitOne(100);
                    continue;
                }

                // Yield immediately if the live UDPFS-Server thread is waiting on a cache miss
                if (Volatile.Read(ref _urgentMissWaiting) > 0)
                {
                    Thread.Yield();
                }

                lock (_diskGate)
                {
                    if (_disposed || entry.Closed)
                        continue;

                    // Re-check cache after acquiring _diskGate
                    bool alreadyCached;
                    lock (_cacheLock)
                    {
                        alreadyCached = _index.ContainsKey(key) || entry.Closed;
                    }
                    if (alreadyCached)
                        continue;

                    try
                    {
                        int validLen = ReadBlockIntoScratch(entry, key.BlockIndex, recordLatency: false);
                        if (validLen > 0)
                            InsertScratchIntoCache(key, validLen);
                    }
                    catch
                    {
                        // Background prefetch failures are non-fatal; foreground Read handles errors cleanly
                    }
                }
            }
        }
        finally
        {
            WindowsBackgroundExecutionGuard.ClearCurrentServerThread();
        }
    }

    private void InvalidateHandleSlotsLocked(int handleId)
    {
        for (int i = 0; i < _maxSlots; i++)
        {
            if (_slots[i].Valid && _slots[i].Key.HandleId == handleId)
            {
                _index.Remove(_slots[i].Key);
                _slots[i].Valid = false;
                _slots[i].ValidLength = 0;
            }
        }
    }

    private static void UpdateMax(ref long location, long candidate)
    {
        long current = Interlocked.Read(ref location);
        while (candidate > current)
        {
            long prev = Interlocked.CompareExchange(ref location, candidate, current);
            if (prev == current)
                break;
            current = prev;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _prefetchWake.Set();
        try { _prefetchThread.Join(TimeSpan.FromSeconds(2)); } catch { }

        List<HandleEntry> toDispose;
        lock (_cacheLock)
        {
            toDispose = new List<HandleEntry>(_handles.Values);
            _handles.Clear();
            _index.Clear();
            _prefetchQueue.Clear();
            _prefetchQueued.Clear();
            for (int i = 0; i < _maxSlots; i++)
                _slots[i].Valid = false;
        }

        lock (_diskGate)
        {
            foreach (HandleEntry h in toDispose)
            {
                h.Closed = true;
                try { h.FileHandle.Dispose(); } catch { }
            }
        }

        _prefetchWake.Dispose();
    }
}
