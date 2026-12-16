//! Mouse and keyboard as one gamepad (`LARP_MNK=1`; off unless set).
//!
//! Ported from Darner (GPL-3.0, TrustNo1, git.gtahub.st/trustno1/Darner,
//! release v2026.12.04.01: `crates/darner-hle/src/modules/gameinput.rs` and
//! `mnk.rs`, `crates/darner-core/src/pad.rs`), so a player gets the same keys
//! and the same mouse as there:
//!
//! - the mouse turns the title's camera 1:1 (`crate::mousehook`): Windows raw
//!   input, no pointer speed or acceleration, `LARP_MOUSE_SENS` radians per
//!   count (default 0.0015) times the title's own zoom scale, `[` and `]` a
//!   step of 15% down and up while playing (logged, not saved),
//!   `LARP_MOUSE_INVERT_Y=1` turns up and down around;
//! - the mouse is captured (hidden, kept in the window) while the world is
//!   played, and let go on pause menus, the map, the F10 menu, the title's
//!   own menus, when the window loses focus, and with F6 (F6 again, or a
//!   click in the window, takes it back);
//! - the mouse buttons by seat: on foot, as a passenger and flying, left =
//!   RT (fire), right = LT (aim); driving, left = RB, right = LB; middle = R3
//!   everywhere;
//! - the keys: Darner's stand-in table (WASD move, I/J/K/L look, Z/C
//!   triggers, Space, R, Shift and Ctrl, the letters by where they are on
//!   the keyboard) plus `bindings.ini` (`LARP_MNK_BINDINGS`, Darner's file
//!   format; unset: `bindings.ini` in the package's folder or `bin\`, else
//!   Darner's own default): a key the file binds drives
//!   only what the file says. `LARP_BINDINGS_ONLY=1`: the file's keys alone.
//!   In the driver's seat W and S are throttle and brake (RT, LT);
//! - the weapon wheel: while it is open the mouse pushes the right stick
//!   toward where it moves (`LARP_WHEEL_SENS`, default 0.008).
//!
//! Left out from Darner: the world map's mouse cursor and drag, mouse hover
//! and clicks in the title's menus, mouse wheel bindings, the vehicle camera
//! auto-center bypass and the F1 settings rows. The keyboard keeps pressing
//! the pad when a host pad is in use as well.

use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicUsize, Ordering};
use std::sync::{LazyLock, Mutex, MutexGuard, PoisonError, RwLock};
use std::time::Instant;

use larp_core::pad::{PadControl, letter_in_layout};
use windows_sys::Win32::Foundation::{HWND, POINT, RECT};
use windows_sys::Win32::Graphics::Gdi::ClientToScreen;
use windows_sys::Win32::UI::WindowsAndMessaging as wm;

use super::{
    A, B, DOWN, KeyState, LEFT, LEFT_SHOULDER, LEFT_STICK, MENU, PadState, RIGHT, RIGHT_SHOULDER,
    RIGHT_STICK, UP, VIEW, X, Y,
};
use crate::mousehook::{self, VehicleSeat};

/// Default native camera sensitivity (radians per raw count) when `LARP_MOUSE_SENS` / `sensitivity = 1.0`.
/// ~0.0008 rad/count gives a comfortable ~25 cm / 360° feel at 800 DPI (~12.5 cm at 1600 DPI).
const DEFAULT_MOUSE_SENS: f32 = 0.0008;
const MIN_MOUSE_SENS: f32 = 0.00005;
const MAX_MOUSE_SENS: f32 = 0.015;
/// Values above this threshold are treated as user-facing multipliers (e.g. `1.0` from
/// the launcher or `controls.ini`), while smaller values remain raw radians per count.
const RAW_RAD_THRESHOLD: f32 = 0.05;
const DEFAULT_WHEEL_SENS: f32 = 0.008;
const WHEEL_DEADZONE: f32 = 0.28;
/// The key that lets the mouse go and takes it back (F8 to F10 are the layer's own).
pub(crate) const VK_TOGGLE: u32 = 0x75; // F6
pub(crate) const VK_SENS_DOWN: u32 = 0xDB; // [
pub(crate) const VK_SENS_UP: u32 = 0xDD; // ]

fn var_is(name: &str, value: &str) -> bool {
    std::env::var_os(name).is_some_and(|v| v == value)
}

fn var_f32(name: &str) -> Option<f32> {
    std::env::var(name)
        .ok()
        .and_then(|v| v.trim().parse::<f32>().ok())
        .filter(|v| v.is_finite())
}

/// Mouse and keyboard is on: `LARP_MNK=1` at the start, then the F10 menu's switch
/// ([`set_enabled`]).
static ON: LazyLock<std::sync::atomic::AtomicBool> =
    LazyLock::new(|| std::sync::atomic::AtomicBool::new(var_is("LARP_MNK", "1")));
/// The mouse may turn the camera while mouse and keyboard is on (`LARP_NATIVE_MOUSE=0` never).
static NATIVE_MOUSE_ALLOWED: LazyLock<bool> = LazyLock::new(|| !var_is("LARP_NATIVE_MOUSE", "0"));
static MOUSE_INVERT_Y: LazyLock<AtomicBool> = LazyLock::new(|| {
    if let Ok(v) = std::env::var("LARP_MOUSE_INVERT_Y").or_else(|_| std::env::var("DARNER_MOUSE_INVERT_Y")) {
        AtomicBool::new(v.trim() == "1" || v.trim().eq_ignore_ascii_case("true"))
    } else {
        AtomicBool::new(controls_ini_bool("invert_y").unwrap_or(false))
    }
});
static WHEEL_SCROLL_INVERT: LazyLock<AtomicBool> = LazyLock::new(|| {
    if let Ok(v) = std::env::var("LARP_WHEEL_SCROLL_INVERT")
        .or_else(|_| std::env::var("DARNER_WHEEL_SCROLL_INVERT"))
    {
        AtomicBool::new(v.trim() == "1" || v.trim().eq_ignore_ascii_case("true"))
    } else {
        AtomicBool::new(controls_ini_bool("wheel_invert").unwrap_or(false))
    }
});
static VEHICLE_AUTO_CENTER: LazyLock<AtomicBool> = LazyLock::new(|| {
    if let Ok(v) = std::env::var("LARP_VEHICLE_AUTO_CENTER")
        .or_else(|_| std::env::var("DARNER_VEHICLE_AUTO_CENTER"))
    {
        let t = v.trim();
        AtomicBool::new(!(t == "0" || t.eq_ignore_ascii_case("false")))
    } else {
        AtomicBool::new(controls_ini_auto_center().unwrap_or(true))
    }
});
static BINDINGS_ONLY: LazyLock<bool> = LazyLock::new(|| var_is("LARP_BINDINGS_ONLY", "1"));
fn resolve_mouse_sens(v: f32) -> f32 {
    let rad = if v > RAW_RAD_THRESHOLD {
        v * DEFAULT_MOUSE_SENS
    } else {
        v
    };
    rad.clamp(MIN_MOUSE_SENS, MAX_MOUSE_SENS)
}

fn controls_ini_value(keys: &[&str]) -> Option<String> {
    let mut candidates = Vec::new();
    if let Some(explicit) = std::env::var_os("LARP_CONTROLS_INI").filter(|p| !p.is_empty()) {
        candidates.push(std::path::PathBuf::from(explicit));
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(bin) = exe.parent() {
            if let Some(root) = bin.parent() {
                candidates.push(root.join("controls.ini"));
                candidates.push(root.join("data").join("7952987A").join("controls.ini"));
            }
            candidates.push(bin.join("controls.ini"));
        }
    }
    for path in candidates {
        let Ok(text) = std::fs::read_to_string(&path) else {
            continue;
        };
        let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
        for raw_line in text.lines() {
            let line = raw_line.split(['#', ';']).next().unwrap_or("").trim();
            let Some((k, v)) = line.split_once('=') else {
                continue;
            };
            let k = k.trim();
            if keys.iter().any(|want| k.eq_ignore_ascii_case(want)) {
                return Some(v.trim().to_owned());
            }
        }
        break;
    }
    None
}

fn controls_ini_sensitivity() -> Option<f32> {
    controls_ini_value(&["sensitivity", "mouse_sensitivity"])
        .and_then(|v| v.parse::<f32>().ok())
        .filter(|v| v.is_finite() && *v > 0.0)
}

fn controls_ini_bool(key: &str) -> Option<bool> {
    controls_ini_value(&[key])
        .map(|v| v == "1" || v.eq_ignore_ascii_case("true"))
}

fn controls_ini_auto_center() -> Option<bool> {
    controls_ini_value(&["vehicle_auto_center"])
        .map(|v| !(v == "0" || v.eq_ignore_ascii_case("false")))
}

static MOUSE_SENS_BITS: LazyLock<AtomicU32> = LazyLock::new(|| {
    let sens = var_f32("LARP_MOUSE_SENS")
        .filter(|&v| v > 0.0)
        .or_else(controls_ini_sensitivity)
        .map(resolve_mouse_sens)
        .unwrap_or(DEFAULT_MOUSE_SENS);
    AtomicU32::new(sens.to_bits())
});
static WHEEL_SENS: LazyLock<f32> = LazyLock::new(|| {
    var_f32("LARP_WHEEL_SENS")
        .unwrap_or(DEFAULT_WHEEL_SENS)
        .clamp(0.0005, 0.1)
});

/// Mouse and keyboard is on (`LARP_MNK=1`, or the F10 menu's switch).
pub fn enabled() -> bool {
    ON.load(Ordering::Relaxed)
}

/// The F10 menu's switch: mouse and keyboard on or off while the title runs. Off lets the
/// mouse go at once; the camera hook and the raw mouse input stay in place and only act
/// while it is on.
pub fn set_enabled(on: bool) {
    if ON.swap(on, Ordering::SeqCst) == on {
        return;
    }
    if !on {
        on_focus_lost();
    }
    tracing::info!(on, "mouse and keyboard: switched in the menu");
}

/// The mouse turns the camera (on with mouse and keyboard; `LARP_NATIVE_MOUSE=0` off).
pub fn native_mouse_enabled() -> bool {
    enabled() && *NATIVE_MOUSE_ALLOWED
}

/// Whether the camera hook and the raw mouse input are put in place at the start, so the
/// menu's switch can turn mouse and keyboard on later (`LARP_NATIVE_MOUSE=0`: not).
pub(crate) fn native_mouse_allowed() -> bool {
    *NATIVE_MOUSE_ALLOWED
}

pub fn mouse_sensitivity() -> f32 {
    f32::from_bits(MOUSE_SENS_BITS.load(Ordering::Relaxed))
}

pub fn mouse_invert_y() -> bool {
    MOUSE_INVERT_Y.load(Ordering::Relaxed)
}

/// Sensitivity times `factor` (`[`, `]`), within its bounds; logged.
pub fn adjust_mouse_sensitivity(factor: f32) -> f32 {
    let next = (mouse_sensitivity() * factor).clamp(MIN_MOUSE_SENS, MAX_MOUSE_SENS);
    MOUSE_SENS_BITS.store(next.to_bits(), Ordering::Relaxed);
    tracing::info!(
        sensitivity = format_args!("{next:.5}"),
        "mouse and keyboard: mouse sensitivity (LARP_MOUSE_SENS) now"
    );
    next
}

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

fn now_us() -> u64 {
    static START: LazyLock<Instant> = LazyLock::new(Instant::now);
    START.elapsed().as_micros() as u64
}

// ---------------------------------------------------------------------------
// Keys: Darner's stand-in table and `bindings.ini`.
// ---------------------------------------------------------------------------

const VK_ESCAPE: u8 = 0x1B;
const VK_TAB: u8 = 0x09;
const VK_RETURN: u8 = 0x0D;
const VK_BACK: u8 = 0x08;
const VK_UP: u8 = 0x26;
const VK_DOWN: u8 = 0x28;
const VK_LEFT: u8 = 0x25;
const VK_RIGHT: u8 = 0x27;

/// The stand-in pad's keys (Darner's table): key, button. The letters are
/// read by where they are on the keyboard ([`pad_key`]).
const FALLBACK_BUTTONS: [(u8, u32); 20] = [
    (VK_ESCAPE, MENU),
    (VK_TAB, VIEW),
    (VK_RETURN, A),
    (VK_BACK, B),
    (b'X', X),
    (b'Y', Y),
    (VK_UP, UP),
    (VK_DOWN, DOWN),
    (VK_LEFT, LEFT),
    (VK_RIGHT, RIGHT),
    (b'Q', LEFT_SHOULDER),
    (b'E', RIGHT_SHOULDER),
    (b'F', LEFT_STICK),
    (b'H', RIGHT_STICK),
    (0x20, A),           // Space
    (b'R', B),           // reload / back
    (0xA0, LEFT_STICK),  // LShift
    (0xA1, LEFT_STICK),  // RShift
    (0xA2, RIGHT_STICK), // LCtrl
    (0xA3, RIGHT_STICK), // RCtrl
];
const KEY_LT: u8 = b'Z';
const KEY_RT: u8 = b'C';
const KEY_MOVE_UP: u8 = b'W';
const KEY_MOVE_DOWN: u8 = b'S';
const KEY_MOVE_LEFT: u8 = b'A';
const KEY_MOVE_RIGHT: u8 = b'D';
const KEY_LOOK_UP: u8 = b'I';
const KEY_LOOK_DOWN: u8 = b'K';
const KEY_LOOK_LEFT: u8 = b'J';
const KEY_LOOK_RIGHT: u8 = b'L';

/// Where the table's letters are (scan code, set 1) and the letter a US
/// layout prints there: the same keys under the fingers on every layout.
const LETTER_POSITIONS: [(u32, u8); 17] = [
    (0x10, b'Q'),
    (0x11, b'W'),
    (0x12, b'E'),
    (0x13, b'R'),
    (0x15, b'Y'),
    (0x17, b'I'),
    (0x1E, b'A'),
    (0x1F, b'S'),
    (0x20, b'D'),
    (0x21, b'F'),
    (0x23, b'H'),
    (0x24, b'J'),
    (0x25, b'K'),
    (0x26, b'L'),
    (0x2C, b'Z'),
    (0x2D, b'X'),
    (0x2E, b'C'),
];

/// Which of the table's keys `key` is: a letter by its place, other keys by
/// their virtual key; 0 for a letter in none of the table's places.
fn pad_key(key: &KeyState) -> u8 {
    match LETTER_POSITIONS
        .iter()
        .find(|(scan, _)| *scan == key.scan_code)
    {
        Some(&(_, letter)) => letter,
        None if key.virtual_key.is_ascii_uppercase() => 0,
        None => key.virtual_key,
    }
}

/// Whether a held key is the one a binding names: the same key, or the left
/// or right one of a binding to plain Shift, Ctrl or Alt.
fn same_key(bound: u8, held: u8) -> bool {
    bound == held
        || matches!(
            (bound, held),
            (0x10, 0xA0 | 0xA1) | (0x11, 0xA2 | 0xA3) | (0x12, 0xA4 | 0xA5)
        )
}

const BUTTON_NAMES: &[(&str, u32)] = &[
    ("A", A),
    ("sprint", A),
    ("confirm", A),
    ("B", B),
    ("reload", B),
    ("cancel", B),
    ("X", X),
    ("jump", X),
    ("Y", Y),
    ("enter_vehicle", Y),
    ("LB", LEFT_SHOULDER),
    ("weapon_wheel", LEFT_SHOULDER),
    ("RB", RIGHT_SHOULDER),
    ("cover", RIGHT_SHOULDER),
    ("LS", LEFT_STICK),
    ("crouch", LEFT_STICK),
    ("RS", RIGHT_STICK),
    ("look_behind", RIGHT_STICK),
    ("Focus", LEFT_STICK | RIGHT_STICK),
    ("l3_r3", LEFT_STICK | RIGHT_STICK),
    ("l3r3", LEFT_STICK | RIGHT_STICK),
    ("special_ability", LEFT_STICK | RIGHT_STICK),
    ("Menu", MENU),
    ("start", MENU),
    ("pause", MENU),
    ("map", MENU),
    ("View", VIEW),
    ("back", VIEW),
    ("select", VIEW),
    ("DpadUp", UP),
    ("dpad_up", UP),
    ("DpadDown", DOWN),
    ("dpad_down", DOWN),
    ("DpadLeft", LEFT),
    ("dpad_left", LEFT),
    ("DpadRight", RIGHT),
    ("dpad_right", RIGHT),
    ("interact", RIGHT),
];
/// The triggers, the left stick's four ways, the right stick's.
const AXES: [&str; 10] = [
    "LT",
    "RT",
    "MoveLeft",
    "MoveRight",
    "MoveDown",
    "MoveUp",
    "LookLeft",
    "LookRight",
    "LookDown",
    "LookUp",
];

fn axis_index(name: &str) -> Option<usize> {
    if let Some(i) = AXES.iter().position(|s| s.eq_ignore_ascii_case(name)) {
        return Some(i);
    }
    match name.to_ascii_lowercase().as_str() {
        "aim_key" | "aim" => Some(0),
        "shoot_key" | "fire" => Some(1),
        "move_left" => Some(2),
        "move_right" => Some(3),
        "move_down" => Some(4),
        "move_up" => Some(5),
        "look_left" => Some(6),
        "look_right" => Some(7),
        "look_down" => Some(8),
        "look_up" => Some(9),
        _ => None,
    }
}

/// Darner's own `bindings.ini`, for when `LARP_MNK_BINDINGS` names none.
const DEFAULT_BINDINGS: &str = "\
Sensitivity = 0.135
MoveUp = W
MoveDown = S
MoveLeft = A
MoveRight = D
RT = Mouse1
LT = Mouse2
A = Shift, Enter
B = R, Backspace
X = Space
Y = F
LB = Tab
RB = Q
LS = Ctrl
RS = Mouse3
Focus = CapsLock
Menu = Esc
View = V
DpadUp = Up
DpadDown = Down
DpadLeft = Left
DpadRight = Right
";

struct Bindings {
    buttons: Vec<(u8, u32)>,
    axes: [Vec<u8>; 10],
}

fn key(name: &str) -> Option<u8> {
    let name = name.trim().to_ascii_uppercase();
    if name.len() == 1 && name.as_bytes()[0].is_ascii_alphanumeric() {
        return Some(name.as_bytes()[0]);
    }
    if let Some(hex) = name.strip_prefix("0X") {
        return u8::from_str_radix(hex, 16)
            .ok()
            .filter(|v| *v > 0 && *v < 255);
    }
    Some(match name.as_str() {
        // The mouse buttons are the seat's (see the module); the wheel is not
        // read. Both are accepted so Darner's file loads as it is.
        "MOUSE1" | "LMB" => 1,
        "MOUSE2" | "RMB" => 2,
        "MOUSE3" | "MMB" => 4,
        "MOUSE4" | "XBUTTON1" => 5,
        "MOUSE5" | "XBUTTON2" => 6,
        "WHEELUP" | "MWHEELUP" => 0x0E,
        "WHEELDOWN" | "MWHEELDOWN" => 0x0F,
        "BACKSPACE" | "BACK" => 8,
        "TAB" => 9,
        "ENTER" | "RETURN" => 13,
        "SHIFT" => 16,
        "LSHIFT" | "LEFT_SHIFT" | "LEFTSHIFT" => 0xA0,
        "RSHIFT" | "RIGHT_SHIFT" | "RIGHTSHIFT" => 0xA1,
        "CTRL" | "CONTROL" => 17,
        "LCTRL" | "LCONTROL" | "LEFT_CTRL" | "LEFTCTRL" => 0xA2,
        "RCTRL" | "RCONTROL" | "RIGHT_CTRL" | "RIGHTCTRL" => 0xA3,
        "ALT" | "MENU" => 18,
        "LALT" | "LMENU" | "LEFT_ALT" | "LEFTALT" => 0xA4,
        "RALT" | "RMENU" | "RIGHT_ALT" | "RIGHTALT" => 0xA5,
        "CAPSLOCK" | "CAPS" => 0x14,
        "ESC" | "ESCAPE" => 27,
        "SPACE" | "SPACEBAR" => 32,
        "PAGEUP" | "PGUP" => 0x21,
        "PAGEDOWN" | "PGDN" => 0x22,
        "END" => 0x23,
        "HOME" => 0x24,
        "LEFT" | "ARROW_LEFT" => 37,
        "UP" | "ARROW_UP" => 38,
        "RIGHT" | "ARROW_RIGHT" => 39,
        "DOWN" | "ARROW_DOWN" => 40,
        "INSERT" | "INS" => 0x2D,
        "DELETE" | "DEL" => 0x2E,
        "NUM0" | "NUMPAD0" => 0x60,
        "NUM1" | "NUMPAD1" => 0x61,
        "NUM2" | "NUMPAD2" => 0x62,
        "NUM3" | "NUMPAD3" => 0x63,
        "NUM4" | "NUMPAD4" => 0x64,
        "NUM5" | "NUMPAD5" => 0x65,
        "NUM6" | "NUMPAD6" => 0x66,
        "NUM7" | "NUMPAD7" => 0x67,
        "NUM8" | "NUMPAD8" => 0x68,
        "NUM9" | "NUMPAD9" => 0x69,
        "F1" => 0x70,
        "F2" => 0x71,
        "F3" => 0x72,
        "F4" => 0x73,
        "F5" => 0x74,
        "F6" => 0x75,
        "F7" => 0x76,
        "F8" => 0x77,
        "F9" => 0x78,
        "F10" => 0x79,
        "F11" => 0x7A,
        "F12" => 0x7B,
        "SEMICOLON" | ";" => 0xBA,
        "EQUALS" | "PLUS" | "=" => 0xBB,
        "COMMA" | "," => 0xBC,
        "MINUS" | "-" => 0xBD,
        "PERIOD" | "DOT" | "." => 0xBE,
        "SLASH" | "/" => 0xBF,
        "GRAVE" | "TILDE" | "`" => 0xC0,
        "LBRACKET" | "[" => 0xDB,
        "BACKSLASH" | "\\" => 0xDC,
        "RBRACKET" | "]" => 0xDD,
        "QUOTE" | "'" => 0xDE,
        _ => return None,
    })
}

fn parse(file: &str) -> Result<Bindings, String> {
    let mut b = Bindings {
        buttons: Vec::new(),
        axes: Default::default(),
    };
    // A byte-order mark (Notepad, PowerShell 5's `Set-Content -Encoding utf8`) is no binding.
    let file = file.strip_prefix('\u{feff}').unwrap_or(file);
    for (i, line) in file.lines().enumerate() {
        let line = line.split(['#', ';']).next().unwrap_or("").trim();
        if line.is_empty() || line.starts_with('[') {
            continue;
        }
        let err = || format!("line {}: {}", i + 1, line);
        let (out, input) = line.split_once('=').ok_or_else(err)?;
        let out = out.trim();
        // Scalar settings (not keybindings).
        if out.eq_ignore_ascii_case("Sensitivity")
            || out.eq_ignore_ascii_case("mouse_sensitivity")
            || out.eq_ignore_ascii_case("invert_y")
            || out.eq_ignore_ascii_case("mouse_invert_y")
            || out.eq_ignore_ascii_case("wheel_invert")
            || out.eq_ignore_ascii_case("wheel_sens")
            || out.eq_ignore_ascii_case("look_sensitivity")
            || out.eq_ignore_ascii_case("vehicle_auto_center")
        {
            continue;
        }
        if input.trim().is_empty() {
            continue;
        }
        let keys = input
            .split(',')
            .filter(|k| !k.trim().is_empty())
            .map(|k| key(k).ok_or_else(err))
            .collect::<Result<Vec<_>, _>>()?;
        if let Some((_, bit)) = BUTTON_NAMES
            .iter()
            .find(|(name, _)| name.eq_ignore_ascii_case(out))
        {
            b.buttons.extend(keys.into_iter().map(|k| (k, *bit)));
        } else {
            let index = axis_index(out).ok_or_else(err)?;
            b.axes[index].extend(keys);
        }
    }
    Ok(b)
}

fn default_binding_candidates(
    exe: Option<&std::path::Path>,
    cwd: Option<&std::path::Path>,
) -> Vec<std::path::PathBuf> {
    let mut candidates = Vec::new();
    if let Some(bin) = exe.and_then(|p| p.parent()) {
        if let Some(root) = bin.parent() {
            candidates.push(root.join("controls.ini"));
            candidates.push(root.join("data").join("7952987A").join("controls.ini"));
            candidates.push(root.join("bindings.ini"));
        }
        candidates.push(bin.join("controls.ini"));
        candidates.push(bin.join("bindings.ini"));
    }
    if let Some(cwd) = cwd {
        candidates.push(cwd.join("controls.ini"));
        candidates.push(cwd.join("bindings.ini"));
    }
    candidates
}

fn load_bindings_from_disk() -> Bindings {
    let explicit_path = std::env::var_os("LARP_MNK_BINDINGS")
        .filter(|p| !p.is_empty())
        .or_else(|| std::env::var_os("LARP_CONTROLS_INI").filter(|p| !p.is_empty()));
    let (from, text) = match explicit_path {
        Some(path) => match std::fs::read_to_string(&path) {
            Ok(text) => (path.to_string_lossy().into_owned(), text),
            Err(e) => {
                tracing::warn!(path = %path.to_string_lossy(), error = %e, "mouse and keyboard: bindings file not read, Darner's defaults used");
                ("the defaults".to_owned(), DEFAULT_BINDINGS.to_owned())
            }
        },
        // Unset: `controls.ini` / `bindings.ini` in package root, `data\7952987A\`, `bin\`, or cwd; else Darner's defaults.
        None => default_binding_candidates(
            std::env::current_exe().ok().as_deref(),
            std::env::current_dir().ok().as_deref(),
        )
        .into_iter()
        .find(|f| f.is_file())
        .and_then(|file| std::fs::read_to_string(&file).ok().map(|text| (file.display().to_string(), text)))
        .unwrap_or_else(|| ("the defaults".to_owned(), DEFAULT_BINDINGS.to_owned())),
    };
    match parse(&text) {
        Ok(b) => {
            tracing::info!(
                from,
                buttons = b.buttons.len(),
                bindings_only = *BINDINGS_ONLY,
                "mouse and keyboard: key bindings"
            );
            b
        }
        Err(e) => {
            tracing::warn!(
                from,
                error = e,
                "mouse and keyboard: a binding is wrong, Darner's defaults used"
            );
            parse(DEFAULT_BINDINGS).unwrap_or(Bindings {
                buttons: Vec::new(),
                axes: Default::default(),
            })
        }
    }
}

static BINDINGS: LazyLock<RwLock<Bindings>> = LazyLock::new(|| RwLock::new(load_bindings_from_disk()));

/// One editable M&K control binding row matching `SanLauncher.cs`'s `controls.ini` schema.
pub(crate) struct ControlBindDef {
    pub(crate) alias_key: &'static str,
    pub(crate) ini_key: &'static str,
    pub(crate) label: &'static str,
    pub(crate) default_primary: &'static str,
    pub(crate) default_secondary: &'static str,
}

pub(crate) const CONTROL_BINDS: &[ControlBindDef] = &[
    ControlBindDef { alias_key: "MoveUp", ini_key: "move_up", label: "Move Forward", default_primary: "W", default_secondary: "" },
    ControlBindDef { alias_key: "MoveDown", ini_key: "move_down", label: "Move Backward", default_primary: "S", default_secondary: "" },
    ControlBindDef { alias_key: "MoveLeft", ini_key: "move_left", label: "Move Left", default_primary: "A", default_secondary: "" },
    ControlBindDef { alias_key: "MoveRight", ini_key: "move_right", label: "Move Right", default_primary: "D", default_secondary: "" },
    ControlBindDef { alias_key: "LS", ini_key: "crouch", label: "Run", default_primary: "LCtrl", default_secondary: "" },
    ControlBindDef { alias_key: "A", ini_key: "sprint", label: "Jump / Climb", default_primary: "LShift", default_secondary: "Enter" },
    ControlBindDef { alias_key: "B", ini_key: "reload", label: "Crouch", default_primary: "R", default_secondary: "Backspace" },
    ControlBindDef { alias_key: "X", ini_key: "jump", label: "Melee", default_primary: "Space", default_secondary: "" },
    ControlBindDef { alias_key: "Y", ini_key: "enter_vehicle", label: "Interact", default_primary: "F", default_secondary: "" },
    ControlBindDef { alias_key: "LT", ini_key: "aim_key", label: "Aim / Interact", default_primary: "Mouse2", default_secondary: "Z" },
    ControlBindDef { alias_key: "RT", ini_key: "shoot_key", label: "Shoot", default_primary: "Mouse1", default_secondary: "X" },
    ControlBindDef { alias_key: "LB", ini_key: "weapon_wheel", label: "Holster", default_primary: "Tab", default_secondary: "Mouse4" },
    ControlBindDef { alias_key: "RB", ini_key: "cover", label: "Cover", default_primary: "Q", default_secondary: "Mouse5" },
    ControlBindDef { alias_key: "RS", ini_key: "look_behind", label: "Look Behind", default_primary: "Mouse3", default_secondary: "C" },
    ControlBindDef { alias_key: "Focus", ini_key: "focus", label: "Focus (L3 + R3)", default_primary: "CapsLock", default_secondary: "" },
    ControlBindDef { alias_key: "DpadUp", ini_key: "dpad_up", label: "Cellphone", default_primary: "Up", default_secondary: "" },
    ControlBindDef { alias_key: "DpadDown", ini_key: "dpad_down", label: "Objective / Minimap", default_primary: "Down", default_secondary: "" },
    ControlBindDef { alias_key: "DpadLeft", ini_key: "dpad_left", label: "Radio Controls", default_primary: "Left", default_secondary: "WheelUp" },
    ControlBindDef { alias_key: "DpadRight", ini_key: "dpad_right", label: "Detonate Explosives", default_primary: "Right", default_secondary: "WheelDown" },
    ControlBindDef { alias_key: "View", ini_key: "view", label: "Map", default_primary: "V", default_secondary: "M" },
    ControlBindDef { alias_key: "Menu", ini_key: "menu", label: "Pause", default_primary: "Esc", default_secondary: "P" },
];

pub(crate) const SENSITIVITY_PRESETS: &[&str] = &[
    "0.25", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0", "2.5", "3.0",
];

pub(crate) struct ControlActionRow {
    pub(crate) label: &'static str,
    pub(crate) bind_index: usize,
}

pub(crate) struct ControlCategoryDef {
    pub(crate) i18n_key: &'static str,
    pub(crate) name: &'static str,
    pub(crate) rows: &'static [ControlActionRow],
}

const BIND_MOVE_UP: usize = 0;
const BIND_MOVE_DOWN: usize = 1;
const BIND_MOVE_LEFT: usize = 2;
const BIND_MOVE_RIGHT: usize = 3;
const BIND_LS: usize = 4;
const BIND_A: usize = 5;
const BIND_B: usize = 6;
const BIND_X: usize = 7;
const BIND_Y: usize = 8;
const BIND_LT: usize = 9;
const BIND_RT: usize = 10;
const BIND_LB: usize = 11;
const BIND_RB: usize = 12;
const BIND_RS: usize = 13;
const BIND_FOCUS: usize = 14;
const BIND_DPAD_UP: usize = 15;
const BIND_DPAD_DOWN: usize = 16;
const BIND_DPAD_LEFT: usize = 17;
const BIND_DPAD_RIGHT: usize = 18;
const BIND_VIEW: usize = 19;
const BIND_MENU: usize = 20;

const ON_FOOT_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Move Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Move Backward", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Move Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Move Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Run", bind_index: BIND_LS },
    ControlActionRow { label: "Jump / Climb", bind_index: BIND_A },
    ControlActionRow { label: "Crouch", bind_index: BIND_B },
    ControlActionRow { label: "Melee", bind_index: BIND_X },
    ControlActionRow { label: "Interact", bind_index: BIND_Y },
    ControlActionRow { label: "Aim / Interact", bind_index: BIND_LT },
    ControlActionRow { label: "Shoot", bind_index: BIND_RT },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Cover", bind_index: BIND_RB },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Focus (L3 + R3)", bind_index: BIND_FOCUS },
    ControlActionRow { label: "Cellphone", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Radio Controls", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Objective / Minimap", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Detonate Explosives", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const AIMING_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Aim / Interact", bind_index: BIND_LT },
    ControlActionRow { label: "Shoot", bind_index: BIND_RT },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Cover", bind_index: BIND_RB },
    ControlActionRow { label: "Quick Swap Weapon", bind_index: BIND_Y },
    ControlActionRow { label: "Melee", bind_index: BIND_X },
    ControlActionRow { label: "Crouch", bind_index: BIND_B },
    ControlActionRow { label: "Run", bind_index: BIND_LS },
    ControlActionRow { label: "Zoom / Throw Path", bind_index: BIND_RS },
    ControlActionRow { label: "Focus (L3 + R3)", bind_index: BIND_FOCUS },
    ControlActionRow { label: "Zoom Scope In", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Switch Shoulder", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Zoom Scope Out", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Detonate Explosives", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const MELEE_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Move Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Move Backward", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Move Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Move Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Lock-On / Strafe", bind_index: BIND_LT },
    ControlActionRow { label: "Grapple", bind_index: BIND_RT },
    ControlActionRow { label: "Punch / Kick", bind_index: BIND_X },
    ControlActionRow { label: "Block / Dodge", bind_index: BIND_A },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const VEHICLES_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Turn Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Turn Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Pitch / Lean Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Pitch / Lean Back", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Accelerate", bind_index: BIND_RT },
    ControlActionRow { label: "Brake / Reverse", bind_index: BIND_LT },
    ControlActionRow { label: "Handbrake", bind_index: BIND_A },
    ControlActionRow { label: "Exit Vehicle", bind_index: BIND_Y },
    ControlActionRow { label: "Shoot", bind_index: BIND_RB },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Melee", bind_index: BIND_X },
    ControlActionRow { label: "Headlights", bind_index: BIND_B },
    ControlActionRow { label: "Horn / Nitrous", bind_index: BIND_LS },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Focus (L3 + R3)", bind_index: BIND_FOCUS },
    ControlActionRow { label: "Cellphone", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Indicate Left", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Objective / Minimap", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Indicate Right", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const AIRCRAFT_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Pitch Down", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Pitch Up", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Roll Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Roll Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Throttle Up", bind_index: BIND_RT },
    ControlActionRow { label: "Throttle Down", bind_index: BIND_LT },
    ControlActionRow { label: "Yaw Left", bind_index: BIND_X },
    ControlActionRow { label: "Yaw Right", bind_index: BIND_B },
    ControlActionRow { label: "Exit Vehicle", bind_index: BIND_Y },
    ControlActionRow { label: "Shoot", bind_index: BIND_RB },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Undercarriage", bind_index: BIND_LS },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Focus (L3 + R3)", bind_index: BIND_FOCUS },
    ControlActionRow { label: "Cellphone", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Radio Controls", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Objective / Minimap", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Partner Menu", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const BICYCLE_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Lean Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Lean Back", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Turn Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Turn Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Pedal / Move Forward", bind_index: BIND_RT },
    ControlActionRow { label: "Brake / Reverse", bind_index: BIND_LT },
    ControlActionRow { label: "Sprint", bind_index: BIND_A },
    ControlActionRow { label: "Bunnyhop", bind_index: BIND_B },
    ControlActionRow { label: "Dismount", bind_index: BIND_Y },
    ControlActionRow { label: "Shoot", bind_index: BIND_RB },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Melee", bind_index: BIND_X },
    ControlActionRow { label: "Bell", bind_index: BIND_LS },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Focus (L3 + R3)", bind_index: BIND_FOCUS },
    ControlActionRow { label: "Cellphone", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Objective / Minimap", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Partner Menu", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const SWIMMING_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Swim Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Swim Backward", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Swim Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Swim Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Swim Faster", bind_index: BIND_LS },
    ControlActionRow { label: "Dive", bind_index: BIND_RB },
    ControlActionRow { label: "Surface", bind_index: BIND_A },
    ControlActionRow { label: "Aim / Strafe", bind_index: BIND_LT },
    ControlActionRow { label: "Shoot", bind_index: BIND_RT },
    ControlActionRow { label: "Holster", bind_index: BIND_LB },
    ControlActionRow { label: "Melee", bind_index: BIND_X },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Radio Controls", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Objective / Minimap", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Partner Menu", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

const PARACHUTE_ROWS: &[ControlActionRow] = &[
    ControlActionRow { label: "Dive / Pitch Forward", bind_index: BIND_MOVE_UP },
    ControlActionRow { label: "Pull Back / Glide", bind_index: BIND_MOVE_DOWN },
    ControlActionRow { label: "Turn Left", bind_index: BIND_MOVE_LEFT },
    ControlActionRow { label: "Turn Right", bind_index: BIND_MOVE_RIGHT },
    ControlActionRow { label: "Open Parachute", bind_index: BIND_A },
    ControlActionRow { label: "Detach Parachute", bind_index: BIND_Y },
    ControlActionRow { label: "Brake Left", bind_index: BIND_LT },
    ControlActionRow { label: "Brake Right", bind_index: BIND_RT },
    ControlActionRow { label: "Shoot", bind_index: BIND_RB },
    ControlActionRow { label: "Loadout", bind_index: BIND_LB },
    ControlActionRow { label: "Look Behind", bind_index: BIND_RS },
    ControlActionRow { label: "Waink App", bind_index: BIND_DPAD_UP },
    ControlActionRow { label: "Radio Menu", bind_index: BIND_DPAD_LEFT },
    ControlActionRow { label: "Quick Navigation", bind_index: BIND_DPAD_DOWN },
    ControlActionRow { label: "Partner Menu", bind_index: BIND_DPAD_RIGHT },
    ControlActionRow { label: "Map", bind_index: BIND_VIEW },
    ControlActionRow { label: "Pause", bind_index: BIND_MENU },
];

pub(crate) const CONTROL_CATEGORIES: &[ControlCategoryDef] = &[
    ControlCategoryDef { i18n_key: "menu.controls.cat.on_foot", name: "On Foot", rows: ON_FOOT_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.aiming", name: "Aiming", rows: AIMING_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.melee", name: "Melee", rows: MELEE_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.vehicles", name: "Vehicles", rows: VEHICLES_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.aircraft", name: "Aircraft", rows: AIRCRAFT_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.bicycle", name: "Bicycle", rows: BICYCLE_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.swimming", name: "Swimming", rows: SWIMMING_ROWS },
    ControlCategoryDef { i18n_key: "menu.controls.cat.parachute", name: "Parachute", rows: PARACHUTE_ROWS },
];

fn controls_ini_target_path() -> Option<std::path::PathBuf> {
    if let Some(p) = std::env::var_os("LARP_MNK_BINDINGS").filter(|p| !p.is_empty()) {
        return Some(std::path::PathBuf::from(p));
    }
    if let Some(p) = std::env::var_os("LARP_CONTROLS_INI").filter(|p| !p.is_empty()) {
        return Some(std::path::PathBuf::from(p));
    }
    let exe = std::env::current_exe().ok();
    let cwd = std::env::current_dir().ok();
    let candidates = default_binding_candidates(exe.as_deref(), cwd.as_deref());
    if let Some(existing) = candidates.into_iter().find(|f| f.is_file()) {
        return Some(existing);
    }
    exe.as_deref()
        .and_then(|p| p.parent())
        .and_then(|bin| bin.parent())
        .map(|root| root.join("data").join("7952987A").join("controls.ini"))
}

fn read_controls_ini_lines(path: &std::path::Path) -> Vec<String> {
    if let Ok(text) = std::fs::read_to_string(path) {
        return text
            .trim_start_matches('\u{FEFF}')
            .lines()
            .map(str::to_owned)
            .collect();
    }
    let mut lines = vec![
        "; San AMD-Enhanced Keyboard & Mouse Controls".to_owned(),
        "sensitivity = 1.0".to_owned(),
        "invert_y = 0".to_owned(),
        "wheel_invert = 0".to_owned(),
        "vehicle_auto_center = 1".to_owned(),
    ];
    for def in CONTROL_BINDS {
        let val = format_bind_pair(def.default_primary, def.default_secondary);
        if !val.is_empty() {
            lines.push(format!("{} = {}", def.ini_key, val));
        }
    }
    lines
}

fn format_bind_pair(primary: &str, secondary: &str) -> String {
    let p = primary.trim();
    let s = secondary.trim();
    match (p.is_empty(), s.is_empty()) {
        (true, true) => String::new(),
        (false, true) => p.to_owned(),
        (true, false) => s.to_owned(),
        (false, false) => {
            if p.eq_ignore_ascii_case(s) {
                p.to_owned()
            } else {
                format!("{p}, {s}")
            }
        }
    }
}

fn split_bind_pair(raw: &str) -> (String, String) {
    let mut parts = raw.split(',').map(str::trim).filter(|s| !s.is_empty());
    let primary = parts.next().unwrap_or("").to_owned();
    let secondary = parts.next().unwrap_or("").to_owned();
    (primary, secondary)
}

fn read_bind_tokens(def: &ControlBindDef) -> (String, String) {
    let Some(path) = controls_ini_target_path() else {
        return (def.default_primary.to_owned(), def.default_secondary.to_owned());
    };
    let Ok(text) = std::fs::read_to_string(path) else {
        return (def.default_primary.to_owned(), def.default_secondary.to_owned());
    };
    let mut by_key: Vec<(&str, &str)> = Vec::new();
    for raw_line in text.trim_start_matches('\u{FEFF}').lines() {
        let clean = raw_line.split([';', '#']).next().unwrap_or("").trim();
        if clean.is_empty() || clean.starts_with('[') {
            continue;
        }
        if let Some((k, v)) = clean.split_once('=') {
            by_key.push((k.trim(), v.trim()));
        }
    }
    for want in [def.ini_key, def.alias_key] {
        if let Some((_, raw)) = by_key.iter().rev().find(|(k, _)| k.eq_ignore_ascii_case(want)) {
            return split_bind_pair(raw);
        }
    }
    (def.default_primary.to_owned(), def.default_secondary.to_owned())
}

fn set_flat_ini_line(lines: &mut Vec<String>, key: &str, value: &str) {
    let formatted = format!("{key} = {value}");
    for i in (0..lines.len()).rev() {
        let t = lines[i].trim();
        if t.is_empty() || t.starts_with(';') || t.starts_with('#') || t.starts_with('[') {
            continue;
        }
        if let Some((k, _)) = t.split_once('=')
            && k.trim().eq_ignore_ascii_case(key)
        {
            lines[i] = formatted;
            return;
        }
    }
    lines.push(formatted);
}

fn remove_flat_ini_line(lines: &mut Vec<String>, key: &str) {
    lines.retain(|raw| {
        let t = raw.trim();
        if t.is_empty() || t.starts_with(';') || t.starts_with('#') || t.starts_with('[') {
            return true;
        }
        t.split_once('=')
            .map(|(k, _)| !k.trim().eq_ignore_ascii_case(key))
            .unwrap_or(true)
    });
}

fn write_controls_ini_lines(path: &std::path::Path, lines: &[String]) {
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let mut text = lines.join("\r\n");
    text.push_str("\r\n");
    let tmp = path.with_extension("ini.new");
    if std::fs::write(&tmp, text.as_bytes()).is_ok() {
        if std::fs::rename(&tmp, path).is_ok() {
            return;
        }
        let _ = std::fs::remove_file(&tmp);
    }
    if let Err(e) = std::fs::write(path, text.as_bytes()) {
        tracing::warn!(path = %path.display(), error = %e, "controls.ini save failed");
    }
}

fn reload_mouse_settings_from_ini() {
    if let Some(sens) = controls_ini_sensitivity().map(resolve_mouse_sens) {
        MOUSE_SENS_BITS.store(sens.to_bits(), Ordering::Relaxed);
    }
    if let Some(inv_y) = controls_ini_bool("invert_y") {
        MOUSE_INVERT_Y.store(inv_y, Ordering::Relaxed);
    }
    if let Some(wheel_inv) = controls_ini_bool("wheel_invert") {
        WHEEL_SCROLL_INVERT.store(wheel_inv, Ordering::Relaxed);
    }
    if let Some(auto_center) = controls_ini_auto_center() {
        VEHICLE_AUTO_CENTER.store(auto_center, Ordering::Relaxed);
    }
}

fn reload_bindings_live() {
    *BINDINGS.write().unwrap_or_else(PoisonError::into_inner) = load_bindings_from_disk();
    reload_mouse_settings_from_ini();
    super::mouse::reload_config();
    larp_game::prompts::use_bound_keys(resolved_prompt_keys());
}

pub(crate) fn vk_to_ini_token(vk: u8) -> Option<String> {
    if matches!(vk, 0 | 0xFF) {
        return None;
    }
    Some(
        match vk {
            0x01 => "Mouse1",
            0x02 => "Mouse2",
            0x04 => "Mouse3",
            0x05 => "Mouse4",
            0x06 => "Mouse5",
            0x0E => "WheelUp",
            0x0F => "WheelDown",
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x10 => "Shift",
            0xA0 => "LShift",
            0xA1 => "RShift",
            0x11 => "Ctrl",
            0xA2 => "LCtrl",
            0xA3 => "RCtrl",
            0x12 => "Alt",
            0xA4 => "LAlt",
            0xA5 => "RAlt",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Insert",
            0x2E => "Delete",
            0x30..=0x39 | 0x41..=0x5A => return Some((vk as char).to_string()),
            0x60..=0x69 => return Some(format!("Num{}", vk - 0x60)),
            0x70..=0x7B => return Some(format!("F{}", vk - 0x70 + 1)),
            0xBA => "Semicolon",
            0xBB => "Equals",
            0xBC => "Comma",
            0xBD => "Minus",
            0xBE => "Period",
            0xBF => "Slash",
            0xC0 => "Grave",
            0xDB => "LBracket",
            0xDC => "Backslash",
            0xDD => "RBracket",
            0xDE => "Quote",
            _ => return Some(format!("0x{vk:02X}")),
        }
        .to_owned(),
    )
}

pub(crate) fn control_pair(index: usize) -> (String, String) {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return (String::new(), String::new());
    };
    read_bind_tokens(def)
}

pub(crate) fn format_slot_pair(primary: &str, secondary: &str) -> String {
    let p = primary.trim();
    let s = secondary.trim();
    let p_disp = if p.is_empty() { "--" } else { p };
    let s_disp = if s.is_empty() { "--" } else { s };
    format!("{p_disp} | {s_disp}")
}

pub(crate) fn control_pair_display(index: usize) -> String {
    let (p, s) = control_pair(index);
    format_slot_pair(&p, &s)
}

pub(crate) fn control_default_pair_display(index: usize) -> String {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return String::new();
    };
    format_slot_pair(def.default_primary, def.default_secondary)
}

pub(crate) fn set_control_slot(index: usize, secondary: bool, vk: u8) -> bool {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return false;
    };
    let Some(token) = vk_to_ini_token(vk) else {
        return false;
    };
    let Some(path) = controls_ini_target_path() else {
        return false;
    };
    let (mut primary, mut sec) = read_bind_tokens(def);
    if secondary {
        sec = token;
    } else {
        primary = token;
    }
    let combined = format_bind_pair(&primary, &sec);
    let mut lines = read_controls_ini_lines(&path);
    if !def.alias_key.eq_ignore_ascii_case(def.ini_key) {
        remove_flat_ini_line(&mut lines, def.alias_key);
    }
    set_flat_ini_line(&mut lines, def.ini_key, &combined);
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
    true
}

pub(crate) fn clear_control_slot(index: usize, secondary: bool) {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return;
    };
    let Some(path) = controls_ini_target_path() else {
        return;
    };
    let (mut primary, mut sec) = read_bind_tokens(def);
    if secondary {
        sec.clear();
    } else {
        primary.clear();
    }
    let combined = format_bind_pair(&primary, &sec);
    let mut lines = read_controls_ini_lines(&path);
    if !def.alias_key.eq_ignore_ascii_case(def.ini_key) {
        remove_flat_ini_line(&mut lines, def.alias_key);
    }
    set_flat_ini_line(&mut lines, def.ini_key, &combined);
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
}

pub(crate) fn reset_control_default(index: usize) {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return;
    };
    let Some(path) = controls_ini_target_path() else {
        return;
    };
    let mut lines = read_controls_ini_lines(&path);
    if !def.alias_key.eq_ignore_ascii_case(def.ini_key) {
        remove_flat_ini_line(&mut lines, def.alias_key);
    }
    let val = format_bind_pair(def.default_primary, def.default_secondary);
    set_flat_ini_line(&mut lines, def.ini_key, &val);
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
}

pub(crate) fn clear_control(index: usize) {
    let Some(def) = CONTROL_BINDS.get(index) else {
        return;
    };
    let Some(path) = controls_ini_target_path() else {
        return;
    };
    let mut lines = read_controls_ini_lines(&path);
    if !def.alias_key.eq_ignore_ascii_case(def.ini_key) {
        remove_flat_ini_line(&mut lines, def.alias_key);
    }
    set_flat_ini_line(&mut lines, def.ini_key, "");
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
}

pub(crate) fn mouse_sensitivity_setting() -> String {
    if let Some(v) = controls_ini_value(&["sensitivity", "mouse_sensitivity"]) {
        return v;
    }
    if let Some(v) = var_f32("LARP_MOUSE_SENS").filter(|&v| v > 0.0) {
        let formatted = format!("{v:.2}");
        let trimmed = formatted.trim_end_matches('0').trim_end_matches('.');
        if !trimmed.is_empty() {
            return trimmed.to_owned();
        }
    }
    "1.0".to_owned()
}

pub(crate) fn mouse_invert_y_setting() -> bool {
    controls_ini_bool("invert_y").unwrap_or_else(mouse_invert_y)
}

pub(crate) fn wheel_invert_setting() -> bool {
    controls_ini_bool("wheel_invert").unwrap_or_else(|| WHEEL_SCROLL_INVERT.load(Ordering::Relaxed))
}

pub(crate) fn vehicle_auto_center_setting() -> bool {
    controls_ini_auto_center().unwrap_or_else(|| VEHICLE_AUTO_CENTER.load(Ordering::Relaxed))
}

fn set_controls_ini_scalar(key: &str, alias_to_remove: Option<&str>, val: &str) {
    let Some(path) = controls_ini_target_path() else {
        return;
    };
    let mut lines = read_controls_ini_lines(&path);
    if let Some(alias) = alias_to_remove {
        remove_flat_ini_line(&mut lines, alias);
    }
    set_flat_ini_line(&mut lines, key, val);
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
}

pub(crate) fn set_mouse_sensitivity_str(val: &str) {
    set_controls_ini_scalar("sensitivity", Some("mouse_sensitivity"), val);
}

pub(crate) fn set_mouse_invert_y(on: bool) {
    set_controls_ini_scalar("invert_y", Some("mouse_invert_y"), if on { "1" } else { "0" });
}

pub(crate) fn set_wheel_invert(on: bool) {
    set_controls_ini_scalar("wheel_invert", None, if on { "1" } else { "0" });
}

pub(crate) fn set_vehicle_auto_center(on: bool) {
    set_controls_ini_scalar("vehicle_auto_center", None, if on { "1" } else { "0" });
}

pub(crate) fn reset_all_controls() {
    let Some(path) = controls_ini_target_path() else {
        return;
    };
    let mut lines = read_controls_ini_lines(&path);
    remove_flat_ini_line(&mut lines, "mouse_sensitivity");
    remove_flat_ini_line(&mut lines, "mouse_invert_y");
    set_flat_ini_line(&mut lines, "sensitivity", "1.0");
    set_flat_ini_line(&mut lines, "invert_y", "0");
    set_flat_ini_line(&mut lines, "wheel_invert", "0");
    set_flat_ini_line(&mut lines, "vehicle_auto_center", "1");
    for def in CONTROL_BINDS {
        if !def.alias_key.eq_ignore_ascii_case(def.ini_key) {
            remove_flat_ini_line(&mut lines, def.alias_key);
        }
        let val = format_bind_pair(def.default_primary, def.default_secondary);
        set_flat_ini_line(&mut lines, def.ini_key, &val);
    }
    write_controls_ini_lines(&path, &lines);
    reload_bindings_live();
}

/// Resolved prompt key bindings from `controls.ini` / `bindings.ini` (or defaults),
/// even when `LARP_PROMPTS=keys` is requested without `LARP_MNK=1`.
pub fn resolved_prompt_keys() -> Vec<(PadControl, Vec<u8>)> {
    let b = BINDINGS.read().unwrap_or_else(PoisonError::into_inner);
    bound_controls(&b)
}

/// The keys bound to each gamepad control, first choice first, for the keyboard
/// prompts (`larp_game::prompts::use_bound_keys`); `None` while mouse and keyboard
/// is off. The right stick is the mouse, so a look way without a key has none.
/// Ported from Darner (`mnk::prompt_keys`).
pub fn prompt_keys() -> Option<Vec<(PadControl, Vec<u8>)>> {
    enabled().then(resolved_prompt_keys)
}

/// [`prompt_keys`] for one set of bindings.
fn bound_controls(b: &Bindings) -> Vec<(PadControl, Vec<u8>)> {
    const BUTTON_CONTROLS: [(u32, PadControl); 14] = [
        (A, PadControl::A),
        (B, PadControl::B),
        (X, PadControl::X),
        (Y, PadControl::Y),
        (LEFT_SHOULDER, PadControl::LeftShoulder),
        (RIGHT_SHOULDER, PadControl::RightShoulder),
        (LEFT_STICK, PadControl::LeftStick),
        (RIGHT_STICK, PadControl::RightStick),
        (MENU, PadControl::Menu),
        (VIEW, PadControl::View),
        (UP, PadControl::Up),
        (DOWN, PadControl::Down),
        (LEFT, PadControl::Left),
        (RIGHT, PadControl::Right),
    ];
    // In `AXES`' order.
    const AXIS_CONTROLS: [PadControl; 10] = [
        PadControl::LeftTrigger,
        PadControl::RightTrigger,
        PadControl::LeftStickLeft,
        PadControl::LeftStickRight,
        PadControl::LeftStickDown,
        PadControl::LeftStickUp,
        PadControl::RightStickLeft,
        PadControl::RightStickRight,
        PadControl::RightStickDown,
        PadControl::RightStickUp,
    ];
    let buttons = BUTTON_CONTROLS.iter().map(|&(bit, control)| {
        let keys = b
            .buttons
            .iter()
            .filter(|&&(_, on)| on == bit)
            .map(|&(key, _)| key);
        (control, keys.collect())
    });
    let axes = AXIS_CONTROLS
        .iter()
        .zip(&b.axes)
        .enumerate()
        .filter(|(i, (_, keys))| *i < 6 || !keys.is_empty())
        .map(|(_, (&control, keys))| (control, keys.clone()));
    buttons.chain(axes).collect()
}

/// For the keyboard prompts: the letter the player's layout prints where the US
/// layout has each of A to Z (Z for W on AZERTY). From Darner.
pub fn printed_letters() -> [u8; 26] {
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        GetKeyboardLayout, MAPVK_VSC_TO_VK, MapVirtualKeyExW,
    };
    // SAFETY: plain queries of the calling thread's layout; no pointers.
    let layout = unsafe { GetKeyboardLayout(0) };
    std::array::from_fn(|i| {
        letter_in_layout(b'A' + i as u8, |scan| unsafe {
            MapVirtualKeyExW(scan, MAPVK_VSC_TO_VK, layout)
        })
    })
}

/// Whether a Windows Alt system chord (`Alt+Enter`, `Alt+Tab`, `Alt+F4`) is
/// currently held, so those keys do not leak into gameplay bindings.
fn is_alt_system_chord(keys: &[KeyState]) -> bool {
    keys.iter().any(|k| same_key(0x12, k.virtual_key))
        && keys
            .iter()
            .any(|k| matches!(k.virtual_key, 0x09 | 0x0D | 0x73))
}

fn vk_active(vk: u8, keys: &[KeyState], mouse_bits: u32, wheel: i32) -> bool {
    match vk {
        1 | 2 | 4 | 5 | 6 => (mouse_bits & (1u32 << vk)) != 0,
        0x0E => wheel > 0,
        0x0F => wheel < 0,
        _ => {
            if matches!(vk, 0x09 | 0x0D | 0x12 | 0x73 | 0xA4 | 0xA5) && is_alt_system_chord(keys) {
                return false;
            }
            keys.iter()
                .any(|k| pad_key(k) == vk || same_key(vk, k.virtual_key))
        }
    }
}

/// The pad from `bindings.ini` alone (`LARP_BINDINGS_ONLY=1`). Driving, MoveUp
/// and MoveDown also press the right and left triggers.
fn bound_only_pad(keys: &[KeyState], b: &Bindings, driving: bool, mouse_bits: u32, wheel: i32) -> PadState {
    let held = |vk: u8| vk_active(vk, keys, mouse_bits, wheel);
    let axis = |i: usize| -> f32 {
        if b.axes[i].iter().any(|&vk| held(vk)) {
            1.0
        } else {
            0.0
        }
    };
    let buttons = b
        .buttons
        .iter()
        .fold(0, |all, &(vk, bit)| if held(vk) { all | bit } else { all });
    let (lt, rt, left_x, up, down) = (axis(0), axis(1), axis(3) - axis(2), axis(5), axis(4));
    let (left_trigger, right_trigger, left_y) = if driving {
        (lt.max(down), rt.max(up), 0.0)
    } else {
        (lt, rt, up - down)
    };
    PadState {
        buttons,
        left_trigger,
        right_trigger,
        left_x,
        left_y,
        right_x: axis(7) - axis(6),
        right_y: axis(9) - axis(8),
    }
}

/// The keys' pad: the table, and the file's buttons and axes, a key the file
/// binds driving only that. Driving: MoveUp and MoveDown are the triggers,
/// Shift and Ctrl pitch (the table's stick clicks on them are off).
fn stand_in_pad_with(
    keys: &[KeyState],
    b: &Bindings,
    seat: VehicleSeat,
    mouse_bits: u32,
    wheel: i32,
) -> PadState {
    let driving = seat == VehicleSeat::Driver;
    if *BINDINGS_ONLY {
        return bound_only_pad(keys, b, driving, mouse_bits, wheel);
    }
    let alt_chord = is_alt_system_chord(keys);
    let on_key = |vk: u8| -> f32 {
        if alt_chord && matches!(vk, 0x09 | 0x0D | 0x12 | 0x73 | 0xA4 | 0xA5) {
            return 0.0;
        }
        if keys.iter().any(|k| pad_key(k) == vk) {
            1.0
        } else {
            0.0
        }
    };
    let rebound = |vk: u8| {
        b.buttons.iter().any(|&(key, _)| same_key(key, vk))
            || b.axes
                .iter()
                .any(|axis| axis.iter().any(|&key| same_key(key, vk)))
    };
    let on = |vk: u8| if rebound(vk) { 0.0 } else { on_key(vk) };
    let axis = |i: usize, fallback_vk: u8, skip_driver_mouse: bool| -> f32 {
        if !b.axes[i].is_empty() {
            if b.axes[i].iter().any(|&vk| {
                !(skip_driver_mouse && (vk == 1 || vk == 2))
                    && vk_active(vk, keys, mouse_bits, wheel)
            }) {
                1.0
            } else {
                0.0
            }
        } else {
            on(fallback_vk)
        }
    };
    let buttons = FALLBACK_BUTTONS
        .iter()
        .filter(|&&(vk, _)| {
            !(driving && matches!(vk, 0xA0..=0xA3)) && !rebound(vk) && on_key(vk) != 0.0
        })
        .fold(0, |all, (_, bit)| all | bit);
    let buttons = b.buttons.iter().fold(buttons, |all, &(vk, bit)| {
        if vk_active(vk, keys, mouse_bits, wheel) {
            all | bit
        } else {
            all
        }
    });
    let lt = axis(0, KEY_LT, driving);
    let rt = axis(1, KEY_RT, driving);
    let left = axis(2, KEY_MOVE_LEFT, false);
    let right = axis(3, KEY_MOVE_RIGHT, false);
    let down = axis(4, KEY_MOVE_DOWN, false);
    let up = axis(5, KEY_MOVE_UP, false);
    let (left_trigger, right_trigger, left_y) = if driving {
        (lt.max(down), rt.max(up), on_key(0xA0) - on_key(0xA2))
    } else {
        (lt, rt, up - down)
    };
    PadState {
        buttons,
        left_trigger,
        right_trigger,
        left_x: right - left,
        left_y,
        right_x: axis(7, KEY_LOOK_RIGHT, false) - axis(6, KEY_LOOK_LEFT, false),
        right_y: axis(9, KEY_LOOK_UP, false) - axis(8, KEY_LOOK_DOWN, false),
    }
}

#[cfg(test)]
fn stand_in_pad(keys: &[KeyState], seat: VehicleSeat) -> PadState {
    let b = BINDINGS.read().unwrap_or_else(PoisonError::into_inner);
    stand_in_pad_with(keys, &b, seat, 0, 0)
}

// ---------------------------------------------------------------------------
// The mouse.
// ---------------------------------------------------------------------------

static GAME_HWND: AtomicUsize = AtomicUsize::new(0);
static RAW_DX: AtomicI32 = AtomicI32::new(0);
static RAW_DY: AtomicI32 = AtomicI32::new(0);
static CAPTURED: AtomicBool = AtomicBool::new(false);
/// The player has not let the mouse go with F6.
static USER_WANTS: AtomicBool = AtomicBool::new(true);
/// The mouse buttons the window's messages have seen down (low 16 bits: held,
/// bit = virtual key 1, 2, 4, 5, 6; high 16 bits: pressed since last poll so
/// quick clicks during frame hitches are never dropped).
static LATCHED: AtomicU32 = AtomicU32::new(0);
const PRESSED_SHIFT: u32 = 16;
const HELD_MASK: u32 = (1 << PRESSED_SHIFT) - 1;
/// Buttons held when the mouse was taken: not given to the title until let go.
static SWALLOWED: AtomicU32 = AtomicU32::new(0);
static WHEEL_ACCUM: AtomicI32 = AtomicI32::new(0);
static WHEEL_GAP: AtomicBool = AtomicBool::new(false);
const WHEEL_BACKLOG: i32 = 8;
/// The block and time of the last delta handed out, and the delta: both of
/// the title's look cameras may ask within one frame.
static BLEND_LATCH: Mutex<(usize, u64, i32, i32)> = Mutex::new((0, 0, 0, 0));
/// The weapon wheel's stick, from the mouse, and whether the wheel was open.
static WHEEL: Mutex<(f32, f32, bool)> = Mutex::new((0.0, 0.0, false));

pub fn mouse_captured() -> bool {
    CAPTURED.load(Ordering::Relaxed)
}

/// The mouse's motion since the last call, for the look hook; repeated for
/// the second camera that asks within 1.5 ms.
pub fn take_mouse_delta_for_block(block: usize) -> (i32, i32) {
    if !mouse_captured() {
        RAW_DX.store(0, Ordering::Relaxed);
        RAW_DY.store(0, Ordering::Relaxed);
        return (0, 0);
    }
    let now = now_us();
    let mut latch = lock(&BLEND_LATCH);
    let (last_block, last_us, last_dx, last_dy) = *latch;
    if block != 0 && last_block != 0 && block != last_block && now.saturating_sub(last_us) < 1_500 {
        return (last_dx, last_dy);
    }
    let dx = RAW_DX.swap(0, Ordering::AcqRel);
    let dy = RAW_DY.swap(0, Ordering::AcqRel);
    *latch = (block, now, dx, dy);
    (dx, dy)
}

/// Asks for raw mouse input on the title's window (its own thread).
pub(crate) fn register_raw_mouse(hwnd: HWND) {
    use windows_sys::Win32::UI::Input::{RAWINPUTDEVICE, RegisterRawInputDevices};
    if !native_mouse_allowed() || hwnd.is_null() {
        return;
    }
    // SAFETY: a plain query.
    if !unsafe { wm::GetParent(hwnd) }.is_null() {
        return;
    }
    GAME_HWND.store(hwnd as usize, Ordering::Relaxed);
    let rid = RAWINPUTDEVICE {
        usUsagePage: 0x01,
        usUsage: 0x02,
        dwFlags: 0,
        hwndTarget: hwnd,
    };
    // SAFETY: one valid entry for `hwnd`.
    if unsafe { RegisterRawInputDevices(&rid, 1, size_of::<RAWINPUTDEVICE>() as u32) } == 0 {
        tracing::warn!(error = %std::io::Error::last_os_error(), "mouse and keyboard: RegisterRawInputDevices failed");
    } else {
        tracing::info!("mouse and keyboard: raw mouse input on the title's window");
    }
}

/// `WM_INPUT`: the mouse's motion, while captured.
pub(crate) fn on_raw_input(lparam: isize) {
    use windows_sys::Win32::UI::Input::{
        GetRawInputData, HRAWINPUT, MOUSE_MOVE_ABSOLUTE, RAWINPUT, RAWINPUTHEADER, RID_INPUT,
        RIM_TYPEMOUSE,
    };
    let mut buf = [0u64; 8];
    let mut size = size_of_val(&buf) as u32;
    // SAFETY: a buffer large enough for a mouse's `RAWINPUT` (48 bytes).
    let read = unsafe {
        GetRawInputData(
            lparam as HRAWINPUT,
            RID_INPUT,
            buf.as_mut_ptr().cast(),
            &mut size,
            size_of::<RAWINPUTHEADER>() as u32,
        )
    };
    if read == u32::MAX || (read as usize) < size_of::<RAWINPUTHEADER>() {
        return;
    }
    // SAFETY: 8-byte aligned, holds at least the header.
    let raw = unsafe { &*(buf.as_ptr() as *const RAWINPUT) };
    if raw.header.dwType != RIM_TYPEMOUSE {
        return;
    }
    // SAFETY: a mouse's data.
    let mouse = unsafe { &raw.data.mouse };
    // Absolute pointers (tablets, remote desktop) give positions, not motion: left out.
    if (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) == 0 {
        RAW_DX.fetch_add(mouse.lLastX, Ordering::Relaxed);
        RAW_DY.fetch_add(mouse.lLastY, Ordering::Relaxed);
    }
}

/// Keeps the cursor inside the window's client area (1 px in).
pub(crate) fn refresh_cursor_clip(hwnd: HWND) {
    if !mouse_captured() || hwnd.is_null() {
        return;
    }
    let mut rect = RECT::default();
    // SAFETY: plain queries on a live window.
    unsafe {
        if wm::GetClientRect(hwnd, &mut rect) == 0 {
            return;
        }
        let mut tl = POINT {
            x: rect.left,
            y: rect.top,
        };
        let mut br = POINT {
            x: rect.right,
            y: rect.bottom,
        };
        if ClientToScreen(hwnd, &mut tl) == 0 || ClientToScreen(hwnd, &mut br) == 0 {
            return;
        }
        if br.x - tl.x > 4 && br.y - tl.y > 4 {
            tl.x += 1;
            tl.y += 1;
            br.x -= 1;
            br.y -= 1;
        }
        wm::ClipCursor(&RECT {
            left: tl.x,
            top: tl.y,
            right: br.x,
            bottom: br.y,
        });
    }
}

/// Asks the window's thread to set its cursor again (hidden while captured).
fn notify_window_cursor(hwnd: HWND) {
    if hwnd.is_null() {
        return;
    }
    // SAFETY: a posted message to a window of ours.
    unsafe {
        wm::PostMessageW(
            hwnd,
            wm::WM_SETCURSOR,
            hwnd as usize,
            (wm::HTCLIENT as isize) | ((wm::WM_MOUSEMOVE as isize) << 16),
        );
    }
}

/// Takes the mouse or lets it go.
fn apply_capture(capture: bool) {
    let capture = capture && native_mouse_enabled();
    if CAPTURED.swap(capture, Ordering::SeqCst) == capture {
        return;
    }
    RAW_DX.store(0, Ordering::Relaxed);
    RAW_DY.store(0, Ordering::Relaxed);
    let hwnd = GAME_HWND.load(Ordering::Relaxed) as HWND;
    if capture {
        // Buttons already down (the click that took it) stay the player's own.
        SWALLOWED.store(LATCHED.load(Ordering::Relaxed) & HELD_MASK, Ordering::Relaxed);
        refresh_cursor_clip(hwnd);
        tracing::info!("mouse and keyboard: mouse captured");
    } else {
        SWALLOWED.store(0, Ordering::Relaxed);
        WHEEL_ACCUM.store(0, Ordering::Relaxed);
        WHEEL_GAP.store(false, Ordering::Relaxed);
        // SAFETY: lets the cursor go.
        unsafe { wm::ClipCursor(std::ptr::null()) };
        tracing::info!(
            cause = mousehook::menu_or_paused_cause(),
            "mouse and keyboard: mouse let go"
        );
    }
    notify_window_cursor(hwnd);
}

fn focused() -> bool {
    let hwnd = GAME_HWND.load(Ordering::Relaxed);
    // SAFETY: a plain query.
    hwnd != 0 && unsafe { wm::GetForegroundWindow() } as usize == hwnd
}

/// Lets go of the mouse capture (used when the world map opens).
pub(crate) fn release_capture() {
    apply_capture(false);
}

/// The window's mouse button messages (the title's thread). Returns true
/// for a click the title is not to see: the one that takes the mouse back.
pub(crate) fn on_button(message: u32, wparam: usize) -> bool {
    let (bit, down) = match message {
        wm::WM_LBUTTONDOWN => (1 << 1, true),
        wm::WM_LBUTTONUP => (1 << 1, false),
        wm::WM_RBUTTONDOWN => (1 << 2, true),
        wm::WM_RBUTTONUP => (1 << 2, false),
        wm::WM_MBUTTONDOWN => (1 << 4, true),
        wm::WM_MBUTTONUP => (1 << 4, false),
        wm::WM_XBUTTONDOWN | wm::WM_XBUTTONUP => {
            let hi = (wparam >> 16) as u16;
            let bit = match hi {
                1 => 1 << 5,
                2 => 1 << 6,
                _ => return false,
            };
            (bit, message == wm::WM_XBUTTONDOWN)
        }
        _ => return false,
    };
    if down {
        LATCHED.fetch_or(bit | (bit << PRESSED_SHIFT), Ordering::Relaxed);
    } else {
        LATCHED.fetch_and(!bit, Ordering::Relaxed);
        SWALLOWED.fetch_and(!bit, Ordering::Relaxed);
    }
    // A left click in the window while the player let the mouse go takes it back.
    if message == wm::WM_LBUTTONDOWN && !mouse_captured() && !USER_WANTS.load(Ordering::Relaxed) {
        USER_WANTS.store(true, Ordering::Relaxed);
        return true;
    }
    false
}

/// `WM_MOUSEWHEEL`: accumulates vertical wheel notches while captured.
pub(crate) fn on_wheel(wparam: usize) {
    if !mouse_captured() {
        return;
    }
    let delta = ((wparam >> 16) as u16) as i16;
    let signed = if WHEEL_SCROLL_INVERT.load(Ordering::Relaxed) {
        -i32::from(delta)
    } else {
        i32::from(delta)
    };
    WHEEL_ACCUM.fetch_add(signed, Ordering::Relaxed);
}

fn polled_mouse_bits() -> u32 {
    let state = LATCHED.fetch_and(HELD_MASK, Ordering::Relaxed);
    if !mouse_captured() {
        return 0;
    }
    let swallowed = SWALLOWED.load(Ordering::Relaxed) & HELD_MASK;
    ((state | (state >> PRESSED_SHIFT)) & HELD_MASK) & !swallowed
}

fn wheel_press() -> i32 {
    const NOTCH: i32 = 120;
    if !mouse_captured() {
        WHEEL_ACCUM.store(0, Ordering::Relaxed);
        WHEEL_GAP.store(false, Ordering::Relaxed);
        return 0;
    }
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

/// The window lost the focus: no button-up messages are coming.
pub(crate) fn on_focus_lost() {
    LATCHED.store(0, Ordering::Relaxed);
    WHEEL_ACCUM.store(0, Ordering::Relaxed);
    WHEEL_GAP.store(false, Ordering::Relaxed);
    apply_capture(false);
}

/// F6: let the mouse go, or take it back.
pub(crate) fn toggle_capture() {
    let wants = !USER_WANTS.load(Ordering::Relaxed);
    USER_WANTS.store(wants, Ordering::Relaxed);
    tracing::info!(wants, "mouse and keyboard: F6");
}

/// The mouse buttons as the pad, by seat, and the weapon wheel's stick.
fn mouse_pad(seat: VehicleSeat, b: &Bindings, held: u32) -> PadState {
    let mut pad = PadState::default();
    let wheel = mouse_captured() && mousehook::is_radial_wheel_active();
    {
        let mut w = lock(&WHEEL);
        if wheel {
            let (dx, dy) = (
                RAW_DX.swap(0, Ordering::AcqRel),
                RAW_DY.swap(0, Ordering::AcqRel),
            );
            let (mut x, mut y) = (w.0 + dx as f32 * *WHEEL_SENS, w.1 - dy as f32 * *WHEEL_SENS);
            let len = (x * x + y * y).sqrt();
            if len > 1.0 {
                (x, y) = (x / len, y / len);
            }
            *w = (x, y, true);
            if len >= WHEEL_DEADZONE {
                // Pushed all the way toward the sector.
                (pad.right_x, pad.right_y) = (x / len, y / len);
            }
        } else if w.2 {
            // The wheel closed: what the mouse did on it does not turn the camera.
            *w = (0.0, 0.0, false);
            RAW_DX.store(0, Ordering::Relaxed);
            RAW_DY.store(0, Ordering::Relaxed);
        }
    }
    if !mouse_captured() {
        return pad;
    }
    let custom_bound = |vk: u8, default_axis: Option<usize>, default_btn: Option<u32>| -> bool {
        b.buttons
            .iter()
            .any(|&(k, bit)| k == vk && Some(bit) != default_btn)
            || b.axes
                .iter()
                .enumerate()
                .any(|(i, keys)| Some(i) != default_axis && keys.contains(&vk))
    };
    let (lmb, rmb, mmb) = (held & (1 << 1) != 0, held & (1 << 2) != 0, held & (1 << 4) != 0);
    if mmb && !custom_bound(4, None, Some(RIGHT_STICK)) {
        pad.buttons |= RIGHT_STICK;
    }
    let use_lmb = lmb && !custom_bound(1, Some(1), None);
    let use_rmb = rmb && !custom_bound(2, Some(0), None);
    if seat == VehicleSeat::Driver {
        if !wheel {
            if use_rmb {
                pad.buttons |= LEFT_SHOULDER;
            }
            if use_lmb {
                pad.buttons |= RIGHT_SHOULDER;
            }
        }
    } else {
        pad.left_trigger = if use_rmb { 1.0 } else { 0.0 };
        pad.right_trigger = if use_lmb { 1.0 } else { 0.0 };
    }
    pad
}

/// One poll's stand-in pad from the keys and the mouse; also takes the mouse
/// or lets it go for what is on the screen.
pub(super) fn pad(keys: &[KeyState]) -> PadState {
    let map_capture_release =
        crate::mapmouse::is_map_active() && !crate::mapmouse::wheel_only();
    let in_menu =
        mousehook::is_menu_or_paused() || crate::settings::is_open() || map_capture_release;
    apply_capture(USER_WANTS.load(Ordering::Relaxed) && focused() && !in_menu);
    let seat = mousehook::vehicle_seat();
    let b = BINDINGS.read().unwrap_or_else(PoisonError::into_inner);
    let mouse_bits = polled_mouse_bits();
    let wheel = wheel_press();
    let k = stand_in_pad_with(keys, &b, seat, mouse_bits, wheel);
    let m = mouse_pad(seat, &b, mouse_bits);
    drop(b);
    let map = crate::mapmouse::pad();
    let further = |a: f32, b: f32| if b.abs() > a.abs() { b } else { a };
    let mut buttons = k.buttons | m.buttons;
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
    let left_trigger = if map.left_trigger {
        1.0
    } else {
        further(k.left_trigger, m.left_trigger)
    };
    let right_trigger = if map.right_trigger {
        1.0
    } else {
        further(k.right_trigger, m.right_trigger)
    };
    PadState {
        buttons,
        left_trigger,
        right_trigger,
        left_x: k.left_x,
        left_y: k.left_y,
        right_x: further(k.right_x, m.right_x),
        right_y: further(k.right_y, m.right_y),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bindings_with_a_byte_order_mark_are_read() {
        let with = format!("\u{feff}{DEFAULT_BINDINGS}");
        let a = parse(&with).expect("read with a byte-order mark");
        let b = parse(DEFAULT_BINDINGS).expect("the defaults");
        assert_eq!(a.buttons.len(), b.buttons.len());
    }

    fn held(vks: &[u8]) -> Vec<KeyState> {
        vks.iter()
            .map(|&vk| KeyState {
                virtual_key: vk,
                ..Default::default()
            })
            .collect()
    }

    #[test]
    fn darners_default_file_parses() {
        let b = parse(DEFAULT_BINDINGS).unwrap();
        assert!(b.buttons.contains(&(0x20, X)));
        assert_eq!(b.axes[5], vec![b'W']);
    }

    #[test]
    fn a_bound_key_drives_only_its_binding() {
        // Space is A in the table and X in the file: X alone.
        let pad = stand_in_pad(&held(&[0x20]), VehicleSeat::None);
        assert_eq!(pad.buttons, X);
    }

    #[test]
    fn driving_w_is_the_throttle() {
        let w = [KeyState {
            scan_code: 0x11,
            virtual_key: b'W',
            ..Default::default()
        }];
        let on_foot = stand_in_pad(&w, VehicleSeat::None);
        assert_eq!((on_foot.left_y, on_foot.right_trigger), (1.0, 0.0));
        let driving = stand_in_pad(&w, VehicleSeat::Driver);
        assert_eq!((driving.left_y, driving.right_trigger), (0.0, 1.0));
    }

    #[test]
    fn mouse_buttons_wheel_and_custom_axes_dispatch_in_stand_in_pad() {
        let b = parse(
            "LB = Tab, Mouse4\n\
             RB = Q, Mouse5\n\
             DpadLeft = Left, WheelUp\n\
             DpadRight = Right, WheelDown\n\
             RT = Mouse1, X\n\
             LT = Mouse2, Z\n\
             MoveUp = W\n",
        )
        .unwrap();
        let pad_x1 = stand_in_pad_with(&[], &b, VehicleSeat::None, 1 << 5, 0);
        assert_eq!(pad_x1.buttons, LEFT_SHOULDER);
        let pad_x2 = stand_in_pad_with(&[], &b, VehicleSeat::None, 1 << 6, 0);
        assert_eq!(pad_x2.buttons, RIGHT_SHOULDER);
        let pad_wu = stand_in_pad_with(&[], &b, VehicleSeat::None, 0, 120);
        assert_eq!(pad_wu.buttons, LEFT);
        let pad_wd = stand_in_pad_with(&[], &b, VehicleSeat::None, 0, -120);
        assert_eq!(pad_wd.buttons, RIGHT);
        let pad_rt_key = stand_in_pad_with(&held(&[b'X']), &b, VehicleSeat::None, 0, 0);
        assert_eq!((pad_rt_key.right_trigger, pad_rt_key.buttons), (1.0, 0));
        // Alt+Tab must not leak Tab (LB) into gameplay.
        let pad_alt_tab = stand_in_pad_with(&held(&[0xA4, 0x09]), &b, VehicleSeat::None, 0, 0);
        assert_eq!(pad_alt_tab.buttons, 0);
    }

    #[test]
    fn focus_chord_sets_left_and_right_stick_simultaneously() {
        let b = parse("Focus = CapsLock\n").unwrap();
        let pad = stand_in_pad_with(&held(&[0x14]), &b, VehicleSeat::None, 0, 0);
        assert_eq!(pad.buttons, LEFT_STICK | RIGHT_STICK);

        let b_only = bound_only_pad(&held(&[0x14]), &b, false, 0, 0);
        assert_eq!(b_only.buttons, LEFT_STICK | RIGHT_STICK);

        let driving = stand_in_pad_with(&held(&[0x14]), &b, VehicleSeat::Driver, 0, 0);
        assert_eq!(driving.buttons, LEFT_STICK | RIGHT_STICK);
    }

    #[test]
    fn custom_controls_ini_keybinds_resolve_for_key_cap_prompts() {
        let ini = "\
; Managed by San AMD-Enhanced Launcher
sensitivity = 1.25
invert_y = 0
wheel_invert = 0
vehicle_auto_center = 1
move_up = E
move_down = D
move_left = S
move_right = F
crouch = C
sprint = Space
reload = CapsLock
jump = G
enter_vehicle = V
aim_key = Mouse2, F1
shoot_key = Mouse1, X
weapon_wheel = Q, Mouse4
cover = LBracket, Mouse5
look_behind = Mouse3
focus = Tab
";
        let parsed = parse(ini).expect("parse SanLauncher controls.ini");
        let resolved = bound_controls(&parsed);
        let keys_for = |want: PadControl| -> &[u8] {
            resolved
                .iter()
                .find(|(c, _)| *c == want)
                .map(|(_, v)| v.as_slice())
                .unwrap_or(&[])
        };
        assert_eq!(keys_for(PadControl::A), &[0x20]); // Space
        assert_eq!(keys_for(PadControl::B), &[0x14]); // CapsLock
        assert_eq!(keys_for(PadControl::X), &[b'G']);
        assert_eq!(keys_for(PadControl::Y), &[b'V']);
        assert_eq!(keys_for(PadControl::LeftStick), &[b'C']);
        assert_eq!(keys_for(PadControl::LeftTrigger), &[0x02, 0x70]); // Mouse2, F1
        assert_eq!(keys_for(PadControl::RightShoulder), &[0xDB, 0x06]); // LBracket, Mouse5
        assert_eq!(keys_for(PadControl::LeftStickUp), &[b'E']);
        assert_eq!(keys_for(PadControl::LeftStickDown), &[b'D']);

        let exe = std::path::Path::new(r"C:\Games\Llama-Runtime\bin\larp.exe");
        let cwd = std::path::Path::new(r"C:\Games\Llama-Runtime");
        let candidates = default_binding_candidates(Some(exe), Some(cwd));
        assert_eq!(
            candidates[0],
            std::path::PathBuf::from(r"C:\Games\Llama-Runtime\controls.ini")
        );
        assert_eq!(
            candidates[1],
            std::path::PathBuf::from(r"C:\Games\Llama-Runtime\data\7952987A\controls.ini")
        );
    }

    #[test]
    fn control_categories_match_launcher_counts_and_valid_indices() {
        let expected_counts = [21usize, 16, 10, 21, 20, 20, 17, 17];
        assert_eq!(CONTROL_CATEGORIES.len(), expected_counts.len());
        for (cat, expected) in CONTROL_CATEGORIES.iter().zip(expected_counts) {
            assert_eq!(cat.rows.len(), expected, "row count mismatch for {}", cat.name);
            for row in cat.rows {
                assert!(
                    row.bind_index < CONTROL_BINDS.len(),
                    "invalid bind_index {} in {}::{}",
                    row.bind_index,
                    cat.name,
                    row.label
                );
            }
        }
    }
}
