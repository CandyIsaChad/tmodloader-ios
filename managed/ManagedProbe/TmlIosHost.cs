using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace ManagedProbe;

public static class TmlIosHost
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

    private static readonly object s_lock = new();
    private static readonly List<Hook> s_hooks = new();
    private static readonly List<ILHook> s_ilHooks = new();
    private static readonly Dictionary<string, string> s_managedAssemblyMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IntPtr> s_nativeLibCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> s_loggedNativeResolves = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> s_pinnedMonoModAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "MonoMod.RuntimeDetour",
        "MonoMod.Core",
        "MonoMod.Utils",
        "MonoMod.Backports",
        "MonoMod.ILHelpers",
        "MonoMod.Iced",
        "Mono.Cecil",
        "Mono.Cecil.Mdb",
        "Mono.Cecil.Pdb",
        "Mono.Cecil.Rocks",
    };

    private static NativeLogDelegate? s_logCb;
    private static string s_docsDir = string.Empty;
    private static string s_tmlDir = string.Empty;
    private static string s_terrariaContentDir = string.Empty;
    private static string s_frameworksDir = string.Empty;
    private static Assembly? s_tmlAssembly;
    private static bool s_resolversInstalled;
    private static bool s_prepared;

    [ThreadStatic]
    private static bool s_suppressFatalExit;

    public static int Prepare(IntPtr docsDirPtr, IntPtr frameworksDirPtr, IntPtr logFnPtr)
    {
        lock (s_lock)
        {
            if (logFnPtr != IntPtr.Zero)
            {
                s_logCb = Marshal.GetDelegateForFunctionPointer<NativeLogDelegate>(logFnPtr);
            }

            if (s_prepared)
            {
                Log("[TmlHost] Already prepared.");
                return 0;
            }

            try
            {
                s_docsDir = Marshal.PtrToStringUTF8(docsDirPtr) ?? string.Empty;
                s_frameworksDir = Marshal.PtrToStringUTF8(frameworksDirPtr) ?? string.Empty;
                s_tmlDir = Path.Combine(s_docsDir, "tModLoader");
                s_terrariaContentDir = Path.Combine(s_docsDir, "Terraria", "Content");

                IosPlatformCompat.EnsureApplied(Log);

                string tmlDllPath = Path.Combine(s_tmlDir, "tModLoader.dll");
                if (!File.Exists(tmlDllPath))
                {
                    Log($"[TmlHost] ERROR: tModLoader.dll not found at '{tmlDllPath}'. Download tModLoader 1.4.5 first.");
                    return -1;
                }

                if (!Directory.Exists(s_terrariaContentDir) ||
                    !Directory.EnumerateFiles(s_terrariaContentDir, "*", SearchOption.AllDirectories).Any())
                {
                    Log($"[TmlHost] ERROR: Terraria Content directory missing or empty at '{s_terrariaContentDir}'. Download Terraria Content first.");
                    return -1;
                }

                string canary981 = Path.Combine(s_terrariaContentDir, "Images", "Projectile_981.xnb");
                if (!File.Exists(canary981))
                {
                    Log($"[TmlHost] Warning: Canary file '{canary981}' not found; Content/ may be incomplete.");
                }

                string[] requiredGameLibs =
                {
                    "libSDL3.dylib",
                    "libSDL2.dylib",
                    "libFNA3D.dylib",
                    "libFAudio.dylib",
                };

                foreach (string libFile in requiredGameLibs)
                {
                    string fullLibPath = Path.Combine(s_frameworksDir, libFile);
                    if (!File.Exists(fullLibPath))
                    {
                        Log($"[TmlHost] ERROR: Missing bundled game framework '{fullLibPath}'.");
                        return -2;
                    }
                    IntPtr handle = NativeLibrary.Load(fullLibPath);
                    s_nativeLibCache[libFile] = handle;
                    Log($"[TmlHost] Preloaded {libFile} = 0x{handle.ToInt64():X}");
                }

                IndexManagedAssemblies();
                InstallResolvers();

                Log($"[TmlHost] Loading {tmlDllPath}...");
                s_tmlAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(tmlDllPath);

                InstallTmlHooks();

                s_prepared = true;
                Log($"[TmlHost] Prepared tModLoader 1.4.5 successfully ({s_hooks.Count} hooks, {s_ilHooks.Count} IL hooks active).");
                return 0;
            }
            catch (Exception ex)
            {
                Log($"[TmlHost] Prepare failed: {ex}");
                return -1;
            }
        }
    }

    public static int RunOnMainThread()
    {
        if (!s_prepared || s_tmlAssembly == null)
        {
            Log("[TmlHost] ERROR: RunOnMainThread called before Prepare succeeded.");
            return -1;
        }

        try
        {
            Directory.SetCurrentDirectory(s_tmlDir);

            Environment.SetEnvironmentVariable("FNA3D_FORCE_DRIVER", "Metal");
            Environment.SetEnvironmentVariable("SDL_GPU_DRIVER", "metal");
            Environment.SetEnvironmentVariable("FNA_GRAPHICS_ENABLE_HIGHDPI", "1");
            Environment.SetEnvironmentVariable("SDL_VIDEO_DRIVER", "uikit");
            Environment.SetEnvironmentVariable("SDL_IOS_HIDE_HOME_INDICATOR", "1");
            Environment.SetEnvironmentVariable("FNA_WORKAROUND_WINDOW_RESIZABLE", "1");

            Type? programType = s_tmlAssembly.GetType("Terraria.Program", throwOnError: false);
            MethodInfo? launchGame = programType?.GetMethod(
                "LaunchGame",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(string[]), typeof(bool) },
                modifiers: null
            );
            if (launchGame == null)
            {
                Log("[TmlHost] ERROR: Could not locate Terraria.Program.LaunchGame(string[], bool).");
                return -1;
            }

            string terrariaSaveDir = Path.Combine(s_docsDir, "Terraria");
            string[] args =
            {
                "-savedirectory", terrariaSaveDir,
                "-tmlsavedirectory", s_tmlDir,
            };

            Log($"[TmlHost] Invoking Terraria.Program.LaunchGame on UIKit main thread (cwd={s_tmlDir}, content={s_terrariaContentDir})...");
            launchGame.Invoke(null, new object[] { args, false });
            Log("[TmlHost] Terraria.Program.LaunchGame exited cleanly.");
            return 0;
        }
        catch (Exception ex)
        {
            Exception actual = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            Log($"[TmlHost] LaunchGame crashed: {actual}");
            return -1;
        }
    }

    private static void IndexManagedAssemblies()
    {
        s_managedAssemblyMap.Clear();

        void TryAdd(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name) || s_pinnedMonoModAssemblies.Contains(name))
            {
                return;
            }
            s_managedAssemblyMap.TryAdd(name, path);
        }

        foreach (string dll in Directory.EnumerateFiles(s_tmlDir, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            TryAdd(dll);
        }

        string libsDir = Path.Combine(s_tmlDir, "Libraries");
        if (Directory.Exists(libsDir))
        {
            foreach (string dll in Directory.EnumerateFiles(libsDir, "*.dll", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(s_tmlDir, dll).Replace('\\', '/');
                if (rel.Contains("/Native/", StringComparison.OrdinalIgnoreCase) ||
                    rel.Contains("/ref/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (rel.Contains("/runtimes/", StringComparison.OrdinalIgnoreCase) &&
                    !rel.Contains("/lib/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                TryAdd(dll);
            }
        }

        Log($"[TmlHost] Indexed {s_managedAssemblyMap.Count} managed assemblies under {s_tmlDir}");
    }

    private static void InstallResolvers()
    {
        if (s_resolversInstalled)
        {
            return;
        }

        AssemblyLoadContext.Default.Resolving += (alc, asmName) =>
        {
            string? simpleName = asmName.Name;
            if (string.IsNullOrEmpty(simpleName) || s_pinnedMonoModAssemblies.Contains(simpleName))
            {
                return null;
            }

            if (s_managedAssemblyMap.TryGetValue(simpleName, out string? path) && File.Exists(path))
            {
                try
                {
                    return alc.LoadFromAssemblyPath(path);
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] Managed assembly load failed for '{simpleName}': {ex.Message}");
                }
            }
            return null;
        };

        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (asm, unmanagedDllName) =>
        {
            string? mappedDylib = MapGameNativeLibraryName(unmanagedDllName);
            if (mappedDylib == null)
            {
                return IntPtr.Zero;
            }

            if (s_nativeLibCache.TryGetValue(mappedDylib, out IntPtr cached) && cached != IntPtr.Zero)
            {
                if (s_loggedNativeResolves.TryAdd($"{asm.GetName().Name}:{unmanagedDllName}", 0))
                {
                    Log($"[TmlHost] Native resolve: {asm.GetName().Name} -> '{unmanagedDllName}' => {mappedDylib}");
                }
                return cached;
            }

            string fullPath = Path.Combine(s_frameworksDir, mappedDylib);
            if (File.Exists(fullPath))
            {
                IntPtr handle = NativeLibrary.Load(fullPath);
                s_nativeLibCache[mappedDylib] = handle;
                if (s_loggedNativeResolves.TryAdd($"{asm.GetName().Name}:{unmanagedDllName}", 0))
                {
                    Log($"[TmlHost] Native resolve (loaded): {asm.GetName().Name} -> '{unmanagedDllName}' => {mappedDylib}");
                }
                return handle;
            }

            return IntPtr.Zero;
        };

        s_resolversInstalled = true;
    }

    private static string? MapGameNativeLibraryName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string file = Path.GetFileName(rawName.Replace('\\', '/')).Trim();
        string norm = file.ToLowerInvariant();
        if (norm.StartsWith("lib", StringComparison.Ordinal))
        {
            norm = norm[3..];
        }
        if (norm.EndsWith(".dll", StringComparison.Ordinal))
        {
            norm = norm[..^4];
        }
        else if (norm.EndsWith(".dylib", StringComparison.Ordinal))
        {
            norm = norm[..^6];
        }
        else
        {
            int soIdx = norm.IndexOf(".so", StringComparison.Ordinal);
            if (soIdx >= 0)
            {
                norm = norm[..soIdx];
            }
        }

        return norm switch
        {
            "sdl2" or "sdl2-2.0" or "sdl2-2.0.0" => "libSDL2.dylib",
            "sdl3" or "sdl3.0" => "libSDL3.dylib",
            "fna3d" or "fna3d.0" => "libFNA3D.dylib",
            "faudio" or "faudio.0" => "libFAudio.dylib",
            _ => null,
        };
    }

    private static void InstallTmlHooks()
    {
        Assembly tml = s_tmlAssembly!;

        // 1. Assembly.GetEntryAssembly() returns null under coreclr_create_delegate.
        MethodInfo? getEntry = typeof(Assembly).GetMethod(nameof(Assembly.GetEntryAssembly), BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        AddHook(getEntry, new Func<Func<Assembly?>, Assembly?>(orig => s_tmlAssembly ?? orig()), "Assembly.GetEntryAssembly");

        // 2. ErrorReporting hooks so fatal errors always hit boot_trace.log cleanly without desktop dialogs.
        Type? errType = tml.GetType("Terraria.ModLoader.Engine.ErrorReporting", throwOnError: false);
        if (errType != null)
        {
            MethodInfo? fatal1 = errType.GetMethod("FatalExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            AddHook(fatal1, new Action<Action<string>, string>((orig, message) =>
            {
                Log($"[TML FATAL] {message}");
                if (s_suppressFatalExit)
                {
                    Log("[TML FATAL suppressed during iOS init]");
                    return;
                }
                orig(message);
            }), "ErrorReporting.FatalExit(string)");

            MethodInfo? fatal2 = errType.GetMethod("FatalExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(Exception) }, null);
            AddHook(fatal2, new Action<Action<string, Exception>, string, Exception>((orig, message, e) =>
            {
                Log($"[TML FATAL] {message}\n{e}");
                if (s_suppressFatalExit)
                {
                    Log("[TML FATAL suppressed during iOS init]");
                    return;
                }
                orig(message, e);
            }), "ErrorReporting.FatalExit(string, Exception)");

            MethodInfo? msgBox = errType.GetMethod("MessageBoxShow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(bool) }, null);
            AddHook(msgBox, new Action<Action<string, bool>, string, bool>((orig, message, fatal) =>
            {
                Log($"[TML MSG{(fatal ? " FATAL" : "")}] {message}");
            }), "ErrorReporting.MessageBoxShow");
        }

        // 3. InstallVerifier: bypass desktop Steam/OS checks and route Terraria vanilla content via GoG mode to Documents/Terraria/Content.
        Type? ivType = tml.GetType("Terraria.ModLoader.Engine.InstallVerifier", throwOnError: false);
        if (ivType != null)
        {
            if (ivType.TypeInitializer != null)
            {
                AddILHook(ivType.TypeInitializer, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ret);
                }, "InstallVerifier..cctor");
            }

            MethodInfo? startupMethod = ivType.GetMethod("Startup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(startupMethod, new Action<Action>(orig =>
            {
                ConfigureInstallVerifierForIos(ivType);
            }), "InstallVerifier.Startup");

            // Seed fields immediately so any static access before Startup() also sees valid values.
            s_suppressFatalExit = true;
            try
            {
                ConfigureInstallVerifierForIos(ivType);
            }
            finally
            {
                s_suppressFatalExit = false;
            }
        }

        // 4. SteamedWraps.Initialize: run InitializeModTags() without calling desktop GameServer.Init (steam_api).
        Type? swType = tml.GetType("Terraria.Social.Steam.SteamedWraps", throwOnError: false);
        if (swType != null)
        {
            MethodInfo? swInit = swType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            MethodInfo? initTags = swType.GetMethod("InitializeModTags", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(swInit, new Action<Action>(orig =>
            {
                try
                {
                    initTags?.Invoke(null, null);
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] SteamedWraps.InitializeModTags note: {ex.Message}");
                }
                Log("[TmlHost] SteamedWraps.Initialize bypassed (iOS).");
            }), "SteamedWraps.Initialize");
        }

        // 5. TerrariaSteamClient: never spawn desktop playtime subprocess.
        Type? tscType = tml.GetType("Terraria.ModLoader.Engine.TerrariaSteamClient", throwOnError: false);
        if (tscType != null)
        {
            MethodInfo? launch = tscType.GetMethod("Launch", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            Type? launchResultType = tscType.GetNestedType("LaunchResult", BindingFlags.Public | BindingFlags.NonPublic);
            if (launch != null && launchResultType != null)
            {
                int okVal = Convert.ToInt32(Enum.Parse(launchResultType, "Ok"));
                AddILHook(launch, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ldc_I4, okVal);
                    c.Emit(OpCodes.Ret);
                }, "TerrariaSteamClient.Launch");
            }

            MethodInfo? shutdown = tscType.GetMethod("Shutdown", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(shutdown, new Action<Action>(orig => { }), "TerrariaSteamClient.Shutdown");
        }

        // 6. Program.AttemptSupportHighDPI: set FNA_GRAPHICS_ENABLE_HIGHDPI=1 directly without premature SDL_VideoInit.
        Type? progType = tml.GetType("Terraria.Program", throwOnError: false);
        if (progType != null)
        {
            MethodInfo? dpi = progType.GetMethod("AttemptSupportHighDPI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(bool) }, null);
            AddHook(dpi, new Action<Action<bool>, bool>((orig, isServer) =>
            {
                if (!isServer)
                {
                    Environment.SetEnvironmentVariable("FNA_GRAPHICS_ENABLE_HIGHDPI", "1");
                    Log("[TmlHost] HighDPI enabled (FNA_GRAPHICS_ENABLE_HIGHDPI=1).");
                }
            }), "Program.AttemptSupportHighDPI");
        }

        // 7. Utils.OpenToURL: avoid xdg-open Process.Start crash on iOS.
        Type? utilsType = tml.GetType("Terraria.Utils", throwOnError: false);
        if (utilsType != null)
        {
            MethodInfo? openUrl = utilsType.GetMethod("OpenToURL", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            AddHook(openUrl, new Action<Action<string>, string>((orig, url) =>
            {
                Log($"[TmlHost] OpenToURL suppressed on iOS: {url}");
            }), "Utils.OpenToURL");
        }
    }

    private static void ConfigureInstallVerifierForIos(Type ivType)
    {
        FieldInfo? distField = ivType.GetField("DistributionPlatform", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (distField != null)
        {
            object gogVal = Enum.Parse(distField.FieldType, "GoG");
            distField.SetValue(null, gogVal);
        }

        FieldInfo? exePathField = ivType.GetField("vanillaExePath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        exePathField?.SetValue(null, Path.Combine(s_docsDir, "Terraria", "Terraria.exe"));

        Log($"[TmlHost] InstallVerifier set to GoG -> Content={s_terrariaContentDir}");
    }

    private static void AddHook(MethodBase? target, Delegate detour, string label)
    {
        if (target == null)
        {
            Log($"[TmlHost] Warning: Could not locate {label} to hook.");
            return;
        }
        try
        {
            s_hooks.Add(new Hook(target, detour));
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Hook failed for {label}: {ex.Message}");
        }
    }

    private static void AddILHook(MethodBase? target, ILContext.Manipulator manipulator, string label)
    {
        if (target == null)
        {
            Log($"[TmlHost] Warning: Could not locate {label} for ILHook.");
            return;
        }
        try
        {
            s_ilHooks.Add(new ILHook(target, manipulator));
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: ILHook failed for {label}: {ex.Message}");
        }
    }

    private static void Log(string message)
    {
        s_logCb?.Invoke(message);
    }
}
