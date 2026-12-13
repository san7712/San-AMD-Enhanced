# San AMD-Enhanced v1.3.1 Release Notes

**San AMD-Enhanced v1.3.1** is our biggest cumulative update since **v1.1.0**, rolling up the **v1.2.0** Vice City CPU/RT overhaul, the previously undocumented **v1.3.0** GPU/compute/sync milestone, and all **v1.3.1** upscaling, frame generation, overlay, launcher, and input upgrades into a single battle-tested release.

---

## Headline Highlights

- **Massive CPU, GPU & D3D12 Speedups:** Full RAGE 9 CPU/subrender overhaul (`rage_opt`, dynamic LPT hoisting, deadlock-proof FIFO reservation), native `WaitOnAddress` fence waits, GPU compute BC texture detiling, adaptive submission splitting (`sendprep`), graphics prelude coalescing (`coalesce_sends`), DirectStorage `inflate_cache`, and Enhanced Barrier deduplication/subsumption.
- **Smart Tiered VRAM Management (8 GB → 24 GB+):** Dedicated memory layouts for every VRAM class — 4-to-1 small host-copy packing under 10 GiB on AMD, alias-pool sharing under 12 GiB (saving ~600–1,170 MiB), automatic Dynamic VRAM Governor at `<=10.5 GiB`, and unshared zero-overhead pools on 16 GB/24 GB+ cards.
- **Intel XeSS v3.0.2 Frame Generation + One-Click Auto-Downloader:** Choose **AMD FSR 3.1 / 4** or **Intel XeSS FG** directly in the launcher or F10 menu, with a built-in one-click **Download XeSS** button that fetches and verifies `libxess_fg.dll` and `libxell.dll` into `bin\xess\`.
- **Zero-Scroll Launcher v1.3.1 & Dark Overlays:** Redesigned Play tab with hardware-tuned GPU presets, duplicate-launch protection, Windows pagefile preflight check, dark 3-state **F9** performance HUD (zero-work when hidden, 4 Hz throttled), and mouse + scroll-wheel navigable **F10** settings menu.
- **Complete Input & Controller Overhaul:** 4-way **Auto / KBM / Xbox / PlayStation** Input tab, visual 8-category keybinder supporting Mouse 4/5 and Scroll Wheel, calibrated mouse sensitivity, hitch-proof taps & Alt-chord protection, and full **DualSense** adaptive triggers, light bar, haptics, and touchpad support.

---

## CPU, GPU, D3D12 & VRAM Performance Optimizations

### CPU, Threading & Streaming (v1.2.0 → v1.3.0 → v1.3.1)
- **RAGE 9 `rage_opt` & Subrender Scheduling:** Host-side fast paths, 4-way subrender command split, Dynamic LPT EMA worker hoisting, RT phase 78 priority boost, and guaranteed reservation of `>=2` FIFO head workers across wave starts to prevent deadlocks.
- **Native `WaitOnAddress` Fence Waits (`v1.3`):** Replaces expensive spin/kernel wait paths on the title's hot fence waits (`LARP_OPT_FENCE_WAIT`, ON by default).
- **Lock-Free Recording, Memory & File I/O:** Recording-thread lock/Arc/atomic/COM contention elimination, 3-level pagetable with Dekker `ReaderSlot` and VEH `write_in_place`, thread-affine `Home<T>` allocators, parallel `DiskIndex::scan`, buffered file I/O, UploadPool v2, and a 64 MiB write-combined (WC) LRU cache.
- **DirectStorage `inflate_cache` & 4-Class Scheduling (`v1.3`):** Cached decompression reuse, 4-class request scheduling, non-blocking mip/texevents zoom path, and `console_insn` decay.
- **Adaptive Submission Overlap (`v1.3` → `v1.3.1`):** `coalesce_sends` batches graphics prelude lists (`object_send`, `mips_send`, `texture_drain`) cleanly without breaking `execute_own`, while `sendprep` lowers default `min_weight` to `64` so multi-list frames overlap CPU prep and GPU execution.

### GPU, D3D12 & Shader Pipeline
- **GPU Compute BC Texture Detiling (`v1.3`):** Offloads BC block-compressed texture detiling onto an internal `cs_5_1` GPU compute pass (`LARP_GPU_DETILE`, ON by default), freeing CPU threads during dense world streaming.
- **Enhanced Barriers & Copy Batching:** Same-sync global barrier merging, subsumption (`subsume_globals`), batched `mips_send` barriers, O(1) upload dedup, parallel RT BLAS/TLAS builds with disjoint-range deferral, and smart indirect dispatch splitting.
- **Work-Priced `wide_run` Fan-Out:** `LARP_WIDE_SMALL` (ON by default) avoids waking helper threads for tiny shadow/upload calls.
- **RX 9070 XT `0x887A0006` Hang Fixes (`v1.3`):** Ports AMD `split_join` scalar descriptor handling and the 5-hash `DEFAULT_NO_LIVE_QUADS` table for rock-solid RDNA 4 stability.
- **Zero-Overhead Default Diagnostics:** `LARP_D3D12_DRED` is strictly **OFF by default** in both `larp.exe` and `SanLauncher.exe`, and `larp.exe` stdout/stderr streams cleanly into `logs/play.log`.

### Tiered VRAM Tuning (8 GB / 10–12 GB / 16 GB / 24 GB+)
| VRAM Tier | Automatic Behavior in v1.3.1 |
|---|---|
| **8 GB** (`<10 GiB` DXGI budget) | Packs 4 small host copies into a single 256 KiB heap on AMD Windows drivers (`PACK_UNDER = 10 GiB`), enables alias-pool sharing, engages the **Dynamic VRAM Governor** (`<=10.5 GiB`) + 64 MiB mip reaper, and falls back safely for non-ReBAR systems. |
| **10–12 GB** (`<12 GiB` DXGI budget) | Enables alias-pool host-copy sharing (`SHARE_UNDER = 12 GiB`) to reclaim **~600–1,170 MiB** of duplicate VRAM while keeping committed small copies fast. |
| **16 GB** | Unshared per-resource host copies for zero aliasing overhead, `128..512 MiB` kept-mips ceiling, and full Series X + RT headroom. |
| **24 GB+** | Unshared host copies, zero governor intervention, and maximum cache residency for 4K / high-FPS play. |

---

## Upscaling, Frame Generation & Display

- **AMD FSR 3.1 & FSR 4:** Automatic FSR 4 selection on RDNA 4 (`RX 9000`) and safe FSR 3.1 defaults on RDNA 2/3 (`RX 6000/7000`), with explicit version pinning (`Auto` / `FSR 3.1` / `FSR 4`) and optional AMD swapchain proxy pacing.
- **Intel XeSS v3.0.2 Frame Generation:** Selectable directly in the launcher and F10 menu (`frame_generator = xess`). Auto-detects `libxess_fg.dll` + `libxell.dll` in `bin\xess\` or `bin\` without manual environment variables, and includes a **one-click Download XeSS** button in the launcher with size and PE-header validation.
- **AMD Anti-Lag 2:** Active for native rendering; experimental FG pairing (`LARP_ANTILAG2_FG`) stays **OFF by default** to avoid driver pacer clamping, with serialized present-chain signaling and pacing telemetry when opted in.
- **Real DXGI HDR10 & Luminance Plumbing:** Reads real display HDR10 luminance for FSR FG, adds live **HDR Paper White** and **HDR Peak Brightness (nits)** controls synced cleanly between Launcher, F10, and `settings.ini` under a single precedence rule.
- **Live ScreenFX Controls:** Toggle **Vignette**, **Film Grain**, **Lens Flares**, and **Motion Blur** directly in F10 or Launcher Settings (with vignettes cleanly restored when re-enabled).

---

## Overlays & Launcher v1.3.1

- **Zero-Scroll Play Tab:** Decluttered layout puts Console Mode, Resolution, FSR Quality (with live internal render size), Frame Generation (`Off` / `AMD FSR` / `Intel XeSS`), Ray Tracing, Skip Intro Videos, GPU Presets, and Shader Warmup on one screen without scrolling.
- **Smart GPU Presets & Guardrails:** **Apply Recommended** tailors presets per GPU family (RDNA 4 / RDNA 3 / RDNA 2 / Intel Arc / NVIDIA) and VRAM tier, while keeping every UI label and tooltip in plain English.
- **Duplicate-Launch Guard & Pagefile Preflight:** Blocks accidental double-launching of `larp.exe` and checks Windows virtual memory via `GlobalMemoryStatusEx` at startup, surfacing a clear pagefile banner with a one-click jump to Windows Virtual Memory settings when commit headroom is low.
- **Dark 3-State F9 Performance Overlay:** Redesigned dark theme matching the launcher with **Off → Compact → Detailed** cycling. Reads a single atomic with **zero work when hidden**, updates at a throttled **4 Hz (250 ms)** when shown, and skips unchanged overlay repaints.
- **Mouse-Navigable F10 Menu:** Full mouse click, right-click, and scroll-wheel navigation inside the F10 in-game overlay, allocating nothing while closed.

---

## Input & Controller Overhaul

- **4-Way Input Tab:** Clean mode selector (**Auto**, **Keyboard & Mouse**, **Xbox Controller**, **PlayStation / DualSense**) showing only relevant controls for your chosen input device.
- **Visual 8-Category KBM & Mouse Keybinder:** Interactive rebinding across all 8 game control schemes (On Foot, Combat, Vehicle, Aircraft, Water, Camera, Menu, Special), including **Mouse 4 / Mouse 5** side buttons and **Scroll Wheel**, saved directly to `controls.ini`.
- **Calibrated Mouse & Hitch-Proof Input:** Calibrated mouse sensitivity curve, atomic mouse click held/pressed tracking so fast clicks never drop, hitch-proof KB/M tap delivery across frame spikes, smoother `camera_live` release handoff, cleared drag state on discarded motion, and an **Alt system-chord guard** (preventing stuck inputs on `Alt+Tab` / `Alt+Enter`).
- **Full DualSense Support:** Adaptive triggers, RGB light bar customization, haptics, touchpad support, and 95% full-pull trigger calibration (with or without adaptive resistance active).

---

## Key Bug Fixes & Stability

- **Write-Combined Heap Lock Fix (`wcheap`):** Ignores read-lock unlocks so active write locks remain intact (`#5466`).
- **Shadow Buffer Retirement Deadlock Fix:** Retires removed and replaced shadow buffers outside `BUFFERS.write()` (`#5470`).
- **Staged Descriptor Slot Hygiene:** Clears retired persistent and per-frame staged descriptors before returning slots to the heap (`#5145`).
- **Unit Test & Build Reliability:** Repaired stale GPU/HLE unit tests, aligned `PACK_UNDER` to 10 GiB, and ensured deterministic Fat LTO (`x86-64-v3`) builds across CI and local releases.

---

## Quick Upgrade Note (from v1.1.x / v1.2.x / v1.3.0)

1. **Installer Users:** Run `San-AMD-Enhanced-1.3.1-Setup.exe` over your existing install — your `data\` saves, `settings.ini`, `controls.ini`, and `cache\` shader cache are preserved automatically (or use the launcher's built-in auto-updater).
2. **Portable Users:** Extract `San-AMD-Enhanced-1.3.1-Portable.zip` and copy over your existing `data\` and `launcher.cfg` (or point the new folder at your game directory in **Setup**).
3. **Recommended First Step After Upgrading:** Click **Apply Recommended** on the Play tab if you want the updated v1.3.1 GPU presets, and run **Shader Warmup** once so new/updated pipelines compile cleanly before entering Vice City.
4. **Want Intel XeSS Frame Generation?** Pick **Intel XeSS** under Frame Generation on the Play tab and click **Download XeSS** — no manual SDK hunting required.
