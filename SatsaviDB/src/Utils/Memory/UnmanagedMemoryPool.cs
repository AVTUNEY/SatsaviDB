using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SatsaviDB.Utils.Memory;

public unsafe class UnmanagedMemoryPool : IDisposable
{
    private struct AllocationHeader
    {
        public ulong Size;                  // Actual requested size (user data only)
        public AllocationHeader* PrevFree;  // Link in free list
        public AllocationHeader* NextFree;  // Link in free list
        public ulong Magic;                 // Magic number for corruption detection
    }

    private const ulong MAGIC = 0xDEADBEEFCAFEBABE;
    
    private AllocationHeader* _freeList;
    private ulong _totalAllocated;
    private ulong _totalFreed;
    private int _activeAllocations;
    private long _peakMemory;
    private readonly object _lockObj = new object();
    private bool _disposed;

    public UnmanagedMemoryPool()
    {
        _freeList = null;
        _totalAllocated = 0;
        _totalFreed = 0;
        _activeAllocations = 0;
        _peakMemory = 0;
        _disposed = false;
    }
    
    public void* Allocate(ulong size)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(UnmanagedMemoryPool));
        if (size == 0)
            throw new ArgumentException("Size must be greater than 0");

        lock (_lockObj)
        {
            var node = _freeList;
            AllocationHeader* prev = null;
            
            while (node != null)
            {
                if (node->Size >= size)
                {
                    if (prev != null)
                        prev->NextFree = node->NextFree;
                    else
                        _freeList = node->NextFree;

                    if (node->NextFree != null)
                        node->NextFree->PrevFree = prev;

                    _totalFreed -= node->Size;
                    _activeAllocations++;
                    return (void*)((byte*)node + sizeof(AllocationHeader));
                }
                prev = node;
                node = node->NextFree;
            }

            ulong totalSize = size + (ulong)sizeof(AllocationHeader);
            IntPtr ptr = Marshal.AllocHGlobal((int)totalSize);
            var header = (AllocationHeader*)ptr;
            header->Size = size;
            header->PrevFree = null;
            header->NextFree = null;
            header->Magic = MAGIC;

            _totalAllocated += size;
            _activeAllocations++;
            
            long current = (long)((_totalAllocated > _totalFreed) ? (_totalAllocated - _totalFreed) : 0);
            if (current > _peakMemory)
                _peakMemory = current;

            return (void*)((byte*)ptr + sizeof(AllocationHeader));
        }
    }

    public void Free(void* ptr)
    {
        if (ptr == null)
            return;

        lock (_lockObj)
        {
            var header = (AllocationHeader*)((byte*)ptr - sizeof(AllocationHeader));
            
            if (header->Magic != MAGIC)
                throw new InvalidOperationException("Memory corruption detected or invalid pointer");

            header->PrevFree = null;
            header->NextFree = _freeList;
            if (_freeList != null)
                _freeList->PrevFree = header;
            _freeList = header;
            _totalFreed += header->Size;
            _activeAllocations--;
        }
    }
    
    public (ulong TotalAllocated, ulong TotalFreed, int ActiveAllocations, long PeakMemory) GetStats()
    {
        lock (_lockObj)
        {
            return (_totalAllocated, _totalFreed, _activeAllocations, _peakMemory);
        }
    }
    
    public void Compact()
    {
        lock (_lockObj)
        {
            var node = _freeList;
            while (node != null)
            {
                var next = node->NextFree;
                Marshal.FreeHGlobal((IntPtr)node);
                node = next;
            }
            _freeList = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        lock (_lockObj)
        {
            var node = _freeList;
            while (node != null)
            {
                var next = node->NextFree;
                Marshal.FreeHGlobal((IntPtr)node);
                node = next;
            }
            _freeList = null;
            _disposed = true;
        }
    }
}
