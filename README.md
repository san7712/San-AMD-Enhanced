# San AMD-Enhanced

A beginner-friendly **Xbox Series X|S → Windows 10/11 x64 Direct3D 12 translation layer and native launcher**, forked from [`llama-spec/larp-amd-enhanced`](https://github.com/llama-spec/larp-amd-enhanced) (`GPL-3.0-or-later`) with an AMD Radeon–first workflow, a zero-bloat Dark/Light WPF launcher (`SanLauncher.exe`), and a one-click `Setup.exe` installer.

> **Important Notice:** This repository and its releases are strictly a runtime, shader translator, and launcher. **No proprietary game files, saves, BIOS dumps, or copyrighted game assets are included.** You must supply your own legally obtained unpacked game files (`game_scarlett_master.exe` and data).

---

## v1.4.2 Release Highlights

`v1.4.2` builds on `v1.4.0`'s VISE Mod Menu, unified overlay theme, and XeSS FG fixes with major **GPU pacing, DirectStorage streaming, startup cache, and stability** upgrades — **100% shader-cache compatible with `v1.4.1`** (zero shader recompile required on upgrade):

- **GPU & Frame Pacing:** Unordered copy-queue uploads (`LARP_PIECES_COPY_UNORDERED=1`), dedicated high-priority `PresentQueue` (`LARP_PRESENT_QUEUE=1`, with automatic fallback for XeSS/DLSS FG), cached `GetResourceAllocationInfo` (`AllocCache` in `texheap.rs`), and `mips_send` hot-path trim.
- **Streaming & Startup:** Windows 11 `IoRing` async DirectStorage backend (`LARP_IORING=1` with automatic `OVERLAPPED` fallback), backward-compatible `VICBLOB2` packed LZ4 PSO cache (~20%+ faster startup hold with zero `v1.4.1` cache wipe), and `LARP_PIPELINE_HOLD=all` enforced by default to eliminate in-game shader compilation stutters.
- **Stability Fixes:** Ported upstream descriptor-slot recycle race fix (PR #726) targeting `0x887A0006` view-heap page faults and atomic small-placed-copy budget fix (`reserve_placement`, PR #727).
- **Opt-In CPU & Pacing Tuning:** Ported 8-core console core-split (`LARP_CORES=console` / `console-bg`) and present pacing (`LARP_PRESENT_PACING=1`) from upstream PR #1227 (opt-in; off by default).

### Preserved v1.4.0 & v1.3.1 Core Stack

- **v1.4.0 Additions:** Integrated **VISE Mod Menu** toggle (**F7**, OFF by default), First-Person View remapped to **F8**, unified Obsidian/Crimson/Rose/Silver overlay theme (`F9`, `F10`, pipeline toast), XeSS FG launch crash fix, and `Focus (L3 + R3)` chord binding (`CapsLock`).

- **CPU, GPU & D3D12 Performance Stack:** RAGE 9 `rage_opt` + 4-way subrender split with deadlock-proof FIFO reservation (`>=2` workers), `WaitOnAddress` native fence waits, adaptive `sendprep` splitting (`min_weight = 64`), `coalesce_sends` graphics prelude batching, GPU compute BC texture detiling, DirectStorage `inflate_cache`, 3-level lock-free pagetable, parallel RT BLAS/TLAS builds, and Enhanced Barrier dedup/subsumption — built with deterministic Fat LTO (`x86-64-v3`).
- **Tiered VRAM Engineering (8 GB → 24 GB+):** Small host-copy 4-to-1 heap packing on `<10 GiB` AMD GPUs, alias-pool sharing on `<12 GiB` GPUs (reclaiming ~600–1,170 MiB VRAM), automatic Dynamic VRAM Governor on `<=10.5 GiB` cards, 64 MiB mip reaper budget, and RX 9070 XT `0x887A0006` hang fixes (`split_join` + 5-hash `DEFAULT_NO_LIVE_QUADS`).
- **FSR 3.1/4, Intel XeSS FG (One-Click Download), Anti-Lag 2, HDR10 & ScreenFX:** Native AMD FSR 4 (RDNA 4) / FSR 3.1 (RDNA 2/3) upscaling and frame generation, **Intel XeSS v3.0.2 Frame Generation** with built-in one-click DLL download (`bin\xess\`), AMD Anti-Lag 2 (safe FG pairing off by default), real DXGI HDR10 luminance + Paper White / Peak Nits controls, and live ScreenFX switches (Vignette, Film Grain, Lens Flares, Motion Blur).
- **Refreshed Zero-Scroll Launcher & Dark Overlays:** Zero-scroll Play tab with hardware-tuned **Apply Recommended** GPU presets, duplicate-launch guard, Windows pagefile preflight banner, dark 3-state **F9** performance overlay (Off → Compact → Detailed; zero-work when hidden, 4 Hz throttled), and mouse + scroll-wheel navigable **F10** in-game menu.
- **Complete Input & Controller Overhaul:** Dedicated **Input** tab with 4-way mode selection (**Auto / Keyboard & Mouse / Xbox / PlayStation**), visual 8-category keybinder supporting Mouse 4/5 and Scroll Wheel, calibrated mouse sensitivity, hitch-proof key/click delivery & Alt-chord guard, and full **DualSense** support (adaptive triggers, light bar, haptics, touchpad, 95% full-pull calibration).

---

## 1. Launcher & In-Game Controls

### Native WPF Launcher (`SanLauncher.exe`)
- **Zero-Bloat Native UI:** Compiled directly with Windows .NET Framework WPF (`csc.exe`, zero Electron/WebView2), crisp at 4K DPI, with **System / Dark / Light** themes and a one-click non-admin `Setup.exe` installer + fail-closed SHA-256 auto-updater.
- **Play Tab (Zero-Scroll):** Console profile (**Series X / Series S**), Output Resolution, **FSR Quality** with live internal render resolution readouts, **Frame Generation** (`Off` / `AMD FSR` / `Intel XeSS`), one-click **Download XeSS** button, **Ray Tracing**, **Skip Intro Videos**, **Apply Recommended** GPU presets, **Shader Warmup** with live ETA, duplicate-launch guard, Windows pagefile preflight check, and **Smart Crash Log Reader**.
- **Input Tab:** 4-way device mode (**Auto**, **Keyboard & Mouse**, **Xbox**, **PlayStation / DualSense**), calibrated mouse sensitivity + Invert Y, DualSense light bar / adaptive triggers / haptics / touchpad options, and a visual **8-category KBM & Mouse keybinder** (On Foot, Combat, Vehicle, Aircraft, Water, Camera, Menu, Special) synced with `controls.ini`.
- **Setup, Saves & Settings Tabs:** Recursive `game_scarlett_master.exe` detection, green/amber/red **Runtime Health Check** + **Auto-Download Missing DLLs**, timestamped save backup/restore & safe import (`saves\` + `storage\`), and searchable **Settings** synced two-way with `data\7952987A\settings.ini`.

### In-Game Hotkeys & Overlays
| Key / Input | Action |
|---|---|
| **F7** | Open / close the **VISE Mod Menu** when enabled via the Launcher **Start** tab (OFF by default). |
| **F8** | Toggle First-Person View (remapped from `F7` to avoid conflicts with VISE). |
| **F9** | Cycle performance overlay: **Off → Compact → Detailed → Off** (zero overhead when hidden; 4 Hz refresh when shown). |
| **F10** | Open / close the in-game settings menu (supports **mouse click**, **right-click**, **scroll wheel**, keyboard, and controller). |
| **CapsLock / Mouse 4 / 5 & Wheel** | Default **Focus (L3 + R3)** chord (`CapsLock`) and mouse bindings; customizable in the Launcher **Input** tab visual keybinder. |

---

## 2. System & Hardware Compatibility

| Component | Recommended / Supported |
|---|---|
| **GPU** | **AMD Radeon RX 9000 Series (RDNA 4)** (`RX 9070 XT`, `RX 9070`, `RX 9060 XT`) with native FSR 4 and RDNA 4 Wave32/BVH paths; **AMD Radeon RX 7000 (RDNA 3)** & **RX 6000 (RDNA 2)** with automatic FSR 3.1 guardrails; **Intel Arc** (automatic safe Wave32 guardrail); and **NVIDIA RTX** *(D3D12 Feature Level `12_2` / Shader Model `6.6` + DXR `1.1`)*. |
| **VRAM** | **16 GB / 24 GB+** ideal for Series X (unshared host copies, `128..512 MiB` kept-mips ceiling); **10–12 GB** supported via automatic alias-pool sharing; **8 GB** supported via Series S mode, 4-to-1 small host-copy packing, automatic Dynamic VRAM Governor, and non-ReBAR heapfeed fallback. |
| **CPU** | **Intel or AMD 64-bit CPU with `x86-64-v3` (AVX2 / FMA / BMI2)** *(Intel Core 4th Gen+ / AMD Ryzen 1000+; Zen 4/5 X3D ideal)*. |
| **RAM & Pagefile** | **16 GB RAM** minimum (**32 GB** recommended) with a Windows pagefile enabled (the launcher automatically checks virtual memory at startup). |
| **OS** | **Windows 10 / Windows 11 64-bit (`x64`)** — Windows 11 24H2+ recommended with latest AMD Adrenalin drivers. |

---

## 3. Quick Start

1. **Download & Install**
   - Grab **`San-AMD-Enhanced-1.4.2-Setup.exe`** *(or **`San-AMD-Enhanced-1.4.2-Portable.zip`**)* from [**Releases**](https://github.com/san7712/San-AMD-Enhanced/releases).
   - Run `Setup.exe` (no admin rights needed) and launch **San AMD-Enhanced**.
2. **Select Your Game Folder (`Setup` Tab)**
   - Click **Select Game Folder** and point to the root folder containing your legally obtained unpacked Xbox files (`game_scarlett_master.exe` is found automatically).
   - Confirm **Runtime Health Check** shows green checks — click **Auto-Download Missing DLLs** if anything is missing.
3. **Configure Input & Optional XeSS FG (`Input` & `Play` Tabs)**
   - Open **Input** to pick Auto / KBM / Xbox / PlayStation mode, tune mouse sensitivity or DualSense options, and customize keybinds visually.
   - On **Play**, pick **Series X** or **Series S** (or click **Apply Recommended** for your GPU). Want **Intel XeSS Frame Generation**? Select **Intel XeSS** in the Frame Generation dropdown and click **Download XeSS** — the launcher downloads and verifies Intel's official `v3.0.2` DLLs (`libxess_fg.dll` + `libxell.dll`) straight into `bin\xess\`.
4. **Warm Up Shaders & Play**
   - Before your first run *(or after a driver update)*, click **Shader Warmup** and let it reach 100%.
   - Click **Play GTA VI**! Toggle **F9** for live telemetry or **F10** to tweak HDR10, ScreenFX, upscaling, and picture settings in-game.
   - *HDR10 tip:* Enable Windows HDR first, enable **Native HDR10** in Settings or F10, then nudge **Settings > Display > HDR Calibration > Paper White** in-game by one step if needed.

---

## 4. Building from Source (Developers)

### Prerequisites
- Windows 10/11 x64
- Rust toolchain matching [`rust-toolchain.toml`](rust-toolchain.toml) (`rustc 1.98.1` + `x86_64-pc-windows-msvc`)
- Visual Studio 2022 C++ Build Tools (MSVC x64) + Windows 10/11 SDK (`dxc.exe`)
- Built-in Windows `.NET Framework 4.x` (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`)
- Optional: [Inno Setup 6.3+](https://jrsoftware.org/isinfo.php) for `installer\setup.iss`

### Commands
```powershell
# Run workspace unit tests
$env:RUSTFLAGS = "-Awarnings"
cargo test --workspace --target x86_64-pc-windows-msvc -q

# Build deterministic Fat LTO x86-64-v3 larp.exe + compiled replacement .dxil shaders
$env:CARGO_PROFILE_RELEASE_LTO = "fat"
$env:CARGO_PROFILE_RELEASE_CODEGEN_UNITS = "1"
cargo build --release -p larp --target x86_64-pc-windows-msvc

# Compile SanLauncher.exe with embedded icon
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$wpf = "$fw\WPF"
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warnaserror /utf8output `
  /win32icon:"launcher\app.ico" /out:"launcher\SanLauncher.exe" `
  /r:System.dll /r:System.Core.dll /r:"$fw\System.Drawing.dll" /r:System.Windows.Forms.dll `
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll `
  /r:"$wpf\WindowsBase.dll" /r:"$wpf\PresentationCore.dll" /r:"$wpf\PresentationFramework.dll" /r:System.Xaml.dll `
  "launcher\SanLauncher.cs"
```

---

## 5. Credits & License

- **Upstream Translation Layer & Engine Work:** Built on [`llama-spec/larp-amd-enhanced`](https://github.com/llama-spec/larp-amd-enhanced), deriving from **`larp`**, **[VIctory](https://github.com/Marvisak/VIctory)**, **[MiniXS](https://github.com/Androtim/MiniXS)**, and community contributors (including XeSS FG from `MrEikka/jaxe` and upstream LarpCeption CPU/RT/D3D12 breakthroughs).
- **License:** **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)** — see [LICENSE](LICENSE).
- **Third-Party Runtime Components:** Official unmodified redistributables fetched during release packaging or via in-app downloaders:
  - Microsoft DirectX 12 Agility SDK (`1.620.2`)
  - SDL3 (`libsdl-org/SDL`)
  - AMD FidelityFX SDK (`GPUOpen-LibrariesAndSDKs/FidelityFX-SDK`)
  - Intel XeSS SDK (`v3.0.2`, downloaded on-demand by the user into `bin\xess\`)
  - [VISE](https://github.com/letilav0/VISE) by `letilav0` (MIT License — included as `bin\LICENSE-VISE.txt`)
