using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ManagedProbe;

public static class SteamBridge
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeEventDelegate(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string eventType,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string jsonPayload
    );

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativePromptDelegate(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        int requestId
    );

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly object s_initLock = new();
    private static readonly object s_cbLock = new();
    private static readonly object s_opLock = new();

    private static NativeLogDelegate? s_logCb;
    private static NativeEventDelegate? s_eventCb;
    private static NativePromptDelegate? s_promptCb;

    private static string s_docsDir = string.Empty;
    private static SteamManager? s_steam;

    private static CancellationTokenSource? s_activeCts;
    private static string? s_activeOpName;

    private static int s_nextPromptId;
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<string?>> s_pendingPrompts = new();

    public static int Initialize(IntPtr docsDirPtr, IntPtr logFnPtr, IntPtr eventFnPtr, IntPtr promptFnPtr)
    {
        lock (s_initLock)
        {
            s_docsDir = Marshal.PtrToStringUTF8(docsDirPtr) ?? string.Empty;

            if (logFnPtr != IntPtr.Zero)
            {
                s_logCb = Marshal.GetDelegateForFunctionPointer<NativeLogDelegate>(logFnPtr);
            }
            if (eventFnPtr != IntPtr.Zero)
            {
                s_eventCb = Marshal.GetDelegateForFunctionPointer<NativeEventDelegate>(eventFnPtr);
            }
            if (promptFnPtr != IntPtr.Zero)
            {
                s_promptCb = Marshal.GetDelegateForFunctionPointer<NativePromptDelegate>(promptFnPtr);
            }

            try
            {
                bool firstInit = (s_steam == null);
                if (firstInit)
                {
                    IosPlatformCompat.EnsureApplied(Log);
                    s_steam = new SteamManager(
                        s_docsDir,
                        Log,
                        auth => EmitEvent("auth", auth),
                        prog => EmitEvent("progress", new
                        {
                            fraction = prog.Fraction,
                            message = prog.Message,
                            busy = prog.Fraction < 1.0 || s_activeOpName != null,
                            completedBytes = prog.CompletedBytes,
                            totalBytes = prog.TotalBytes,
                            speedMbps = prog.SpeedMbps,
                            filesDone = prog.FilesDone,
                            totalFiles = prog.TotalFiles,
                        })
                    );
                    Log($"[SteamBridge] Initialized (docsDir={s_docsDir})");
                }

                EmitStatusSnapshot();
                EmitInstalledMods();
                return 0;
            }
            catch (Exception ex)
            {
                Log($"[SteamBridge] Initialize failed: {ex}");
                return -1;
            }
        }
    }

    public static int DispatchCommand(IntPtr cmdNamePtr, IntPtr jsonArgsPtr)
    {
        string cmd = Marshal.PtrToStringUTF8(cmdNamePtr) ?? string.Empty;
        string argsJson = Marshal.PtrToStringUTF8(jsonArgsPtr) ?? "{}";

        try
        {
            switch (cmd)
            {
                case "get_status":
                    EmitStatusSnapshot();
                    EmitInstalledMods();
                    return 0;

                case "cancel":
                    CancelActiveOperation();
                    return 0;

                case "prompt_response":
                    HandlePromptResponse(argsJson);
                    return 0;

                case "delete_mod":
                    HandleDeleteMod(argsJson);
                    return 0;

                case "try_auto_login":
                    StartBackgroundOperation("try_auto_login", cancelPreviousAuth: true, async ct =>
                    {
                        await s_steam!.TryAutoLoginAsync(ct).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                    });
                    return 0;

                case "login_qr":
                    StartBackgroundOperation("login_qr", cancelPreviousAuth: true, async ct =>
                    {
                        EmitProgress(0.0, "Requesting QR code...", busy: true);
                        await s_steam!.LoginWithQrAsync(
                            url => EmitEvent("qr", new { url }),
                            status => EmitProgress(0.0, status, busy: true),
                            ct
                        ).ConfigureAwait(false);
                        EmitEvent("qr", new { url = string.Empty });
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(1.0, $"Signed in as {s_steam.GetAuthStatus().AccountName}", busy: false);
                    });
                    return 0;

                case "login_credentials":
                    StartBackgroundOperation("login_credentials", cancelPreviousAuth: true, async ct =>
                    {
                        using var doc = JsonDocument.Parse(argsJson);
                        string username = doc.RootElement.TryGetProperty("username", out var u) ? (u.GetString() ?? "") : "";
                        string password = doc.RootElement.TryGetProperty("password", out var p) ? (p.GetString() ?? "") : "";
                        bool remember = !doc.RootElement.TryGetProperty("remember", out var r) || r.GetBoolean();

                        EmitProgress(0.0, $"Signing in as {username}...", busy: true);
                        await s_steam!.LoginWithCredentialsAsync(
                            username,
                            password,
                            remember,
                            PromptNativeAsync,
                            status => EmitProgress(0.0, status, busy: true),
                            ct
                        ).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(1.0, $"Signed in as {s_steam.GetAuthStatus().AccountName}", busy: false);
                    });
                    return 0;

                case "logout":
                    StartBackgroundOperation("logout", cancelPreviousAuth: true, async _ =>
                    {
                        await s_steam!.LogoutAsync().ConfigureAwait(false);
                        EmitEvent("qr", new { url = string.Empty });
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(0.0, "Signed out", busy: false);
                    });
                    return 0;

                case "download_tml":
                    StartBackgroundOperation("download_tml", cancelPreviousAuth: false, async ct =>
                    {
                        EmitProgress(0.0, "Starting tModLoader 1.4.5 download...", busy: true);
                        await TmlReleaseFetcher.DownloadAndInstallLatestAsync(
                            s_docsDir,
                            Log,
                            (frac, msg) => EmitProgress(frac, msg, busy: true),
                            ct
                        ).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(1.0, "tModLoader 1.4.5 installed!", busy: false);
                    });
                    return 0;

                case "download_terraria":
                    StartBackgroundOperation("download_terraria", cancelPreviousAuth: false, async ct =>
                    {
                        EmitProgress(0.0, "Starting PC Terraria Content/ download...", busy: true);
                        await s_steam!.DownloadTerrariaContentAsync(ct).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(1.0, "Terraria Content/ ready!", busy: false);
                    });
                    return 0;

                case "workshop_search":
                    StartBackgroundOperation("workshop_search", cancelPreviousAuth: false, async ct =>
                    {
                        using var doc = JsonDocument.Parse(argsJson);
                        string query = doc.RootElement.TryGetProperty("query", out var q) ? (q.GetString() ?? "") : "";
                        int page = doc.RootElement.TryGetProperty("page", out var pg) ? pg.GetInt32() : 1;

                        EmitProgress(0.0, string.IsNullOrWhiteSpace(query) ? "Loading popular Workshop mods..." : $"Searching '{query}'...", busy: true);
                        List<WorkshopSearchResultDto> results = await s_steam!.SearchWorkshopAsync(query, page, ct).ConfigureAwait(false);
                        EmitEvent("search_results", new { query, page, items = results });
                        EmitProgress(1.0, $"Found {results.Count} Workshop items", busy: false);
                    });
                    return 0;

                case "workshop_install":
                    StartBackgroundOperation("workshop_install", cancelPreviousAuth: false, async ct =>
                    {
                        using var doc = JsonDocument.Parse(argsJson);
                        string input = doc.RootElement.TryGetProperty("input", out var iEl) ? (iEl.GetString() ?? "") : "";

                        EmitProgress(0.0, $"Installing Workshop item '{input}'...", busy: true);
                        List<InstalledModDto> mods = await s_steam!.InstallWorkshopItemAsync(input, ct).ConfigureAwait(false);
                        EmitEvent("installed_mods", new { items = mods });
                        EmitStatusSnapshot(busyOpOverride: null);
                        EmitProgress(1.0, "Workshop install finished!", busy: false);
                    });
                    return 0;

                case "ps5_export":
                    StartBackgroundOperation("ps5_export", cancelPreviousAuth: false, async ct =>
                    {
                        using var doc = JsonDocument.Parse(argsJson);
                        string host = doc.RootElement.TryGetProperty("host", out var hEl) ? (hEl.GetString() ?? "") : "";
                        int port = doc.RootElement.TryGetProperty("port", out var pEl) ? pEl.GetInt32() : 2121;
                        string mode = doc.RootElement.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "saves") : "saves";

                        await Ps5FtpSync.PushToPs5Async(
                            s_docsDir,
                            host,
                            port,
                            mode,
                            Log,
                            (frac, msg) => EmitProgress(frac, msg, busy: frac < 1.0),
                            ct
                        ).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                    });
                    return 0;

                case "ps5_pull_saves":
                    StartBackgroundOperation("ps5_pull_saves", cancelPreviousAuth: false, async ct =>
                    {
                        using var doc = JsonDocument.Parse(argsJson);
                        string host = doc.RootElement.TryGetProperty("host", out var hEl) ? (hEl.GetString() ?? "") : "";
                        int port = doc.RootElement.TryGetProperty("port", out var pEl) ? pEl.GetInt32() : 2121;

                        await Ps5FtpSync.PullSavesFromPs5Async(
                            s_docsDir,
                            host,
                            port,
                            Log,
                            (frac, msg) => EmitProgress(frac, msg, busy: frac < 1.0),
                            ct
                        ).ConfigureAwait(false);
                        EmitStatusSnapshot(busyOpOverride: null);
                    });
                    return 0;

                default:
                    Log($"[SteamBridge] Unknown command '{cmd}'");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Log($"[SteamBridge] Command '{cmd}' error: {ex}");
            return -1;
        }
    }

    private static void StartBackgroundOperation(string opName, bool cancelPreviousAuth, Func<CancellationToken, Task> work)
    {
        if (s_steam == null)
        {
            Log("[SteamBridge] Not initialized.");
            return;
        }

        CancellationTokenSource cts;
        CancellationTokenSource? prevCts = null;
        lock (s_opLock)
        {
            if (s_activeCts != null)
            {
                bool isAuthOp = s_activeOpName is "try_auto_login" or "login_qr" or "login_credentials";
                if (cancelPreviousAuth && isAuthOp)
                {
                    Log($"[SteamBridge] Cancelling active '{s_activeOpName}' before '{opName}'...");
                    CancelPendingPromptsLocked();
                    prevCts = s_activeCts;
                    s_activeCts = null;
                    s_activeOpName = null;
                }
                else
                {
                    Log($"[SteamBridge] Busy running '{s_activeOpName}'. Tap Cancel first.");
                    return;
                }
            }

            cts = new CancellationTokenSource();
            s_activeCts = cts;
            s_activeOpName = opName;
        }

        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await work(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Log($"[SteamBridge] Operation '{opName}' cancelled.");
                EmitProgress(0.0, "Cancelled", busy: false);
                EmitStatusSnapshot(busyOpOverride: null);
            }
            catch (Exception ex)
            {
                Log($"[SteamBridge] Operation '{opName}' failed: {ex}");
                EmitProgress(0.0, $"Error: {ex.GetType().Name}: {ex.Message}", busy: false);
                EmitStatusSnapshot(busyOpOverride: null);
            }
            finally
            {
                lock (s_opLock)
                {
                    if (ReferenceEquals(s_activeCts, cts))
                    {
                        s_activeCts = null;
                        s_activeOpName = null;
                    }
                }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    internal static SteamManager? TakeSteamManagerForGame(Action<string> log, Action<DownloadProgressDto> onProgress)
    {
        lock (s_opLock)
        {
            // Keep any in-flight auto-login running so the session finishes seamlessly;
            // only cancel active launcher download/search operations.
            bool isAuthOp = s_activeOpName is "try_auto_login" or "login_qr" or "login_credentials";
            if (s_activeCts != null && !isAuthOp)
            {
                try { s_activeCts.Cancel(); } catch { }
            }
            CancelPendingPromptsLocked();
        }

        lock (s_initLock)
        {
            s_eventCb = null;
            s_promptCb = null;
            SteamManager? steam = s_steam;
            s_steam = null;
            if (steam != null)
            {
                steam.RebindCallbacks(log, null, onProgress);
                SteamAuthStatus st = steam.GetAuthStatus();
                log($"[SteamBridge] Carried live Steam session into tModLoader (loggedOn={st.LoggedOn}, account={st.AccountName ?? "none"}).");
            }
            return steam;
        }
    }

    public static void ShutdownForGameplay()
    {
        CancelActiveOperation();
        lock (s_initLock)
        {
            if (s_steam != null)
            {
                Log("[SteamBridge] Disconnecting background Steam session for gameplay...");
                s_steam.DisconnectForGameplay();
                s_steam = null;
            }
            s_eventCb = null;
            s_promptCb = null;
        }
    }

    private static void CancelActiveOperation()
    {
        CancellationTokenSource? toCancel = null;
        lock (s_opLock)
        {
            CancelPendingPromptsLocked();
            if (s_activeCts != null)
            {
                Log($"[SteamBridge] Cancelling '{s_activeOpName}'...");
                toCancel = s_activeCts;
            }
        }

        if (toCancel != null)
        {
            try { toCancel.Cancel(); } catch { }
        }
    }

    private static void CancelPendingPromptsLocked()
    {
        foreach (var kv in s_pendingPrompts)
        {
            if (s_pendingPrompts.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }
    }

    private static void HandlePromptResponse(string argsJson)
    {
        using var doc = JsonDocument.Parse(argsJson);
        int reqId = doc.RootElement.TryGetProperty("requestId", out var rEl) ? rEl.GetInt32() : 0;
        string? val = doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.String
            ? vEl.GetString()
            : null;
        if (s_pendingPrompts.TryRemove(reqId, out var tcs))
        {
            tcs.TrySetResult(val);
        }
    }

    private static void HandleDeleteMod(string argsJson)
    {
        if (s_steam == null)
        {
            return;
        }
        using var doc = JsonDocument.Parse(argsJson);
        string fileName = doc.RootElement.TryGetProperty("fileName", out var fEl) ? (fEl.GetString() ?? "") : "";
        s_steam.DeleteInstalledMod(fileName);
        EmitInstalledMods();
        EmitStatusSnapshot();
    }

    private static async Task<string?> PromptNativeAsync(string title, string message)
    {
        NativePromptDelegate? cb = s_promptCb;
        if (cb == null)
        {
            throw new InvalidOperationException("Native prompt handler unavailable.");
        }

        int reqId = Interlocked.Increment(ref s_nextPromptId);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        s_pendingPrompts[reqId] = tcs;

        try
        {
            lock (s_cbLock)
            {
                cb(title, message, reqId);
            }

            CancellationToken activeToken = s_activeCts?.Token ?? CancellationToken.None;
            return await tcs.Task.WaitAsync(activeToken).ConfigureAwait(false);
        }
        finally
        {
            s_pendingPrompts.TryRemove(reqId, out _);
        }
    }

    private static void EmitStatusSnapshot()
        => EmitStatusSnapshot(s_activeOpName);

    private static void EmitStatusSnapshot(string? busyOpOverride)
    {
        if (s_steam == null)
        {
            return;
        }
        SteamAuthStatus auth = s_steam.GetAuthStatus();
        TerrariaInstallStatus terraria = s_steam.GetTerrariaStatus();
        TmlInstallStatus tml = TmlReleaseFetcher.GetStatus(s_docsDir);
        List<InstalledModDto> mods = s_steam.GetInstalledMods();

        EmitEvent("status", new
        {
            auth,
            terraria,
            tml,
            modCount = mods.Count,
            busyOp = busyOpOverride,
        });
    }

    private static void EmitInstalledMods()
    {
        if (s_steam == null)
        {
            return;
        }
        List<InstalledModDto> mods = s_steam.GetInstalledMods();
        EmitEvent("installed_mods", new { items = mods });
    }

    private static void EmitProgress(double fraction, string message, bool busy)
    {
        EmitEvent("progress", new
        {
            fraction = Math.Clamp(fraction, 0.0, 1.0),
            message,
            busy,
            completedBytes = 0L,
            totalBytes = 0L,
            speedMbps = 0.0,
            filesDone = 0,
            totalFiles = 0,
        });
    }

    private static void EmitEvent(string eventType, object payload)
    {
        NativeEventDelegate? cb = s_eventCb;
        if (cb == null)
        {
            return;
        }

        try
        {
            string json = JsonSerializer.Serialize(payload, s_jsonOptions);
            lock (s_cbLock)
            {
                cb(eventType, json);
            }
        }
        catch (Exception ex)
        {
            Log($"[SteamBridge] EmitEvent '{eventType}' failed: {ex.Message}");
        }
    }

    private static void Log(string msg)
    {
        NativeLogDelegate? cb = s_logCb;
        if (cb != null)
        {
            lock (s_cbLock)
            {
                cb(msg);
            }
        }
    }
}
