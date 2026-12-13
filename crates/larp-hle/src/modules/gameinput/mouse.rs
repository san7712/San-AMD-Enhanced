//! Full Mouse & Keyboard support for `larp` (`LARP_CONTROLS=auto|mnk|pad`).
//!
//! - Raw Input (`WM_INPUT`) mouse look mapped smoothly to the right analog stick
//! - Mouse buttons: LMB = Right Trigger (Shoot/Gas), RMB = Left Trigger (Aim/Brake),
//!   MMB = Right Stick Click, XButton1 = LB, XButton2 = RB
//! - Scroll wheel (`WM_MOUSEWHEEL`) for weapon/radio cycling (`LARP_WHEEL_SENS`, `LARP_WHEEL_SCROLL_INVERT`)
//! - Classic PC keybinds by default (`profile = classic`), including contextual driving,
//!   aircraft pilot keys, walking, Focus/Special and mouse puzzle dragging
//! - Customizable `controls.ini` beside `larp`; `profile = modern` restores the previous layout
//! - Auto cursor capture on window click (when in `mnk` mode or no controller used),
//!   auto release on focus loss, `F10` menu open, or `Alt+Tab`

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::Instant;

use super::{
    A, B, DOWN, KeyState, LEFT, LEFT_SHOULDER, LEFT_STICK, MENU, PadState, RIGHT, RIGHT_SHOULDER,
    RIGHT_STICK, UP, VIEW, X, Y,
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
static MOUSE_BUTTONS: AtomicU32 = AtomicU32::new(0);
static CAPTURED: AtomicBool = AtomicBool::new(false);
static REGISTERED: AtomicBool = AtomicBool::new(false);
static SENS_BITS: AtomicU32 = AtomicU32::new(0);
static INVERT_Y: AtomicBool = AtomicBool::new(false);
static WHEEL_INVERT: AtomicBool = AtomicBool::new(false);
static VEHICLE_AUTO_CENTER: AtomicBool = AtomicBool::new(true);
static KEYBOARD_DRIVING: AtomicBool = AtomicBool::new(false);
static FLIGHT_MOUSE: AtomicBool = AtomicBool::new(false);
static WALK_SCALE_BITS: AtomicU32 = AtomicU32::new(0);
static DRAG_RANGE_BITS: AtomicU32 = AtomicU32::new(0);

const MB_LEFT: u32 = 1 << 0;
const MB_RIGHT: u32 = 1 << 1;
const MB_MIDDLE: u32 = 1 << 2;
const MB_X1: u32 = 1 << 3;
const MB_X2: u32 = 1 << 4;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Profile {
    Classic,
    Modern,
}

#[derive(Clone, Default)]
struct FlightBinds {
    throttle_up: Vec<u8>,
    throttle_down: Vec<u8>,
    yaw_left: Vec<u8>,
    yaw_right: Vec<u8>,
    pitch_down: Vec<u8>,
    pitch_up: Vec<u8>,
    roll_left: Vec<u8>,
    roll_right: Vec<u8>,
    fire: Vec<u8>,
    gear: Vec<u8>,
}

impl FlightBinds {
    fn any(&self) -> bool {
        [
            &self.throttle_up,
            &self.throttle_down,
            &self.yaw_left,
            &self.yaw_right,
            &self.pitch_down,
            &self.pitch_up,
            &self.roll_left,
            &self.roll_right,
            &self.fire,
            &self.gear,
        ]
        .iter()
        .any(|v| !v.is_empty())
    }

    fn claims(&self, vk: u8) -> bool {
        [
            &self.throttle_up,
            &self.throttle_down,
            &self.yaw_left,
            &self.yaw_right,
            &self.pitch_down,
            &self.pitch_up,
            &self.roll_left,
            &self.roll_right,
            &self.fire,
            &self.gear,
        ]
        .iter()
        .any(|v| v.contains(&vk))
    }
}

const BINDING_KEY_NAMES: &[&str] = &[
    "menu",
    "start",
    "pause",
    "view",
    "back",
    "select",
    "map",
    "a",
    "sprint",
    "confirm",
    "x",
    "jump",
    "b",
    "reload",
    "cancel",
    "y",
    "enter_vehicle",
    "interact",
    "lb",
    "weapon_wheel",
    "rb",
    "cover",
    "ls",
    "crouch",
    "rs",
    "look_behind",
    "dpadup",
    "dpad_up",
    "dpaddown",
    "dpad_down",
    "dpadleft",
    "dpad_left",
    "dpadright",
    "dpad_right",
    "lt",
    "aim_key",
    "rt",
    "shoot_key",
    "moveup",
    "move_up",
    "movedown",
    "move_down",
    "moveleft",
    "move_left",
    "moveright",
    "move_right",
    "right_stick_up",
    "right_stick_down",
    "right_stick_left",
    "right_stick_right",
    "walk",
    "focus",
    "handbrake",
    "right_stick_mouse",
    "horn",
    "radio_wheel",
    "headlights",
    "left_stick_drag",
    "right_stick_drag",
    "flight_throttle_up",
    "flightthrottleup",
    "flight_throttle_down",
    "flightthrottledown",
    "flight_yaw_left",
    "flightyawleft",
    "flight_yaw_right",
    "flightyawright",
    "flight_pitch_down",
    "flightpitchdown",
    "flight_pitch_up",
    "flightpitchup",
    "flight_roll_left",
    "flightrollleft",
    "flight_roll_right",
    "flightrollright",
    "flight_fire",
    "flightfire",
    "flight_gear",
    "flightgear",
];

#[derive(Clone)]
struct Bindings {
    // Map of virtual key code -> button bit
    buttons: Vec<(u8, u32)>,
    left_trigger_vks: Vec<u8>,
    right_trigger_vks: Vec<u8>,
    move_up: Vec<u8>,
    move_down: Vec<u8>,
    move_left: Vec<u8>,
    move_right: Vec<u8>,
    right_stick_up: Vec<u8>,
    right_stick_down: Vec<u8>,
    right_stick_left: Vec<u8>,
    right_stick_right: Vec<u8>,
    walk_vks: Vec<u8>,
    focus_vks: Vec<u8>,
    handbrake_vk: u8,
    right_stick_mouse_vk: u8,
    horn_vks: Vec<u8>,
    radio_vks: Vec<u8>,
    headlights_vks: Vec<u8>,
    left_drag_vks: Vec<u8>,
    right_drag_vks: Vec<u8>,
    flight: FlightBinds,
    keyboard_driving: bool,
    wheel_phone_back: bool,
    walk_scale: f32,
    stick_drag_range: f32,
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
        "MOUSE1" | "LMB" | "LEFTMOUSE" => Some(0x01),
        "MOUSE2" | "RMB" | "RIGHTMOUSE" => Some(0x02),
        "MOUSE3" | "MMB" => Some(0x04),
        "MOUSE4" | "XBUTTON1" => Some(0x05),
        "MOUSE5" | "XBUTTON2" => Some(0x06),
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
        "NUMMULTIPLY" | "NUMPADMULTIPLY" | "NUM*" => Some(0x6A),
        "NUMADD" | "NUMPADADD" | "NUMPLUS" | "NUM+" => Some(0x6B),
        "NUMSUBTRACT" | "NUMPADSUBTRACT" | "NUMMINUS" | "NUM-" => Some(0x6D),
        "NUMDECIMAL" | "NUMPADDECIMAL" | "NUM." => Some(0x6E),
        "NUMDIVIDE" | "NUMPADDIVIDE" | "NUM/" => Some(0x6F),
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
        0x10 => keys
            .iter()
            .any(|k| matches!(k.virtual_key, 0x10 | 0xA0 | 0xA1)),
        0x11 => keys
            .iter()
            .any(|k| matches!(k.virtual_key, 0x11 | 0xA2 | 0xA3)),
        0x12 => keys
            .iter()
            .any(|k| matches!(k.virtual_key, 0x12 | 0xA4 | 0xA5)),
        _ => keys.iter().any(|k| k.virtual_key == vk),
    }
}

fn on_off(value: &str) -> bool {
    matches!(
        value.trim().to_ascii_lowercase().as_str(),
        "1" | "true" | "on" | "yes"
    )
}

fn parse_key_list(raw: &str) -> Vec<u8> {
    if raw.trim().eq_ignore_ascii_case("none") {
        return Vec::new();
    }
    raw.split(',')
        .filter_map(|part| parse_vk(part.trim()))
        .collect()
}

fn env_flag(larp: &str, darner: &str) -> Option<bool> {
    std::env::var(larp)
        .or_else(|_| std::env::var(darner))
        .ok()
        .map(|v| on_off(&v))
}

fn infer_profile(custom: &HashMap<String, String>) -> Profile {
    let has_binding_override = BINDING_KEY_NAMES
        .iter()
        .any(|key| custom.contains_key(*key));
    match custom.get("profile").map(|v| v.trim().to_ascii_lowercase()) {
        Some(v) if v == "modern" || v == "custom" => Profile::Modern,
        Some(v) if v == "classic" => Profile::Classic,
        None if has_binding_override => Profile::Modern,
        _ => Profile::Classic,
    }
}

fn load_config() -> &'static Bindings {
    static CONFIG: OnceLock<Bindings> = OnceLock::new();
    CONFIG.get_or_init(|| {
        let mut sens = std::env::var("LARP_MOUSE_SENS")
            .or_else(|_| std::env::var("DARNER_MOUSE_SENS"))
            .ok()
            .and_then(|s| s.trim().parse::<f32>().ok())
            .filter(|v| v.is_finite() && *v > 0.05)
            .unwrap_or(1.0);
        let mut invert_y = std::env::var("LARP_MOUSE_INVERT_Y")
            .or_else(|_| std::env::var("DARNER_MOUSE_INVERT_Y"))
            .is_ok_and(|v| v.trim() == "1");
        let mut wheel_inv = std::env::var("LARP_WHEEL_SCROLL_INVERT")
            .or_else(|_| std::env::var("DARNER_WHEEL_SCROLL_INVERT"))
            .is_ok_and(|v| v.trim() == "1");
        let mut auto_center = std::env::var("LARP_VEHICLE_AUTO_CENTER")
            .or_else(|_| std::env::var("DARNER_VEHICLE_AUTO_CENTER"))
            .map_or(true, |v| v.trim() != "0");
        let env_keyboard_driving = env_flag("LARP_KEYBOARD_DRIVING", "DARNER_KEYBOARD_DRIVING");
        let env_flight_mouse = env_flag("LARP_FLIGHT_MOUSE", "DARNER_FLIGHT_MOUSE");
        let mut walk_scale = std::env::var("LARP_WALK_SCALE")
            .ok()
            .and_then(|v| v.trim().parse::<f32>().ok())
            .filter(|v| v.is_finite())
            .unwrap_or(0.4)
            .clamp(0.1, 0.95);
        let mut stick_drag_range = std::env::var("LARP_STICK_DRAG_RANGE")
            .ok()
            .and_then(|v| v.trim().parse::<f32>().ok())
            .filter(|v| v.is_finite())
            .unwrap_or(400.0)
            .clamp(50.0, 5000.0);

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

        if let Some(v) = custom
            .get("sensitivity")
            .or_else(|| custom.get("mouse_sensitivity"))
            .and_then(|s| s.parse::<f32>().ok())
        {
            if v.is_finite() && v >= 0.01 {
                sens = v;
            }
        }
        if let Some(v) = custom.get("invert_y") {
            invert_y = on_off(v);
        }
        if let Some(v) = custom.get("wheel_invert") {
            wheel_inv = on_off(v);
        }
        if let Some(v) = custom.get("vehicle_auto_center") {
            auto_center = on_off(v);
        }
        if let Some(v) = custom.get("walk_scale").and_then(|s| s.parse::<f32>().ok()) {
            if v.is_finite() {
                walk_scale = v.clamp(0.1, 0.95);
            }
        }
        if let Some(v) = custom
            .get("stick_drag_range")
            .and_then(|s| s.parse::<f32>().ok())
        {
            if v.is_finite() {
                stick_drag_range = v.clamp(50.0, 5000.0);
            }
        }

        // As upstream does: a file with only non-binding options (or no file) is
        // Classic PC, while an existing bindings file without `profile` keeps the
        // previous Enhanced/Modern base instead of unexpectedly hybridizing it.
        let profile = infer_profile(&custom);
        let classic = profile == Profile::Classic;
        let keyboard_driving = custom
            .get("keyboard_driving")
            .map(|v| on_off(v))
            .or(env_keyboard_driving)
            .unwrap_or(classic);
        let flight_mouse = custom
            .get("flight_mouse")
            .map(|v| on_off(v))
            .or(env_flight_mouse)
            .unwrap_or(false);
        let wheel_phone_back = custom
            .get("wheel_phone_back")
            .map(|v| on_off(v))
            .unwrap_or(true);

        SENS_BITS.store(sens.to_bits(), Ordering::Relaxed);
        INVERT_Y.store(invert_y, Ordering::Relaxed);
        WHEEL_INVERT.store(wheel_inv, Ordering::Relaxed);
        VEHICLE_AUTO_CENTER.store(auto_center, Ordering::Relaxed);
        KEYBOARD_DRIVING.store(keyboard_driving, Ordering::Relaxed);
        FLIGHT_MOUSE.store(flight_mouse, Ordering::Relaxed);
        WALK_SCALE_BITS.store(walk_scale.to_bits(), Ordering::Relaxed);
        DRAG_RANGE_BITS.store(stick_drag_range.to_bits(), Ordering::Relaxed);

        // Values are the Classic PC preset first and the previous Enhanced
        // layout second. An explicit controls.ini key always wins. `none`
        // really unbinds; comma-separated alternatives are supported.
        let key_for = |names: &[&str], classic_default: &str, modern_default: &str| -> Vec<u8> {
            for &name in names {
                if let Some(raw) = custom.get(name) {
                    return parse_key_list(raw);
                }
            }
            parse_key_list(if classic {
                classic_default
            } else {
                modern_default
            })
        };

        // Supports both larp controls.ini names (sprint, jump, enter_vehicle, ...)
        // and Darner bindings.ini names (A, X, Y, B, LB, RB, LS, RS, Menu, View, DpadUp, MoveUp, ...).
        // The larp names refer to emulated pad buttons: `sprint` sends A, `jump` X,
        // `crouch` L3 and `reload` B, however the action is labelled in the game.
        let mut buttons: Vec<(u8, u32)> = Vec::new();
        let mut push_bind =
            |names: &[&str], classic_default: &str, modern_default: &str, bit: u32| {
                for vk in key_for(names, classic_default, modern_default) {
                    buttons.push((vk, bit));
                }
            };
        push_bind(&["menu", "start"], "ESC", "ESC", MENU);
        push_bind(&["pause"], "P", "P", MENU);
        push_bind(&["view", "back", "select"], "V, M", "V", VIEW);
        push_bind(&["map"], "none", "M", MENU);
        push_bind(&["a", "sprint"], "SPACE", "SHIFT", A);
        push_bind(&["confirm"], "ENTER", "ENTER", A);
        push_bind(&["x", "jump"], "B", "SPACE", X);
        push_bind(&["b", "reload"], "CTRL", "R", B);
        push_bind(&["cancel"], "BACKSPACE", "BACKSPACE", B);
        push_bind(&["y", "enter_vehicle"], "F, E", "F", Y);
        push_bind(&["interact"], "none", "E", RIGHT);
        push_bind(&["lb", "weapon_wheel"], "TAB", "TAB", LEFT_SHOULDER);
        push_bind(&["rb", "cover"], "Q, MOUSE3", "Q", RIGHT_SHOULDER);
        push_bind(&["ls", "crouch"], "SHIFT", "CTRL", LEFT_STICK);
        push_bind(&["rs", "look_behind"], "C", "C", RIGHT_STICK);
        push_bind(&["dpadup", "dpad_up"], "UP, T", "UP", UP);
        push_bind(&["dpaddown", "dpad_down"], "DOWN", "DOWN", DOWN);
        push_bind(&["dpadleft", "dpad_left"], "LEFT", "LEFT", LEFT);
        push_bind(&["dpadright", "dpad_right"], "RIGHT", "RIGHT", RIGHT);
        if !classic {
            buttons.push((b'1', UP));
            buttons.push((b'2', DOWN));
            buttons.push((b'3', LEFT));
            buttons.push((b'4', RIGHT));
        }

        let first_key = |names: &[&str], classic_default: &str, modern_default: &str| -> u8 {
            key_for(names, classic_default, modern_default)
                .into_iter()
                .next()
                .unwrap_or(0)
        };
        let flight = FlightBinds {
            throttle_up: key_for(
                &["flight_throttle_up", "flightthrottleup"],
                "W, NUMADD",
                "none",
            ),
            throttle_down: key_for(
                &["flight_throttle_down", "flightthrottledown"],
                "S, NUMSUBTRACT",
                "none",
            ),
            yaw_left: key_for(&["flight_yaw_left", "flightyawleft"], "A, NUM7", "none"),
            yaw_right: key_for(&["flight_yaw_right", "flightyawright"], "D, NUM9", "none"),
            pitch_down: key_for(&["flight_pitch_down", "flightpitchdown"], "NUM8, I", "none"),
            pitch_up: key_for(&["flight_pitch_up", "flightpitchup"], "NUM5, K", "none"),
            roll_left: key_for(&["flight_roll_left", "flightrollleft"], "NUM4, J", "none"),
            roll_right: key_for(&["flight_roll_right", "flightrollright"], "NUM6, L", "none"),
            fire: key_for(&["flight_fire", "flightfire"], "SPACE, NUM0", "none"),
            gear: key_for(&["flight_gear", "flightgear"], "G", "none"),
        };

        tracing::info!(
            sensitivity = sens,
            invert_y,
            wheel_invert = wheel_inv,
            profile = if classic { "classic" } else { "modern/custom" },
            keyboard_driving,
            flight_keys = flight.any(),
            binds = buttons.len(),
            "mouse & keyboard config ready"
        );

        Bindings {
            buttons,
            left_trigger_vks: key_for(&["lt", "aim_key"], "Z", "Z"),
            right_trigger_vks: key_for(&["rt", "shoot_key"], "X", "X"),
            move_up: key_for(&["moveup", "move_up"], "W", "W"),
            move_down: key_for(&["movedown", "move_down"], "S", "S"),
            move_left: key_for(&["moveleft", "move_left"], "A", "A"),
            move_right: key_for(&["moveright", "move_right"], "D", "D"),
            right_stick_up: key_for(&["right_stick_up"], "I", "I"),
            right_stick_down: key_for(&["right_stick_down"], "K", "K"),
            right_stick_left: key_for(&["right_stick_left"], "J", "J"),
            right_stick_right: key_for(&["right_stick_right"], "L", "L"),
            walk_vks: key_for(&["walk"], "G", "none"),
            focus_vks: key_for(&["focus"], "CAPSLOCK", "CAPSLOCK"),
            handbrake_vk: first_key(&["handbrake"], "SPACE", "SPACE"),
            right_stick_mouse_vk: first_key(&["right_stick_mouse"], "ALT", "ALT"),
            horn_vks: key_for(&["horn"], "G", "none"),
            radio_vks: key_for(&["radio_wheel"], "Q", "none"),
            headlights_vks: key_for(&["headlights"], "H", "none"),
            left_drag_vks: key_for(&["left_stick_drag"], "MOUSE4", "none"),
            right_drag_vks: key_for(&["right_stick_drag"], "R, MOUSE5", "none"),
            flight,
            keyboard_driving,
            wheel_phone_back,
            walk_scale,
            stick_drag_range,
        }
    })
}

/// The keys mouse & keyboard binds to each gamepad control, first choice
/// first: what the key-cap prompts show. Right-stick directions list only
/// their keyboard fallback keys; mouse look itself has no key-cap label.
pub fn bound_keys() -> Vec<(larp_core::pad::PadControl, Vec<u8>)> {
    let cfg = load_config();
    bound_keys_of(cfg)
}

fn bound_keys_of(cfg: &Bindings) -> Vec<(larp_core::pad::PadControl, Vec<u8>)> {
    use larp_core::pad::PadControl as C;

    let keys = |bit: u32| -> Vec<u8> {
        let mut found = Vec::new();
        for &(vk, bound) in &cfg.buttons {
            if bound == bit && !found.contains(&vk) {
                found.push(vk);
            }
        }
        found
    };
    let then = |mut first: Vec<u8>, more: &[u8]| -> Vec<u8> {
        for &vk in more {
            if vk != 0 && !first.contains(&vk) {
                first.push(vk);
            }
        }
        first
    };
    let then_unclaimed_mouse = |first: Vec<u8>, vk: u8| -> Vec<u8> {
        if mouse_claimed(cfg, vk, false, false) {
            first
        } else {
            then(first, &[vk])
        }
    };
    let trigger_keys = |vks: &[u8], hard_vk: u8| -> Vec<u8> {
        let first = if vks.iter().any(|&vk| is_mouse_vk(vk)) {
            Vec::new()
        } else {
            vec![hard_vk]
        };
        then(first, vks)
    };

    vec![
        (C::Menu, keys(MENU)),
        (C::View, keys(VIEW)),
        (C::A, keys(A)),
        (C::B, keys(B)),
        (C::X, keys(X)),
        (C::Y, keys(Y)),
        (C::Up, keys(UP)),
        (C::Down, keys(DOWN)),
        (C::Left, keys(LEFT)),
        (C::Right, keys(RIGHT)),
        (
            C::LeftShoulder,
            then_unclaimed_mouse(keys(LEFT_SHOULDER), 0x05),
        ),
        (
            C::RightShoulder,
            then_unclaimed_mouse(keys(RIGHT_SHOULDER), 0x06),
        ),
        (C::LeftStick, keys(LEFT_STICK)),
        (C::RightStick, then_unclaimed_mouse(keys(RIGHT_STICK), 0x04)),
        (C::LeftTrigger, trigger_keys(&cfg.left_trigger_vks, 0x02)),
        (C::RightTrigger, trigger_keys(&cfg.right_trigger_vks, 0x01)),
        (C::LeftStickUp, cfg.move_up.clone()),
        (C::LeftStickDown, cfg.move_down.clone()),
        (C::LeftStickLeft, cfg.move_left.clone()),
        (C::LeftStickRight, cfg.move_right.clone()),
        (C::RightStickUp, cfg.right_stick_up.clone()),
        (C::RightStickDown, cfg.right_stick_down.clone()),
        (C::RightStickLeft, cfg.right_stick_left.clone()),
        (C::RightStickRight, cfg.right_stick_right.clone()),
    ]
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
    let _ = load_config();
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
                let mut tl = windows_sys::Win32::Foundation::POINT {
                    x: rc.left,
                    y: rc.top,
                };
                let mut br = windows_sys::Win32::Foundation::POINT {
                    x: rc.right,
                    y: rc.bottom,
                };
                ClientToScreen(hwnd, &mut tl);
                ClientToScreen(hwnd, &mut br);
                let clip = RECT {
                    left: tl.x,
                    top: tl.y,
                    right: br.x,
                    bottom: br.y,
                };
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
        return false;
    }
    if !REGISTERED.load(Ordering::Relaxed) {
        register_raw_mouse(hwnd);
    }

    match message {
        wm::WM_KILLFOCUS => {
            set_capture(hwnd, false);
            false
        }
        wm::WM_ACTIVATE => {
            if (wparam & 0xFFFF) == 0 {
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
            MOUSE_BUTTONS.fetch_or(MB_LEFT, Ordering::Relaxed);
            false
        }
        wm::WM_LBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_LEFT, Ordering::Relaxed);
            false
        }
        wm::WM_RBUTTONDOWN => {
            MOUSE_BUTTONS.fetch_or(MB_RIGHT, Ordering::Relaxed);
            false
        }
        wm::WM_RBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_RIGHT, Ordering::Relaxed);
            false
        }
        wm::WM_MBUTTONDOWN => {
            MOUSE_BUTTONS.fetch_or(MB_MIDDLE, Ordering::Relaxed);
            false
        }
        wm::WM_MBUTTONUP => {
            MOUSE_BUTTONS.fetch_and(!MB_MIDDLE, Ordering::Relaxed);
            false
        }
        wm::WM_XBUTTONDOWN => {
            let hi = (wparam >> 16) as u16;
            if hi == 1 {
                MOUSE_BUTTONS.fetch_or(MB_X1, Ordering::Relaxed);
            } else if hi == 2 {
                MOUSE_BUTTONS.fetch_or(MB_X2, Ordering::Relaxed);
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
            if wparam == 0x79
            /* VK_F10 */
            {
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
        // Scale so `sensitivity = 1.0` maps ~800 counts/sec to full stick deflection
        // (responsive PC-like feel; scales linearly with `sensitivity` in controls.ini).
        let scale = sens * 0.00125 / dt;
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

fn mouse_bit_for_vk(vk: u8) -> Option<u32> {
    match vk {
        0x01 => Some(MB_LEFT),
        0x02 => Some(MB_RIGHT),
        0x04 => Some(MB_MIDDLE),
        0x05 => Some(MB_X1),
        0x06 => Some(MB_X2),
        _ => None,
    }
}

fn bound_vk_held(keys: &[KeyState], mb: u32, vk: u8) -> bool {
    if let Some(bit) = mouse_bit_for_vk(vk) {
        mb & bit != 0
    } else {
        key_held(keys, vk)
    }
}

fn any_bound_vk_held(keys: &[KeyState], mb: u32, vks: &[u8]) -> bool {
    vks.iter().any(|&vk| bound_vk_held(keys, mb, vk))
}

fn held_f32(keys: &[KeyState], mb: u32, vks: &[u8]) -> f32 {
    if any_bound_vk_held(keys, mb, vks) {
        1.0
    } else {
        0.0
    }
}

fn is_move_vk(cfg: &Bindings, vk: u8) -> bool {
    [
        &cfg.move_up,
        &cfg.move_down,
        &cfg.move_left,
        &cfg.move_right,
    ]
    .iter()
    .any(|v| v.contains(&vk))
}

fn is_mouse_vk(vk: u8) -> bool {
    matches!(vk, 0x01 | 0x02 | 0x04 | 0x05 | 0x06)
}

fn normalize_unit_circle(x: f32, y: f32) -> (f32, f32) {
    let len = x.hypot(y);
    if len > 1.0 {
        (x / len, y / len)
    } else {
        (x, y)
    }
}

/// Shift / Ctrl (either side): the lean keys at the wheel.
fn is_lean_key(vk: u8) -> bool {
    matches!(vk, 0x10 | 0x11 | 0xA0..=0xA3)
}

/// The generic key (Shift 0x10 / Ctrl 0x11) of a lean key, either side.
fn lean_side(vk: u8) -> u8 {
    match vk {
        0x10 | 0xA0 | 0xA1 => 0x10,
        _ => 0x11,
    }
}

/// A key (or mouse button) bound to LB, the weapon / item wheel, is held.
fn lb_key_held(cfg: &Bindings, keys: &[KeyState], mb: u32) -> bool {
    cfg.buttons
        .iter()
        .any(|&(vk, bit)| bit == LEFT_SHOULDER && bound_vk_held(keys, mb, vk))
}

fn mouse_claimed(cfg: &Bindings, vk: u8, in_vehicle: bool, handbrake_active: bool) -> bool {
    cfg.buttons.iter().any(|&(k, _)| k == vk)
        || cfg.focus_vks.contains(&vk)
        || (handbrake_active && cfg.handbrake_vk == vk)
        || cfg.right_stick_mouse_vk == vk
        || cfg.left_trigger_vks.contains(&vk)
        || cfg.right_trigger_vks.contains(&vk)
        || cfg.walk_vks.contains(&vk)
        || cfg.left_drag_vks.contains(&vk)
        || cfg.right_drag_vks.contains(&vk)
        || [
            &cfg.right_stick_up,
            &cfg.right_stick_down,
            &cfg.right_stick_left,
            &cfg.right_stick_right,
        ]
        .iter()
        .any(|vks| vks.contains(&vk))
        || is_move_vk(cfg, vk)
        || (in_vehicle
            && (cfg.horn_vks.contains(&vk)
                || cfg.radio_vks.contains(&vk)
                || cfg.headlights_vks.contains(&vk)))
}

fn eval_buttons(cfg: &Bindings, keys: &[KeyState], mb: u32, driving: bool, cinematic: bool) -> u32 {
    // Horn / radio / headlights keys act only at the wheel; their on-foot action stays on foot.
    // While the weapon / item wheel key (LB, Tab) is held they keep their on-foot action
    // there too: the wheel's next-panel prompt is RB (Q), which the radio key would
    // otherwise turn into D-pad Left.
    let in_vehicle = driving && !lb_key_held(cfg, keys, mb);
    // At the wheel Shift / Ctrl lean, and the configurable handbrake key sends Xbox A.
    // In Cinematic Camera and non-gameplay vehicle cameras they keep their normal bindings.
    let lean_active = driving && !cinematic;
    let handbrake_active = lean_active && cfg.handbrake_vk != 0;
    let mut buttons = cfg
        .buttons
        .iter()
        .filter(|&&(vk, _)| {
            !(lean_active && is_lean_key(vk))
                && !(handbrake_active && vk == cfg.handbrake_vk)
                && !(in_vehicle
                    && (cfg.horn_vks.contains(&vk)
                        || cfg.radio_vks.contains(&vk)
                        || cfg.headlights_vks.contains(&vk)))
                && bound_vk_held(keys, mb, vk)
        })
        .fold(0u32, |all, &(_, bit)| all | bit);
    if in_vehicle {
        if any_bound_vk_held(keys, mb, &cfg.horn_vks) {
            buttons |= LEFT_STICK;
        }
        if any_bound_vk_held(keys, mb, &cfg.radio_vks) {
            buttons |= LEFT;
        }
        if any_bound_vk_held(keys, mb, &cfg.headlights_vks) {
            buttons |= X;
        }
    }
    if handbrake_active && bound_vk_held(keys, mb, cfg.handbrake_vk) {
        buttons |= A;
    }
    if any_bound_vk_held(keys, mb, &cfg.focus_vks) {
        buttons |= LEFT_STICK | RIGHT_STICK;
    }

    if mb & MB_MIDDLE != 0 && !mouse_claimed(cfg, 0x04, in_vehicle, handbrake_active) {
        buttons |= RIGHT_STICK;
    }
    if mb & MB_X1 != 0 && !mouse_claimed(cfg, 0x05, in_vehicle, handbrake_active) {
        buttons |= LEFT_SHOULDER;
    }
    if mb & MB_X2 != 0 && !mouse_claimed(cfg, 0x06, in_vehicle, handbrake_active) {
        buttons |= RIGHT_SHOULDER;
    }
    buttons
}

fn apply_driving_overrides(
    cfg: &Bindings,
    keys: &[KeyState],
    mb: u32,
    radial_wheel_active: bool,
    cinematic: bool,
    buttons: &mut u32,
    left_trigger: &mut f32,
    right_trigger: &mut f32,
    left_y: &mut f32,
) {
    // Move up / down are gas / brake, Shift / Ctrl lean, and the handbrake key
    // sends A (in eval_buttons). In normal driving LMB fires RB; while the
    // radial wheel is open, LMB/RMB keep their trigger roles for its items.
    if !radial_wheel_active {
        if cinematic {
            *left_trigger = (*left_trigger).max(held_f32(keys, mb, &cfg.move_down));
            *right_trigger = (*right_trigger).max(held_f32(keys, mb, &cfg.move_up));
        } else {
            *left_trigger =
                held_f32(keys, mb, &cfg.left_trigger_vks).max(held_f32(keys, mb, &cfg.move_down));
            *right_trigger =
                held_f32(keys, mb, &cfg.right_trigger_vks).max(held_f32(keys, mb, &cfg.move_up));
            if mb & MB_LEFT != 0 {
                *buttons |= RIGHT_SHOULDER;
            }
        }
    }
    if !cinematic {
        *left_y = if key_held(keys, 0x10) { 1.0 } else { 0.0 }
            - if key_held(keys, 0x11) { 1.0 } else { 0.0 };
    }
}

/// How long after the last phone input the phone counts as open at the wheel.
const WHEEL_PHONE_IDLE: std::time::Duration = std::time::Duration::from_secs(8);
/// A back press stays active briefly so a second press can leave a nested screen.
const WHEEL_PHONE_BACK_GRACE: std::time::Duration = std::time::Duration::from_secs(2);

/// Whether the phone is likely open at the wheel, inferred only from input.
#[derive(Clone, Copy, Debug, Default)]
struct WheelPhone {
    up_was_held: bool,
    last_input: Option<Instant>,
    last_back: Option<Instant>,
}

impl WheelPhone {
    fn step(
        &mut self,
        now: Instant,
        at_wheel: bool,
        up_held: bool,
        phone_input: bool,
        back_held: bool,
    ) -> bool {
        if !at_wheel {
            *self = Self::default();
            return false;
        }
        let mut open = self
            .last_input
            .is_some_and(|t| now.duration_since(t) < WHEEL_PHONE_IDLE)
            || self
                .last_back
                .is_some_and(|t| now.duration_since(t) < WHEEL_PHONE_BACK_GRACE);
        if up_held && !self.up_was_held {
            self.last_input = Some(now);
            self.last_back = None;
            open = true;
        }
        self.up_was_held = up_held;
        if open {
            if back_held {
                self.last_input = None;
                self.last_back = Some(now);
            } else if phone_input {
                self.last_back = None;
                self.last_input = Some(now);
            }
        }
        let open = self
            .last_input
            .is_some_and(|t| now.duration_since(t) < WHEEL_PHONE_IDLE)
            || self
                .last_back
                .is_some_and(|t| now.duration_since(t) < WHEEL_PHONE_BACK_GRACE);
        if !open {
            self.last_input = None;
            self.last_back = None;
        }
        open
    }
}

static WHEEL_PHONE: Mutex<WheelPhone> = Mutex::new(WheelPhone {
    up_was_held: false,
    last_input: None,
    last_back: None,
});

fn wheel_phone_back_held(cfg: &Bindings, keys: &[KeyState]) -> bool {
    let is_b = |side: u8| {
        cfg.buttons
            .iter()
            .any(|&(vk, bit)| bit == B && is_lean_key(vk) && lean_side(vk) == side)
    };
    (is_b(0x10) && key_held(keys, 0x10)) || (is_b(0x11) && key_held(keys, 0x11))
}

fn apply_wheel_phone_back(
    cfg: &Bindings,
    keys: &[KeyState],
    phone_open: bool,
    buttons: &mut u32,
    left_y: &mut f32,
) {
    if !phone_open {
        return;
    }
    let is_b = |side: u8| {
        cfg.buttons
            .iter()
            .any(|&(vk, bit)| bit == B && is_lean_key(vk) && lean_side(vk) == side)
    };
    let (shift_b, ctrl_b) = (is_b(0x10), is_b(0x11));
    let (shift, ctrl) = (key_held(keys, 0x10), key_held(keys, 0x11));
    if (shift_b && shift) || (ctrl_b && ctrl) {
        *buttons |= B;
    }
    let lean = |held: bool, is_b: bool| if held && !is_b { 1.0 } else { 0.0 };
    *left_y = lean(shift, shift_b) - lean(ctrl, ctrl_b);
}

fn phone_input_held(cfg: &Bindings, keys: &[KeyState], mb: u32) -> bool {
    cfg.buttons.iter().any(|&(vk, bit)| {
        bit & (UP | DOWN | LEFT | RIGHT | A | B) != 0
            && vk != cfg.handbrake_vk
            && !cfg.radio_vks.contains(&vk)
            && bound_vk_held(keys, mb, vk)
    })
}

/// The game's stick dead zone, cleared radially for puzzle drags.
const DRAG_DEAD_ZONE: f32 = 0.24;
/// Drags shorter than this (stick units) stay centered.
const DRAG_REST: f32 = 0.02;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct DragSticks {
    left: Option<(f32, f32)>,
    right: Option<(f32, f32)>,
    right_newest: bool,
}

static DRAG: Mutex<DragSticks> = Mutex::new(DragSticks {
    left: None,
    right: None,
    right_newest: false,
});

fn drag_step(pos: (f32, f32), dx: f32, dy: f32, range: f32, invert_y: bool) -> (f32, f32) {
    let y_sign = if invert_y { 1.0 } else { -1.0 };
    normalize_unit_circle(pos.0 + dx / range, pos.1 + dy * y_sign / range)
}

fn drag_output(pos: (f32, f32)) -> (f32, f32) {
    let len = pos.0.hypot(pos.1);
    if len < DRAG_REST {
        return (0.0, 0.0);
    }
    let out = DRAG_DEAD_ZONE + (1.0 - DRAG_DEAD_ZONE) * len.min(1.0);
    (pos.0 / len * out, pos.1 / len * out)
}

fn advance_drag(
    slot: &mut Option<(f32, f32)>,
    held: bool,
    dx: f32,
    dy: f32,
    range: f32,
    invert_y: bool,
) -> Option<(f32, f32)> {
    if !held {
        *slot = None;
        return None;
    }
    let pos = drag_step(slot.unwrap_or((0.0, 0.0)), dx, dy, range, invert_y);
    *slot = Some(pos);
    Some(drag_output(pos))
}

/// With both held, the mouse moves only the stick pressed last; the other
/// stays where it was left, so two-stick puzzles can be set one at a time.
fn advance_drags(
    d: &mut DragSticks,
    left_held: bool,
    right_held: bool,
    dx: f32,
    dy: f32,
    range: f32,
    invert_y: bool,
) -> (Option<(f32, f32)>, Option<(f32, f32)>) {
    if right_held && d.right.is_none() {
        d.right_newest = true;
    }
    if left_held && d.left.is_none() {
        d.right_newest = false;
    }
    let both = left_held && right_held;
    let (left_moves, right_moves) = (!both || !d.right_newest, !both || d.right_newest);
    let delta = |moves: bool| if moves { (dx, dy) } else { (0.0, 0.0) };
    let (ldx, ldy) = delta(left_moves);
    let (rdx, rdy) = delta(right_moves);
    (
        advance_drag(&mut d.left, left_held, ldx, ldy, range, invert_y),
        advance_drag(&mut d.right, right_held, rdx, rdy, range, invert_y),
    )
}

/// eval_buttons in the pilot's seat: keys bound to flying do that only.
fn eval_flight_buttons(cfg: &Bindings, keys: &[KeyState], mb: u32) -> u32 {
    let mut free = Bindings {
        buttons: cfg
            .buttons
            .iter()
            .copied()
            .filter(|&(vk, _)| !cfg.flight.claims(vk))
            .collect(),
        focus_vks: cfg
            .focus_vks
            .iter()
            .copied()
            .filter(|&vk| !cfg.flight.claims(vk))
            .collect(),
        ..cfg.clone()
    };
    let mut mb_free = mb;
    for (vk, bit) in [(0x04, MB_MIDDLE), (0x05, MB_X1), (0x06, MB_X2)] {
        if cfg.flight.claims(vk) {
            mb_free &= !bit;
        }
    }
    free.walk_vks.clear();
    free.left_drag_vks.clear();
    free.right_drag_vks.clear();
    eval_buttons(&free, keys, mb_free, false, false)
}

/// Pilot-seat keys on the pad the game's aircraft read: RT/LT throttle,
/// X/B yaw, left stick pitch and roll, RB fire, L3 landing gear.
fn apply_flight_overrides(
    cfg: &Bindings,
    keys: &[KeyState],
    mb: u32,
    buttons: &mut u32,
    left_trigger: &mut f32,
    right_trigger: &mut f32,
    left_x: &mut f32,
    left_y: &mut f32,
) {
    let f = &cfg.flight;
    let held = |vks: &[u8]| held_f32(keys, mb, vks);
    let free = |vks: &[u8]| -> f32 {
        if vks
            .iter()
            .any(|&vk| !f.claims(vk) && bound_vk_held(keys, mb, vk))
        {
            1.0
        } else {
            0.0
        }
    };
    *left_x = (held(&f.roll_right) - held(&f.roll_left) + free(&cfg.move_right)
        - free(&cfg.move_left))
    .clamp(-1.0, 1.0);
    *left_y = (held(&f.pitch_down) - held(&f.pitch_up) + free(&cfg.move_up) - free(&cfg.move_down))
        .clamp(-1.0, 1.0);
    *right_trigger = (*right_trigger).max(held(&f.throttle_up));
    *left_trigger = (*left_trigger).max(held(&f.throttle_down));
    if held(&f.yaw_left) > 0.0 {
        *buttons |= X;
    }
    if held(&f.yaw_right) > 0.0 {
        *buttons |= B;
    }
    if held(&f.fire) > 0.0 {
        *buttons |= RIGHT_SHOULDER;
    }
    if held(&f.gear) > 0.0 {
        *buttons |= LEFT_STICK;
    }
}

/// Evaluates a trigger from its configured binds and its hard mouse-button fallback.
/// Binding it to any mouse button frees that hard fallback; keys claimed by flight
/// do not bleed into throttle/brake in the pilot's seat.
fn trigger_for_seat(
    keys: &[KeyState],
    mb: u32,
    vks: &[u8],
    hard_bit: u32,
    hard_vk: u8,
    flying: bool,
    flight: &FlightBinds,
) -> f32 {
    let bound_claimed = vks.iter().any(|&vk| flying && flight.claims(vk));
    if !bound_claimed && any_bound_vk_held(keys, mb, vks) {
        1.0
    } else if !vks.iter().any(|&vk| is_mouse_vk(vk))
        && !(flying && flight.claims(hard_vk))
        && mb & hard_bit != 0
    {
        1.0
    } else {
        0.0
    }
}

fn keyboard_right_stick(cfg: &Bindings, keys: &[KeyState], mb: u32, flying: bool) -> (f32, f32) {
    let axis = |vks: &[u8]| -> f32 {
        if vks
            .iter()
            .any(|&vk| !(flying && cfg.flight.claims(vk)) && bound_vk_held(keys, mb, vk))
        {
            1.0
        } else {
            0.0
        }
    };
    normalize_unit_circle(
        axis(&cfg.right_stick_right) - axis(&cfg.right_stick_left),
        axis(&cfg.right_stick_up) - axis(&cfg.right_stick_down),
    )
}

fn walk_stick(x: f32, y: f32, scale: f32) -> (f32, f32) {
    let len = x.hypot(y);
    if len <= 0.001 {
        return (x, y);
    }
    (x / len * scale, y / len * scale)
}

fn stronger(key: f32, mouse: f32) -> f32 {
    if mouse.abs() > key.abs() { mouse } else { key }
}

/// Builds a `PadState` from PC Mouse & Keyboard when `LARP_CONTROLS=mnk` or mouse is captured.
pub(super) fn mnk_pad(keys: &[KeyState]) -> PadState {
    let cfg = load_config();
    let captured = CAPTURED.load(Ordering::Relaxed);
    let mb = if captured {
        MOUSE_BUTTONS.load(Ordering::Relaxed)
    } else {
        0
    };

    let seat = if cfg.keyboard_driving || cfg.flight.any() {
        crate::mousehook::vehicle_seat()
    } else {
        crate::mousehook::VehicleSeat::None
    };
    let driving = cfg.keyboard_driving && seat == crate::mousehook::VehicleSeat::Driver;
    let flying = cfg.flight.any() && seat == crate::mousehook::VehicleSeat::AircraftPilot;
    let wheel_open = crate::mousehook::is_radial_wheel_active();
    let cinematic = driving && crate::mousehook::is_cinematic_camera_active();

    let mut buttons = if flying {
        eval_flight_buttons(cfg, keys, mb)
    } else {
        eval_buttons(cfg, keys, mb, driving, cinematic)
    };

    let wheel = WHEEL_ACCUM.swap(0, Ordering::Relaxed);
    if wheel > 0 {
        buttons |= LEFT;
    } else if wheel < 0 {
        buttons |= RIGHT;
    }

    let mut left_trigger = trigger_for_seat(
        keys,
        mb,
        &cfg.left_trigger_vks,
        MB_RIGHT,
        0x02,
        flying,
        &cfg.flight,
    );
    let mut right_trigger = trigger_for_seat(
        keys,
        mb,
        &cfg.right_trigger_vks,
        MB_LEFT,
        0x01,
        flying,
        &cfg.flight,
    );
    let mut left_y = held_f32(keys, mb, &cfg.move_up) - held_f32(keys, mb, &cfg.move_down);
    let mut left_x = held_f32(keys, mb, &cfg.move_right) - held_f32(keys, mb, &cfg.move_left);

    if driving {
        apply_driving_overrides(
            cfg,
            keys,
            mb,
            wheel_open,
            cinematic,
            &mut buttons,
            &mut left_trigger,
            &mut right_trigger,
            &mut left_y,
        );
        let up_held = cfg
            .buttons
            .iter()
            .any(|&(vk, bit)| bit == UP && bound_vk_held(keys, mb, vk));
        let phone_enabled = cfg.wheel_phone_back && !cinematic;
        let phone_open = WHEEL_PHONE.lock().unwrap_or_else(|e| e.into_inner()).step(
            Instant::now(),
            phone_enabled,
            phone_enabled && up_held,
            phone_enabled && phone_input_held(cfg, keys, mb),
            phone_enabled && wheel_phone_back_held(cfg, keys),
        );
        apply_wheel_phone_back(cfg, keys, phone_open, &mut buttons, &mut left_y);
    } else {
        WHEEL_PHONE.lock().unwrap_or_else(|e| e.into_inner()).step(
            Instant::now(),
            false,
            false,
            false,
            false,
        );
        if flying {
            apply_flight_overrides(
                cfg,
                keys,
                mb,
                &mut buttons,
                &mut left_trigger,
                &mut right_trigger,
                &mut left_x,
                &mut left_y,
            );
        }
    }

    let dx = RAW_DX.swap(0, Ordering::Relaxed) as f32;
    let dy = RAW_DY.swap(0, Ordering::Relaxed) as f32;
    let sens = f32::from_bits(SENS_BITS.load(Ordering::Relaxed)).max(0.01);
    let invert_y = INVERT_Y.load(Ordering::Relaxed);
    let left_drag_held = captured && any_bound_vk_held(keys, mb, &cfg.left_drag_vks);
    let right_drag_held = captured && any_bound_vk_held(keys, mb, &cfg.right_drag_vks);
    let (left_drag, right_drag) = {
        let mut d = DRAG.lock().unwrap_or_else(|e| e.into_inner());
        advance_drags(
            &mut d,
            left_drag_held,
            right_drag_held,
            dx,
            dy,
            cfg.stick_drag_range,
            invert_y,
        )
    };

    let flight_mouse = flying && captured && FLIGHT_MOUSE.load(Ordering::Relaxed);
    let (mut rx, mut ry) = if left_drag_held || right_drag_held {
        (0.0, 0.0)
    } else if flight_mouse {
        let (mx, my) = smooth_mouse_stick(dx, dy, sens, invert_y);
        left_x = stronger(left_x, mx);
        left_y = stronger(left_y, my);
        (0.0, 0.0)
    } else {
        smooth_mouse_stick(dx, dy, sens, invert_y)
    };

    if rx == 0.0 && ry == 0.0 {
        (rx, ry) = keyboard_right_stick(cfg, keys, mb, flying);
    }

    if !driving && !flying && any_bound_vk_held(keys, mb, &cfg.walk_vks) {
        (left_x, left_y) = walk_stick(left_x, left_y, cfg.walk_scale);
    }
    if let Some(l) = left_drag {
        (left_x, left_y) = l;
    }
    if let Some(r) = right_drag {
        (rx, ry) = r;
    }

    PadState {
        buttons,
        left_trigger,
        right_trigger,
        left_x,
        left_y,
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
        assert!(
            key_held(&keys, 0xA0),
            "explicit LSHIFT must match VK_LSHIFT"
        );
        assert!(
            !key_held(&keys, 0xA1),
            "explicit RSHIFT must not match VK_LSHIFT"
        );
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

    fn keys(raw: &str) -> Vec<u8> {
        parse_key_list(raw)
    }

    fn classic_bindings() -> Bindings {
        let flight = FlightBinds {
            throttle_up: keys("W, NUMADD"),
            throttle_down: keys("S, NUMSUBTRACT"),
            yaw_left: keys("A, NUM7"),
            yaw_right: keys("D, NUM9"),
            pitch_down: keys("NUM8, I"),
            pitch_up: keys("NUM5, K"),
            roll_left: keys("NUM4, J"),
            roll_right: keys("NUM6, L"),
            fire: keys("SPACE, NUM0"),
            gear: keys("G"),
        };
        Bindings {
            buttons: vec![
                (0x20, A),
                (0x0D, A),
                (b'B', X),
                (0x11, B),
                (0x08, B),
                (b'F', Y),
                (b'E', Y),
                (0x09, LEFT_SHOULDER),
                (b'Q', RIGHT_SHOULDER),
                (0x04, RIGHT_SHOULDER),
                (0x10, LEFT_STICK),
                (b'C', RIGHT_STICK),
                (0x26, UP),
                (b'T', UP),
                (0x28, DOWN),
                (0x25, LEFT),
                (0x27, RIGHT),
                (b'V', VIEW),
                (b'M', VIEW),
                (0x1B, MENU),
                (b'P', MENU),
            ],
            left_trigger_vks: keys("Z"),
            right_trigger_vks: keys("X"),
            move_up: keys("W"),
            move_down: keys("S"),
            move_left: keys("A"),
            move_right: keys("D"),
            right_stick_up: keys("I"),
            right_stick_down: keys("K"),
            right_stick_left: keys("J"),
            right_stick_right: keys("L"),
            walk_vks: keys("G"),
            focus_vks: keys("CAPSLOCK"),
            handbrake_vk: 0x20,
            right_stick_mouse_vk: 0x12,
            horn_vks: keys("G"),
            radio_vks: keys("Q"),
            headlights_vks: keys("H"),
            left_drag_vks: keys("MOUSE4"),
            right_drag_vks: keys("R, MOUSE5"),
            flight,
            keyboard_driving: true,
            wheel_phone_back: true,
            walk_scale: 0.4,
            stick_drag_range: 400.0,
        }
    }

    #[test]
    fn key_lists_support_none_mouse_buttons_and_numpad_operations() {
        assert!(parse_key_list("none").is_empty());
        assert_eq!(parse_key_list("Mouse4"), vec![0x05]);
        assert_eq!(parse_key_list("NUMADD, NUMSUBTRACT"), vec![0x6B, 0x6D]);
    }

    #[test]
    fn classic_prompt_keys_name_the_primary_pc_binding() {
        use larp_core::pad::PadControl as C;
        let cfg = classic_bindings();
        let bound = bound_keys_of(&cfg);
        let keys_for = |control| {
            bound
                .iter()
                .find(|(c, _)| *c == control)
                .map(|(_, keys)| keys.clone())
                .unwrap_or_default()
        };
        assert_eq!(keys_for(C::Y)[0], b'F', "loot/interact shows F first");
        assert_eq!(keys_for(C::A)[0], 0x20, "jump/confirm shows Space first");
        assert_eq!(keys_for(C::LeftStick)[0], 0x10, "sprint shows Shift first");
        assert_eq!(keys_for(C::B)[0], 0x11, "crouch/reload shows Ctrl first");
        assert_eq!(keys_for(C::LeftTrigger)[0], 0x02, "aim shows RMB first");
        assert_eq!(keys_for(C::RightTrigger)[0], 0x01, "shoot shows LMB first");
    }

    #[test]
    fn vehicle_action_keys_replace_their_on_foot_actions_only_while_driving() {
        let cfg = classic_bindings();
        let keys = [ks(b'G'), ks(b'Q'), ks(b'H')];
        let foot = eval_buttons(&cfg, &keys, 0, false, false);
        assert_eq!(foot & RIGHT_SHOULDER, RIGHT_SHOULDER, "Q is cover on foot");
        assert_eq!(foot & (LEFT_STICK | LEFT | X), 0);

        let driving = eval_buttons(&cfg, &keys, 0, true, false);
        assert_eq!(driving & (LEFT_STICK | LEFT | X), LEFT_STICK | LEFT | X);
        assert_eq!(
            driving & RIGHT_SHOULDER,
            0,
            "Q is radio, not cover, at the wheel"
        );
    }

    #[test]
    fn driving_moves_throttle_to_move_keys_and_lean_to_shift_ctrl() {
        let cfg = classic_bindings();
        let keys = [ks(b'W'), ks(0xA0)];
        let mut buttons = eval_buttons(&cfg, &keys, 0, true, false);
        assert_eq!(
            buttons & LEFT_STICK,
            0,
            "Shift leans instead of clicking L3"
        );
        let (mut lt, mut rt, mut ly) = (0.0, 0.0, 0.0);
        apply_driving_overrides(
            &cfg,
            &keys,
            0,
            false,
            false,
            &mut buttons,
            &mut lt,
            &mut rt,
            &mut ly,
        );
        assert_eq!(rt, 1.0, "W is gas");
        assert_eq!(lt, 0.0);
        assert_eq!(ly, 1.0, "Shift leans forward");
    }

    #[test]
    fn normal_keyboard_driving_resets_hard_mouse_trigger_fallbacks() {
        let cfg = classic_bindings();
        let mut buttons = 0;
        let (mut lt, mut rt, mut ly) = (1.0, 1.0, 0.0);
        apply_driving_overrides(
            &cfg,
            &[],
            MB_LEFT | MB_RIGHT,
            false,
            false,
            &mut buttons,
            &mut lt,
            &mut rt,
            &mut ly,
        );
        assert_eq!(lt, 0.0, "RMB must not keep braking in keyboard driving");
        assert_eq!(
            rt, 0.0,
            "LMB must not keep accelerating in keyboard driving"
        );
        assert_eq!(
            buttons & RIGHT_SHOULDER,
            RIGHT_SHOULDER,
            "LMB fires from vehicles"
        );
    }

    #[test]
    fn flight_keys_send_aircraft_controls_without_their_on_foot_actions() {
        let cfg = classic_bindings();
        let keys = [ks(b'W'), ks(b'A'), ks(b'I'), ks(0x20), ks(b'G')];
        let mut buttons = eval_flight_buttons(&cfg, &keys, 0);
        assert_eq!(
            buttons & A,
            0,
            "Space is aircraft fire, not its normal A binding"
        );
        let (mut lt, mut rt, mut lx, mut ly) = (0.0, 0.0, 0.0, 0.0);
        apply_flight_overrides(
            &cfg,
            &keys,
            0,
            &mut buttons,
            &mut lt,
            &mut rt,
            &mut lx,
            &mut ly,
        );
        assert_eq!(rt, 1.0, "W is throttle");
        assert_eq!(
            buttons & (X | RIGHT_SHOULDER | LEFT_STICK),
            X | RIGHT_SHOULDER | LEFT_STICK
        );
        assert!(ly > 0.0, "I pitches the aircraft nose down / stick forward");
    }

    #[test]
    fn mouse_buttons_claimed_by_flight_do_not_use_trigger_fallback() {
        let mut cfg = classic_bindings();
        cfg.flight.fire = vec![0x01];
        assert_eq!(
            trigger_for_seat(&[], MB_LEFT, &cfg.move_up, MB_LEFT, 0x01, true, &cfg.flight),
            0.0,
            "in the pilot seat LMB is aircraft fire, not also throttle"
        );
        assert_eq!(
            trigger_for_seat(
                &[],
                MB_LEFT,
                &cfg.move_up,
                MB_LEFT,
                0x01,
                false,
                &cfg.flight
            ),
            1.0,
            "outside aircraft the usual LMB throttle fallback remains"
        );
    }

    #[test]
    fn puzzle_drag_offsets_clear_the_deadzone_and_release_recenters() {
        let mut drag = DragSticks::default();
        let (left, right) = advance_drags(&mut drag, true, false, 200.0, 0.0, 400.0, false);
        let (x, y) = left.expect("left stick drag");
        assert!(x > DRAG_DEAD_ZONE && y.abs() < 1e-6);
        assert!(right.is_none());
        let (left, _) = advance_drags(&mut drag, false, false, 0.0, 0.0, 400.0, false);
        assert!(left.is_none());
    }

    #[test]
    fn walk_shortens_the_left_stick_without_changing_direction() {
        let (x, y) = walk_stick(1.0, 1.0, 0.4);
        assert!((x.hypot(y) - 0.4).abs() < 1e-5);
        assert!((x - y).abs() < 1e-6);
    }
    #[test]
    fn an_existing_binding_file_without_a_profile_stays_modern_based() {
        let mut ini = HashMap::new();
        assert_eq!(infer_profile(&ini), Profile::Classic);
        ini.insert("sensitivity".to_owned(), "1.5".to_owned());
        assert_eq!(infer_profile(&ini), Profile::Classic);
        ini.insert("sprint".to_owned(), "SHIFT".to_owned());
        assert_eq!(infer_profile(&ini), Profile::Modern);
        ini.insert("profile".to_owned(), "classic".to_owned());
        assert_eq!(infer_profile(&ini), Profile::Classic);
    }
    #[test]
    fn wheel_phone_ctrl_is_back_only_while_the_phone_is_open() {
        let cfg = classic_bindings();
        let ctrl = [ks(0xA2)];
        assert!(wheel_phone_back_held(&cfg, &ctrl));
        assert!(!wheel_phone_back_held(&cfg, &[ks(0xA0)]));
        let run = |open: bool| {
            let mut buttons = 0;
            let mut ly = -1.0;
            apply_wheel_phone_back(&cfg, &ctrl, open, &mut buttons, &mut ly);
            (buttons, ly)
        };
        assert_eq!(run(false), (0, -1.0));
        assert_eq!(run(true), (B, 0.0));
        assert!(
            !phone_input_held(&cfg, &[ks(0x20)], 0),
            "handbrake is not phone input"
        );
        assert!(
            !phone_input_held(&cfg, &[ks(b'Q')], 0),
            "radio is not phone input"
        );
        assert!(phone_input_held(&cfg, &[ks(0x26)], 0));
        assert!(phone_input_held(&cfg, &[ks(0x0D)], 0));
    }

    #[test]
    fn wheel_phone_opens_on_phone_key_and_closes_when_idle_or_off_the_wheel() {
        let t0 = Instant::now();
        let at = |ms: u64| t0 + std::time::Duration::from_millis(ms);
        let mut phone = WheelPhone::default();
        assert!(!phone.step(at(0), true, false, false, false));
        assert!(phone.step(at(10), true, true, false, false));
        assert!(phone.step(at(7_000), true, false, true, false));
        assert!(phone.step(at(14_000), true, false, false, false));
        assert!(!phone.step(at(15_100), true, false, false, false));
        assert!(phone.step(at(15_300), true, true, false, false));
        assert!(phone.step(at(15_350), true, false, true, true));
        assert!(
            phone.step(at(16_000), true, false, false, false),
            "back grace"
        );
        assert!(!phone.step(at(17_500), true, false, false, false));
    }
}
