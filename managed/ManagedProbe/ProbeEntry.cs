using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using MonoMod.RuntimeDetour;

namespace ManagedProbe;

public static class ProbeEntry
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

    private static NativeLogDelegate? s_log;

    private static void InitLogger(IntPtr logFnPtr)
    {
        if (s_log == null && logFnPtr != IntPtr.Zero)
        {
            s_log = Marshal.GetDelegateForFunctionPointer<NativeLogDelegate>(logFnPtr);
        }
    }

    private static void Log(string message)
    {
        s_log?.Invoke(message);
    }

    public static int RunCoreTests(IntPtr logFnPtr, IntPtr pluginsDirPtr)
    {
        InitLogger(logFnPtr);
        try
        {
            string pluginsDir = Marshal.PtrToStringUTF8(pluginsDirPtr) ?? string.Empty;

            Log("------------------------------------------------------------");
            Log($"[.NET] Framework: {RuntimeInformation.FrameworkDescription}");
            Log($"[.NET] Arch: {RuntimeInformation.ProcessArchitecture} | OS: {RuntimeInformation.OSDescription}");
            Log($"[.NET] IsDynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported} | IsDynamicCodeCompiled={RuntimeFeature.IsDynamicCodeCompiled}");

            var sw = Stopwatch.StartNew();
            int primeCount = CountPrimes(200_000);
            sw.Stop();
            Log($"[.NET] Prime benchmark (N=200k): count={primeCount} in {sw.Elapsed.TotalMilliseconds:F2} ms");
            if (primeCount != 17984)
            {
                Log("[.NET] FAIL: Unexpected prime count!");
                return 1;
            }

            var dyn = new DynamicMethod("RyuJitAddMul", typeof(int), new[] { typeof(int), typeof(int) });
            ILGenerator il = dyn.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, 100);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);

            var fn = (Func<int, int, int>)dyn.CreateDelegate(typeof(Func<int, int, int>));
            int emitResult = fn(13, 37);
            Log($"[.NET] Reflection.Emit DynamicMethod(13, 37) => {emitResult}");
            if (emitResult != 1337)
            {
                Log("[.NET] FAIL: DynamicMethod returned wrong value!");
                return 2;
            }

            string pluginPath = Path.Combine(pluginsDir, "DynamicPlugin.dll");
            if (!File.Exists(pluginPath))
            {
                Log($"[.NET] FAIL: Missing plugin at {pluginPath}");
                return 3;
            }

            var alc = new AssemblyLoadContext("ModTest", isCollectible: true);
            try
            {
                Assembly pluginAsm = alc.LoadFromAssemblyPath(pluginPath);
                Type? entryType = pluginAsm.GetType("DynamicPlugin.PluginEntry");
                MethodInfo? greetMethod = entryType?.GetMethod("Greet", BindingFlags.Public | BindingFlags.Static);
                string? greeting = greetMethod?.Invoke(null, new object[] { 21 }) as string;
                Log($"[.NET] ALC result: {greeting ?? "(null)"}");
                if (greeting == null || !greeting.Contains("42"))
                {
                    Log("[.NET] FAIL: DynamicPlugin returned unexpected greeting!");
                    return 4;
                }
            }
            finally
            {
                alc.Unload();
            }

            Log("[.NET] ALL CORE TESTS PASS (RyuJIT + Reflection.Emit + Dynamic ALC)!");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"[.NET] EXCEPTION: {ex}");
            return -1;
        }
    }

    public static unsafe int RunMonoModTest(IntPtr logFnPtr)
    {
        InitLogger(logFnPtr);
        try
        {
            Log("------------------------------------------------------------");
            IosTxmMonoMod.EnsureInitialized(Log);

            // 1. Managed Hook (Detour + orig clone + Undo)
            int beforeAdd = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) before Hook = {beforeAdd}");

            MethodInfo targetAdd = typeof(ProbeEntry).GetMethod(
                nameof(TargetAdd),
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(ProbeEntry), nameof(TargetAdd));

            Func<Func<int, int, int>, int, int, int> detour = HookAdd;
            using var hook = new Hook(targetAdd, detour);

            int duringAdd = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) during Hook = {duringAdd}");

            hook.Undo();
            int afterAdd = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) after Undo = {afterAdd}");

            // 2. ILHook (Mono.Cecil IL manipulation + Undo)
            int beforeMul = TargetMul(6, 7);
            Log($"[MonoMod] TargetMul(6, 7) before ILHook = {beforeMul}");

            MethodInfo targetMul = typeof(ProbeEntry).GetMethod(
                nameof(TargetMul),
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(ProbeEntry), nameof(TargetMul));

            using var ilHook = new ILHook(targetMul, il =>
            {
                var c = new MonoMod.Cil.ILCursor(il);
                if (!c.TryGotoNext(MonoMod.Cil.MoveType.Before, i => MonoMod.Cil.ILPatternMatchingExt.MatchRet(i)))
                {
                    throw new InvalidOperationException("Failed to locate ret instruction in TargetMul IL");
                }
                c.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4, 500);
                c.Emit(Mono.Cecil.Cil.OpCodes.Add);
            });

            int duringMul = TargetMul(6, 7);
            Log($"[MonoMod] TargetMul(6, 7) during ILHook = {duringMul}");

            ilHook.Undo();
            int afterMul = TargetMul(6, 7);
            Log($"[MonoMod] TargetMul(6, 7) after Undo = {afterMul}");

            // 3. NativeDetour + AltEntry trampoline in 8 MiB TXM reserve
            int beforeSub = TargetSub(50, 8);
            Log($"[MonoMod] TargetSub(50, 8) before NativeDetour = {beforeSub}");

            MethodInfo targetSub = typeof(ProbeEntry).GetMethod(
                nameof(TargetSub),
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(ProbeEntry), nameof(TargetSub));

            MethodInfo nativeSubRepl = typeof(ProbeEntry).GetMethod(
                nameof(NativeSubReplacement),
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(ProbeEntry), nameof(NativeSubReplacement));

            var triple = MonoMod.Core.Platforms.PlatformTriple.Current;
            triple.Compile(targetSub);
            triple.Compile(nativeSubRepl);
            IntPtr fromAddr = triple.GetNativeMethodBody(targetSub);
            IntPtr toAddr = triple.GetNativeMethodBody(nativeSubRepl);
            Log($"[MonoMod] NativeDetour addresses: from=0x{(ulong)fromAddr:X} to=0x{(ulong)toAddr:X}");

            var nativeDetour = triple.CreateNativeDetour(fromAddr, toAddr);
            int duringSub;
            int altSub = 0;
            bool hasAlt = nativeDetour.HasAltEntry;
            try
            {
                Log($"[MonoMod] NativeDetour HasAltEntry={hasAlt} AltEntry=0x{(ulong)nativeDetour.AltEntry:X}");
                duringSub = TargetSub(50, 8);
                Log($"[MonoMod] TargetSub(50, 8) during NativeDetour = {duringSub}");

                if (hasAlt && nativeDetour.AltEntry != IntPtr.Zero)
                {
                    altSub = ((delegate*<int, int, int>)nativeDetour.AltEntry)(50, 8);
                    Log($"[MonoMod] AltEntry(50, 8) trampoline = {altSub}");
                }
            }
            finally
            {
                nativeDetour.Simple.Dispose();
                nativeDetour.AltHandle?.Dispose();
            }

            int afterSub = TargetSub(50, 8);
            Log($"[MonoMod] TargetSub(50, 8) after Undo = {afterSub}");

            if (beforeAdd == 42 && duringAdd == 1042 && afterAdd == 42 &&
                beforeMul == 42 && duringMul == 542 && afterMul == 42 &&
                beforeSub == 42 && duringSub == 2042 && hasAlt && altSub == 42 && afterSub == 42)
            {
                Log("[MonoMod] PASS: Hook + ILHook + NativeDetour AltEntry all worked natively on iOS TXM!");
                return 0;
            }

            Log("[MonoMod] FAIL: Unexpected hook return values!");
            return 1;
        }
        catch (Exception ex)
        {
            Log($"[MonoMod] EXCEPTION ({ex.GetType().FullName}): {ex.Message}");
            Log(ex.ToString());
            return -1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int TargetAdd(int a, int b) => a + b;

    private static int HookAdd(Func<int, int, int> orig, int a, int b) => orig(a, b) + 1000;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int TargetMul(int a, int b) => a * b;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int TargetSub(int a, int b)
    {
        int diff = a - b;
        return diff;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int NativeSubReplacement(int a, int b) => (a - b) + 2000;

    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static int CountPrimes(int limit)
    {
        if (limit < 2) return 0;
        bool[] isComposite = new bool[limit + 1];
        int count = 0;
        for (int i = 2; i <= limit; i++)
        {
            if (!isComposite[i])
            {
                count++;
                if ((long)i * i <= limit)
                {
                    for (int j = i * i; j <= limit; j += i)
                    {
                        isComposite[j] = true;
                    }
                }
            }
        }
        return count;
    }
}
