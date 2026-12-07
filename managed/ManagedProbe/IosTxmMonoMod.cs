using Mono.Cecil.Cil;
using MonoMod.Core;
using MonoMod.Core.Platforms;
using MonoMod.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedProbe;

internal static unsafe class NativeTxmHost
{
    private static readonly delegate* unmanaged[Cdecl]<IntPtr*, IntPtr*, nuint*, void> s_getPoolInfo;
    private static readonly delegate* unmanaged[Cdecl]<nuint, IntPtr*, IntPtr*, byte> s_allocTrampoline;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, nuint, byte, IntPtr, byte> s_patchData;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, nuint, nuint> s_vmReadableSize;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, nuint, void> s_flushIcache;

    static NativeTxmHost()
    {
        IntPtr main = NativeLibrary.GetMainProgramHandle();
        s_getPoolInfo = (delegate* unmanaged[Cdecl]<IntPtr*, IntPtr*, nuint*, void>)
            NativeLibrary.GetExport(main, "tml_txm_get_pool_info");
        s_allocTrampoline = (delegate* unmanaged[Cdecl]<nuint, IntPtr*, IntPtr*, byte>)
            NativeLibrary.GetExport(main, "tml_txm_alloc_trampoline");
        s_patchData = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, nuint, byte, IntPtr, byte>)
            NativeLibrary.GetExport(main, "tml_txm_patch_data");
        s_vmReadableSize = (delegate* unmanaged[Cdecl]<IntPtr, nuint, nuint>)
            NativeLibrary.GetExport(main, "tml_vm_readable_size");
        s_flushIcache = (delegate* unmanaged[Cdecl]<IntPtr, nuint, void>)
            NativeLibrary.GetExport(main, "tml_txm_flush_icache");
    }

    public static void GetPoolInfo(out IntPtr rx, out IntPtr rw, out nuint size)
    {
        IntPtr rxVal = IntPtr.Zero;
        IntPtr rwVal = IntPtr.Zero;
        nuint szVal = 0;
        s_getPoolInfo(&rxVal, &rwVal, &szVal);
        rx = rxVal;
        rw = rwVal;
        size = szVal;
    }

    public static bool TryAllocTrampoline(nuint size, out IntPtr rx, out IntPtr rw)
    {
        IntPtr rxVal = IntPtr.Zero;
        IntPtr rwVal = IntPtr.Zero;
        byte ok = s_allocTrampoline(size, &rxVal, &rwVal);
        rx = rxVal;
        rw = rwVal;
        return ok != 0 && rxVal != IntPtr.Zero;
    }

    public static bool PatchData(IntPtr target, IntPtr data, nuint len, bool isExec, IntPtr backup)
        => s_patchData(target, data, len, isExec ? (byte)1 : (byte)0, backup) != 0;

    public static nuint GetReadableSize(IntPtr start, nuint guess)
        => s_vmReadableSize(start, guess);

    public static void FlushInstructionCache(IntPtr rx, nuint size)
        => s_flushIcache(rx, size);
}

internal sealed unsafe class IosTxmMemoryAllocator : IMemoryAllocator
{
    public int MaxSize => 1024 * 1024;

    public bool TryAllocate(AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
    {
        if (request.Size <= 0 || request.Size > MaxSize)
        {
            allocated = null;
            return false;
        }

        if (request.Executable)
        {
            int align = Math.Max(16, request.Alignment);
            int extra = align > 16 ? (align - 16) : 0;
            nuint allocSize = (nuint)(request.Size + extra);
            if (!NativeTxmHost.TryAllocTrampoline(allocSize, out IntPtr rx, out _))
            {
                allocated = null;
                return false;
            }

            nuint rxAddr = (nuint)(nint)rx;
            nuint mask = (nuint)(align - 1);
            nuint alignedRx = (rxAddr + mask) & ~mask;
            allocated = new TxmAllocatedMemory((IntPtr)alignedRx, request.Size);
            return true;
        }
        else
        {
            nuint align = (nuint)Math.Max(8, request.Alignment);
            void* mem = NativeMemory.AlignedAlloc((nuint)request.Size, align);
            if (mem == null)
            {
                allocated = null;
                return false;
            }
            new Span<byte>(mem, request.Size).Clear();
            allocated = new HeapAllocatedMemory((IntPtr)mem, request.Size);
            return true;
        }
    }

    public bool TryAllocateInRange(PositionedAllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
    {
        if (!TryAllocate(request.Base, out var mem))
        {
            allocated = null;
            return false;
        }

        ulong start = (ulong)(nuint)mem.BaseAddress;
        ulong end = start + (ulong)(uint)mem.Size;
        ulong low = (ulong)(nuint)request.LowBound;
        ulong high = (ulong)(nuint)request.HighBound;
        if (end < start || start < low || end > high)
        {
            mem.Dispose();
            allocated = null;
            return false;
        }

        allocated = mem;
        return true;
    }

    private sealed class TxmAllocatedMemory : IAllocatedMemory
    {
        public bool IsExecutable => true;
        public IntPtr BaseAddress { get; }
        public int Size { get; }

        public TxmAllocatedMemory(IntPtr baseAddress, int size)
        {
            BaseAddress = baseAddress;
            Size = size;
        }

        public Span<byte> Memory => new Span<byte>((void*)BaseAddress, Size);

        public void Dispose()
        {
            // Persistent TXM bump trampoline region cannot be unmapped individually.
        }
    }

    private sealed class HeapAllocatedMemory : IAllocatedMemory
    {
        private int _disposed;

        public bool IsExecutable => false;
        public IntPtr BaseAddress { get; }
        public int Size { get; }

        public HeapAllocatedMemory(IntPtr baseAddress, int size)
        {
            BaseAddress = baseAddress;
            Size = size;
        }

        public Span<byte> Memory => new Span<byte>((void*)BaseAddress, Size);

        ~HeapAllocatedMemory() => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && BaseAddress != IntPtr.Zero)
            {
                NativeMemory.AlignedFree((void*)BaseAddress);
            }
            GC.SuppressFinalize(this);
        }
    }
}

internal sealed unsafe class IosTxmSystem : ISystem
{
    private const string LibSystem = "libSystem.dylib";

    [DllImport(LibSystem, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint _dyld_image_count();

    [DllImport(LibSystem, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr _dyld_get_image_name(uint imageIndex);

    [DllImport(LibSystem, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr _dyld_get_image_header(uint imageIndex);

    private static readonly ConcurrentDictionary<Type, bool> s_nonFloatFieldCache = new();

    public OSKind Target => OSKind.IOS;

    public SystemFeature Features => SystemFeature.RXPages;

    public Abi? DefaultAbi { get; } = new Abi(
        new[]
        {
            SpecialArgumentKind.ThisPointer,
            SpecialArgumentKind.UserArguments,
        },
        ClassifyArm64,
        ReturnsReturnBuffer: false
    );

    public IMemoryAllocator MemoryAllocator { get; } = new IosTxmMemoryAllocator();

    public INativeExceptionHelper? NativeExceptionHelper => null;

    internal static TypeClassification ClassifyArm64(Type type, bool isReturn)
    {
        int totalSize = type.GetManagedSize();
        if (totalSize > 16)
        {
            if (totalSize > 32)
            {
                return isReturn ? TypeClassification.ByReference : TypeClassification.OnStack;
            }

            if (AnyFieldsNotFloat(type))
            {
                return isReturn ? TypeClassification.ByReference : TypeClassification.OnStack;
            }
        }

        return TypeClassification.InRegister;
    }

    private static bool AnyFieldsNotFloat(Type type)
    {
        return s_nonFloatFieldCache.GetOrAdd(type, static t =>
        {
            foreach (FieldInfo field in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                Type ft = field.FieldType;
                if (ft is { IsPrimitive: false, IsValueType: true } && AnyFieldsNotFloat(ft))
                {
                    return true;
                }
                if (Type.GetTypeCode(ft) is not TypeCode.Single and not TypeCode.Double)
                {
                    return true;
                }
            }
            return false;
        });
    }

    public IEnumerable<LoadedModule> EnumerateLoadedModules()
    {
        uint count = _dyld_image_count();
        var list = new List<LoadedModule>((int)count);
        for (uint i = 0; i < count; i++)
        {
            IntPtr hdr = _dyld_get_image_header(i);
            IntPtr namePtr = _dyld_get_image_name(i);
            string? name = namePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(namePtr) : null;
            list.Add(new LoadedModule((ulong)hdr, name, null));
        }
        return list;
    }

    public IEnumerable<string?> EnumerateLoadedModuleFiles()
    {
        foreach (LoadedModule mod in EnumerateLoadedModules())
        {
            yield return mod.FileName;
        }
    }

    public nint GetSizeOfReadableMemory(IntPtr start, nint guess)
    {
        if (guess <= 0)
        {
            return 0;
        }
        return (nint)NativeTxmHost.GetReadableSize(start, (nuint)guess);
    }

    public void PatchData(PatchTargetKind targetKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
    {
        if (data.IsEmpty)
        {
            return;
        }

        Span<byte> orig = stackalloc byte[Math.Min(data.Length, 64)];
        byte[]? heapOrig = null;
        if (!backup.IsEmpty)
        {
            if (data.Length > 64)
            {
                heapOrig = new byte[data.Length];
                orig = heapOrig;
            }
            else
            {
                orig = orig.Slice(0, data.Length);
            }
        }
        else
        {
            orig = Span<byte>.Empty;
        }

        bool isExec = targetKind == PatchTargetKind.Executable;
        fixed (byte* dataPtr = data)
        fixed (byte* origPtr = orig)
        {
            if (!NativeTxmHost.PatchData(patchTarget, (IntPtr)dataPtr, (nuint)data.Length, isExec, (IntPtr)origPtr))
            {
                throw new InvalidOperationException($"tml_txm_patch_data failed for 0x{patchTarget:X16} len={data.Length} exec={isExec}");
            }
        }

        if (!backup.IsEmpty)
        {
            orig.TryCopyTo(backup);
        }
    }

    public void FlushInstructionCache(IntPtr address, nuint size)
        => NativeTxmHost.FlushInstructionCache(address, size);

    public IntPtr GetNativeJitHookConfig(uint runtimeId, int runtimeMajMin)
        => IntPtr.Zero;
}

internal sealed unsafe class IosTxmRuntime : IRuntime
{
    private static readonly Type? s_rtDynamicMethod =
        typeof(DynamicMethod).GetNestedType("RTDynamicMethod", BindingFlags.NonPublic);
    private static readonly FieldInfo? s_rtDynamicMethodOwner =
        s_rtDynamicMethod?.GetField("m_owner", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? s_dynamicMethodHandleField =
        typeof(DynamicMethod).GetField("m_method", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? s_dynamicMethodGetDescriptor =
        typeof(DynamicMethod).GetMethod("GetMethodDescriptor", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo? s_rmhValueField =
        typeof(RuntimeMethodHandle).GetField("m_value", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly Type? s_iRuntimeMethodInfoType =
        typeof(RuntimeMethodHandle).Assembly.GetType("System.IRuntimeMethodInfo");
    private static readonly MethodInfo? s_iRuntimeMethodInfoGetValue =
        s_iRuntimeMethodInfoType?.GetMethod("GetValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? s_iRuntimeMethodInfoType?.GetMethod("get_Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? s_bclCompileMethod =
        typeof(RuntimeHelpers).GetMethod("_CompileMethod", BindingFlags.NonPublic | BindingFlags.Static)
        ?? typeof(RuntimeHelpers).GetMethod("CompileMethod", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly string? s_bclCompileFirstParamName =
        s_bclCompileMethod?.GetParameters().FirstOrDefault()?.ParameterType.FullName;

    public RuntimeKind Target => RuntimeKind.CoreCLR;

    public MonoMod.Core.Platforms.RuntimeFeature Features =>
        MonoMod.Core.Platforms.RuntimeFeature.RequiresMethodIdentification |
        MonoMod.Core.Platforms.RuntimeFeature.DisableInlining |
        MonoMod.Core.Platforms.RuntimeFeature.PreciseGC |
        MonoMod.Core.Platforms.RuntimeFeature.RequiresBodyThunkWalking |
        MonoMod.Core.Platforms.RuntimeFeature.GenericSharing |
        MonoMod.Core.Platforms.RuntimeFeature.HasKnownABI |
        MonoMod.Core.Platforms.RuntimeFeature.RequiresCustomMethodCompile;

    public Abi Abi { get; } = new Abi(
        new[]
        {
            SpecialArgumentKind.ThisPointer,
            SpecialArgumentKind.GenericContext,
            SpecialArgumentKind.UserArguments,
        },
        IosTxmSystem.ClassifyArm64,
        ReturnsReturnBuffer: false
    );

    public event OnMethodCompiledCallback? OnMethodCompiled
    {
        add { }
        remove { }
    }

    public MethodBase GetIdentifiable(MethodBase method)
    {
        if (s_rtDynamicMethodOwner != null && method.GetType() == s_rtDynamicMethod)
        {
            return (MethodBase)s_rtDynamicMethodOwner.GetValue(method)!;
        }
        return method;
    }

    public RuntimeMethodHandle GetMethodHandle(MethodBase method)
    {
        if (method is DynamicMethod dm)
        {
            if (s_dynamicMethodGetDescriptor != null)
            {
                var h = (RuntimeMethodHandle)s_dynamicMethodGetDescriptor.Invoke(dm, null)!;
                if (TryInvokeBclCompileMethod(h))
                {
                    return h;
                }
            }

            try
            {
                dm.CreateDelegate(typeof(MulticastDelegate));
            }
            catch
            {
                // Expected to throw while forcing DynamicMethod compilation.
            }

            if (s_dynamicMethodGetDescriptor != null)
            {
                return (RuntimeMethodHandle)s_dynamicMethodGetDescriptor.Invoke(dm, null)!;
            }
            if (s_dynamicMethodHandleField != null)
            {
                return (RuntimeMethodHandle)s_dynamicMethodHandleField.GetValue(dm)!;
            }
        }

        return method.MethodHandle;
    }

    public MethodAbiFlags GetMethodAbiFlags(MethodAbiUsage usage, MethodBase method, RuntimeMethodHandle handle = default)
        => MethodRequiresGenericContext(method) && usage == MethodAbiUsage.RealMethodBody
            ? MethodAbiFlags.HasGenericContext
            : default;

    public void EmitAbiFixupEpilog(ILProcessor il, MethodAbi abi)
    {
    }

    public void DisableInlining(MethodBase method, RuntimeMethodHandle handle = default)
    {
        if (handle == default)
        {
            handle = GetMethodHandle(GetIdentifiable(method));
        }

        if (handle.Value != IntPtr.Zero)
        {
            // MethodDesc::m_wFlags is at offset +6 in Release CoreCLR builds (mdfNotInline = 0x2000).
            ushort* pwFlags = (ushort*)((byte*)handle.Value + 6);
            *pwFlags |= 0x2000;
        }
    }

    public IDisposable? PinMethodIfNeeded(MethodBase method) => null;

    public IntPtr GetMethodEntryPoint(MethodBase method, RuntimeMethodHandle handle = default)
    {
        method = GetIdentifiable(method);
        if (handle == default)
        {
            handle = GetMethodHandle(method);
        }

        if (method.IsVirtual && (method.DeclaringType?.IsValueType ?? false))
        {
            return method.GetLdftnPointer();
        }

        return handle.GetFunctionPointer();
    }

    public void Compile(MethodBase method, RuntimeMethodHandle handle = default)
    {
        method = GetIdentifiable(method);
        if (handle == default)
        {
            handle = GetMethodHandle(method);
        }

        if (method.IsGenericMethod)
        {
            Type[] typeArgs = method.GetGenericArguments();
            var argHandles = new RuntimeTypeHandle[typeArgs.Length];
            for (int i = 0; i < typeArgs.Length; i++)
            {
                argHandles[i] = typeArgs[i].TypeHandle;
            }
            RuntimeHelpers.PrepareMethod(handle, argHandles);
        }
        else
        {
            RuntimeHelpers.PrepareMethod(handle);
        }

        TryInvokeBclCompileMethod(handle);
    }

    public bool TryGetRuntimeAsyncInfo(MethodBase method, out RuntimeAsyncMethodInfo runtimeAsyncInfo)
    {
        runtimeAsyncInfo = default;
        return false;
    }

    public (MethodInfo Method, RuntimeMethodHandle Variant) GetAsyncVariantRealDetourTarget(
        GetAsyncVariantRealDetourTargetArgs args,
        AbiArgumentMap argumentMap,
        out IDisposable? handle)
        => throw new NotSupportedException();

    private static bool TryInvokeBclCompileMethod(RuntimeMethodHandle handle)
    {
        if (s_bclCompileMethod == null)
        {
            return false;
        }

        if (s_bclCompileFirstParamName == "System.IntPtr")
        {
            s_bclCompileMethod.Invoke(null, new object?[] { handle.Value });
            return true;
        }

        if (s_rmhValueField == null || s_iRuntimeMethodInfoGetValue == null)
        {
            return false;
        }

        object? rtMethodInfo = s_rmhValueField.GetValue(handle);
        if (s_bclCompileFirstParamName == "System.IRuntimeMethodInfo")
        {
            s_bclCompileMethod.Invoke(null, new object?[] { rtMethodInfo });
            return true;
        }

        if (s_bclCompileFirstParamName == "System.RuntimeMethodHandleInternal")
        {
            object? internalHandle = s_iRuntimeMethodInfoGetValue.IsStatic
                ? s_iRuntimeMethodInfoGetValue.Invoke(null, new object?[] { rtMethodInfo })
                : s_iRuntimeMethodInfoGetValue.Invoke(rtMethodInfo, null);
            s_bclCompileMethod.Invoke(null, new object?[] { internalHandle });
            return true;
        }

        return false;
    }

    private static bool MethodRequiresGenericContext(MethodBase method)
    {
        Type declaringType = method.DeclaringType ?? typeof(object);
        if (!method.IsGenericMethod && !declaringType.IsGenericType)
        {
            return false;
        }

        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
        if (methodArgs.Any(IsGenericSharedType))
        {
            return true;
        }

        bool mayNeedHiddenArg = method.IsGenericMethod
            || method.IsStatic
            || declaringType.IsValueType
            || (declaringType.IsInterface && !method.IsAbstract);
        if (!mayNeedHiddenArg)
        {
            return false;
        }

        Type[] typeArgs = declaringType.IsGenericType ? declaringType.GetGenericArguments() : Type.EmptyTypes;
        return typeArgs.Any(IsGenericSharedType);
    }

    private static bool IsGenericSharedType(Type type)
        => !type.IsPrimitive && (!type.IsValueType || (type.IsGenericType && type.GetGenericArguments().Any(IsGenericSharedType)));
}

internal static class IosTxmMonoMod
{
    private static readonly object s_initLock = new();
    private static bool s_initialized;

    public static void EnsureInitialized(Action<string> log)
    {
        lock (s_initLock)
        {
            if (s_initialized)
            {
                return;
            }

            NativeTxmHost.GetPoolInfo(out IntPtr rx, out IntPtr rw, out nuint size);
            log($"[MonoMod] Host TXM pool: rx=0x{(ulong)rx:X} rw=0x{(ulong)rw:X} size={size / (1024 * 1024)} MiB");

            // iPadOS/iOS uname().machine returns the hardware model (e.g. "iPad16,6") instead of "arm64",
            // so MonoMod's PlatformDetection leaves Architecture as Unknown unless seeded beforehand.
            Type pd = typeof(PlatformDetection);
            pd.GetField("os", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, OSKind.IOS);
            pd.GetField("arch", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, ArchitectureKind.Arm64);
            pd.GetField("platInitState", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, 1);
            log($"[MonoMod] PlatformDetection: OS={PlatformDetection.OS} Arch={PlatformDetection.Architecture} Runtime={PlatformDetection.Runtime} Ver={PlatformDetection.RuntimeVersion}");

            var system = new IosTxmSystem();
            IArchitecture arch = PlatformTriple.CreateCurrentArchitecture(system);
            var runtime = new IosTxmRuntime();
            var triple = new PlatformTriple(arch, system, runtime);
            PlatformTriple.SetPlatformTriple(triple);

            s_initialized = true;
            log($"[MonoMod] PlatformTriple initialized: ({triple.HostTriple.Arch}, {triple.HostTriple.OS}, {triple.HostTriple.Runtime})");
        }
    }
}
