using System.Diagnostics;
using System.Reflection;
using MonoMod.RuntimeDetour;

namespace ManagedProbe;

internal static class IosPlatformCompat
{
    private static readonly object s_lock = new();
    private static readonly List<Hook> s_hooks = new();
    private static readonly DateTime s_startTimeLocal = DateTime.Now;
    private static readonly DateTime s_startTimeUtc = DateTime.UtcNow;
    private static bool s_applied;

    public static void EnsureApplied(Action<string> log)
    {
        lock (s_lock)
        {
            if (s_applied)
            {
                return;
            }

            AppContext.SetSwitch("System.Net.Security.UseNetworkFramework", true);
            log("[Compat] System.Net.Security.UseNetworkFramework=true");

            IosTxmMonoMod.EnsureInitialized(log);

            InstallHook(
                typeof(Process).GetProperty(nameof(Process.StartTime), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookStartTime,
                "Process.get_StartTime",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.ProcessName), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookProcessName,
                "Process.get_ProcessName",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.TotalProcessorTime), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookTotalProcessorTime,
                "Process.get_TotalProcessorTime",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.PrivateMemorySize64), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookEstimatedMemoryBytes,
                "Process.get_PrivateMemorySize64",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.WorkingSet64), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookEstimatedMemoryBytes,
                "Process.get_WorkingSet64",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.VirtualMemorySize64), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookEstimatedMemoryBytes,
                "Process.get_VirtualMemorySize64",
                log
            );
            InstallHook(
                typeof(Process).GetProperty(nameof(Process.PagedMemorySize64), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookEstimatedMemoryBytes,
                "Process.get_PagedMemorySize64",
                log
            );
            InstallHook(
                typeof(Process).GetMethod(nameof(Process.Refresh), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes),
                HookRefresh,
                "Process.Refresh",
                log
            );

            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            DateTime st = proc.StartTime;
            string name = proc.ProcessName;
            long memMb = proc.PrivateMemorySize64 / (1024 * 1024);
            log($"[Compat] Process hooks active: pid={proc.Id} name={name} start={st:HH:mm:ss} mem={memMb}MB");

            s_applied = true;
        }
    }

    private static void InstallHook(MethodInfo? target, Delegate replacement, string label, Action<string> log)
    {
        if (target == null)
        {
            log($"[Compat] Warning: Could not locate {label}");
            return;
        }
        s_hooks.Add(new Hook(target, replacement));
    }

    private static DateTime HookStartTime(Func<Process, DateTime> orig, Process self)
        => s_startTimeLocal;

    private static string HookProcessName(Func<Process, string> orig, Process self)
        => "tModLoader";

    private static TimeSpan HookTotalProcessorTime(Func<Process, TimeSpan> orig, Process self)
    {
        TimeSpan elapsed = DateTime.UtcNow - s_startTimeUtc;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private static long GetEstimatedMemoryBytes()
        => Math.Max(GC.GetTotalMemory(false), GC.GetGCMemoryInfo().HeapSizeBytes);

    private static long HookEstimatedMemoryBytes(Func<Process, long> orig, Process self)
        => GetEstimatedMemoryBytes();

    private static void HookRefresh(Action<Process> orig, Process self)
    {
        // No-op on iOS where Darwin proc info APIs are restricted.
    }
}
