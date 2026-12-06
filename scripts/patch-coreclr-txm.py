#!/usr/bin/env python3
"""Patch dotnet/runtime CoreCLR for iOS TXM split-W^X double-mapping."""

import pathlib
import sys


def replace_exact(path: pathlib.Path, old: str, new: str, label: str) -> None:
    text = path.read_text(encoding="utf-8")
    if old not in text:
        raise RuntimeError(f"Anchor not found in {path} for: {label}")
    count = text.count(old)
    if count != 1:
        raise RuntimeError(f"Expected 1 occurrence in {path} for {label}, found {count}")
    path.write_text(text.replace(old, new, 1), encoding="utf-8")
    print(f"Patched {path.name}: {label}")


def patch_executable_allocator_header(root: pathlib.Path) -> None:
    p = root / "src/coreclr/inc/executableallocator.h"
    replace_exact(
        p,
        """#if defined(HOST_APPLE) && defined(HOST_ARM64) && !defined(DACCESS_COMPILE)
        if (m_addressRX != NULL)
        {
            VMToOSInterface::JitWriteProtect(false);
        }""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64) && !defined(DACCESS_COMPILE)
        if (m_addressRX != NULL)
        {
            VMToOSInterface::JitWriteProtect(false);
        }""",
        "ExecutableWriterHolder::Unmap HOST_OSX guard",
    )
    replace_exact(
        p,
        """#if defined(HOST_APPLE) && defined(HOST_ARM64)
        m_addressRW = addressRX;
        VMToOSInterface::JitWriteProtect(true);""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64)
        m_addressRW = addressRX;
        VMToOSInterface::JitWriteProtect(true);""",
        "ExecutableWriterHolder ctor HOST_OSX guard",
    )


def patch_executable_allocator(root: pathlib.Path) -> None:
    p = root / "src/coreclr/utilcode/executableallocator.cpp"
    replace_exact(
        p,
        """bool ExecutableAllocator::IsDoubleMappingEnabled()
{
    LIMITED_METHOD_CONTRACT;

#if defined(HOST_APPLE) && defined(HOST_ARM64)
    return false;
#else
    return g_isWXorXEnabled;
#endif
}""",
        """bool ExecutableAllocator::IsDoubleMappingEnabled()
{
    LIMITED_METHOD_CONTRACT;

#if defined(HOST_IOS) || defined(TARGET_IOS)
    return true;
#elif defined(HOST_APPLE) && defined(HOST_ARM64)
    return false;
#else
    return g_isWXorXEnabled;
#endif
}""",
        "IsDoubleMappingEnabled",
    )
    replace_exact(
        p,
        """void* ExecutableAllocator::MapRW(void* pRX, size_t size, CacheableMapping cacheMapping)
{
    LIMITED_METHOD_CONTRACT;

    if (!IsDoubleMappingEnabled())
    {
        return pRX;
    }

#ifdef LOG_EXECUTABLE_ALLOCATOR_STATISTICS
    StopWatch swAll(&g_mapTimeWithLockSum);
#endif""",
        """void* ExecutableAllocator::MapRW(void* pRX, size_t size, CacheableMapping cacheMapping)
{
    LIMITED_METHOD_CONTRACT;

    if (!IsDoubleMappingEnabled())
    {
        return pRX;
    }

#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)cacheMapping;
    void* pRW = VMToOSInterface::GetRWMapping(m_doubleMemoryMapperHandle, pRX, 0, size);
    if (pRW == NULL)
    {
        g_fatalErrorHandler(COR_E_EXECUTIONENGINE, W("The RX block to map as RW was not found"));
    }
    return pRW;
#else
#ifdef LOG_EXECUTABLE_ALLOCATOR_STATISTICS
    StopWatch swAll(&g_mapTimeWithLockSum);
#endif""",
        "MapRW start",
    )
    replace_exact(
        p,
        """    // The executable memory block was not found, so we cannot provide the writeable mapping.
    g_fatalErrorHandler(COR_E_EXECUTIONENGINE, W("The RX block to map as RW was not found"));
    return NULL;
}""",
        """    // The executable memory block was not found, so we cannot provide the writeable mapping.
    g_fatalErrorHandler(COR_E_EXECUTIONENGINE, W("The RX block to map as RW was not found"));
    return NULL;
#endif // HOST_IOS || TARGET_IOS
}""",
        "MapRW end",
    )
    replace_exact(
        p,
        """void ExecutableAllocator::UnmapRW(void* pRW) noexcept
{
    LIMITED_METHOD_CONTRACT;

#ifdef LOG_EXECUTABLE_ALLOCATOR_STATISTICS
    StopWatch swAll(&g_unmapTimeWithLockSum);
#endif

    if (!IsDoubleMappingEnabled())
    {
        return;
    }

    CRITSEC_Holder csh = ClrTakeCriticalSection(m_CriticalSection);""",
        """void ExecutableAllocator::UnmapRW(void* pRW) noexcept
{
    LIMITED_METHOD_CONTRACT;

#ifdef LOG_EXECUTABLE_ALLOCATOR_STATISTICS
    StopWatch swAll(&g_unmapTimeWithLockSum);
#endif

    if (!IsDoubleMappingEnabled())
    {
        return;
    }

#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)pRW;
    return;
#else
    CRITSEC_Holder csh = ClrTakeCriticalSection(m_CriticalSection);""",
        "UnmapRW start",
    )
    replace_exact(
        p,
        """    if (unmapAddress && !VMToOSInterface::ReleaseRWMapping(unmapAddress, unmapSize))
    {
        g_fatalErrorHandler(COR_E_EXECUTIONENGINE, W("Releasing the RW mapping failed"));
    }
}""",
        """    if (unmapAddress && !VMToOSInterface::ReleaseRWMapping(unmapAddress, unmapSize))
    {
        g_fatalErrorHandler(COR_E_EXECUTIONENGINE, W("Releasing the RW mapping failed"));
    }
#endif // HOST_IOS || TARGET_IOS
}""",
        "UnmapRW end",
    )


def patch_execmem_allocator(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/execmemallocator.cpp"
    replace_exact(
        p,
        """#if defined(TARGET_APPLE)
    bool IsJitMappingRequired()""",
        """#if defined(TARGET_APPLE) && !defined(HOST_IOS) && !defined(TARGET_IOS)
    bool IsJitMappingRequired()""",
        "guard IsJitMappingRequired",
    )
    replace_exact(
        p,
        """    void* ReserveFromOS(void* address, size_t size)
    {
        int flags = MAP_ANON | MAP_PRIVATE;
#if defined(TARGET_APPLE)
        if (IsJitMappingRequired())
        {
            flags |= MAP_JIT;
        }
#endif // TARGET_APPLE

        void* result = mmap(address, size, PROT_NONE, flags, -1, 0);
        if (result == MAP_FAILED)
        {
            return nullptr;
        }

        if (address != nullptr && result != address)
        {
            munmap(result, size);
            return nullptr;
        }

#if defined(MADV_DONTDUMP)
        // This allocator never commits the memory it reserves; exclude it from core dumps.
        madvise(result, size, MADV_DONTDUMP);
#endif // MADV_DONTDUMP

        return result;
    }""",
        """    void* ReserveFromOS(void* address, size_t size)
    {
#if defined(HOST_IOS) || defined(TARGET_IOS)
        (void)address;
        (void)size;
        return nullptr;
#else
        int flags = MAP_ANON | MAP_PRIVATE;
#if defined(TARGET_APPLE)
        if (IsJitMappingRequired())
        {
            flags |= MAP_JIT;
        }
#endif // TARGET_APPLE

        void* result = mmap(address, size, PROT_NONE, flags, -1, 0);
        if (result == MAP_FAILED)
        {
            return nullptr;
        }

        if (address != nullptr && result != address)
        {
            munmap(result, size);
            return nullptr;
        }

#if defined(MADV_DONTDUMP)
        // This allocator never commits the memory it reserves; exclude it from core dumps.
        madvise(result, size, MADV_DONTDUMP);
#endif // MADV_DONTDUMP

        return result;
#endif
    }""",
        "ReserveFromOS",
    )


def patch_double_mapping(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/doublemapping.cpp"

    replace_exact(
        p,
        """#ifdef TARGET_APPLE

#include <mach/mach.h>

#else // TARGET_APPLE""",
        """#ifdef TARGET_APPLE

#include <mach/mach.h>

#if defined(HOST_IOS) || defined(TARGET_IOS)
static void* g_txmRxBase = NULL;
static void* g_txmRwBase = NULL;
static size_t g_txmPoolSize = 0;

extern "C" __attribute__((visibility("default")))
void coreclr_txm_set_jit_pool(void* rxBase, void* rwBase, size_t poolSize)
{
    g_txmRxBase = rxBase;
    g_txmRwBase = rwBase;
    g_txmPoolSize = poolSize;
}
#endif

#else // TARGET_APPLE""",
        "TXM pool globals and coreclr_txm_set_jit_pool",
    )

    replace_exact(
        p,
        """bool VMToOSInterface::CreateDoubleMemoryMapper(void** pHandle, size_t *pMaxExecutableCodeSize)
{
    if (minipal_detect_rosetta())""",
        """bool VMToOSInterface::CreateDoubleMemoryMapper(void** pHandle, size_t *pMaxExecutableCodeSize)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    if (g_txmRxBase == NULL || g_txmRwBase == NULL || g_txmPoolSize == 0)
    {
        return false;
    }
    *pMaxExecutableCodeSize = g_txmPoolSize;
    *pHandle = (void*)1;
    return true;
#else
    if (minipal_detect_rosetta())""",
        "CreateDoubleMemoryMapper start",
    )

    replace_exact(
        p,
        """    *pMaxExecutableCodeSize = SIZE_MAX;
    *pHandle = NULL;
#endif // !TARGET_APPLE

    return true;
}""",
        """    *pMaxExecutableCodeSize = SIZE_MAX;
    *pHandle = NULL;
#endif // !TARGET_APPLE

    return true;
#endif // HOST_IOS || TARGET_IOS
}""",
        "CreateDoubleMemoryMapper end",
    )

    replace_exact(
        p,
        """void* VMToOSInterface::ReserveDoubleMappedMemory(void *mapperHandle, size_t offset, size_t size, const void *rangeStart, const void* rangeEnd)
{
    int fd = (int)(size_t)mapperHandle;""",
        """void* VMToOSInterface::ReserveDoubleMappedMemory(void *mapperHandle, size_t offset, size_t size, const void *rangeStart, const void* rangeEnd)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)mapperHandle;
    if (g_txmRxBase == NULL || offset > g_txmPoolSize || size > (g_txmPoolSize - offset))
    {
        return NULL;
    }
    uint8_t* ptr = ((uint8_t*)g_txmRxBase) + offset;
    bool isUnlimitedRange = (rangeStart == NULL) && (rangeEnd == NULL);
    if (!isUnlimitedRange)
    {
        if ((rangeStart != NULL && ptr < (const uint8_t*)rangeStart) ||
            (rangeEnd != NULL && (ptr + size) > (const uint8_t*)rangeEnd))
        {
            return NULL;
        }
    }
    return ptr;
#else
    int fd = (int)(size_t)mapperHandle;""",
        "ReserveDoubleMappedMemory start",
    )

    replace_exact(
        p,
        """    if (result == MAP_FAILED)
    {
        assert(false);
        result = NULL;
    }
    return result;
}""",
        """    if (result == MAP_FAILED)
    {
        assert(false);
        result = NULL;
    }
    return result;
#endif // HOST_IOS || TARGET_IOS
}""",
        "ReserveDoubleMappedMemory end",
    )

    replace_exact(
        p,
        """void *VMToOSInterface::CommitDoubleMappedMemory(void* pStart, size_t size, bool isExecutable)
{
    if (mprotect(pStart, size, isExecutable ? (PROT_READ | PROT_EXEC) : (PROT_READ | PROT_WRITE)) == -1)
    {
        return NULL;
    }

    return pStart;
}""",
        """void *VMToOSInterface::CommitDoubleMappedMemory(void* pStart, size_t size, bool isExecutable)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    if (!isExecutable)
    {
        if (mprotect(pStart, size, PROT_READ | PROT_WRITE) == -1)
        {
            return NULL;
        }
    }
    return pStart;
#else
    if (mprotect(pStart, size, isExecutable ? (PROT_READ | PROT_EXEC) : (PROT_READ | PROT_WRITE)) == -1)
    {
        return NULL;
    }

    return pStart;
#endif
}""",
        "CommitDoubleMappedMemory",
    )

    replace_exact(
        p,
        """bool VMToOSInterface::ReleaseDoubleMappedMemory(void *mapperHandle, void* pStart, size_t offset, size_t size)
{
#ifndef TARGET_APPLE
    int fd = (int)(size_t)mapperHandle;
    if (mmap(pStart, size, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, fd, offset) == MAP_FAILED)
    {
        return false;
    }
    memset(pStart, 0, size);
#endif // TARGET_APPLE
    return munmap(pStart, size) != -1;
}""",
        """bool VMToOSInterface::ReleaseDoubleMappedMemory(void *mapperHandle, void* pStart, size_t offset, size_t size)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)mapperHandle;
    (void)pStart;
    if (g_txmRwBase != NULL && offset <= g_txmPoolSize && size <= (g_txmPoolSize - offset))
    {
        memset(((uint8_t*)g_txmRwBase) + offset, 0, size);
    }
    return true;
#else
#ifndef TARGET_APPLE
    int fd = (int)(size_t)mapperHandle;
    if (mmap(pStart, size, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, fd, offset) == MAP_FAILED)
    {
        return false;
    }
    memset(pStart, 0, size);
#endif // TARGET_APPLE
    return munmap(pStart, size) != -1;
#endif
}""",
        "ReleaseDoubleMappedMemory",
    )

    replace_exact(
        p,
        """void* VMToOSInterface::GetRWMapping(void *mapperHandle, void* pStart, size_t offset, size_t size)
{
#ifndef TARGET_APPLE""",
        """void* VMToOSInterface::GetRWMapping(void *mapperHandle, void* pStart, size_t offset, size_t size)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)mapperHandle;
    (void)offset;
    if (g_txmRxBase == NULL || g_txmRwBase == NULL || pStart == NULL)
    {
        return NULL;
    }
    ptrdiff_t rel = (const uint8_t*)pStart - (const uint8_t*)g_txmRxBase;
    if (rel < 0 || (size_t)rel > g_txmPoolSize || size > (g_txmPoolSize - (size_t)rel))
    {
        return NULL;
    }
    return ((uint8_t*)g_txmRwBase) + rel;
#else
#ifndef TARGET_APPLE""",
        "GetRWMapping start",
    )

    replace_exact(
        p,
        """#else // TARGET_AMD64
    // This method should not be called on OSX ARM64
    assert(false);
    return NULL;
#endif // TARGET_AMD64
#endif // TARGET_APPLE
}""",
        """#else // TARGET_AMD64
    // This method should not be called on OSX ARM64
    assert(false);
    return NULL;
#endif // TARGET_AMD64
#endif // TARGET_APPLE
#endif // HOST_IOS || TARGET_IOS
}""",
        "GetRWMapping end",
    )

    replace_exact(
        p,
        """bool VMToOSInterface::ReleaseRWMapping(void* pStart, size_t size)
{
    return munmap(pStart, size) != -1;
}""",
        """bool VMToOSInterface::ReleaseRWMapping(void* pStart, size_t size)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    (void)pStart;
    (void)size;
    return true;
#else
    return munmap(pStart, size) != -1;
#endif
}""",
        "ReleaseRWMapping",
    )


def patch_loader_heap(root: pathlib.Path) -> None:
    p = root / "src/coreclr/utilcode/loaderheap.cpp"
    replace_exact(
        p,
        """        if (fReleaseMemory)
        {
            ExecutableAllocator::Instance()->Release(pVirtualAddress, pSearch->dwVirtualSize);
        }""",
        """        if (fReleaseMemory)
        {
#if defined(HOST_IOS) || defined(TARGET_IOS)
            if (!IsExecutable())
            {
                VMToOSInterface::ReleaseMemoryReservation(pVirtualAddress, pSearch->dwVirtualSize);
            }
            else
#endif
            ExecutableAllocator::Instance()->Release(pVirtualAddress, pSearch->dwVirtualSize);
        }""",
        "UnlockedLoaderHeap dtor block release",
    )
    replace_exact(
        p,
        """    if (m_reservedBlock.m_fReleaseMemory)
    {
        ExecutableAllocator::Instance()->Release(m_reservedBlock.pVirtualAddress, m_reservedBlock.dwVirtualSize);
    }""",
        """    if (m_reservedBlock.m_fReleaseMemory)
    {
#if defined(HOST_IOS) || defined(TARGET_IOS)
        if (!IsExecutable())
        {
            VMToOSInterface::ReleaseMemoryReservation(m_reservedBlock.pVirtualAddress, m_reservedBlock.dwVirtualSize);
        }
        else
#endif
        ExecutableAllocator::Instance()->Release(m_reservedBlock.pVirtualAddress, m_reservedBlock.dwVirtualSize);
    }""",
        "UnlockedLoaderHeap dtor reservedBlock release",
    )
    replace_exact(
        p,
        """BOOL UnlockedLoaderHeap::CommitPages(void* pData, size_t dwSizeToCommitPart)
{
    // Commit first set of pages, since it will contain the LoaderHeapBlock
    void *pTemp = ExecutableAllocator::Instance()->Commit(pData, dwSizeToCommitPart, IsExecutable());""",
        """BOOL UnlockedLoaderHeap::CommitPages(void* pData, size_t dwSizeToCommitPart)
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    if (!IsExecutable())
    {
        return VMToOSInterface::CommitReservedMemory(pData, dwSizeToCommitPart, VMToOSInterface::MemoryProtection::ReadWrite) != NULL;
    }
#endif
    // Commit first set of pages, since it will contain the LoaderHeapBlock
    void *pTemp = ExecutableAllocator::Instance()->Commit(pData, dwSizeToCommitPart, IsExecutable());""",
        "UnlockedLoaderHeap::CommitPages",
    )
    replace_exact(
        p,
        """    ReservedMemoryHolder pDataHolder;
    BYTE* pData = NULL;""",
        """    ReservedMemoryHolder pDataHolder;
#if defined(HOST_IOS) || defined(TARGET_IOS)
    struct DataReservedMemoryGuard
    {
        BYTE* p = NULL;
        size_t sz = 0;
        ~DataReservedMemoryGuard()
        {
            if (p != NULL)
            {
                VMToOSInterface::ReleaseMemoryReservation(p, sz);
            }
        }
        void Detach() { p = NULL; }
    } pDataOsGuard;
#endif
    BYTE* pData = NULL;""",
        "UnlockedLoaderHeap::UnlockedReservePages DataReservedMemoryGuard",
    )
    replace_exact(
        p,
        """        // Reserve the memory for even non-executable stuff close to the executable code, as it has profound effect
        // on e.g. a static variable access performance.
        pData = (BYTE *)ExecutableAllocator::Instance()->Reserve(dwSizeToReserve);""",
        """        // Reserve the memory for even non-executable stuff close to the executable code, as it has profound effect
        // on e.g. a static variable access performance.
#if defined(HOST_IOS) || defined(TARGET_IOS)
        if (!IsExecutable())
        {
            pData = (BYTE *)VMToOSInterface::ReserveMemory(dwSizeToReserve, false);
        }
        else
#endif
        pData = (BYTE *)ExecutableAllocator::Instance()->Reserve(dwSizeToReserve);""",
        "UnlockedLoaderHeap::UnlockedReservePages Reserve",
    )
    replace_exact(
        p,
        """    if (fReleaseMemory)
    {
        // This method reserved the memory (or the caller asked us to release the
        // provided block), so own it for automatic cleanup on the error paths below.
        pDataHolder = ReservedMemoryBlock{ pData, dwSizeToReserve };
    }""",
        """    if (fReleaseMemory)
    {
        // This method reserved the memory (or the caller asked us to release the
        // provided block), so own it for automatic cleanup on the error paths below.
#if defined(HOST_IOS) || defined(TARGET_IOS)
        if (!IsExecutable())
        {
            pDataOsGuard.p = pData;
            pDataOsGuard.sz = dwSizeToReserve;
        }
        else
#endif
        pDataHolder = ReservedMemoryBlock{ pData, dwSizeToReserve };
    }""",
        "UnlockedLoaderHeap::UnlockedReservePages holder assignment",
    )
    replace_exact(
        p,
        """    pDataHolder.Detach();

    pNewBlock->dwVirtualSize    = dwSizeToReserve;""",
        """    pDataHolder.Detach();
#if defined(HOST_IOS) || defined(TARGET_IOS)
    pDataOsGuard.Detach();
#endif

    pNewBlock->dwVirtualSize    = dwSizeToReserve;""",
        "UnlockedLoaderHeap::UnlockedReservePages Detach",
    )


def patch_loader_allocator(root: pathlib.Path) -> None:
    p = root / "src/coreclr/vm/loaderallocator.cpp"
    replace_exact(
        p,
        """    if (IsCollectible())
    {
        dwLowFrequencyHeapReserveSize  = COLLECTIBLE_LOW_FREQUENCY_HEAP_SIZE;
        dwHighFrequencyHeapReserveSize = COLLECTIBLE_HIGH_FREQUENCY_HEAP_SIZE;
        dwCodeHeapReserveSize          = COLLECTIBLE_CODEHEAP_SIZE;
        dwVSDHeapReserveSize           = COLLECTIBLE_VIRTUALSTUBDISPATCH_HEAP_SPACE;
        dwStaticsHeapReserveSize       = 0;
    }""",
        """    if (IsCollectible())
    {
        dwLowFrequencyHeapReserveSize  = COLLECTIBLE_LOW_FREQUENCY_HEAP_SIZE;
        dwHighFrequencyHeapReserveSize = COLLECTIBLE_HIGH_FREQUENCY_HEAP_SIZE;
#if defined(HOST_IOS) || defined(TARGET_IOS)
        dwCodeHeapReserveSize          = 0;
#else
        dwCodeHeapReserveSize          = COLLECTIBLE_CODEHEAP_SIZE;
#endif
        dwVSDHeapReserveSize           = COLLECTIBLE_VIRTUALSTUBDISPATCH_HEAP_SPACE;
        dwStaticsHeapReserveSize       = 0;
    }""",
        "LoaderAllocator::Init collectible code heap size",
    )
    replace_exact(
        p,
        """    // The global heap needs a bit of space for executable memory that is not associated with a rangelist.
    // Take a page from the high-frequency heap for this.
    if (pExecutableHeapMemory != NULL)
    {
        dwExecutableHeapReserveSize = minipal_getpagesize();

        _ASSERTE(dwExecutableHeapReserveSize < dwHighFrequencyHeapReserveSize);
        dwHighFrequencyHeapReserveSize -= dwExecutableHeapReserveSize;
    }""",
        """    // The global heap needs a bit of space for executable memory that is not associated with a rangelist.
    // Take a page from the high-frequency heap for this.
#if !defined(HOST_IOS) && !defined(TARGET_IOS)
    if (pExecutableHeapMemory != NULL)
    {
        dwExecutableHeapReserveSize = minipal_getpagesize();

        _ASSERTE(dwExecutableHeapReserveSize < dwHighFrequencyHeapReserveSize);
        dwHighFrequencyHeapReserveSize -= dwExecutableHeapReserveSize;
    }
#endif""",
        "LoaderAllocator::Init skip executable carve from data heap",
    )
    replace_exact(
        p,
        """    dwTotalReserveMemSize = (DWORD) ALIGN_UP(dwTotalReserveMemSize, VIRTUAL_ALLOC_RESERVE_GRANULARITY);

    BYTE * initReservedMem = (BYTE*)ExecutableAllocator::Instance()->Reserve(dwTotalReserveMemSize);""",
        """    dwTotalReserveMemSize = (DWORD) ALIGN_UP(dwTotalReserveMemSize, VIRTUAL_ALLOC_RESERVE_GRANULARITY);

#if defined(HOST_IOS) || defined(TARGET_IOS)
    BYTE * initReservedMem = (BYTE*)VMToOSInterface::ReserveMemory(dwTotalReserveMemSize, false);
#else
    BYTE * initReservedMem = (BYTE*)ExecutableAllocator::Instance()->Reserve(dwTotalReserveMemSize);
#endif""",
        "LoaderAllocator::Init ReserveMemory for data heaps",
    )
    replace_exact(
        p,
        """    if (IsCollectible())
    {
        m_pCodeHeapInitialAlloc = initReservedMem;
        initReservedMem += dwCodeHeapReserveSize;
        m_pVSDHeapInitialAlloc = initReservedMem;
        initReservedMem += dwVSDHeapReserveSize;
    }""",
        """    if (IsCollectible())
    {
#if defined(HOST_IOS) || defined(TARGET_IOS)
        m_pCodeHeapInitialAlloc = NULL;
        m_pVSDHeapInitialAlloc = initReservedMem;
        initReservedMem += dwVSDHeapReserveSize;
#else
        m_pCodeHeapInitialAlloc = initReservedMem;
        initReservedMem += dwCodeHeapReserveSize;
        m_pVSDHeapInitialAlloc = initReservedMem;
        initReservedMem += dwVSDHeapReserveSize;
#endif
    }""",
        "LoaderAllocator::Init collectible initial block split",
    )
    replace_exact(
        p,
        """    if (dwExecutableHeapReserveSize != 0)
    {
        _ASSERTE(!IsCollectible());

        m_pExecutableHeap = new (pExecutableHeapMemory) LoaderHeap(EXECUTABLE_HEAP_RESERVE_SIZE,
                                                                      EXECUTABLE_HEAP_COMMIT_SIZE,
                                                                      initReservedMem,
                                                                      dwExecutableHeapReserveSize,
                                                                      NULL,
                                                                      LoaderHeapImplementationKind::Executable
                                                                      );
        initReservedMem += dwExecutableHeapReserveSize;
    }""",
        """#if defined(HOST_IOS) || defined(TARGET_IOS)
    if (pExecutableHeapMemory != NULL)
    {
        _ASSERTE(!IsCollectible());

        m_pExecutableHeap = new (pExecutableHeapMemory) LoaderHeap(EXECUTABLE_HEAP_RESERVE_SIZE,
                                                                   EXECUTABLE_HEAP_COMMIT_SIZE,
                                                                   (const BYTE*)NULL,
                                                                   0,
                                                                   NULL,
                                                                   LoaderHeapImplementationKind::Executable
                                                                   );
    }
#else
    if (dwExecutableHeapReserveSize != 0)
    {
        _ASSERTE(!IsCollectible());

        m_pExecutableHeap = new (pExecutableHeapMemory) LoaderHeap(EXECUTABLE_HEAP_RESERVE_SIZE,
                                                                      EXECUTABLE_HEAP_COMMIT_SIZE,
                                                                      initReservedMem,
                                                                      dwExecutableHeapReserveSize,
                                                                      NULL,
                                                                      LoaderHeapImplementationKind::Executable
                                                                      );
        initReservedMem += dwExecutableHeapReserveSize;
    }
#endif""",
        "LoaderAllocator::Init separate m_pExecutableHeap",
    )
    replace_exact(
        p,
        """    if (m_InitialReservedMemForLoaderHeaps)
    {
        ExecutableAllocator::Instance()->Release(m_InitialReservedMemForLoaderHeaps, m_InitialReservedMemForLoaderHeapsSize);
        m_InitialReservedMemForLoaderHeaps=NULL;
    }""",
        """    if (m_InitialReservedMemForLoaderHeaps)
    {
#if defined(HOST_IOS) || defined(TARGET_IOS)
        VMToOSInterface::ReleaseMemoryReservation(m_InitialReservedMemForLoaderHeaps, m_InitialReservedMemForLoaderHeapsSize);
#else
        ExecutableAllocator::Instance()->Release(m_InitialReservedMemForLoaderHeaps, m_InitialReservedMemForLoaderHeapsSize);
#endif
        m_InitialReservedMemForLoaderHeaps=NULL;
    }""",
        "LoaderAllocator::Terminate release data heaps",
    )


def patch_virtual_call_stub(root: pathlib.Path) -> None:
    p = root / "src/coreclr/vm/virtualcallstub.cpp"
    replace_exact(
        p,
        """        initReservedMem = (BYTE*)ExecutableAllocator::Instance()->Reserve(dwTotalReserveMemSize);

        m_initialReservedMemForHeaps = (BYTE *) initReservedMem;""",
        """#if defined(HOST_IOS) || defined(TARGET_IOS)
        initReservedMem = (BYTE*)VMToOSInterface::ReserveMemory(dwTotalReserveMemSize, false);
#else
        initReservedMem = (BYTE*)ExecutableAllocator::Instance()->Reserve(dwTotalReserveMemSize);
#endif

        m_initialReservedMemForHeaps = (BYTE *) initReservedMem;""",
        "VirtualCallStubManager::Init ReserveMemory",
    )
    replace_exact(
        p,
        """    if (m_initialReservedMemForHeaps && !m_loaderAllocator->IsCollectible())
        ExecutableAllocator::Instance()->Release(m_initialReservedMemForHeaps, m_initialReservedMemForHeapsSize);""",
        """    if (m_initialReservedMemForHeaps && !m_loaderAllocator->IsCollectible())
#if defined(HOST_IOS) || defined(TARGET_IOS)
        VMToOSInterface::ReleaseMemoryReservation(m_initialReservedMemForHeaps, m_initialReservedMemForHeapsSize);
#else
        ExecutableAllocator::Instance()->Release(m_initialReservedMemForHeaps, m_initialReservedMemForHeapsSize);
#endif""",
        "VirtualCallStubManager dtor ReleaseMemoryReservation",
    )


def patch_minipal_mapping(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/mapping.cpp"
    replace_exact(
        p,
        """#ifdef TARGET_APPLE
static bool IsJitMappingRequired()
{
#ifdef HOST_ARM64
    return true;
#else // HOST_ARM64
    return VMToOSInterface::IsMapJitFlagNeeded();
#endif // HOST_ARM64
}
#endif // TARGET_APPLE""",
        """#ifdef TARGET_APPLE
static bool IsJitMappingRequired()
{
#if defined(HOST_IOS) || defined(TARGET_IOS)
    return false;
#elif defined(HOST_ARM64)
    return true;
#else // HOST_ARM64
    return VMToOSInterface::IsMapJitFlagNeeded();
#endif // HOST_ARM64
}
#endif // TARGET_APPLE""",
        "IsJitMappingRequired false on iOS",
    )
    replace_exact(
        p,
        """#if defined(TARGET_APPLE) && defined(HOST_ARM64)
    // Apple Silicon JIT mappings keep RWX page protection and enforce W^X per thread.
    if ((nativeProtection & PROT_EXEC) != 0)
    {
        nativeProtection = PROT_READ | PROT_WRITE | PROT_EXEC;
    }
#endif // TARGET_APPLE && HOST_ARM64""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64)
    // Apple Silicon JIT mappings keep RWX page protection and enforce W^X per thread.
    if ((nativeProtection & PROT_EXEC) != 0)
    {
        nativeProtection = PROT_READ | PROT_WRITE | PROT_EXEC;
    }
#endif // HOST_OSX && HOST_ARM64""",
        "GetNativeProtection HOST_OSX guard",
    )


def patch_pe_image_layout(root: pathlib.Path) -> None:
    p = root / "src/coreclr/vm/peimagelayout.cpp"
    replace_exact(
        p,
        """#if defined(__APPLE__) && defined(HOST_ARM64)
                // Disable writing on Apple Silicon
                if (IsExecutableProtection(oldProtection))
                    VMToOSInterface::JitWriteProtect(false);
#else
                if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, oldProtection))
                    ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // __APPLE__ && HOST_ARM64""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64)
                // Disable writing on Apple Silicon
                if (IsExecutableProtection(oldProtection))
                    VMToOSInterface::JitWriteProtect(false);
#else
                if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, oldProtection))
                    ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // HOST_OSX && HOST_ARM64""",
        "ApplyBaseRelocations restore section protection",
    )
    replace_exact(
        p,
        """#if defined(__APPLE__) && defined(HOST_ARM64)
                    // Enable writing on Apple Silicon
                    VMToOSInterface::JitWriteProtect(true);
#else
                    // On SELinux, we cannot change protection that doesn't have execute access rights
                    // to one that has it, so we need to set the protection to RWX instead of RW
                    newProtection = VMToOSInterface::MemoryProtection::ExecuteReadWrite;
#endif
                }
#endif // TARGET_UNIX
#if defined(__APPLE__) && defined(HOST_ARM64)
                // Writing was already enabled above via VMToOSInterface::JitWriteProtect.
#else
                if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, newProtection))
                    ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // __APPLE__ && HOST_ARM64""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64)
                    // Enable writing on Apple Silicon
                    VMToOSInterface::JitWriteProtect(true);
#else
                    // On SELinux, we cannot change protection that doesn't have execute access rights
                    // to one that has it, so we need to set the protection to RWX instead of RW
                    newProtection = VMToOSInterface::MemoryProtection::ExecuteReadWrite;
#endif
                }
#endif // TARGET_UNIX
#if defined(HOST_OSX) && defined(HOST_ARM64)
                // Writing was already enabled above via VMToOSInterface::JitWriteProtect.
#else
                if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, newProtection))
                    ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // HOST_OSX && HOST_ARM64""",
        "ApplyBaseRelocations enable section write",
    )
    replace_exact(
        p,
        """#if defined(__APPLE__) && defined(HOST_ARM64)
        // Disable writing on Apple Silicon
        if (IsExecutableProtection(oldProtection))
            VMToOSInterface::JitWriteProtect(false);
#else
        // Restore the protection
        if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, oldProtection))
            ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // __APPLE__ && HOST_ARM64""",
        """#if defined(HOST_OSX) && defined(HOST_ARM64)
        // Disable writing on Apple Silicon
        if (IsExecutableProtection(oldProtection))
            VMToOSInterface::JitWriteProtect(false);
#else
        // Restore the protection
        if (!VMToOSInterface::ProtectMemory(pWriteableRegion, cbWriteableRegion, oldProtection))
            ThrowHR(VMToOSInterface::GetLastMemoryMappingError());
#endif // HOST_OSX && HOST_ARM64""",
        "ApplyBaseRelocations final restore",
    )


def patch_exports(root: pathlib.Path) -> None:
    p = root / "src/coreclr/dlls/mscoree/mscorwks_unixexports.src"
    replace_exact(
        p,
        "coreclr_shutdown_2\n",
        "coreclr_shutdown_2\ncoreclr_txm_set_jit_pool\n",
        "export coreclr_txm_set_jit_pool",
    )


def patch_feature_defines(root: pathlib.Path) -> None:
    p = root / "src/coreclr/clr.featuredefines.props"
    replace_exact(
        p,
        """    <PropertyGroup Condition="'$(TargetsMacCatalyst)' == 'true' OR '$(TargetsiOS)' == 'true' OR '$(TargetstvOS)' == 'true'">
        <FeatureInterpreter>true</FeatureInterpreter>
    </PropertyGroup>""",
        """    <PropertyGroup Condition="('$(TargetsMacCatalyst)' == 'true' OR '$(TargetsiOS)' == 'true' OR '$(TargetstvOS)' == 'true') AND '$(FeatureDynamicCodeCompiled)' != 'true'">
        <FeatureInterpreter>true</FeatureInterpreter>
    </PropertyGroup>""",
        "gate FeatureInterpreter on non-JIT iOS/tvOS/Catalyst",
    )


def main() -> int:
    if len(sys.argv) != 2:
        print(f"Usage: {sys.argv[0]} <dotnet-runtime-root>", file=sys.stderr)
        return 1
    root = pathlib.Path(sys.argv[1]).resolve()
    patch_executable_allocator_header(root)
    patch_executable_allocator(root)
    patch_execmem_allocator(root)
    patch_double_mapping(root)
    patch_loader_heap(root)
    patch_loader_allocator(root)
    patch_virtual_call_stub(root)
    patch_minipal_mapping(root)
    patch_pe_image_layout(root)
    patch_exports(root)
    patch_feature_defines(root)
    print("All CoreCLR TXM patches applied successfully.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
