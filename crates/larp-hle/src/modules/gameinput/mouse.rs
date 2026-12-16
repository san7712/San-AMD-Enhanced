//! Full Mouse & Keyboard support for `larp` (`LARP_CONTROLS=auto|mnk|pad`).
//!
//! - Raw Input (`WM_INPUT`) mouse look mapped smoothly to the right analog stick
//! - Mouse buttons: LMB = Right Trigger (Shoot/Gas), RMB = Left Trigger (Aim/Brake),
//!   MMB = Right Stick Click, XButton1 = LB, XButton2 = RB
//! - Scroll wheel (`WM_MOUSEWHEEL`) for weapon/radio cycling (`LARP_WHEEL_SENS`, `LARP_WHEEL_SCROLL_INVERT`)
//! - Natural PC GTA keybinds + customizable `controls.ini` beside `larp`
//! - Auto cursor capture on window click (when in `mnk` mode or no controller used),
//!   auto release on focus loss, `F10` menu open, or `Alt+Tab`

use std::collections::HashMap;
use std::sync::{LazyLock, Mutex, OnceLock, RwLock, RwLockReadGuard};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::time::Instant;

use super::{
    A, B, DOWN, LEFT, LEFT_SHOULDER, LEFT_STICK, MENU, PadState, RIGHT, RIGHT_SHOULDER, RIGHT_STICK,
    UP, VIEW, X, Y, KeyState,
};

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum ControlsMode {
    Auto,
    Mnk,
    Pad,
}

pub fn controls_mode() -> ControlsMode {
    static MODE: OnceLock<ControlsMode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let v = std::env::var("LARP_CONTROLS")
            .or_else(|_| std::env::var("DARNER_CONTROLS"))
            .unwrap_or_default()
            .trim()
            .to_ascii_lowercase();
        match v.as_str() {
            "mnk" | "kbm" | "kb" | "mouse" | "keyboard" => ControlsMode::Mnk,
            "pad" | "controller" | "gamepad" => ControlsMode::Pad,
            _ => ControlsMode::Auto,
        }
    })
}

pub fn mnk_enabled() -> bool {
    controls_mode() != ControlsMode::Pad
}

static RAW_DX: AtomicI32 = AtomicI32::new(0);
static RAW_DY: AtomicI32 = AtomicI32::new(0);
static WHEEL_ACCUM: AtomicI32 = AtomicI32::new(0);
/// The poll after a wheel notch's press shows none ([`wheel_press`]).
static WHEEL_GAP: AtomicBool = AtomicBool::new(false);
/// The mouse buttons from the window's messages. The bits under
/// [`PRESSED_SHIFT`] are the buttons held now; the same bits above it are the
/// buttons that went down since the last poll, so a click whose up message
/// came before the poll (the window's messages handled in a burst after a
/// stall) still shows down to it once. One word, so a down message and a
/// poll can't interleave ([`mouse_down`], [`polled_mouse_buttons`]).
static MOUSE_BUTTONS: AtomicU32 = AtomicU32::new(0);
const PRESSED_SHIFT: u32 = 16;
/// The held half of [`MOUSE_BUTTONS`].
const HELD: u32 = (1 << PRESSED_SHIFT) - 1;
static CAPTURED: AtomicBool = AtomicBool::new(false);
static MAP_RELEASED: AtomicBool = AtomicBool::new(false);
static REGISTERED: AtomicBool = AtomicBool::new(false);
static SENS_BITS: AtomicU32 = AtomicU32::new(0);
static INVERT_Y: AtomicBool = AtomicBool::new(false);
static WHEEL_INVERT: AtomicBool = AtomicBool::new(false);
static VEHICLE_AUTO_CENTER: AtomicBool = AtomicBool::new(true);

const MB_LEFT: u32 = 1 << 0;
const MB_RIGHT: u32 = 1 << 1;
const MB_MIDDLE: u32 = 1 << 2;
const MB_X1: u32 = 1 << 3;
const MB_X2: u32 = 1 << 4;

struct Bindings {
    // Map of virtual key code -> button bit
    buttons: Vec<(u8, u32)>,
    left_trigger_vks: Vec<u8>,
    right_trigger_vks: Vec<u8>,
    move_up: Vec<u8>,
    move_down: Vec<u8>,
    move_left: Vec<u8>,
    move_right: Vec<u8>,
}

fn parse_vk(name: &str) -> Option<u8> {
    let s = name.trim().to_ascii_uppercase();
    if s.len() == 1 {
        let b = s.as_bytes()[0];
        if b.is_ascii_alphanumeric() {
            return Some(b);
        }
    }
    if let Some(hex) = s.strip_prefix("0X") {
        if let Ok(v) = u8::from_str_radix(hex, 16) {
            return Some(v);
        }
    }
    match s.as_str() {
        "MOUSE1" | "LMB" => Some(0x01),
        "MOUSE2" | "RMB" => Some(0x02),
        "MOUSE3" | "MMB" => Some(0x04),
        "MOUSE4" | "XBUTTON1" => Some(0x05),
        "MOUSE5" | "XBUTTON2" => Some(0x06),
        "WHEELUP" | "MWHEELUP" => Some(0x0E),
        "WHEELDOWN" | "MWHEELDOWN" => Some(0x0F),
        "SPACE" | "SPACEBAR" => Some(0x20),
        "SHIFT" => Some(0x10),
        "LSHIFT" | "LEFT_SHIFT" | "LEFTSHIFT" => Some(0xA0),
        "RSHIFT" | "RIGHT_SHIFT" | "RIGHTSHIFT" => Some(0xA1),
        "CTRL" | "CONTROL" => Some(0x11),
        "LCTRL" | "LCONTROL" | "LEFT_CTRL" | "LEFTCTRL" => Some(0xA2),
        "RCTRL" | "RCONTROL" | "RIGHT_CTRL" | "RIGHTCTRL" => Some(0xA3),
        "ALT" | "MENU" => Some(0x12),
        "LALT" | "LMENU" | "LEFT_ALT" | "LEFTALT" => Some(0xA4),
        "RALT" | "RMENU" | "RIGHT_ALT" | "RIGHTALT" => Some(0xA5),
        "TAB" => Some(0x09),
        "ENTER" | "RETURN" => Some(0x0D),
        "ESC" | "ESCAPE" => Some(0x1B),
        "BACKSPACE" | "BACK" => Some(0x08),
        "UP" | "ARROW_UP" => Some(0x26),
        "DOWN" | "ARROW_DOWN" => Some(0x28),
        "LEFT" | "ARROW_LEFT" => Some(0x25),
        "RIGHT" | "ARROW_RIGHT" => Some(0x27),
        "CAPSLOCK" | "CAPS" => Some(0x14),
        "INSERT" | "INS" => Some(0x2D),
        "DELETE" | "DEL" => Some(0x2E),
        "HOME" => Some(0x24),
        "END" => Some(0x23),
        "PAGEUP" | "PGUP" => Some(0x21),
        "PAGEDOWN" | "PGDN" => Some(0x22),
        "F1" => Some(0x70),
        "F2" => Some(0x71),
        "F3" => Some(0x72),
        "F4" => Some(0x73),
        "F5" => Some(0x74),
        "F6" => Some(0x75),
        "F7" => Some(0x76),
        "F8" => Some(0x77),
        "F9" => Some(0x78),
        "F10" => Some(0x79),
        "F11" => Some(0x7A),
        "F12" => Some(0x7B),
        "NUM0" | "NUMPAD0" => Some(0x60),
        "NUM1" | "NUMPAD1" => Some(0x61),
        "NUM2" | "NUMPAD2" => Some(0x62),
        "NUM3" | "NUMPAD3" => Some(0x63),
        "NUM4" | "NUMPAD4" => Some(0x64),
        "NUM5" | "NUMPAD5" => Some(0x65),
        "NUM6" | "NUMPAD6" => Some(0x66),
        "NUM7" | "NUMPAD7" => Some(0x67),
        "NUM8" | "NUMPAD8" => Some(0x68),
        "NUM9" | "NUMPAD9" => Some(0x69),
        "MINUS" | "-" => Some(0xBD),
        "EQUALS" | "PLUS" | "=" => Some(0xBB),
        "COMMA" | "," => Some(0xBC),
        "PERIOD" | "DOT" | "." => Some(0xBE),
        "SLASH" | "/" => Some(0xBF),
        "SEMICOLON" | ";" => Some(0xBA),
        "LBRACKET" | "[" => Some(0xDB),
        "RBRACKET" | "]" => Some(0xDD),
        "BACKSLASH" | "\\" => Some(0xDC),
        "GRAVE" | "TILDE" | "`" => Some(0xC0),
        "QUOTE" | "'" => Some(0xDE),
        _ => None,
    }
}

fn parse_ini_text(text: &str) -> HashMap<String, String> {
    let mut custom = HashMap::new();
    for line in text.trim_start_matches('\u{FEFF}').lines() {
        let t = line.split([';', '#']).next().unwrap_or("").trim();
        if t.is_empty() || t.starts_with('[') {
            continue;
        }
        if let Some((k, v)) = t.split_once('=') {
            let key = k.trim().trim_start_matches('\u{FEFF}').to_ascii_lowercase();
            let val = v.trim().to_owned();
            if !key.is_empty() && !val.is_empty() {
                custom.insert(key, val);
            }
        }
    }
    custom
}

fn key_held(keys: &[KeyState], vk: u8) -> bool {
    // `gameinput::host::keys()` intentionally omits generic VK_SHIFT/CONTROL/MENU
    // (0x10..=0x12) and reports left/right virtual keys (0xA0..=0xA5) instead.
    match vk {
        0x10 => keys.iter().any(|k| matches!(k.virtual_key, 0x10 | 0xA0 | 0xA1)),
        0x11 => keys.iter().any(|k| matches!(k.virtual_key, 0x11 | 0xA2 | 0xA3)),
        0x12 => keys.iter().any(|k| matches!(k.virtual_key, 0x12 | 0xA4 | 0xA5)),
        _ => keys.iter().any(|k| k.virtual_key == vk),
    }
}

fn build_config() -> Bindings {
    build_config_inner(false)
}

fn build_config_inner(prefer_ini: bool) -> Bindings {
    let env_sens = std::env::var("LARP_MOUSE_SENS")
            .or_else(|_| std::env::var("DARNER_MOUSE_SENS"))
            .ok()
            .and_then(|s| s.trim().parse::<f32>().ok())
            .filter(|v| v.is_finite() && *v > 0.05);
        let env_invert_y = std::env::var("LARP_MOUSE_INVERT_Y")
            .or_else(|_| std::env::var("DARNER_MOUSE_INVERT_Y"))
            .ok()
            .map(|v| v.trim() == "1");
        let env_wheel_inv = std::env::var("LARP_WHEEL_SCROLL_INVERT")
            .or_else(|_| std::env::var("DARNER_WHEEL_SCROLL_INVERT"))
            .ok()
            .map(|v| v.trim() == "1");
        let env_auto_center = std::env::var("LARP_VEHICLE_AUTO_CENTER")
            .or_else(|_| std::env::var("DARNER_VEHICLE_AUTO_CENTER"))
            .ok()
            .map(|v| v.trim() != "0");

        let mut sens = env_sens.unwrap_or(1.0);
        let mut invert_y = env_invert_y.unwrap_or(false);
        let mut wheel_inv = env_wheel_inv.unwrap_or(false);
        let mut auto_center = env_auto_center.unwrap_or(true);

        let mut custom: HashMap<String, String> = HashMap::new();
        let mut candidates: Vec<std::path::PathBuf> = Vec::new();
        if let Ok(explicit) = std::env::var("LARP_CONTROLS_INI") {
            let trimmed = explicit.trim();
            if !trimmed.is_empty() {
                candidates.push(std::path::PathBuf::from(trimmed));
            }
        }
        if let Ok(exe) = std::env::current_exe() {
            if let Some(root) = exe.parent().and_then(|p| p.parent()) {
                candidates.push(root.join("controls.ini"));
                candidates.push(root.join("data").join("7952987A").join("controls.ini"));
            }
            if let Some(bin) = exe.parent() {
                candidates.push(bin.join("controls.ini"));
            }
        }
        if let Ok(cwd) = std::env::current_dir() {
            candidates.push(cwd.join("controls.ini"));
        }
        for path in candidates {
            if let Ok(text) = std::fs::read_to_string(&path) {
                custom = parse_ini_text(&text);
                tracing::info!(
                    path = %path.display(),
                    entries = custom.len(),
                    "loaded custom controls.ini"
                );
                break;
            }
        }

        if (prefer_ini || env_sens.is_none())
            && let Some(v) = custom
                .get("sensitivity")
                .or_else(|| custom.get("mouse_sensitivity"))
                .and_then(|s| s.parse::<f32>().ok())
        {
            if v.is_finite() && v >= 0.01 {
                sens = v;
            }
        }
        if (prefer_ini || env_invert_y.is_none())
            && let Some(v) = custom.get("invert_y")
        {
            invert_y = v == "1" || v.eq_ignore_ascii_case("true");
        }
        if (prefer_ini || env_wheel_inv.is_none())
            && let Some(v) = custom.get("wheel_invert")
        {
            wheel_inv = v == "1" || v.eq_ignore_ascii_case("true");
        }
        if (prefer_ini || env_auto_center.is_none())
            && let Some(v) = custom.get("vehicle_auto_center")
        {
            auto_center = !(v == "0" || v.eq_ignore_ascii_case("false"));
        }

        SENS_BITS.store(sens.to_bits(), Ordering::Relaxed);
        INVERT_Y.store(invert_y, Ordering::Relaxed);
        WHEEL_INVERT.store(wheel_inv, Ordering::Relaxed);
        VEHICLE_AUTO_CENTER.store(auto_center, Ordering::Relaxed);

        let key_for = |names: &[&str], default: u8| -> Vec<u8> {
            for &name in names {
                if let Some(raw) = custom.get(name) {
                    let parsed: Vec<u8> = raw
                        .split(',')
                        .filter_map(|part| parse_vk(part.trim()))
                        .collect();
                    if !parsed.is_empty() {
                        return parsed;
                    }
                }
            }
            vec![default]
        };

        // Supports both larp controls.ini names (sprint, jump, enter_vehicle, ...)
        // and Darner bindings.ini names (A, X, Y, B, LB, RB, LS, RS, Menu, View, DpadUp, MoveUp, ...),
        // including comma-separated multi-key binds (e.g. `A = Shift, Enter`).
        let mut buttons: Vec<(u8, u32)> = Vec::new();
        let mut push_bind = |names: &[&str], default: u8, bit: u32| {
            for vk in key_for(names, default) {
                buttons.push((vk, bit));
            }
        };
        push_bind(&["menu", "start"], 0x1B, MENU);
        push_bind(&["pause"], b'P', MENU);
        push_bind(&["view", "back", "select"], b'V', VIEW);
        push_bind(&["map"], b'M', MENU);
        push_bind(&["a", "sprint"], 0x10, A);
        push_bind(&["confirm"], 0x0D, A);
        push_bind(&["x", "jump"], 0x20, X);
        push_bind(&["b", "reload"], b'R', B);
        push_bind(&["cancel"], 0x08, B);
        push_bind(&["y", "enter_vehicle"], b'F', Y);
        push_bind(&["interact"], b'E', RIGHT);
        push_bind(&["lb", "weapon_wheel"], 0x09, LEFT_SHOULDER);
        push_bind(&["rb", "cover"], b'Q', RIGHT_SHOULDER);
        push_bind(&["ls", "crouch"], 0x11, LEFT_STICK);
        push_bind(&["rs", "look_behind"], b'C', RIGHT_STICK);
        push_bind(&["dpadup", "dpad_up"], 0x26, UP);
        push_bind(&["dpaddown", "dpad_down"], 0x28, DOWN);
        push_bind(&["dpadleft", "dpad_left"], 0x25, LEFT);
        push_bind(&["dpadright", "dpad_right"], 0x27, RIGHT);
        buttons.push((b'1', UP));
        buttons.push((b'2', DOWN));
        buttons.push((b'3', LEFT));
        buttons.push((b'4', RIGHT));

        tracing::info!(
            sensitivity = sens,
            invert_y,
            wheel_invert = wheel_inv,
            binds = buttons.len(),
            "mouse & keyboard config ready"
        );

        Bindings {
            buttons,
            left_trigger_vks: key_for(&["lt", "aim_key"], b'Z'),
            right_trigger_vks: key_for(&["rt", "shoot_key"], b'X'),
            move_up: key_for(&["moveup", "move_up"], b'W'),
            move_down: key_for(&["movedown", "move_down"], b'S'),
            move_left: key_for(&["moveleft", "move_left"], b'A'),
            move_right: key_for(&["moveright", "move_right"], b'D'),
        }
}

static CONFIG: LazyLock<RwLock<Bindings>> = LazyLock::new(|| RwLock::new(build_config()));

fn load_config() -> RwLockReadGuard<'static, Bindings> {
    CONFIG.read().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// Reloads `controls.ini` bindings into the `mouse` driver after live edits
/// in the F10 Controls page so `Auto` mode stays synced without restart.
pub(super) fn reload_config() {
    *CONFIG.write().unwrap_or_else(std::sync::PoisonError::into_inner) = build_config_inner(true);
}

pub fn mouse_captured() -> bool {
    CAPTURED.load(Ordering::Relaxed)
}

#[cfg(windows)]
pub fn register_raw_mouse(hwnd: windows_sys::Win32::Foundation::HWND) {
    use windows_sys::Win32::UI::Input::{RAWINPUTDEVICE, RegisterRawInputDevices};
    if !mnk_enabled() || REGISTERED.swap(true, Ordering::Relaxed) {
        return;
    }
    drop(load_config());
    let rid = RAWINPUTDEVICE {
        usUsagePage: 0x01, // HID_USAGE_PAGE_GENERIC
        usUsage: 0x02,     // HID_USAGE_GENERIC_MOUSE
        dwFlags: 0,
        hwndTarget: hwnd,
    };
    let ok = unsafe { RegisterRawInputDevices(&rid, 1, size_of::<RAWINPUTDEVICE>() as u32) };
    if ok == 0 {
        tracing::warn!("mouse: RegisterRawInputDevices failed");
    } else {
        tracing::info!("mouse: Raw Input registered for KB+M camera control");
    }
}

#[cfg(windows)]
pub fn set_capture(hwnd: windows_sys::Win32::Foundation::HWND, capture: bool) {
    use windows_sys::Win32::Foundation::RECT;
    use windows_sys::Win32::Graphics::Gdi::ClientToScreen;
    use windows_sys::Win32::UI::WindowsAndMessaging::{ClipCursor, GetClientRect, ShowCursor};
    let prev = CAPTURED.swap(capture, Ordering::Relaxed);
    if prev == capture {
        return;
    }
    unsafe {
        if capture {
            let mut rc = RECT::default();
            if GetClientRect(hwnd, &mut rc) != 0 {
                let mut tl = windows_sys::Win32::Foundation::POINT { x: rc.left, y: rc.top };
                let mut br = windows_sys::Win32::Foundation::POINT { x: rc.right, y: rc.bottom };
                ClientToScreen(hwnd, &mut tl);
                ClientToScreen(hwnd, &mut br);
                let clip = RECT { left: tl.x, top: tl.y, right: br.x, bottom: br.y };
                ClipCursor(&clip);
            }
            while ShowCursor(0) >= 0 {}
            tracing::debug!("mouse: captured for camera look");
        } else {
            ClipCursor(std::ptr::null());
            while ShowCursor(1) < 0 {}
            MOUSE_BUTTONS.store(0, Ordering::Relaxed);
            RAW_DX.store(0, Ordering::Relaxed);
            RAW_DY.store(0, Ordering::Relaxed);
            WHEEL_ACCUM.store(0, Ordering::Relaxed);
            WHEEL_GAP.store(false, Ordering::Relaxed);
            if let Ok(mut f) = LOOK_FILTER.lock() {
                f.vx = 0.0;
                f.vy = 0.0;
                f.last = None;
                f.last_motion = None;
            }
            tracing::debug!("mouse: released");
        }
    }
}

/// Normalized client coordinates `(nx, ny)` in `[0..=1]` for mouse messages
/// whose `lparam` carries client-area `(x, y)` pixels.
///
/// The presenter swap chain uses `DXGI_SCALING_STRETCH`, so normalized client
/// coordinates `[0..=1]` match normalized swap-chain output coordinates `[0..=1]`
/// even when the window and buffer aspect ratios differ (ultrawide/16:10
/// aspect compensation happens inside `overlay::squeeze`, which is already
/// reflected in `overlay::MiddleLayout::rect`).
#[cfg(windows)]
fn client_norm(hwnd: windows_sys::Win32::Foundation::HWND, lparam: isize) -> Option<(f32, f32)> {
    use windows_sys::Win32::Foundation::RECT;
    use windows_sys::Win32::UI::WindowsAndMessaging::GetClientRect;
    if hwnd.is_null() {
        return None;
    }
    let mut rc = RECT::default();
    // SAFETY: valid stack `RECT` passed to Win32 `GetClientRect`.
    if unsafe { GetClientRect(hwnd, &mut rc) } == 0 {
        return None;
    }
    let w = (rc.right - rc.left) as f32;
    let h = (rc.bottom - rc.top) as f32;
    if w <= 0.0 || h <= 0.0 {
        return None;
    }
    let x = (lparam as u32 & 0xFFFF) as i16 as f32;
    let y = ((lparam as u32 >> 16) & 0xFFFF) as i16 as f32;
    Some(((x / w).clamp(0.0, 1.0), (y / h).clamp(0.0, 1.0)))
}

/// Routes mouse clicks and wheel notches to the F10 settings overlay while it
/// is open. Returns `true` when consumed so clicks/scrolls do not leak to the
#[cfg(windows)]
fn is_f10_mouse_message(message: u32) -> bool {
    use windows_sys::Win32::UI::WindowsAndMessaging as wm;
    matches!(
        message,
        wm::WM_LBUTTONDOWN | wm::WM_RBUTTONDOWN | wm::WM_MBUTTONDOWN | wm::WM_XBUTTONDOWN | wm::WM_MOUSEWHEEL
    )
}

/// title window.
#[cfg(windows)]
fn dispatch_f10_mouse(
    hwnd: windows_sys::Win32::Foundation::HWND,
    message: u32,
    wparam: usize,
    lparam: isize,
) -> bool {
    use windows_sys::Win32::UI::WindowsAndMessaging as wm;
    if crate::settings::is_capturing() {
        let vk = match message {
            wm::WM_LBUTTONDOWN => Some(0x01u8),
            wm::WM_RBUTTONDOWN => Some(0x02u8),
            wm::WM_MBUTTONDOWN => Some(0x04u8),
            wm::WM_XBUTTONDOWN => match (wparam >> 16) as u16 {
                1 => Some(0x05u8),
                2 => Some(0x06u8),
                _ => None,
            },
            wm::WM_MOUSEWHEEL => {
                let delta = ((wparam >> 16) as u16) as i16;
                if delta > 0 {
                    Some(0x0Eu8)
                } else if delta < 0 {
                    Some(0x0Fu8)
                } else {
                    None
                }
            }
            _ => None,
        };
        if let Some(vk) = vk {
            crate::settings::on_capture_mouse(vk);
            return true;
        }
    }
    match message {
        wm::WM_LBUTTONDOWN => {
            if let Some((nx, ny)) = client_norm(hwnd, lparam) {
                crate::settings::on_mouse_click(nx, ny);
                return true;
            }
            false
        }
        wm::WM_RBUTTONDOWN => {
            crate::settings::on_mouse_right_click();
            true
        }
        wm::WM_MOUSEWHEEL => {
            let delta = ((wparam >> 16) as u16) as i16;
            crate::settings::on_mouse_wheel(delta);
            true
        }
        _ => false,
    }
}
/// Routes F10 overlay clicks and wheel scrolling regardless of whether `mnk`
/// (`LARP_MNK=1`) or `mouse` owns gameplay input.
#[cfg(windows)]
pub(crate) fn handle_f10_overlay_message(
    hwnd: windows_sys::Win32::Foundation::HWND,
    message: u32,
    wparam: usize,
    lparam: isize,
) -> bool {
    use windows_sys::Win32::UI::WindowsAndMessaging as wm;
    if !crate::settings::is_open() {
        return false;
    }
    if CAPTURED.load(Ordering::Relaxed) {
        set_capture(hwnd, false);
    }
    if is_f10_mouse_message(message) && unsafe { wm::GetForegroundWindow() == hwnd } {
        return dispatch_f10_mouse(hwnd, message, wparam, lparam);
    }
    false
}

#[cfg(windows)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct MapRoute {
    let_go: bool,
    to_map: bool,
}

#[cfg(windows)]
fn map_route(wheel_only: bool, message: u32) -> MapRoute {
    use windows_sys::Win32::UI::WindowsAndMessaging as wm;
    if wheel_only {
        return MapRoute {
            let_go: false,
            to_map: message == wm::WM_MOUSEWHEEL,
        };
    }
    let to_map = matches!(
        message,
        wm::WM_MOUSEMOVE
            | wm::WM_LBUTTONDOWN
            | wm::WM_LBUTTONUP
            | wm::WM_RBUTTONDOWN
            | wm::WM_RBUTTONUP
            | wm::WM_MBUTTONDOWN
            | wm::WM_MBUTTONUP
            | wm::WM_XBUTTONDOWN
            | wm::WM_MOUSEWHEEL
    );
    MapRoute {
        let_go: true,
        to_map,
    }
}

#[cfg(windows)]
pub fn handle_window_message(
    hwnd: windows_sys::Win32::Foundation::HWND,
    message: u32,
    wparam: usize,
    lparam: isize,
) -> bool {
    use windows_sys::Win32::UI::Input::{
        GetRawInputData, HRAWINPUT, RAWINPUT, RAWINPUTHEADER, RID_INPUT, RIM_TYPEMOUSE,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging as wm;

    if !mnk_enabled() {
        if CAPTURED.load(Ordering::Relaxed) {
            set_capture(hwnd, false);
        }
        if crate::settings::is_open() {
            return dispatch_f10_mouse(hwnd, message, wparam, lparam);
        }
        return false;
    }
    if !REGISTERED.load(Ordering::Relaxed) {
        register_raw_mouse(hwnd);
    }

    if crate::settings::is_open() {
        if CAPTURED.load(Ordering::Relaxed) {
            set_capture(hwnd, false);
        }
        if is_f10_mouse_message(message) && unsafe { wm::GetForegroundWindow() == hwnd } {
            return dispatch_f10_mouse(hwnd, message, wparam, lparam);
        }
    }
    if crate::mapmouse::is_map_active() {
        let route = map_route(crate::mapmouse::wheel_only(), message);
        if route.let_go && CAPTURED.load(Ordering::Relaxed) {
            set_capture(hwnd, false);
            MAP_RELEASED.store(true, Ordering::Relaxed);
        }
        if route.to_map {
            crate::mapmouse::on_message(hwnd, message, wparam, lparam);
            return false;
        }
    } else if MAP_RELEASED.load(Ordering::Relaxed)
        && matches!(message, wm::WM_MOUSEMOVE | wm::WM_INPUT)
        && !crate::settings::is_open()
    {
        MAP_RELEASED.store(false, Ordering::Relaxed);
        set_capture(hwnd, true);
    }
    match message {
        wm::WM_KILLFOCUS => {
            MAP_RELEASED.store(false, Ordering::Relaxed);
            crate::mapmouse::on_focus_lost();
            set_capture(hwnd, false);
            false
        }
        wm::WM_ACTIVATE => {
            if (wparam & 0xFFFF) == 0 {
                MAP_RELEASED.store(false, Ordering::Relaxed);
                crate::mapmouse::on_focus_lost();
                set_capture(hwnd, false);
            }
            false
        }
        wm::WM_LBUTTONDOWN => {
            if !CAPTURED.load(Ordering::Relaxed)
                && (controls_mode() == ControlsMode::Mnk
                    || !super::HOST_PAD_USED.load(Ordering::Relaxed))
            {
                set_capture(hwnd, true);
                return true;
            }
            mouse_down(MB_LEFT);
            false
        }
        wm::WM_LBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_LEFT, Ordering::Relaxed);
            false
        }
        wm::WM_RBUTTONDOWN => {
            mouse_down(MB_RIGHT);
            false
        }
        wm::WM_RBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_RIGHT, Ordering::Relaxed);
            false
        }
        wm::WM_MBUTTONDOWN => {
            mouse_down(MB_MIDDLE);
            false
        }
        wm::WM_MBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_MIDDLE, Ordering::Relaxed);
            false
        }
        wm::WM_XBUTTONDOWN => {
            let hi = (wparam >> 16) as u16;
            if hi == 1 {
                mouse_down(MB_X1);
            } else if hi == 2 {
                mouse_down(MB_X2);
            }
            false
        }
        wm::WM_XBUTTONUP => {
            let hi = (wparam >> 16) as u16;
            if hi == 1 {
                MOUSE_BUTTONS.fetch_and(!MB_X1, Ordering::Relaxed);
            } else if hi == 2 {
                MOUSE_BUTTONS.fetch_and(!MB_X2, Ordering::Relaxed);
            }
            false
        }
        wm::WM_MOUSEWHEEL => {
            if CAPTURED.load(Ordering::Relaxed) {
                let delta = ((wparam >> 16) as u16) as i16;
                let signed = if WHEEL_INVERT.load(Ordering::Relaxed) {
                    -i32::from(delta)
                } else {
                    i32::from(delta)
                };
                WHEEL_ACCUM.fetch_add(signed, Ordering::Relaxed);
            }
            false
        }
        wm::WM_KEYDOWN => {
            // Alt+M or F10 releases mouse capture cleanly
            if wparam == 0x79 /* VK_F10 */ {
                set_capture(hwnd, false);
            }
            false
        }
        wm::WM_INPUT => {
            if !CAPTURED.load(Ordering::Relaxed) {
                return false;
            }
            let mut raw = std::mem::MaybeUninit::<RAWINPUT>::zeroed();
            let mut size = size_of::<RAWINPUT>() as u32;
            let got = unsafe {
                GetRawInputData(
                    lparam as HRAWINPUT,
                    RID_INPUT,
                    raw.as_mut_ptr().cast(),
                    &mut size,
                    size_of::<RAWINPUTHEADER>() as u32,
                )
            };
            if got != u32::MAX {
                let raw = unsafe { raw.assume_init() };
                if raw.header.dwType == RIM_TYPEMOUSE as u32 {
                    let m = unsafe { raw.data.mouse };
                    if (m.usFlags & 1) == 0 {
                        // Relative motion
                        RAW_DX.fetch_add(m.lLastX, Ordering::Relaxed);
                        RAW_DY.fetch_add(m.lLastY, Ordering::Relaxed);
                    }
                }
            }
            false
        }
        _ => false,
    }
}

struct LookFilter {
    vx: f32,
    vy: f32,
    last: Option<Instant>,
    last_motion: Option<Instant>,
}

static LOOK_FILTER: Mutex<LookFilter> = Mutex::new(LookFilter {
    vx: 0.0,
    vy: 0.0,
    last: None,
    last_motion: None,
});

/// Converts raw mouse counts into a responsive right-stick vector using Darner's
/// velocity-filtered radial deadzone-clear curve (`0.24 + 0.76 * len.min(1.0)`).
/// Clearing the game's ~0.24 right-stick deadzone radially preserves exact aim
/// direction while keeping slow and fast mouse sweeps responsive (Issues #11, #30).
fn smooth_mouse_stick(dx: f32, dy: f32, sens: f32, invert_y: bool) -> (f32, f32) {
    let now = Instant::now();
    let (vx, vy) = {
        let mut f = LOOK_FILTER.lock().unwrap_or_else(|e| e.into_inner());
        let dt = f
            .last
            .replace(now)
            .map(|t| now.duration_since(t).as_secs_f32())
            .unwrap_or(0.004)
            .clamp(0.001, 0.05);
        if dx != 0.0 || dy != 0.0 {
            f.last_motion = Some(now);
        }
        if f.last_motion
            .is_none_or(|t| now.duration_since(t).as_millis() >= 40)
        {
            f.vx = 0.0;
            f.vy = 0.0;
            return (0.0, 0.0);
        }
        // Exponential smoothing (~20 ms tau, matching Darner's mnk.rs)
        let weight = 1.0 - (-dt / 0.020).exp();
        // Scale so `sensitivity = 1.0` maps ~2200 counts/sec to full stick deflection
        // (comfortable PC third-person feel; scales linearly with `sensitivity` in controls.ini).
        let scale = sens * 0.00045 / dt;
        let y_sign = if invert_y { 1.0 } else { -1.0 };
        let target_x = dx * scale;
        let target_y = dy * y_sign * scale;
        f.vx += weight * (target_x - f.vx);
        f.vy += weight * (target_y - f.vy);
        (f.vx, f.vy)
    };

    let length = vx.hypot(vy);
    if length <= 0.001 {
        return (0.0, 0.0);
    }
    // Darner radial deadzone clear (0.24 floor, linear to 1.0) preserving exact angle.
    let gain = (0.24 + 0.76 * length.min(1.0)) / length;
    ((vx * gain).clamp(-1.0, 1.0), (vy * gain).clamp(-1.0, 1.0))
}

/// A mouse button went down (its window message): held, and pressed since
/// the last poll, in one step.
fn mouse_down(bit: u32) {
    MOUSE_BUTTONS.fetch_or(bit | bit << PRESSED_SHIFT, Ordering::Relaxed);
}

/// The mouse buttons a poll sees: held now, or pressed since the last poll.
/// Reading them and taking the presses is one step, so a press the poll sees
/// held is taken with it and can't show again after its up.
fn polled_mouse_buttons(captured: bool) -> u32 {
    let state = MOUSE_BUTTONS.fetch_and(HELD, Ordering::Relaxed);
    if captured {
        (state | state >> PRESSED_SHIFT) & HELD
    } else {
        0
    }
}

/// One wheel notch (`WHEEL_DELTA`, 120) a press, and a poll with none
/// between two, so quick notches stay presses of their own instead of
/// merging into one long press. At most [`WHEEL_BACKLOG`] notches wait.
/// Up / away from the player is positive.
fn wheel_press() -> i32 {
    const NOTCH: i32 = 120;
    if WHEEL_GAP.swap(false, Ordering::Relaxed) {
        return 0;
    }
    let mut notch = 0;
    let _ = WHEEL_ACCUM.fetch_update(Ordering::Relaxed, Ordering::Relaxed, |acc| {
        notch = acc.clamp(-NOTCH, NOTCH);
        let most = WHEEL_BACKLOG * NOTCH;
        Some((acc - notch).clamp(-most, most))
    });
    WHEEL_GAP.store(notch != 0, Ordering::Relaxed);
    notch
}

/// Wheel notches kept for later presses: a quick spin's, not a long scroll's.
const WHEEL_BACKLOG: i32 = 8;

/// Whether a Windows Alt system chord (`Alt+Enter`, `Alt+Tab`, `Alt+F4`) is
/// currently held, so those keys do not leak into gameplay bindings.
fn is_alt_system_chord(keys: &[KeyState]) -> bool {
    key_held(keys, 0x12) && (key_held(keys, 0x0D) || key_held(keys, 0x09) || key_held(keys, 0x73))
}

/// Builds a `PadState` from PC Mouse & Keyboard when `LARP_CONTROLS=mnk` or mouse is captured.
pub(super) fn mnk_pad(keys: &[KeyState]) -> PadState {
    let cfg = load_config();
    let mb = polled_mouse_buttons(CAPTURED.load(Ordering::Relaxed));
    let wheel = wheel_press();
    let on = |vk: u8| -> f32 {
        match vk {
            0x01 => return if mb & MB_LEFT != 0 { 1.0 } else { 0.0 },
            0x02 => return if mb & MB_RIGHT != 0 { 1.0 } else { 0.0 },
            0x04 => return if mb & MB_MIDDLE != 0 { 1.0 } else { 0.0 },
            0x05 => return if mb & MB_X1 != 0 { 1.0 } else { 0.0 },
            0x06 => return if mb & MB_X2 != 0 { 1.0 } else { 0.0 },
            0x0E => return if wheel > 0 { 1.0 } else { 0.0 },
            0x0F => return if wheel < 0 { 1.0 } else { 0.0 },
            _ => {}
        }
        if matches!(vk, 0x09 | 0x0D | 0x12 | 0x73 | 0xA4 | 0xA5) && is_alt_system_chord(keys) {
            return 0.0;
        }
        if key_held(keys, vk) {
            1.0
        } else {
            0.0
        }
    };
    let on_any = |vks: &[u8]| -> f32 {
        if vks.iter().any(|&vk| on(vk) != 0.0) {
            1.0
        } else {
            0.0
        }
    };
    let is_bound = |vk: u8| -> bool {
        cfg.buttons.iter().any(|&(bvk, _)| bvk == vk)
            || cfg.left_trigger_vks.contains(&vk)
            || cfg.right_trigger_vks.contains(&vk)
            || cfg.move_up.contains(&vk)
            || cfg.move_down.contains(&vk)
            || cfg.move_left.contains(&vk)
            || cfg.move_right.contains(&vk)
    };

    let mut buttons = cfg
        .buttons
        .iter()
        .filter(|(vk, _)| on(*vk) != 0.0)
        .fold(0u32, |all, (_, bit)| all | bit);

    if mb & MB_MIDDLE != 0 && !is_bound(0x04) {
        buttons |= RIGHT_STICK;
    }
    if mb & MB_X1 != 0 && !is_bound(0x05) {
        buttons |= LEFT_SHOULDER;
    }
    if mb & MB_X2 != 0 && !is_bound(0x06) {
        buttons |= RIGHT_SHOULDER;
    }

    if wheel > 0 && !is_bound(0x0E) {
        buttons |= LEFT;
    } else if wheel < 0 && !is_bound(0x0F) {
        buttons |= RIGHT;
    }

    let mut left_trigger = if mb & MB_RIGHT != 0 && !is_bound(0x02) {
        1.0
    } else {
        on_any(&cfg.left_trigger_vks)
    };
    let mut right_trigger = if mb & MB_LEFT != 0 && !is_bound(0x01) {
        1.0
    } else {
        on_any(&cfg.right_trigger_vks)
    };

    let map = crate::mapmouse::pad();
    for (pressed, bit) in [
        (map.a, A),
        (map.b, B),
        (map.x, X),
        (map.left_shoulder, LEFT_SHOULDER),
        (map.right_shoulder, RIGHT_SHOULDER),
    ] {
        if pressed {
            buttons |= bit;
        }
    }
    if map.left_trigger {
        left_trigger = 1.0;
    }
    if map.right_trigger {
        right_trigger = 1.0;
    }

    let dx = RAW_DX.swap(0, Ordering::Relaxed) as f32;
    let dy = RAW_DY.swap(0, Ordering::Relaxed) as f32;
    let sens = f32::from_bits(SENS_BITS.load(Ordering::Relaxed)).max(0.01);
    let (mut rx, mut ry) = smooth_mouse_stick(dx, dy, sens, INVERT_Y.load(Ordering::Relaxed));

    // If vehicle auto-center is disabled, keep tiny deadzone-breaking nudge only when moving
    if !VEHICLE_AUTO_CENTER.load(Ordering::Relaxed) && rx.abs() < 0.02 && ry.abs() < 0.02 {
        // Leave stick neutral
    }

    // Keyboard arrow-style fallback for right stick (I/J/K/L) if mouse isn't moving
    if rx == 0.0 {
        rx = on(b'L') - on(b'J');
    }
    if ry == 0.0 {
        ry = on(b'I') - on(b'K');
    }

    PadState {
        buttons,
        left_trigger,
        right_trigger,
        left_x: on_any(&cfg.move_right) - on_any(&cfg.move_left),
        left_y: on_any(&cfg.move_up) - on_any(&cfg.move_down),
        right_x: rx,
        right_y: ry,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ks(vk: u8) -> KeyState {
        KeyState {
            virtual_key: vk,
            ..Default::default()
        }
    }

    #[test]
    fn ini_parses_with_utf8_bom_comments_and_sections() {
        let raw = "\u{FEFF}sensitivity = 2.5 ; fast\r\n[Controls]\r\njump = E # remap jump\r\nsprint = LSHIFT\r\n";
        let map = parse_ini_text(raw);
        assert_eq!(map.get("sensitivity").map(String::as_str), Some("2.5"));
        assert_eq!(map.get("jump").map(String::as_str), Some("E"));
        assert_eq!(map.get("sprint").map(String::as_str), Some("LSHIFT"));
    }

    #[test]
    fn modifier_vks_match_left_and_right_host_keys() {
        // Host reports VK_LSHIFT (0xA0), VK_RCONTROL (0xA3), VK_LMENU (0xA4)
        let keys = [ks(0xA0), ks(0xA3), ks(0xA4)];
        assert!(key_held(&keys, 0x10), "generic SHIFT must match VK_LSHIFT");
        assert!(key_held(&keys, 0xA0), "explicit LSHIFT must match VK_LSHIFT");
        assert!(!key_held(&keys, 0xA1), "explicit RSHIFT must not match VK_LSHIFT");
        assert!(key_held(&keys, 0x11), "generic CTRL must match VK_RCONTROL");
        assert!(key_held(&keys, 0x12), "generic ALT must match VK_LMENU");
    }

    #[test]
    fn parse_vk_supports_extended_keys() {
        assert_eq!(parse_vk("SHIFT"), Some(0x10));
        assert_eq!(parse_vk("LSHIFT"), Some(0xA0));
        assert_eq!(parse_vk("RCTRL"), Some(0xA3));
        assert_eq!(parse_vk("F5"), Some(0x74));
        assert_eq!(parse_vk("NUM0"), Some(0x60));
        assert_eq!(parse_vk("0x45"), Some(0x45));
    }
}
