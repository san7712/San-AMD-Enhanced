# Changelog

Changes of this fork (`san7712/San-AMD-Enhanced`, upstream `llama-spec/larp-amd-enhanced` / `iceboerg00/larp-amd`) on top of [gamingwithhomie/larp](https://github.com/gamingwithhomie/larp).
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [1.5.0] - 2026-12-16

### Added
- **Intel XeSS 3.0.2 Super Resolution + Frame Generation:** Added Intel XeSS 3.0.2 (`libxess.dll`), XeSS 2x Frame Generation (`libxess_fg.dll` 1.3.1), and XeLL (`libxell.dll` 1.3.2) support.
- **Full In-Game F10 `[Controls]` Parity:** Added Mouse & Camera settings, all 8 keybind categories, Primary/Secondary slots, Reset All to Defaults, live `controls.ini` sync, and full 7-locale coverage (`en`, `de`, `fr`, `pl`, `tr`, `zh-CN`, `zh-TW`).
- **`SanLauncher` Spotify Toggle & Setup DLL Manager:** Added an aligned Play status readout, `Spotify` toggle + setup guide, and per-DLL Download/Delete controls + Auto-Download All DLLs on the `Setup` tab.
- **`warm-manifest` Fast Boot & Background Saves:** Added `pipeline/manifest.rs` warm-manifest startup acceleration and asynchronous background XGameSave writes.

### Changed
- **Lossless CPU, Decompression & Frame Pacing (Zero Shader-Cache Rebuild):** Integrated `fast-bcpack 0.2.0` with MT row-band detile, `libdeflate 1.27`, `libopus 1.5.2`, `ReOpenFile` handles, EcoQoS disable, auto `sendprep` / 64-shard views / inline barriers (PR #153), `v2.4.0` draw-list translator priority & disk-read yield, VISE car-spawn pipeline worker throttling, and verified lossless CPU/logging/query/detile wins from VODKA `v0.7.6`.

### Fixed
- **RDNA 2 & `<= 8 GB` VRAM / `<= 16 GB` RAM Stability:** Added RDNA 2 glass prepass crash skip (`cad3ecfdcdcf2a7d`), `5c6224a6bc3a4066` GPU page-fault descriptor & zero-buffer safety guards, automatic FSR 4 → FSR 3.1 fallback on non-RDNA 4 AMD GPUs, constrained-memory caps, compile-thread scaling, startup GPU-discovery race fixes, FPS cap fixes, launcher UI freeze fixes, and PR #152 GPU/RT/D16S8 fixes.

> **Upgrade Note:** 100% shader-cache compatible with `v1.4.x` (zero shader recompile required).

## [1.4.3] - 2026-12-16

### Added
- **Global OptiScaler / ReShade / OpenNR Compatibility (`LARP_PROXY_COMPAT=auto|1|0`):** Auto-detects non-system `dxgi.dll`/`d3d12.dll` and OptiScaler/ReShade/OpenNR modules, cleanly falling back from `PresentQueue` to the main graphics queue and expanding PSO worker stacks to 4 MiB to fix pipeline-prep crashes (zero overhead when unproxied).
- **SanLauncher v1.4.3 Pre-Flight Boot Guards:** Added RDNA 2 / `<= 8 GB` VRAM `compile_threads` cap guard and Series S / `<= 8 GB` `upscaler_scale = 1.0` pre-flight boot guard.

### Changed
- **CPU & Heavy-NPC Performance:** `GetAsyncKeyState` polling gate (`efdf47f6`) and GPU hot-path lock/linear-scan trims (`b7a71019`) yielding 3–6 ms frame-time gains in dense 8k–10k draw scenarios with zero visual compromise.

### Fixed
- **RDNA 2 & 16 GB RAM Boot / Paging Stability:** Ported upstream partial 64 KiB `MEM_COMMIT` placeholders (`#6901`), Windows commit-limit exhaustion survival (`#6784`), 512 MiB `<= 8 GiB` VRAM headroom (`27e8dbd`), and RDNA 2 180 s PSO build deadlock guard (`3b762b7`).
- **Mission, Audio, Save & GPU Crash Fixes:** Ported upstream audio/voice buffer retention (`#1955`), XGameSave size-change guard (`#6905`), XMA EOF decoder fix (`#6906`), fence wait preservation (`#6859`), cancelled piece-upload wake (`#6855`), copyback source retention (`#6889`), absent BVH index guard (`#6856`), MSAA resolve validation (`#6862`), recording-thread staging reclaim (`#6885`, zero-stutter `MINE_DROPPED` sweep), and host RT TLAS NaN/Inf guard (`fda86e8`).
- **SanLauncher Crash Diagnostics:** Fixed Crash Diagnostics to parse only the latest `crashes.log` entry with dedicated `0xC0000005` diagnosis.

> **Upgrade Note:** 100% shader-cache compatible with `v1.4.1` and `v1.4.2` (zero shader recompile required).

## [1.4.2] - 2026-12-15

### Added
- **GPU & Frame Pacing (`LARP_PIECES_COPY_UNORDERED=1`, `LARP_PRESENT_QUEUE=1`):** Unordered copy-queue uploads for `CopyClass::Heap` piece transfers and a dedicated high-priority `PresentQueue` with GPU fence bracketing (automatic fallback to graphics queue for XeSS/DLSS FG).
- **Windows 11 `IoRing` Async DirectStorage (`LARP_IORING=1`):** Per-worker `IoRing` async reads with automatic `OVERLAPPED` fallback on unsupported systems.
- **Opt-In CPU & Pacing Tuning (PR #1227):** Ported 8-core console core-split (`LARP_CORES=console` / `console-bg`) and present-level pacing (`LARP_PRESENT_PACING=1`) — opt-in, off by default.

### Changed
- **`AllocCache` & `mips_send` Hot-Path Trim:** Cached `GetResourceAllocationInfo` queries (including 4 KiB small-resource probes) in `texheap.rs` and trimmed `mips_send` overhead.
- **`VICBLOB2` Packed LZ4 PSO Cache & `LARP_PIPELINE_HOLD=all`:** Backward-compatible LZ4-compressed `VICBLOB2` pipeline cache (~20%+ faster startup hold with zero `v1.4.1` cache wipe) alongside `LARP_PIPELINE_HOLD=all` enforced by default to eliminate in-game shader compilation stutters.

### Fixed
- **Upstream Stability Fixes (PR #726, #727):** Fixed descriptor-slot recycle race (#726) targeting `0x887A0006` view-heap page faults and atomic small-placed-copy budget reservation (`reserve_placement`, #727).

> **Upgrade Note:** 100% shader-cache compatible with `v1.4.1` — zero shader recompile required on upgrade.

## [1.4.0] - 2026-12-14

### Added
- **Integrated VISE Mod Menu (4K Obsidian & Crimson UI):**
  - Added a **VISE Mod Menu** toggle to `SanLauncher`'s **Start** tab (OFF by default via `xinput1_4.dll.disabled` for clean vanilla launches).
  - Remodeled the VISE menu layout and logo for crisp native 4K HiDPI rendering matching `SanLauncher`'s Obsidian & Crimson palette, with `vise-mnk.asi` disabled by default.
  - Bound the VISE Mod Menu to **F7** in-game and included VISE's MIT license (`bin\LICENSE-VISE.txt`).
- **Inputs — `Focus (L3 + R3)` Binding:** Added the `Focus (L3 + R3)` controller chord binding to `larp`'s KBM backend and `SanLauncher`'s Inputs tab (default: `CapsLock`).

### Changed
- **Unified Overlay Theme (`F9`, `F10`, and Pipeline Toast):** Unified colors across the **F9 Performance** overlay, **F10 Settings** menu, and **Compiling pipelines** progress toast with `SanLauncher`'s Obsidian / Crimson / Rose / Silver palette.
- **First-Person Mod Hotkey Remap:** Remapped `larp`'s First-Person View toggle from `F7` to **F8** to eliminate hotkey conflicts with the VISE Mod Menu (`F10` remains `larp` Settings).

### Fixed
- **XeSS Frame Generation Launch Crash:** Fixed the `libxess_fg.dll` (`0xC0000005`) startup access violation by skipping the XeSS FG hook when disabled and fixing swapchain `BufferCount` and lifetime handling.
- **F10 Layout & Text Overlap:** Rebalanced F10 column spacing with dedicated gutters, enforced ellipsis clipping on rows, and shortened verbose default labels (e.g., `Borderless fullscreen` -> `default (auto)`).

## [1.1.0] - 2026-12-12

### Added
- **Fat LTO + PGO `x86-64-v3` Runtime Build:** Compiled `larp.exe` with Fat LTO, Profile-Guided Optimization (PGO), and `x86-64-v3` (AVX2/FMA/BMI2) codegen for higher 1% lows and lower CPU frame times.
- **Wave 1–4A CPU Optimizations & AVX2/BMI2 BCPack Decoder:** Broad host-side hot-path reductions across command-list recording, view mirroring, copy batching, release-held reaping, and SIMD-accelerated BCPack texture decompression.
- **Dynamic VRAM Governor (Stages 1–2):** Automatic VRAM pressure shedding (`LARP_DYNAMIC_VRAM`) with dynamic `LARP_KEPT_MIPS_MB` ceilings (`128..256 MiB` on `<11 GiB` VRAM, `128..512 MiB` on `>=11 GiB` VRAM) and reaper byte-budget accounting fixes.
- **Ray Tracing Toggle (`LARP_HW_RT`):** Direct Play-tab and environment switch to enable or disable hardware ray tracing cleanly.
- **Skip Intro Videos (`-skipToIIS`):** One-click toggle in Play and Settings to bypass opening intro sequences.
- **Fail-Closed SHA-256 Auto-Updater:** In-app GitHub Releases updater that cross-checks `SHA256SUMS.txt` and release asset digests (failing closed on mismatch), blocks launches/warmups during install, and re-verifies no active `larp.exe` or warmup session before handoff.
- **Flagship Dark/Light UI Overhaul & Multi-GPU Presets:** Redesigned `SanLauncher.exe` with `System / Dark / Light` themes + native Windows 10/11 titlebar sync, `Play GTA VI` hero layout, `Apply Recommended` multi-GPU auto-presets (RDNA 4 / RDNA 3 / RDNA 2 / Intel Arc / NVIDIA), collapsible `Advanced Engine Tuning`, `Smart Crash Log Reader`, and in-game HDR10 calibration guidance.
- **Intel Arc Guardrail:** Automatically sets `LARP_NATIVE_WAVE32=0` on Intel Arc GPUs to prevent shader GRF register spilling.
- **Bespoke Obsidian-Crimson Multi-Res Icon:** Embedded multi-resolution `app.ico` across `SanLauncher.exe` and `Setup.exe` with proper `1.1.0.0` assembly version metadata.

### Changed
- **Even Frame Pacing Default ON:** `LARP_EVEN_PACING` now defaults to `1` for steadier frame delivery and smoother FSR Frame Generation pacing.
- **Shader Warmup Parity:** `ToggleShaderWarmup()` now forwards `LARP_BVH_FENCES` and `LARP_TITLE_WATCHDOG` identically to `LaunchGame()` so shader cache keys never mismatch.

### Fixed
- **Order #3 AMD Hang Fix:** Resolved AMD GPU hang/device-removed stability regression under Windows D3D12.
- **Reaper Byte-Budget Accounting:** Fixed VRAM reaper byte-budget tracking under sustained streaming pressure.

## [2026.12.06-amd-4.3-test1] – 2026-12-06 (pre-release)

Test build for AMD Radeon RX 6000 (RDNA 2), on top of 2026.12.05-amd-4.2. Shader recompile: yes.

### Fixed
- RX 6000: the AMD crash fix (`heap_first_lane`) only in pixel shaders; in compute shaders the first
  thread's texture index went to every thread (crashes with damage effects and in cutscenes, #13;
  probably the green water and lights) (5d7f95f).
- RX 6000: compute 3e28ebd6128bd351 (first-cutscene crash) has its heap indices marked non-uniform,
  on by default on RX 6000; `LARP_HEAP_NONUNIFORM` / `heap_nonuniform` to change the list (39da78c).
- A second descriptor heap keeps its table until the GPU has run the list (22dd01b, from
  gamingwithhomie/larp a3eef66).
- Unfilled indirect draw and mesh records run empty; direct mesh dispatches are capped (e670613,
  from gamingwithhomie/larp 037e2b7).
- Boat mission: no hang after the binoculars scene (a128ae1, from gamingwithhomie/larp PR #103).
- Pipeline wait no longer drops one-time colour-table and skin draws (fea84bb, from
  gamingwithhomie/larp c048b3a, #335).
- The device-removed data is logged before a crash stops the game (464871e).

### Added
- First-person view: F7 or the F10 menu (1337ebc, from gamingwithhomie/larp PR #86).
- F10 menu: mouse and keyboard (Darner) on and off (464871e).
- Frame generation without the HUD in the generated frames (d2a20de, from gamingwithhomie/larp
  PR #84); off by default in the package (`fg_hudless`) after a crash report (#56).
- `LARP_DSP_GAIN` and `LARP_DSP_CONVOLVE=0` against crackling sound (e49298a).
- Package: launcher options Pipeline wait, CPU cores, Shader compile threads; `options.ini` keys
  `pipeline_wait`, `cpu_cores`, `compile_threads`, `heap_nonuniform`, `fg_hudless`, `leave_out`.

## [2026.12.05-amd-4.2] – 2026-12-05

Back to the base that worked: **2026.12.05-amd-3 with the RX 6000 fix of test build 3**. amd-4 and
amd-4.1 (upstream v1.1.0 merged) left characters drawn as their hair alone for some players and are
withdrawn; their changes come back one at a time once that is found. Built on gamingwithhomie/larp
v1.0.10.

### Fixed
- **AMD Radeon RX 6000 (RDNA 2) crash** ("device removed", exit -2005270523) a few seconds after
  entering the world: descriptor heap indices are read as one value for the wave before their handle
  is made (`heap_first_lane`, `LARP_HEAP_FIRST_LANE`). On by default on RX 6000 (AMD cards without
  byte offset views); `on` in `options.ini` (or the launcher) also on other AMD cards, which helped an
  RX 9000 that crashed at the gun shop. Found and measured on an RX 6750 XT by a tester.

### Added
- **Launcher** (`launcher.cmd`): a window to pick the console, frame rate, the AMD crash fix, mouse and
  keyboard, shader wave width, FSR frame generation version and GPU crash data, then start the game;
  it can also zip the logs for a bug report. Everything is kept in `options.ini`.
- `logs\system.log` at each start: graphics card and driver, CPU, RAM, Windows (no user names).
- `mesh_counts = exact` (`LARP_MESH_COUNTS`), a test switch ported from Darner; off, it did not fix
  the RX 6000 crash.

## [2026.12.05-amd-3] – 2026-12-05

Same `larp.exe` as 2026.12.05-amd-2; the package changes.

### Added
- **`gpu_debug = on`** in `options.ini` (`LARP_D3D12_DRED=1`): for each list of commands the runtime
  keeps how far the card came and the shader programs it ran, so a crash ("device removed",
  "device hung") names them in `logs\play.log` instead of "no breadcrumbs". Costs some speed;
  turn it on only to send a log of a crash. Off by default.

## [2026.12.05-amd-2] – 2026-12-05

Based on gamingwithhomie/larp up to **v1.0.10**.

### Added
- **Darner mouse and keyboard** as an option (`darner_mouse = on` in `options.ini`, or `LARP_MNK=1`):
  the mouse turns the camera 1:1 instead of emulating the right stick; mouse buttons follow the seat
  (on foot, driving, flying). Click into the window to capture the mouse, **F6** lets it go and takes it
  back, **[** and **]** change the sensitivity. Off by default; when on, the built-in mouse and keyboard
  is not used. Port by IndianStalker of Darner's code (GPL-3.0).
- **`bindings.ini`** beside `series-x.cmd` is read for the Darner keys without a switch
  (`LARP_MNK_BINDINGS` still wins). The package ships one with Darner's defaults.
- **Borderless fullscreen** in the F10 menu (on/off, takes effect at once, `LARP_BORDERLESS`).
  Alt+Enter still switches.
- **FSR frame generation version** can be pinned: `fsr_fg_version = 3.1 | 4.0` in `options.ini`
  (`LARP_FSR_FG_VERSION`). A pin the runtime refuses falls back to its own pick.
- **`LARP_FSR_VERSION=3`** pins the FSR upscaler to 3.1.6 (from gamingwithhomie's `amd-test`).
- `options.ini`: `wave_lanes`, `darner_mouse`, `fsr_fg_version`.
- The pipeline progress panel says that you can continue once the pipelines are compiled.

### Changed
- **English is the default language.** The OS language only when asked for (`LARP_LANGUAGE=auto`);
  any language can still be picked in F10.
- Merged gamingwithhomie/larp v1.0.7 to v1.0.10: water surface mosaic fix, letterbox/pillarbox on
  16:10, 21:9 and 32:9 monitors, faster pipeline prewarm, indexed DirectStorage checks, phone call
  audio, custom resolution fix, 7 UI languages, smoother built-in mouse look, stable shader cache keys
  across line endings.

### Fixed (AMD Radeon)
- **Faces and water:** compute programs that a card with 64-lane waves refused to translate (they were
  dropped, 14 dispatches per frame) are now tried without their early-outs and skips, and, if still
  refused, translated with the forms for 32-lane waves that are tested on NVIDIA. Every program that
  translated before stays as it was.
- Four replacement shaders made for 32-lane waves declare `WaveSize(32)`, so an AMD card runs them as
  NVIDIA does.
- **BVH builder atomic UAV fences** on AMD (`LARP_BVH_FENCES=0|1` overrides; from gamingwithhomie's
  `amd-test`, a port of VIctory-Belobug-AMD / Darner).

### Notes
- Use the **complete ZIP**: `bin\larp.exe` belongs to the `bin\shader-replace` of the same package.
- The first start translates every shader once (20 to 30 minutes).
- Known: with frame generation on as a Series X, the HUD wobbles (it goes through the interpolation);
  as a Series S it does not.
- Tested on an AMD Radeon RX 7800 XT (RDNA 3) with ray tracing on.

## [2026.12.05-amd-fix] – 2026-12-05

Based on gamingwithhomie/larp `1c2a608` with its changes up to `d5656ef3`.

### Fixed (AMD Radeon)
- **Black picture:** the descriptor heap is 1,000,000 views on every card, as on NVIDIA. On AMD it was
  2,097,152, while the replacement shaders have the slots of a 1,000,000-view heap built in (the null
  slots 606,782 and 999,999 and the heap view at 606,783): lighting and ray-traced shadows read other
  views and the picture came out black. `LARP_VIEW_HEAP=uncapped` keeps the larger heap.

### Added
- `LARP_HOST_MAX_WAVE` (32 or 64): the wave width the shader translator assumes; the card's widest by
  default.

### Notes
- The first start translates every shader once.
- Tested on an AMD Radeon RX 7800 XT (RDNA 3) with ray tracing on.
