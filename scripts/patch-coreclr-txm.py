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
    (void)size;
    (void)isExecutable;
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
    patch_exports(root)
    patch_feature_defines(root)
    print("All CoreCLR TXM patches applied successfully.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
