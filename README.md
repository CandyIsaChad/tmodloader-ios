# tmodloader-ios (Milestone 1: Native iOS Probe)

Experimental native iOS port of **tModLoader** for personal sideloading on Apple Silicon iPads (targeting **LiveContainer** + **StikDebug** + **DualSense**).

> **Note:** This repository contains **zero** copyrighted Terraria binaries, game assets, or Steam credentials.

## Milestone 1 (`tModLoaderProbe`)

Before porting the .NET runtime and tModLoader C# codebase, `tModLoaderProbe` verifies all risky native iOS primitives on real hardware:

1. **Container & Hardware Diagnostics**: Device model (`hw.machine`), iPadOS version, CPU count, `os_proc_available_memory()` (high-RAM entitlement check), `csops(CS_OPS_STATUS)` / `CS_DEBUGGED` flag, and writable `Documents/` directory.
2. **FNA3D + SDL3 + Metal**: Renders via `FNA3D` (`FNA3D_DRIVER_SDL` -> `SDL_GPU` -> Apple Metal), hooks `FNA3D_HookLogFunctions`, and reports `FNA3D_SupportsDXT1` and `FNA3D_GetMaxTextureSlots`.
3. **DualSense Input**: Live gamepad axis/trigger/button readout and on-screen stick cursor indicator.
4. **Interactive JIT Probes** (button-triggered so startup never crashes):
   - **Test MAP_JIT**: `mmap(..., MAP_JIT)` + `pthread_jit_write_protect_np` + executes ARM64 `mov w0, #42; ret`.
   - **Test JIT26**: Gated by `CS_DEBUGGED`; allocates RW memory, writes `mov w0, #1337; ret`, calls StikDebug's `JIT26PrepareRegion` (`mov x16, #1; brk #0xf00d; ret`), flushes icache, executes RX code, and checks dynamic rewrite / `vm_remap` behavior.

## Getting the `.ipa`

1. Go to the **Actions** tab of this repository.
2. Open the latest **Build iOS Probe IPA** workflow run.
3. Download the `tModLoaderProbe-ios-arm64` artifact (contains `tModLoaderProbe-ios-arm64.ipa`).
4. Import the `.ipa` into **LiveContainer**, configure **StikDebug** (`universal.js` on iPadOS 26/27 with LocalDevVPN active), launch, and tap **Test MAP_JIT** / **Test JIT26** + **Copy Log**.

## Roadmap

- **Milestone 1 (Current):** Native `SDL3` + `FNA3D` (Metal) + DualSense + StikDebug JIT probe `.ipa` via GitHub Actions.
- **Milestone 2:** JIT-enabled `.NET` runtime (`ios-arm64`) + dynamic `.dll` loading + `MonoMod` detour probe + `SteamKit2` PC Terraria / Workshop downloader.
- **Milestone 3:** Full tModLoader bringup, iOS platform hooks, and DualSense/touch UI ergonomics.
