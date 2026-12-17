# San AMD-Enhanced

**San AMD-Enhanced** is an AMD Radeon–focused Direct3D 12 runtime build and native Windows launcher (`SanLauncher.exe`) designed for high-stability, low-overhead gameplay on Windows 10/11 x64.

> **Experimental Release Channel:** `v1.5.1-rc1` (**Experimental Release Candidate**)
> - **Primary Verified Hardware:** **AMD RDNA 4 (Radeon RX 9000 Series, Windows 11)**
> - **Supported (Gated):** **AMD RDNA 3 (Radeon RX 7000 Series)** with automatic OS/hardware feature gating
> - **Untested & Experimental:** **AMD RDNA 2 (Radeon RX 6000 Series)** — community testers and diagnostic logs are welcome

> **Notice:** This repository and its releases ship strictly the runtime, shader pipeline, and launcher. **No game files, BIOS dumps, saves, or copyrighted assets are included.** Supply your own legally obtained unpacked game directory.

---

## Key Features & Engineering Highlights

### GPU Stability & Memory Safety
- **GPU-Fence Watermark Gating:** Descriptor slot recycling and buffer-to-texture (`V# -> T#`) overwrites are gated behind live GPU fence watermarks, eliminating heavy-explosion `0x887A0006` device hangs.
- **Sparse Geometry Tile Synchronization:** Sparse tile updates are strictly ordered behind copy-queue transfers to prevent race conditions during rapid streaming.
- **Dynamic VRAM Streaming Budgets:** Adaptive memory management scales residency budgets cleanly across 8 GB, 10–12 GB, and 16+ GB Radeon cards.

### Low-Overhead CPU & Command Submission
- **Deferred Multi-Threaded Command-List Recording:** Records D3D12 command lists off the critical submission path, achieving **`0.0 ms` GPU wait** even under dense draw-count spikes.
- **Lock-Free Data Structures:** Lock-free per-slot bitmaps, `O(1)` state binding, and `O(ready)` lock-free FIFO deferral queues minimize CPU overhead across high-draw scenes.
- **Stall-Free In-Game Overlay:** Lock-free state gathering (`~0.02 ms`) paired with multi-buffered D3D12 overlay submission eliminates the 15–22 ms overlay frame stalls previously seen when HUD telemetry or menus are active.

### AMD Visuals, Upscaling & Quality of Life
- **Upscaling & Frame Generation:** Native **AMD FSR 4**, **FSR 3.1**, and **Intel XeSS Frame Generation** with automatic hardware and Windows version gating.
- **Built-in FidelityFX CAS:** Integrated Contrast Adaptive Sharpening in the runtime pipeline—**no external sharpening DLL required**, two-way synced with both Quick Tuning and the `F10` Picture menu.
- **Image Quality & Lighting:** Pre-upscale temporal firefly/specular filtering, Hardware Ray Tracing toggle, Native **HDR10** output, and Ultrawide HUD scaling/placement.
- **QoL & Integrations:** Dynamic Weather Fix, Skip Intro Video, integrated **VISE Mod Menu** (`F7`), and **Spotify** radio integration.

---

## AMD GPU Support Matrix

| Architecture | Status | Upscaling & Sharpening | Frame Generation | Notes |
|---|---|---|---|---|
| **RDNA 4** *(RX 9000 Series)* | **Verified Primary** *(Win 11)* | FSR 4, FSR 3.1, Built-in CAS | FSR FG 4.0 *(Win 11)*, FSR 3.1.6 FG, XeSS FG | Full feature set hardware-verified on Windows 11. |
| **RDNA 3** *(RX 7000 Series)* | **Supported** | FSR 3.1 Upscaling, Built-in CAS | FSR 3.1.6 FG, XeSS FG *(FSR FG 4.0 auto-disabled)* | Automatic hardware/OS gating prevents unsupported FSR 4 FG paths. |
| **RDNA 2** *(RX 6000 Series)* | **Untested / Experimental** | FSR 3.1, Built-in CAS | FSR 3.1.6 FG, XeSS FG | Feature-gated safely, but not yet hardware-verified; tester logs appreciated. |

---

## Verified Performance Benchmarks

- **Test System:** AMD Ryzen 7 5800X3D · AMD Radeon RX 9070 XT (16 GB) · 32 GB DDR4 · Windows 11
- **Test Settings:** Series X Profile · `3840x2160` (4K) · Hardware RT On · FSR 4 Balanced · Built-in CAS · Frame Generation OFF

| Scene / Workload | Draw Calls | Measured FPS | Frame Time | GPU Wait / Stability |
|---|---|---|---|---|
| **Open World / Standard** | ~5.5k – 6.6k | **39.9 – 43.3 FPS** | `23.1 – 25.0 ms` | `0.0 – 0.4 ms` GPU wait |
| **Heavy Combat & Chain Explosions** | ~7.8k – 9.8k | **35.1 – 38.4 FPS** | `26.1 – 28.5 ms` | `0.0 ms` GPU wait · **Zero `0x887A0006` hangs** |
| **Dense Downtown High-Speed Driving** | ~9.4k – 10.7k | **30.2 – 31.6 FPS** | `31.7 – 33.1 ms` | `0.0 ms` GPU wait |

> [!TIP]
> **Recommended Setting for Smooth Driving:** Set **Frame Rate Cap = `30`** in **Quick Tuning** so **`Even Pacing`** locks frame delivery to a flat, stutter-free frame-time graph across open-world draw-count swings (from 5.5k to 10.7k draws).

---

## `SanLauncher.exe` Usage Guide

### 1. First-Time Setup
1. Download **`San-AMD-Enhanced-1.5.1-rc1-Setup.exe`** *(one-click installer)* or **`San-AMD-Enhanced-1.5.1-rc1-Portable.zip`** from [Releases](https://github.com/san7712/San-AMD-Enhanced/releases).
2. Open **`SanLauncher.exe`** and go to the **`Setup`** menu to select your unpacked game folder.
3. Verify runtime dependencies in the built-in **`bin\fsr` DLL Manager** (note: **built-in FidelityFX CAS works directly inside the runtime and needs no external DLL**).
4. Click **`Apply Recommended`** to configure optimal defaults for your detected Radeon GPU and VRAM capacity.
5. Click **`Shader Warmup`** before your first session *(and again after AMD Adrenalin driver updates)* to pre-compile shaders and minimize in-game stutter.

### 2. Start Screen Overview
- **Action Buttons:**
  - **`Play`** — Launches the runtime with your active Quick Tuning and `settings.ini` configuration.
  - **`Apply Recommended`** — Applies GPU-aware presets (including safe RDNA 3 / Windows 10 feature gating).
  - **`Shader Warmup`** — Runs offline shader pre-compilation with progress feedback.
  - **`Crash Log`** — Opens the diagnostic log viewer for `logs\play.log` and `logs\crashes.log`.
- **Quick Toggles:** **`VISE Mod Menu`**, **`Spotify`**, and **`Skip Intro Video`**.
- **Active-Config Summary Strip:** Displays your active profile, resolution, upscaler/FG mode, sharpening, and cap at a glance before launch.

### 3. Quick Tuning (4-Row Layout)
| Row | Controls | Notes |
|---|---|---|
| **Row 1** | **Graphics Profile** · **Ray Tracing** · **Frame Rate Cap** | Choose Series X / Series S profile, toggle Hardware RT, and set Frame Rate Cap (`30` recommended for flat `Even Pacing` while driving). |
| **Row 2** | **Output Resolution** · **Upscaler Quality** | Set display output resolution and FSR/XeSS quality tier. |
| **Row 3** | **FSR Version** · **Frame Generation** | Select FSR 4 / FSR 3.1 and Frame Generation (`Off` / `FSR FG` / `XeSS FG`). **FSR FG 4.0 is automatically gated off on RDNA 3 and Windows 10.** |
| **Row 4** | **Sharpening (CAS)** · **CAS Sharpness** | Toggle built-in FidelityFX CAS and fine-tune sharpness (`0.0`–`1.0`); **two-way synced with the in-game `F10` Picture menu**. |

### 4. In-Game Hotkeys
| Hotkey | Function |
|---|---|
| **`F9`** | Cycle the stall-free performance overlay (**Off → Compact → Detailed → Off**). |
| **`F10`** | Open / close the in-game **Settings & Picture** menu (supports mouse click, scroll wheel, keyboard, and controller; CAS settings stay synced with the launcher). |
| **`F7`** | Open / close the **VISE Mod Menu** (when enabled in the launcher Start screen). |

---

## Troubleshooting & Bug Reports

> [!WARNING]
> **Keep `LARP_D3D12_DRED` OFF during normal gameplay.** DRED inserts heavy per-command GPU breadcrumbs that add significant overhead and can trigger false AMD TDR timeouts during intense chain explosions. Only enable it when explicitly requested for crash isolation.

When reporting an issue—especially on **RDNA 2**, **RDNA 3**, or **RDNA 4**:
1. Click **`Crash Log`** on the Start screen (or navigate to `logs\` in your runtime folder).
2. Attach both **`logs\play.log`** and **`logs\crashes.log`**, along with your GPU model, Windows version (`Win 10` / `Win 11`), AMD Adrenalin driver version, and Quick Tuning settings, to a [GitHub Issue](https://github.com/san7712/San-AMD-Enhanced/issues).

---

## Building from Source

```powershell
# Run workspace checks/tests
cargo check -p larp-gpu --lib
cargo test -p larp-hle --lib
cargo test -p larp-shader --lib

# Build release runtime (Fat LTO)
$env:CARGO_PROFILE_RELEASE_LTO = "fat"
$env:CARGO_PROFILE_RELEASE_CODEGEN_UNITS = "1"
cargo build --release -p larp --target x86_64-pc-windows-msvc

# Build SanLauncher.exe (.NET Framework 4.x x64)
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warnaserror /utf8output `
  /win32icon:"launcher\app.ico" /out:"launcher\SanLauncher.exe" `
  /r:System.dll /r:System.Core.dll /r:"$fw\System.Drawing.dll" /r:System.Windows.Forms.dll `
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll `
  /r:"$fw\WPF\WindowsBase.dll" /r:"$fw\WPF\PresentationCore.dll" /r:"$fw\WPF\PresentationFramework.dll" /r:System.Xaml.dll `
  "launcher\SanLauncher.cs"
```

## License

Licensed under the **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)** — see [LICENSE](LICENSE).
