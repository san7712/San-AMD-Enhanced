# Controls, Mouse & Keyboard, DualSense & Trainer Guide

---

## 1. Mouse & Keyboard (`LARP_CONTROLS=auto|mnk|pad`)

San AMD-Enhanced supports keyboard/mouse as an emulated Xbox pad with Raw Input mouse camera movement, mouse triggers, scroll-wheel cycling, PC keyboard key-cap prompts, and customizable `controls.ini` keybinds. The input layer now includes the Classic PC control behavior ported from the LarpCity release.

### Capturing & Releasing the Mouse
- **Capture mouse:** Wait for startup shader compilation to finish, then **left-click inside the game window** (when no controller is active, or anytime when `LARP_CONTROLS=mnk`).
- **Release mouse:** Press **`F10`** (opens the settings overlay) or **`Alt+Tab`** out of the window.
- In `auto`, an active physical controller takes priority; `mnk` locks keyboard/mouse input on.

### Classic PC Default Bindings

| Action | Default Key / Mouse Button | Xbox Equivalent |
|---|---|---|
| **Move / Steer** | `W` `A` `S` `D` | Left Stick |
| **Camera Look / Aim** | **Mouse Movement** *(or `I` `J` `K` `L`)* | Right Stick |
| **Shoot / Accelerate (Gas)** | **Left Mouse Button** *(or `X`)* | Right Trigger (`RT`) |
| **Aim / Brake / Reverse** | **Right Mouse Button** *(or `Z`)* | Left Trigger (`LT`) |
| **Jump / Handbrake** | `Space` | `A` |
| **Sprint** | `Shift` | Left Stick Click (`L3`) |
| **Confirm / Accept** | `Enter` | `A` |
| **Crouch / Back** | `Ctrl` / `Backspace` | `B` |
| **Melee** | `B` | `X` |
| **Interact / Enter or Exit Vehicle** | `F` or `E` | `Y` |
| **Weapon / Item Wheel** | `Tab` | Left Bumper (`LB`) |
| **Take Cover / Radio** | `Q` or middle click | Right Bumper (`RB`) / D-Pad Left while driving |
| **Cycle Weapons / D-Pad Left-Right** | **Mouse Scroll Wheel** | D-Pad Left / Right |
| **Walk slowly** | Hold `G` | Left Stick pushed part-way |
| **Look Behind** | `C` | Right Stick Click (`R3`) |
| **Focus / Special** | `CapsLock` | `L3` + `R3` |
| **Phone** | `T` or `Up` | D-Pad Up |
| **D-Pad** | Arrow keys | D-Pad |
| **Camera Mode / Map** | `V` or `M` | View |
| **Pause** | `Esc` or `P` | Menu |
| **Larp Settings Menu** | **`F10`** | — |
| **Larp Performance Overlay** | **`F9`** | — |
| **Borderless Window Toggle** | **`Alt + Enter`** | — |

### Contextual driving, phone and flight behavior
- **Cars, bikes and boats:** `W`/`S` are gas/brake, `A`/`D` steer, `Shift`/`Ctrl` lean, `Space` is handbrake, and LMB uses the vehicle weapon bumper. `G` is horn, `Q` radio/vehicle menu, and `H` headlights while driving.
- **Phone at the wheel:** after opening the phone with `T`/`Up`, `Ctrl` acts as the phone's Back / Put Away button instead of leaning until the phone has been idle for a few seconds. Set `wheel_phone_back = 0` to disable this.
- **Planes and helicopters:** Classic PC flight keys work only in the pilot seat: `W`/`S` throttle, `A`/`D` yaw, `I`/`K` or numpad `8`/`5` pitch, `J`/`L` or numpad `4`/`6` roll, `Space` fire, `G` landing gear. Set `flight_mouse = 1` to use mouse movement as pitch/roll instead of camera movement.
- **Puzzle dragging:** hold **Mouse4** for the left stick or **`R` / Mouse5** for the right stick and move the mouse. Release to recenter.
- **Radial weapon/item wheel:** while the wheel is open, LMB/RMB keep their trigger roles for item cycling instead of being overridden by driving behavior.

### Controls profiles and `controls.ini`
Classic PC is the default for a new installation. Use `profile = modern` in `controls.ini` to keep the previous San AMD-Enhanced layout. For compatibility, an existing `controls.ini` that already contains bindings but no `profile` keeps the modern base rather than unexpectedly switching layouts. Editing bindings manually is supported; comma-separated alternatives such as `enter_vehicle = F, E` and mouse buttons (`Mouse1` through `Mouse5`) are accepted.

`controls.ini` is **optional**. To customize bindings or sensitivity:
1. Copy [`docs/controls.example.ini`](controls.example.ini) into your main **`Larp\`** folder and rename it to **`controls.ini`** (next to `options.ini`).
2. Edit any key or sensitivity value and restart the game.

San's launcher includes **Quick Keyboard Mapping** on the Input settings card. It shows the effective binding for each action, writes a clean canonical `controls.ini`, and can reset stale mixed Classic/Modern bindings to the selected profile's defaults. The upstream LarpCity F10 in-game rebinding editor is not included; manual `controls.ini` editing remains available for advanced users.

### Showing PC Key-Cap Button Prompts In-Game
With `LARP_PROMPTS=auto` (the default), San uses PC keyboard key caps when `LARP_CONTROLS=mnk` or no XInput/PlayStation pad is connected at startup. In the launcher this is **Button Prompts → Auto**. Force them with `LARP_PROMPTS=keys` or **Button Prompts → Keyboard Keys**; force Xbox icons with `LARP_PROMPTS=xbox`.

---

## 2. PlayStation DualSense / DualSense Edge / DualShock 4

Enhanced `larp.exe` includes **native HID support** over **both USB and Bluetooth** â€” no third-party remappers needed!

1. **Close DS4Windows and Steam completely** before launching! Both tools intercept or create virtual Xbox controllers that conflict with native HID polling.
2. Connect your DualSense or DualShock 4 via USB or Bluetooth and launch `series-s.cmd` or `series-x.cmd`.
3. **PlayStation Prompts** (`Cross`, `Circle`, `Square`, `Triangle`, `L1`â€“`R2`, `Touchpad`) activate **automatically** when `LARP_PROMPTS=auto` detects a PlayStation controller.
4. **Adaptive Triggers** (`LARP_DS_TRIGGERS=1`) are enabled by default in `launch.ps1`.
5. **Optional Customization** (in `Larp\bin\launch.ps1`):
   - `$env:LARP_DS_LIGHTBAR = 'FF0080'` (hex RGB color, or `'off'` to turn off the LED bar)
   - `$env:LARP_DS_TRIGGER_RUMBLE = '1'` (mirrors game rumble motors onto adaptive triggers)
   - `$env:LARP_PROMPTS = 'xbox'` (if you prefer Xbox ABXY icons on a PlayStation pad)

---

## 3. Native `mods\` Loader & Trainers (WorldSmith / Z-ROX / Kerosene)

Enhanced `larp.exe` loads `.dll` and `.asi` mods natively at startup â€” no `xinput1_4.dll` proxy needed:

1. Create a **`mods`** folder inside your `Larp\` folder (`Larp\mods\`).
2. Drop your trainer `.dll` or `.asi` (e.g., `worldsmith.dll`) into `Larp\mods\`.
3. **Z-ROX Controller Hold (`LARP_TRAINER=1`):** When `LARP_TRAINER=1` is set, `larp.exe` maps the shared Z-ROX memory page (`0x5A52_4F58_0000`) so navigating the Z-ROX menu on a gamepad pauses D-Pad / A / B / LB / RB inputs in-game automatically.
4. Set `$env:LARP_NO_MODS = '1'` if you want to temporarily boot with all mods disabled.
