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

            InstallGetterHook(
                typeof(Process).GetProperty(nameof(Process.StartTime), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookStartTime,
                "Process.get_StartTime",
                log
            );
            InstallGetterHook(
                typeof(Process).GetProperty(nameof(Process.ProcessName), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookProcessName,
                "Process.get_ProcessName",
                log
            );
            InstallGetterHook(
                typeof(Process).GetProperty(nameof(Process.TotalProcessorTime), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
                HookTotalProcessorTime,
                "Process.get_TotalProcessorTime",
                log
            );

            using var proc = Process.GetCurrentProcess();
            DateTime st = proc.StartTime;
            string name = proc.ProcessName;
            log($"[Compat] Process hooks active: pid={proc.Id} name={name} start={st:HH:mm:ss}");

            s_applied = true;
        }
    }

    private static void InstallGetterHook(MethodInfo? getter, Delegate replacement, string label, Action<string> log)
    {
        if (getter == null)
        {
            log($"[Compat] Warning: Could not locate {label}");
            return;
        }
        s_hooks.Add(new Hook(getter, replacement));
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
}
