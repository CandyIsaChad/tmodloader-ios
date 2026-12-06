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

    public static int RunMonoModTest(IntPtr logFnPtr)
    {
        InitLogger(logFnPtr);
        try
        {
            Log("------------------------------------------------------------");
            int before = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) before Hook = {before}");

            MethodInfo target = typeof(ProbeEntry).GetMethod(
                nameof(TargetAdd),
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(ProbeEntry), nameof(TargetAdd));

            Func<Func<int, int, int>, int, int, int> detour = HookAdd;
            using var hook = new Hook(target, detour);

            int during = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) during Hook = {during}");

            hook.Undo();
            int after = TargetAdd(20, 22);
            Log($"[MonoMod] TargetAdd(20, 22) after Undo = {after}");

            if (before == 42 && during == 1042 && after == 42)
            {
                Log("[MonoMod] PASS: MonoMod.RuntimeDetour Hook worked natively on iOS TXM!");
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TargetAdd(int a, int b) => a + b;

    private static int HookAdd(Func<int, int, int> orig, int a, int b) => orig(a, b) + 1000;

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
