using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    private static int s_nativeScreenW = 1920;
    private static int s_nativeScreenH = 1200;
    private static float s_nativeScreenScale = 2.0f;

    private static Type? s_mainType;
    private static Type? s_displayModeType;
    private static ConstructorInfo? s_displayModeCtor;
    private static object? s_surfaceFormatColor;
    private static PropertyInfo? s_adapterSupportedModesProp;
    private static FieldInfo? s_displayModeCollectionModesField;
    private static PropertyInfo? s_displayModeWidthProp;
    private static PropertyInfo? s_displayModeHeightProp;

    private static FieldInfo? s_mouseWindowWField;
    private static FieldInfo? s_mouseWindowHField;
    private static MethodInfo? s_mouseOnClickedMethod;
    private static float s_dsCursorX = -1f;
    private static float s_dsCursorY = -1f;
    private static int s_lastSdlMouseX = int.MinValue;
    private static int s_lastSdlMouseY = int.MinValue;
    private static bool s_touchpadActive;
    private static bool s_prevDsLeft;
    private static bool s_prevDsRight;

    [ThreadStatic]
    private static bool s_suppressFatalExit;

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern void tml_get_native_screen_pixels(out int w, out int h, out float scale);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int tml_dualsense_poll_touchpad(out float dx, out float dy, out int left, out int right, out int touching);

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

                try
                {
                    tml_get_native_screen_pixels(out int nw, out int nh, out float nscale);
                    if (nw >= 800 && nh >= 600)
                    {
                        s_nativeScreenW = nw;
                        s_nativeScreenH = nh;
                        s_nativeScreenScale = nscale > 0f ? nscale : 1.0f;
                    }
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] Warning: tml_get_native_screen_pixels failed: {ex.Message}");
                }
                Log($"[TmlHost] Native iOS screen pixels: {s_nativeScreenW}x{s_nativeScreenH} (scale={s_nativeScreenScale:0.##}x)");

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
            Environment.SetEnvironmentVariable("SDL_VIDEODRIVER", "uikit");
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
        var bestByName = new Dictionary<string, (string Path, int Priority, string RelPath)>(StringComparer.OrdinalIgnoreCase);

        void Consider(string path, int defaultPriority)
        {
            string fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string rel = Path.GetRelativePath(s_tmlDir, path).Replace('\\', '/');
            string lowerRel = "/" + rel.ToLowerInvariant();

            if (lowerRel.Contains("/native/", StringComparison.Ordinal) ||
                lowerRel.Contains("/ref/", StringComparison.Ordinal) ||
                lowerRel.Contains("/buildhost-netcore/", StringComparison.Ordinal) ||
                lowerRel.Contains("/buildhost-net472/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/win/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/win-", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/linux/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/linux-", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/browser/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/browser-", StringComparison.Ordinal))
            {
                return;
            }

            int runtimesIdx = lowerRel.IndexOf("/runtimes/", StringComparison.Ordinal);
            if (runtimesIdx >= 0 && !lowerRel.Contains("/lib/", StringComparison.Ordinal))
            {
                return;
            }

            int priority = defaultPriority;
            if (lowerRel.Contains("/runtimes/ios/lib/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/ios-arm64/lib/", StringComparison.Ordinal))
            {
                priority = 100;
            }
            else if (lowerRel.Contains("/runtimes/osx/lib/", StringComparison.Ordinal) ||
                     lowerRel.Contains("/runtimes/osx-arm64/lib/", StringComparison.Ordinal))
            {
                priority = 90;
            }
            else if (lowerRel.Contains("/runtimes/unix/lib/", StringComparison.Ordinal))
            {
                priority = 80;
            }

            string name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name) || s_pinnedMonoModAssemblies.Contains(name))
            {
                return;
            }

            if (!bestByName.TryGetValue(name, out var existing) || priority > existing.Priority)
            {
                bestByName[name] = (path, priority, rel);
            }
        }

        foreach (string dll in Directory.EnumerateFiles(s_tmlDir, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            Consider(dll, 50);
        }

        string libsDir = Path.Combine(s_tmlDir, "Libraries");
        if (Directory.Exists(libsDir))
        {
            foreach (string dll in Directory.EnumerateFiles(libsDir, "*.dll", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                Consider(dll, 40);
            }
        }

        foreach (var kvp in bestByName)
        {
            s_managedAssemblyMap[kvp.Key] = kvp.Value.Path;
        }

        Log($"[TmlHost] Indexed {s_managedAssemblyMap.Count} managed assemblies under {s_tmlDir}");
        if (bestByName.TryGetValue("Steamworks.NET", out var steamworks))
        {
            Log($"[TmlHost] Resolved Steamworks.NET -> {steamworks.RelPath} (priority={steamworks.Priority})");
        }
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
                bool ilOk = AddILHook(ivType.TypeInitializer, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ret);
                }, "InstallVerifier..cctor");

                if (!ilOk)
                {
                    AddHook(ivType.TypeInitializer, new Action<Action>(orig => { }), "InstallVerifier..cctor (Hook fallback)");
                }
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

        // 6. Program.AttemptSupportHighDPI & Program.ForceJITOnAssembly.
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

            FieldInfo? thingsToLoadField = progType.GetField("ThingsToLoad", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo? thingsLoadedField = progType.GetField("ThingsLoaded", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo? forceJit = progType.GetMethod("ForceJITOnAssembly", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(IEnumerable<Type>) }, null);
            AddHook(forceJit, new Action<Action<IEnumerable<Type>>, IEnumerable<Type>>((orig, types) =>
            {
                if (thingsToLoadField != null && thingsLoadedField != null)
                {
                    object? targetCount = thingsToLoadField.GetValue(null);
                    if (targetCount != null)
                    {
                        thingsLoadedField.SetValue(null, targetCount);
                    }
                }
                Log("[TmlHost] Skipped eager ForceJITOnAssembly (using on-demand RyuJIT for iOS TXM pool).");
            }), "Program.ForceJITOnAssembly");

            MethodInfo? forceStaticAsm = progType.GetMethod("ForceStaticInitializers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly) }, null);
            AddHook(forceStaticAsm, new Action<Action<Assembly>, Assembly>((orig, asm) =>
            {
                if (asm != null)
                {
                    RunStaticInitializersSafe(asm.GetTypes());
                }
            }), "Program.ForceStaticInitializers(Assembly)");

            MethodInfo? forceStaticTypes = progType.GetMethod("ForceStaticInitializers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type[]) }, null);
            AddHook(forceStaticTypes, new Action<Action<Type[]>, Type[]>((orig, types) =>
            {
                if (types != null)
                {
                    RunStaticInitializersSafe(types);
                }
            }), "Program.ForceStaticInitializers(Type[])");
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

        // 8. MonoLaunch.NativePlatformDir: return "OSX" instead of throwing "Unknown OS." on iOS.
        Type? monoLaunchType = tml.GetType("Terraria.MonoLaunch", throwOnError: false);
        MethodInfo? nativePlatformDirGetter = monoLaunchType
            ?.GetProperty("NativePlatformDir", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetGetMethod(nonPublic: true);
        AddHook(nativePlatformDirGetter, new Func<Func<string>, string>(orig => "OSX"), "MonoLaunch.get_NativePlatformDir");

        // 9. LoaderUtils.ResetStaticMembers: .NET 12 InvokerEmitUtil emits illegal `newobj` for .cctor on non-abstract classes (like ItemID.Sets).
        Type? loaderUtilsType = tml.GetType("Terraria.ModLoader.Core.LoaderUtils", throwOnError: false);
        MethodInfo? resetStatic = loaderUtilsType?.GetMethod("ResetStaticMembers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type), typeof(bool) }, null);
        AddHook(resetStatic, new Action<Action<Type, bool>, Type, bool>((orig, type, recursive) =>
        {
            ResetStaticMembersSafe(type, recursive);
        }), "LoaderUtils.ResetStaticMembers");

        // 10. Unlock native iPad Retina resolutions and DualSense touchpad cursor via FNA & Main hooks.
        InstallFnaResolutionAndInputHooks();
    }

    private static void InstallFnaResolutionAndInputHooks()
    {
        s_mainType = s_tmlAssembly?.GetType("Terraria.Main", throwOnError: false);
        if (s_mainType != null)
        {
            MethodInfo? loadSettings = s_mainType.GetMethod("LoadSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            MethodInfo? applyMaxRes = typeof(TmlIosHost).GetMethod(nameof(ApplyIosMaxResolutionLimits), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (loadSettings != null && applyMaxRes != null)
            {
                AddILHook(loadSettings, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Call, applyMaxRes);
                }, "Main.LoadSettings");
            }
        }

        Assembly? fnaAsm = null;
        try
        {
            fnaAsm = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("FNA"));
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Could not load FNA assembly for resolution/touchpad hooks: {ex.Message}");
            return;
        }

        Type? fnaPlatform = fnaAsm.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform", throwOnError: false);
        Type? adapterType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.GraphicsAdapter", throwOnError: false);
        s_displayModeType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.DisplayMode", throwOnError: false);
        Type? displayModeCollectionType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.DisplayModeCollection", throwOnError: false);
        Type? surfaceFormatType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SurfaceFormat", throwOnError: false);

        if (s_displayModeType != null && surfaceFormatType != null)
        {
            s_displayModeCtor = s_displayModeType.GetConstructor(new[] { typeof(int), typeof(int), surfaceFormatType });
            s_surfaceFormatColor = Enum.Parse(surfaceFormatType, "Color");
            s_displayModeWidthProp = s_displayModeType.GetProperty("Width", BindingFlags.Public | BindingFlags.Instance);
            s_displayModeHeightProp = s_displayModeType.GetProperty("Height", BindingFlags.Public | BindingFlags.Instance);
        }

        s_adapterSupportedModesProp = adapterType?.GetProperty("SupportedDisplayModes", BindingFlags.Public | BindingFlags.Instance);
        s_displayModeCollectionModesField = displayModeCollectionType?.GetField("modes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        if (fnaPlatform != null)
        {
            MethodInfo? getAdapters = fnaPlatform.GetMethod("GetGraphicsAdapters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            MethodInfo? augmentAdapters = typeof(TmlIosHost).GetMethod(nameof(AugmentGraphicsAdapters), BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null);
            if (getAdapters != null && augmentAdapters != null)
            {
                AddILHook(getAdapters, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Dup);
                        c.Emit(OpCodes.Call, augmentAdapters);
                        c.Index++;
                    }
                }, "SDL2_FNAPlatform.GetGraphicsAdapters");
            }

            MethodInfo? getCurrentMode = fnaPlatform.GetMethod("GetCurrentDisplayMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int) }, null);
            MethodInfo? createNativeMode = typeof(TmlIosHost).GetMethod(nameof(CreateNativeDisplayMode), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (getCurrentMode != null && createNativeMode != null && s_displayModeType != null && s_displayModeCtor != null)
            {
                AddILHook(getCurrentMode, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Call, createNativeMode);
                    c.Emit(OpCodes.Castclass, il.Import(s_displayModeType));
                    c.Emit(OpCodes.Ret);
                }, "SDL2_FNAPlatform.GetCurrentDisplayMode");
            }

            Type? mouseType = fnaAsm.GetType("Microsoft.Xna.Framework.Input.Mouse", throwOnError: false);
            if (mouseType != null)
            {
                s_mouseWindowWField = mouseType.GetField("INTERNAL_WindowWidth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                s_mouseWindowHField = mouseType.GetField("INTERNAL_WindowHeight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                s_mouseOnClickedMethod = mouseType.GetMethod("INTERNAL_onClicked", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int) }, null);
            }

            MethodInfo? getMouseState = fnaPlatform
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => string.Equals(m.Name, "GetMouseState", StringComparison.Ordinal) && m.GetParameters().Length == 8);
            MethodInfo? applyTouchpad = typeof(TmlIosHost).GetMethod(nameof(ApplyDualSenseTouchpadMouse), BindingFlags.Public | BindingFlags.Static);
            if (getMouseState != null && applyTouchpad != null)
            {
                AddILHook(getMouseState, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Ldarg_1);
                        c.Emit(OpCodes.Ldarg_2);
                        c.Emit(OpCodes.Ldarg_3);
                        c.Emit(OpCodes.Ldarg_S, il.Method.Parameters[5]);
                        c.Emit(OpCodes.Call, applyTouchpad);
                        c.Index++;
                    }
                }, "SDL2_FNAPlatform.GetMouseState");
            }
        }
    }

    public static void ApplyIosMaxResolutionLimits()
    {
        if (s_mainType == null)
        {
            return;
        }

        int maxW = Math.Max(1920, s_nativeScreenW);
        int maxH = Math.Max(1200, s_nativeScreenH);

        SetStaticMember(s_mainType, "maxScreenW", maxW);
        SetStaticMember(s_mainType, "maxScreenH", maxH);
        SetStaticMember(s_mainType, "Support4K", true);
        SetStaticMember(s_mainType, "Support8K", true);
        Log($"[TmlHost] Unlocked max resolution to {maxW}x{maxH} (Support4K=true, Support8K=true)");
    }

    public static object CreateNativeDisplayMode()
    {
        if (s_displayModeCtor == null || s_surfaceFormatColor == null)
        {
            throw new InvalidOperationException("FNA DisplayMode constructor not cached.");
        }
        return s_displayModeCtor.Invoke(new[] { (object)s_nativeScreenW, (object)s_nativeScreenH, s_surfaceFormatColor });
    }

    public static void AugmentGraphicsAdapters(object? adaptersObj)
    {
        if (adaptersObj is not Array adapters ||
            s_adapterSupportedModesProp == null ||
            s_displayModeCollectionModesField == null ||
            s_displayModeCtor == null ||
            s_surfaceFormatColor == null ||
            s_displayModeWidthProp == null ||
            s_displayModeHeightProp == null)
        {
            return;
        }

        var candidates = new List<(int W, int H)>();
        foreach (double factor in new[] { 0.50, 0.60, 0.70, 0.75, 0.85, 1.00 })
        {
            int cw = ((int)Math.Round(s_nativeScreenW * factor / 8.0)) * 8;
            int ch = ((int)Math.Round(s_nativeScreenH * factor / 8.0)) * 8;
            if (cw >= 800 && ch >= 720)
            {
                candidates.Add((cw, ch));
            }
        }

        if (s_nativeScreenW >= 1600 && s_nativeScreenH >= 1200)
        {
            candidates.Add((1600, 1200));
        }
        if (s_nativeScreenW >= 1920 && s_nativeScreenH >= 1080)
        {
            candidates.Add((1920, 1080));
        }
        candidates.Add((s_nativeScreenW, s_nativeScreenH));

        foreach (object? adapter in adapters)
        {
            if (adapter == null)
            {
                continue;
            }
            object? supportedModes = s_adapterSupportedModesProp.GetValue(adapter);
            if (supportedModes == null || s_displayModeCollectionModesField.GetValue(supportedModes) is not IList modeList)
            {
                continue;
            }

            var seen = new HashSet<(int, int)>();
            var allModes = new List<(int W, int H, object Mode)>();
            foreach (object? m in modeList)
            {
                if (m == null)
                {
                    continue;
                }
                int w = Convert.ToInt32(s_displayModeWidthProp.GetValue(m));
                int h = Convert.ToInt32(s_displayModeHeightProp.GetValue(m));
                if (seen.Add((w, h)))
                {
                    allModes.Add((w, h, m));
                }
            }

            foreach ((int cw, int ch) in candidates)
            {
                if (seen.Add((cw, ch)))
                {
                    object newMode = s_displayModeCtor.Invoke(new[] { (object)cw, (object)ch, s_surfaceFormatColor });
                    allModes.Add((cw, ch, newMode));
                }
            }

            allModes.Sort(static (a, b) =>
            {
                int cmp = a.W.CompareTo(b.W);
                return cmp != 0 ? cmp : a.H.CompareTo(b.H);
            });

            modeList.Clear();
            foreach (var entry in allModes)
            {
                modeList.Add(entry.Mode);
            }
        }
    }

    public static void ApplyDualSenseTouchpadMouse(IntPtr window, ref int x, ref int y, ref int left, ref int right)
    {
        if (tml_dualsense_poll_touchpad(out float dx, out float dy, out int dsLeft, out int dsRight, out _) == 0)
        {
            s_touchpadActive = false;
            s_prevDsLeft = false;
            s_prevDsRight = false;
            return;
        }

        int winW = s_mouseWindowWField?.GetValue(null) is int ww && ww > 0 ? ww : 1376;
        int winH = s_mouseWindowHField?.GetValue(null) is int wh && wh > 0 ? wh : 1032;

        if (s_dsCursorX < 0f || s_dsCursorY < 0f)
        {
            s_dsCursorX = winW * 0.5f;
            s_dsCursorY = winH * 0.5f;
        }

        if (s_lastSdlMouseX != int.MinValue &&
            (x != s_lastSdlMouseX || y != s_lastSdlMouseY || left != 0 || right != 0))
        {
            s_dsCursorX = Math.Clamp(x, 0, Math.Max(1, winW - 1));
            s_dsCursorY = Math.Clamp(y, 0, Math.Max(1, winH - 1));
            s_touchpadActive = false;
        }

        s_lastSdlMouseX = x;
        s_lastSdlMouseY = y;

        if (dx != 0f || dy != 0f || dsLeft != 0 || dsRight != 0)
        {
            s_touchpadActive = true;
            s_dsCursorX = Math.Clamp(s_dsCursorX + dx, 0f, Math.Max(1, winW - 1));
            s_dsCursorY = Math.Clamp(s_dsCursorY + dy, 0f, Math.Max(1, winH - 1));
        }

        if (s_touchpadActive)
        {
            x = (int)MathF.Round(s_dsCursorX);
            y = (int)MathF.Round(s_dsCursorY);

            if (dsLeft != 0)
            {
                left = 1;
                if (!s_prevDsLeft)
                {
                    s_mouseOnClickedMethod?.Invoke(null, new object[] { 0 });
                }
            }

            if (dsRight != 0)
            {
                right = 1;
                if (!s_prevDsRight)
                {
                    s_mouseOnClickedMethod?.Invoke(null, new object[] { 2 });
                }
            }
        }

        s_prevDsLeft = dsLeft != 0;
        s_prevDsRight = dsRight != 0;
    }

    private static void SetStaticMember<T>(Type type, string name, T value)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo? field = type.GetField(name, flags);
        if (field != null)
        {
            field.SetValue(null, value);
            return;
        }
        PropertyInfo? prop = type.GetProperty(name, flags);
        prop?.SetValue(null, value);
    }

    private static void ResetStaticMembersSafe(Type? type, bool recursive)
    {
        if (type == null)
        {
            return;
        }

        ConstructorInfo? cctor = type.TypeInitializer;
        if (cctor != null)
        {
            InvokeStaticConstructorDirect(type, cctor);
        }

        if (recursive)
        {
            foreach (Type nestedType in type.GetNestedTypes())
            {
                ResetStaticMembersSafe(nestedType, recursive);
            }
        }
    }

    private static unsafe void InvokeStaticConstructorDirect(Type type, ConstructorInfo cctor)
    {
        // Ensure CoreCLR initializes static storage and class state before calling .cctor directly.
        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        RuntimeHelpers.PrepareMethod(cctor.MethodHandle);
        IntPtr fnPtr = cctor.MethodHandle.GetFunctionPointer();
        ((delegate*<void>)fnPtr)();
    }

    private static void RunStaticInitializersSafe(Type[] types)
    {
        int skipped = 0;
        foreach (Type type in types)
        {
            if (type.IsGenericType)
            {
                continue;
            }
            try
            {
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
            catch (Exception ex)
            {
                skipped++;
                Exception inner = ex is TypeInitializationException tie && tie.InnerException != null
                    ? tie.InnerException
                    : ex;
                Log($"[TmlHost] ForceStaticInitializers skipped {type.FullName}: {inner.GetType().Name}: {inner.Message}");
            }
        }
        if (skipped > 0)
        {
            Log($"[TmlHost] ForceStaticInitializers completed ({skipped} desktop-only type(s) skipped).");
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

    private static bool AddILHook(MethodBase? target, ILContext.Manipulator manipulator, string label)
    {
        if (target == null)
        {
            Log($"[TmlHost] Warning: Could not locate {label} for ILHook.");
            return false;
        }
        try
        {
            s_ilHooks.Add(new ILHook(target, manipulator));
            return true;
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: ILHook failed for {label}: {ex.Message}");
            return false;
        }
    }

    private static void Log(string message)
    {
        s_logCb?.Invoke(message);
    }
}
