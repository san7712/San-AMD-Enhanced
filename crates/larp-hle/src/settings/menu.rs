//! The settings menu over the game: toggled with F10, driven by a pad's
//! d-pad or left stick, A and B and the shoulders, or by the keyboard's
//! arrows, Enter, Escape, Tab and the page keys (`crate::modules::gameinput`
//! gives the buttons held at each of its polls). While it is open, and
//! until everything is let go after it closes, the title is given no pad
//! or keyboard input. Drawn by `larp_gpu::overlay`.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use larp_game::settings::{Page, Target, When};
use larp_gpu::overlay::{self, Band, Panel, Row, Span, Tone};

use super::{Pick, QUEUED, State, file, save, state};
use crate::modules::gameinput::{KeyState, mnk};

/// The menu's actions, as bits of what is held.
pub const UP: u32 = 1;
pub const DOWN: u32 = 2;
pub const LEFT: u32 = 4;
pub const RIGHT: u32 = 8;
pub const CONFIRM: u32 = 0x10;
pub const BACK: u32 = 0x20;
pub const PREV_PAGE: u32 = 0x40;
pub const NEXT_PAGE: u32 = 0x80;
pub const TOGGLE: u32 = 0x100;
/// Not the menu's: F8 switches the `first_person` option, menu open or not.
pub const FIRST_PERSON: u32 = 0x200;
/// On `[Controls]`: Del resets the selected row to its default binding.
pub const RESET_KEY: u32 = 0x400;
/// On `[Controls]`: Backspace clears the selected row's binding.
pub const CLEAR_KEY: u32 = 0x800;
/// On `[Controls]`: Space rebinds the Secondary slot (or cycles Category).
pub const REBIND_SECONDARY: u32 = 0x1000;

static CAPTURING: AtomicBool = AtomicBool::new(false);

/// Queued mouse actions from `WndProc` while the F10 menu is open, drained on
/// the input poll thread under `settings::state()` so `WndProc` never blocks on
/// menu locks.
#[derive(Clone, Copy, Debug)]
enum MouseEvent {
    LeftClick(f32, f32),
    RightClick,
    Wheel(i16),
    CaptureMouse(u8),
}

static MOUSE_EVENTS: Mutex<Vec<MouseEvent>> = Mutex::new(Vec::new());

/// Queues a left click at normalized window coordinates `[0..=1]` while F10 is open.
pub fn on_mouse_click(nx: f32, ny: f32) {
    if nx.is_finite() && ny.is_finite() {
        let mut q = MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner());
        if q.len() < 32 {
            q.push(MouseEvent::LeftClick(nx, ny));
        }
    }
}

/// Queues a right click (`BACK`) while F10 is open.
pub fn on_mouse_right_click() {
    let mut q = MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner());
    if q.len() < 32 {
        q.push(MouseEvent::RightClick);
    }
}

/// Queues a mouse wheel delta (`WHEEL_DELTA = 120` per notch) while F10 is open.
pub fn on_mouse_wheel(delta: i16) {
    if delta != 0 {
        let mut q = MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner());
        if q.len() < 32 {
            q.push(MouseEvent::Wheel(delta));
        }
    }
}

/// Whether the F10 `[Controls]` page is currently waiting for a key or mouse bind.
pub fn is_capturing() -> bool {
    CAPTURING.load(Ordering::Relaxed)
}

/// Queues a captured mouse button or wheel virtual key (`Mouse1..Mouse5`, `WheelUp/Down`)
/// while `[Controls]` keybind capture is active.
pub fn on_capture_mouse(vk: u8) {
    let mut q = MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner());
    if q.len() < 32 {
        q.push(MouseEvent::CaptureMouse(vk));
    }
}

fn clear_mouse_queue() {
    MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner()).clear();
}

/// Drops cached hit-testing geometry whenever menu state changes so clicks
/// arriving before the next overlay redraw miss safely instead of hitting old rows.
fn invalidate_mouse_layout() {
    overlay::clear_middle_layout();
}

/// Whether the menu is currently inside a sub-view/dialog where right-click
/// should step back without dismissing the top-level F10 overlay.
fn in_subview(s: &State) -> bool {
    s.menu.edit.is_some() || s.menu.capturing.is_some()
}

const DIRECTIONS: u32 = UP | DOWN | LEFT | RIGHT;
/// A direction held repeats after this, then this often.
const REPEAT_AFTER: Duration = Duration::from_millis(350);
const REPEAT_EVERY: Duration = Duration::from_millis(90);

const COLUMNS: u16 = 82;
/// Options shown at once; the list scrolls past them.
const VISIBLE: usize = 14;
const LABEL_AT: u16 = 2;
const LABEL_W: usize = 30;
const VALUE_AT: u16 = 34;
const VALUE_W: usize = 29;
const WHEN_AT: u16 = 65;
const WHEN_W: usize = 14;
/// Rows of the selected option's description.
const ABOUT_ROWS: usize = 2;
/// Rows of when its change takes effect.
const EFFECT_ROWS: usize = 2;

#[derive(Default)]
pub(super) struct Menu {
    open: bool,
    page: usize,
    /// Per page: the option the cursor is on and the first one shown.
    cursor: [usize; 3],
    top: [usize; 3],
    /// While a value is being chosen: its index in the option's picks
    /// (0 the default), or on `[Controls]` the selected Category / Sensitivity index.
    edit: Option<usize>,
    /// Selected `[Controls]` category: `0` = Mouse & Camera, `1..=8` = keybind categories.
    controls_cat: usize,
    /// `(bind_index, is_secondary, action_label)` while capturing a new key/mouse bind.
    capturing: Option<(usize, bool, &'static str)>,
    /// Virtual keys already held when capture started (ignored until released).
    capture_prev_vks: Vec<u8>,
    /// Whether Shift was held on the current poll (for `Shift+Enter` / `Shift+Backspace`).
    shift_held: bool,
    /// What was held at the last poll.
    held: u32,
    /// The direction repeating and when it repeats next.
    repeat: Option<(u32, Instant)>,
    /// Closed, and the title gets nothing until all is let go.
    swallow: bool,
    /// A line for the next panel (a refused change).
    note: Option<String>,
    /// Remainder for high-resolution mouse wheels (`WHEEL_DELTA = 120` per step).
    wheel_rem: i32,
}

const PAGES: [Page; 3] = [Page::Picture, Page::Controls, Page::Untested];
const CONTROLS_CAT_MOUSE: usize = 0;
const CONTROLS_CAT_COUNT: usize = 9;

#[derive(Clone, Copy)]
enum ControlsRow {
    Category,
    MouseSensitivity,
    MouseInvertY,
    WheelInvert,
    VehicleAutoCenter,
    Keybind { label: &'static str, bind_index: usize },
    ResetAll,
}

fn controls_list_len(cat: usize) -> usize {
    if cat == CONTROLS_CAT_MOUSE {
        6
    } else {
        mnk::CONTROL_CATEGORIES
            .get(cat - 1)
            .map_or(2, |c| c.rows.len() + 2)
    }
}

fn controls_row(cat: usize, idx: usize) -> Option<ControlsRow> {
    if idx == 0 {
        return Some(ControlsRow::Category);
    }
    if cat == CONTROLS_CAT_MOUSE {
        return match idx {
            1 => Some(ControlsRow::MouseSensitivity),
            2 => Some(ControlsRow::MouseInvertY),
            3 => Some(ControlsRow::WheelInvert),
            4 => Some(ControlsRow::VehicleAutoCenter),
            5 => Some(ControlsRow::ResetAll),
            _ => None,
        };
    }
    let category = mnk::CONTROL_CATEGORIES.get(cat - 1)?;
    let row_idx = idx - 1;
    if let Some(action) = category.rows.get(row_idx) {
        Some(ControlsRow::Keybind {
            label: action.label,
            bind_index: action.bind_index,
        })
    } else if row_idx == category.rows.len() {
        Some(ControlsRow::ResetAll)
    } else {
        None
    }
}

fn controls_cat_label(cat: usize) -> &'static str {
    if cat == CONTROLS_CAT_MOUSE {
        larp_core::i18n::text("menu.controls.cat.mouse")
    } else if let Some(c) = mnk::CONTROL_CATEGORIES.get(cat - 1) {
        larp_core::i18n::text(c.i18n_key)
    } else {
        ""
    }
}

fn sensitivity_preset_index() -> usize {
    let cur = mnk::mouse_sensitivity_setting();
    if let Some(exact) = mnk::SENSITIVITY_PRESETS.iter().position(|&p| p == cur) {
        return exact;
    }
    if let Ok(val) = cur.parse::<f32>()
        && val.is_finite()
    {
        return mnk::SENSITIVITY_PRESETS
            .iter()
            .enumerate()
            .min_by(|(_, a), (_, b)| {
                let da = (a.parse::<f32>().unwrap_or(1.0) - val).abs();
                let db = (b.parse::<f32>().unwrap_or(1.0) - val).abs();
                da.total_cmp(&db)
            })
            .map_or(3, |(i, _)| i);
    }
    3
}

fn bool_label(on: bool) -> &'static str {
    if on {
        larp_core::i18n::text("menu.choice.on")
    } else {
        larp_core::i18n::text("menu.choice.off")
    }
}

fn cancel_capture(s: &mut State) {
    s.menu.capturing = None;
    s.menu.capture_prev_vks.clear();
    CAPTURING.store(false, Ordering::Relaxed);
}

fn apply_captured_vk(s: &mut State, bind_index: usize, secondary: bool, label: &'static str, vk: u8) {
    if matches!(vk, 0x79 | 0x1B) {
        s.menu.note = Some("F10 and Esc are reserved for menu navigation.".to_owned());
        cancel_capture(s);
        return;
    }
    if mnk::set_control_slot(bind_index, secondary, vk) {
        let slot_name = if secondary { "Secondary" } else { "Primary" };
        s.menu.note = Some(format!(
            "{label} ({slot_name}): {} (saved to controls.ini).",
            mnk::control_pair_display(bind_index)
        ));
    }
    cancel_capture(s);
}

/// The options of page `page`, by index into the state's.
fn on_page(s: &State, page: usize) -> Vec<usize> {
    (0..s.opts.len())
        .filter(|&i| s.opts[i].def.page == PAGES[page])
        .collect()
}

/// Where `pick` stands in an option's picks: the default first.
fn index(pick: Pick) -> usize {
    pick.map_or(0, |i| i + 1)
}

fn pick(index: usize) -> Pick {
    index.checked_sub(1)
}

/// Whether the menu is shown (mouse and keyboard lets the mouse go while it is).
pub fn is_open() -> bool {
    state().as_ref().is_some_and(|s| s.menu.open)
}

/// The menu's share of a poll of the input: `held`, the actions held now,
/// and whether anything at all is pressed. True if the title is to get no
/// input from this poll.
pub fn input(held: u32, anything: bool) -> bool {
    input_with_keys(held, &[], anything)
}

/// Like [`input`], with raw keyboard `KeyState`s so `[Controls]` can capture
/// arbitrary newly pressed keys while open.
pub(crate) fn input_with_keys(held: u32, keys: &[KeyState], anything: bool) -> bool {
    let mut guard = state();
    let Some(s) = guard.as_mut() else {
        return false;
    };
    let pressed = held & !s.menu.held;
    s.menu.held = held;
    s.menu.shift_held = keys
        .iter()
        .any(|k| matches!(k.virtual_key, 0x10 | 0xA0 | 0xA1));
    if pressed & FIRST_PERSON != 0
        && let Some(o) = s.opts.iter().position(|o| o.def.target == Target::FirstPerson)
    {
        // Its choices are off, on.
        change(s, o, Some(usize::from(!crate::firstperson::on())));
        if s.menu.open {
            show(s);
        }
    }
    if pressed & TOGGLE != 0 {
        if s.menu.open {
            close(s);
        } else {
            s.menu.open = true;
            s.menu.wheel_rem = 0;
            clear_mouse_queue();
            invalidate_mouse_layout();
            s.menu.swallow = false;
            show(s);
        }
        return true;
    }
    if !s.menu.open {
        if s.menu.swallow && anything {
            return true;
        }
        s.menu.swallow = false;
        return false;
    }
    if let Some((bind_index, secondary, label)) = s.menu.capturing {
        let mut dirty = false;
        if pressed & BACK != 0 {
            cancel_capture(s);
            s.menu.note = Some("Rebind cancelled.".to_owned());
            invalidate_mouse_layout();
            dirty = true;
        } else {
            s.menu
                .capture_prev_vks
                .retain(|prev| keys.iter().any(|k| k.virtual_key == *prev));
            if let Some(new_key) = keys
                .iter()
                .map(|k| k.virtual_key)
                .find(|vk| !s.menu.capture_prev_vks.contains(vk))
            {
                apply_captured_vk(s, bind_index, secondary, label, new_key);
                invalidate_mouse_layout();
                dirty = true;
            }
        }
        if s.menu.open && drain_mouse(s) {
            dirty = true;
        }
        if dirty && s.menu.open {
            show(s);
        }
        return true;
    }
    let now = Instant::now();
    let mut act = pressed;
    match s.menu.repeat {
        _ if pressed & DIRECTIONS != 0 => {
            let d = pressed & DIRECTIONS;
            s.menu.repeat = Some((d & d.wrapping_neg(), now + REPEAT_AFTER));
        }
        Some((d, _)) if held & d == 0 => s.menu.repeat = None,
        Some((d, at)) if now >= at => {
            act |= d;
            s.menu.repeat = Some((d, now + REPEAT_EVERY));
        }
        _ => {}
    }
    let mut dirty = false;
    let was_capturing = s.menu.capturing.is_some();
    if act != 0 {
        act_on(s, act);
        invalidate_mouse_layout();
        dirty = true;
    }
    if s.menu.open && drain_mouse(s) {
        dirty = true;
    }
    if !was_capturing && s.menu.capturing.is_some() {
        s.menu.capture_prev_vks = keys.iter().map(|k| k.virtual_key).collect();
    }
    if dirty && s.menu.open {
        show(s);
    }
    true
}

fn drain_mouse(s: &mut State) -> bool {
    let mut changed = false;
    let events: Vec<MouseEvent> = {
        let mut q = MOUSE_EVENTS.lock().unwrap_or_else(|e| e.into_inner());
        std::mem::take(&mut *q)
    };
    for ev in events {
        if !s.menu.open {
            break;
        }
        match ev {
            MouseEvent::CaptureMouse(vk) => {
                if let Some((bind_index, secondary, label)) = s.menu.capturing {
                    apply_captured_vk(s, bind_index, secondary, label, vk);
                    invalidate_mouse_layout();
                    changed = true;
                }
            }
            MouseEvent::LeftClick(nx, ny) => {
                if s.menu.capturing.is_none() && classic_mouse_click(s, nx, ny) {
                    invalidate_mouse_layout();
                    changed = true;
                }
            }
            MouseEvent::RightClick => {
                if let Some((bind_index, secondary, label)) = s.menu.capturing {
                    apply_captured_vk(s, bind_index, secondary, label, 0x02);
                    invalidate_mouse_layout();
                    changed = true;
                } else if in_subview(s) {
                    // Cancel open inline edits, but do not dismiss the entire F10
                    // overlay on an accidental top-page right click.
                    act_on(s, BACK);
                    invalidate_mouse_layout();
                    changed = true;
                }
            }
            MouseEvent::Wheel(delta) => {
                if s.menu.capturing.is_some() {
                    continue;
                }
                s.menu.wheel_rem = s.menu.wheel_rem.saturating_add(i32::from(delta));
                let mut steps = 0i32;
                while s.menu.wheel_rem >= 120 {
                    s.menu.wheel_rem -= 120;
                    steps += 1;
                }
                while s.menu.wheel_rem <= -120 {
                    s.menu.wheel_rem += 120;
                    steps -= 1;
                }
                if steps != 0 {
                    let dir = if steps > 0 { UP } else { DOWN };
                    for _ in 0..steps.unsigned_abs().min(5) {
                        if !s.menu.open {
                            break;
                        }
                        act_on(s, dir);
                        invalidate_mouse_layout();
                        changed = true;
                    }
                }
            }
        }
    }
    changed
}

fn classic_hit_row_col(nx: f32, ny: f32) -> Option<(usize, i32)> {
    let layout = overlay::middle_layout()?;
    let grid = layout.grid?;
    let [x0, y0, x1, y1] = layout.rect;
    let rw = x1 - x0;
    let rh = y1 - y0;
    if rw <= 0.0 || rh <= 0.0 || nx < x0 || nx > x1 || ny < y0 || ny > y1 {
        return None;
    }
    let u = (nx - x0) / rw;
    let v = (ny - y0) / rh;
    let row_idx = grid.rows.iter().position(|&(ry0, ry1)| v >= ry0 && v < ry1)?;
    let col = if grid.col_w_u > 0.0 {
        ((u - grid.margin_u) / grid.col_w_u).floor() as i32
    } else {
        0
    };
    Some((row_idx, col))
}

fn classic_list_len(s: &State, page: usize) -> usize {
    if PAGES[page] == Page::Controls {
        controls_list_len(s.menu.controls_cat)
    } else {
        on_page(s, page).len()
    }
}

fn classic_mouse_click(s: &mut State, nx: f32, ny: f32) -> bool {
    if s.menu.capturing.is_some() {
        return false;
    }
    let Some((row_idx, col)) = classic_hit_row_col(nx, ny) else {
        return false;
    };
    // Row 0: title bar tabs (`[Picture] [Controls] [Untested]`).
    if row_idx == 0 {
        for (i, (c0, c1)) in classic_tab_columns().into_iter().enumerate() {
            if col >= i32::from(c0) && col < i32::from(c1) {
                if s.menu.page != i || s.menu.edit.is_some() {
                    s.menu.page = i;
                    s.menu.edit = None;
                    cancel_capture(s);
                    s.menu.note = None;
                    return true;
                }
                return false;
            }
        }
        return false;
    }
    if !(3..3 + VISIBLE).contains(&row_idx) {
        return false;
    }
    let page = s.menu.page;
    let target = s.menu.top[page] + (row_idx - 3);
    let len = classic_list_len(s, page);
    if target >= len {
        return false;
    }
    if s.menu.edit.is_some() {
        if s.menu.cursor[page] != target {
            s.menu.edit = None;
            s.menu.cursor[page] = target;
            s.menu.note = None;
            return true;
        }
        if col >= i32::from(VALUE_AT) && col < i32::from(VALUE_AT + 3) {
            act_on(s, LEFT);
        } else if col >= i32::from(WHEN_AT.saturating_sub(4)) && col < i32::from(WHEN_AT) {
            act_on(s, RIGHT);
        } else {
            act_on(s, CONFIRM);
        }
        return true;
    }
    let was_selected = s.menu.cursor[page] == target;
    s.menu.cursor[page] = target;
    if was_selected || col >= i32::from(VALUE_AT) {
        if PAGES[page] == Page::Controls
            && col >= i32::from(VALUE_AT)
            && col < i32::from(WHEN_AT)
            && let Some(ControlsRow::Keybind { bind_index, .. }) =
                controls_row(s.menu.controls_cat, target)
        {
            let (p, _) = mnk::control_pair(bind_index);
            let p_len = if p.is_empty() { 2 } else { p.chars().count().min(13) };
            let split = i32::from(VALUE_AT) + p_len as i32 + 1;
            if col >= split {
                act_on(s, REBIND_SECONDARY);
                return true;
            }
        }
        act_on(s, CONFIRM);
    } else {
        s.menu.note = None;
    }
    true
}

fn close(s: &mut State) {
    s.menu.open = false;
    s.menu.wheel_rem = 0;
    clear_mouse_queue();
    invalidate_mouse_layout();
    s.menu.edit = None;
    cancel_capture(s);
    s.menu.repeat = None;
    s.menu.note = None;
    s.menu.swallow = true;
    overlay::hide();
}

fn act_on(s: &mut State, act: u32) {
    let page = s.menu.page;
    s.menu.note = None;
    if PAGES[page] == Page::Controls {
        let len = controls_list_len(s.menu.controls_cat);
        let at = s.menu.cursor[page].min(len.saturating_sub(1));
        if let Some(e) = s.menu.edit {
            match controls_row(s.menu.controls_cat, at) {
                Some(ControlsRow::Category) => {
                    let n = CONTROLS_CAT_COUNT;
                    if act & (UP | LEFT) != 0 {
                        s.menu.edit = Some((e + n - 1) % n);
                    } else if act & (DOWN | RIGHT) != 0 {
                        s.menu.edit = Some((e + 1) % n);
                    } else if act & CONFIRM != 0 {
                        s.menu.edit = None;
                        if s.menu.controls_cat != e {
                            s.menu.controls_cat = e;
                            s.menu.cursor[page] = 0;
                            s.menu.top[page] = 0;
                        }
                    } else if act & BACK != 0 {
                        s.menu.edit = None;
                    }
                }
                Some(ControlsRow::MouseSensitivity) => {
                    let n = mnk::SENSITIVITY_PRESETS.len();
                    if act & (UP | LEFT) != 0 {
                        s.menu.edit = Some((e + n - 1) % n);
                    } else if act & (DOWN | RIGHT) != 0 {
                        s.menu.edit = Some((e + 1) % n);
                    } else if act & CONFIRM != 0 {
                        s.menu.edit = None;
                        let val = mnk::SENSITIVITY_PRESETS[e];
                        mnk::set_mouse_sensitivity_str(val);
                        s.menu.note = Some(format!(
                            "{}: {val} (saved to controls.ini).",
                            larp_core::i18n::text("menu.controls.mouse.sensitivity")
                        ));
                    } else if act & BACK != 0 {
                        s.menu.edit = None;
                    }
                }
                _ => {
                    s.menu.edit = None;
                }
            }
            return;
        }
        if act & UP != 0 {
            s.menu.cursor[page] = (at + len - 1) % len;
        } else if act & DOWN != 0 {
            s.menu.cursor[page] = (at + 1) % len;
        } else if act & (LEFT | PREV_PAGE) != 0 {
            s.menu.page = (page + PAGES.len() - 1) % PAGES.len();
        } else if act & (RIGHT | NEXT_PAGE) != 0 {
            s.menu.page = (page + 1) % PAGES.len();
        } else if act & (CONFIRM | REBIND_SECONDARY) != 0 {
            let is_sec = (act & REBIND_SECONDARY != 0) || s.menu.shift_held;
            match controls_row(s.menu.controls_cat, at) {
                Some(ControlsRow::Category) => {
                    if act & REBIND_SECONDARY != 0 {
                        s.menu.controls_cat = (s.menu.controls_cat + 1) % CONTROLS_CAT_COUNT;
                        s.menu.cursor[page] = 0;
                        s.menu.top[page] = 0;
                    } else {
                        s.menu.edit = Some(s.menu.controls_cat);
                    }
                }
                Some(ControlsRow::MouseSensitivity) => {
                    s.menu.edit = Some(sensitivity_preset_index());
                }
                Some(ControlsRow::MouseInvertY) => {
                    let next = !mnk::mouse_invert_y_setting();
                    mnk::set_mouse_invert_y(next);
                    s.menu.note = Some(format!(
                        "{}: {} (saved to controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.invert_y"),
                        bool_label(next)
                    ));
                }
                Some(ControlsRow::WheelInvert) => {
                    let next = !mnk::wheel_invert_setting();
                    mnk::set_wheel_invert(next);
                    s.menu.note = Some(format!(
                        "{}: {} (saved to controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.wheel_invert"),
                        bool_label(next)
                    ));
                }
                Some(ControlsRow::VehicleAutoCenter) => {
                    let next = !mnk::vehicle_auto_center_setting();
                    mnk::set_vehicle_auto_center(next);
                    s.menu.note = Some(format!(
                        "{}: {} (saved to controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.auto_center"),
                        bool_label(next)
                    ));
                }
                Some(ControlsRow::Keybind { label, bind_index }) => {
                    s.menu.capturing = Some((bind_index, is_sec, label));
                    CAPTURING.store(true, Ordering::Relaxed);
                }
                Some(ControlsRow::ResetAll) => {
                    if act & CONFIRM != 0 {
                        mnk::reset_all_controls();
                        s.menu.note = Some(
                            "All controls & mouse settings reset to defaults (controls.ini)."
                                .to_owned(),
                        );
                    }
                }
                None => {}
            }
        } else if act & RESET_KEY != 0 {
            match controls_row(s.menu.controls_cat, at) {
                Some(ControlsRow::MouseSensitivity) => {
                    mnk::set_mouse_sensitivity_str("1.0");
                    s.menu.note = Some(format!(
                        "{}: reset to 1.0 (controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.sensitivity")
                    ));
                }
                Some(ControlsRow::MouseInvertY) => {
                    mnk::set_mouse_invert_y(false);
                    s.menu.note = Some(format!(
                        "{}: reset to {} (controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.invert_y"),
                        bool_label(false)
                    ));
                }
                Some(ControlsRow::WheelInvert) => {
                    mnk::set_wheel_invert(false);
                    s.menu.note = Some(format!(
                        "{}: reset to {} (controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.wheel_invert"),
                        bool_label(false)
                    ));
                }
                Some(ControlsRow::VehicleAutoCenter) => {
                    mnk::set_vehicle_auto_center(true);
                    s.menu.note = Some(format!(
                        "{}: reset to {} (controls.ini).",
                        larp_core::i18n::text("menu.controls.mouse.auto_center"),
                        bool_label(true)
                    ));
                }
                Some(ControlsRow::Keybind { label, bind_index }) => {
                    mnk::reset_control_default(bind_index);
                    s.menu.note = Some(format!(
                        "{label}: reset to {} (controls.ini).",
                        mnk::control_pair_display(bind_index)
                    ));
                }
                _ => {}
            }
        } else if act & CLEAR_KEY != 0
            && let Some(ControlsRow::Keybind { label, bind_index }) =
                controls_row(s.menu.controls_cat, at)
        {
            if s.menu.shift_held {
                mnk::clear_control_slot(bind_index, true);
                s.menu.note = Some(format!(
                    "{label}: secondary cleared (controls.ini)."
                ));
            } else {
                mnk::clear_control(bind_index);
                s.menu.note = Some(format!("{label}: cleared (controls.ini)."));
            }
        } else if act & BACK != 0 {
            close(s);
            return;
        }
        let page = s.menu.page;
        let len = controls_list_len(s.menu.controls_cat);
        let at = s.menu.cursor[page].min(len.saturating_sub(1));
        let top = &mut s.menu.top[page];
        if at < *top {
            *top = at;
        } else if at >= *top + VISIBLE {
            *top = at + 1 - VISIBLE;
        }
        return;
    }
    let list = on_page(s, page);
    let at = s.menu.cursor[page].min(list.len().saturating_sub(1));
    let Some(&o) = list.get(at) else { return };
    if let Some(e) = s.menu.edit {
        let n = s.opts[o].def.choices.len() + 1;
        if act & (UP | LEFT) != 0 {
            s.menu.edit = Some((e + n - 1) % n);
        } else if act & (DOWN | RIGHT) != 0 {
            s.menu.edit = Some((e + 1) % n);
        } else if act & CONFIRM != 0 {
            s.menu.edit = None;
            change(s, o, pick(e));
        } else if act & BACK != 0 {
            s.menu.edit = None;
        }
        return;
    }
    if act & UP != 0 {
        s.menu.cursor[page] = (at + list.len() - 1) % list.len();
    } else if act & DOWN != 0 {
        s.menu.cursor[page] = (at + 1) % list.len();
    } else if act & (LEFT | PREV_PAGE) != 0 {
        s.menu.page = (page + PAGES.len() - 1) % PAGES.len();
    } else if act & (RIGHT | NEXT_PAGE) != 0 {
        s.menu.page = (page + 1) % PAGES.len();
    } else if act & CONFIRM != 0 {
        match s.opts[o].def.env.filter(|_| s.opts[o].env.is_some()) {
            Some(var) => {
                s.menu.note = Some(larp_core::i18n::format("menu.note.fixed_by_env", &[&var]));
            }
            None => s.menu.edit = Some(index(s.opts[o].wanted)),
        }
    } else if act & BACK != 0 {
        close(s);
        return;
    }
    // The cursor's row stays in view.
    let page = s.menu.page;
    let at = s.menu.cursor[page];
    let top = &mut s.menu.top[page];
    if at < *top {
        *top = at;
    } else if at >= *top + VISIBLE {
        *top = at + 1 - VISIBLE;
    }
}

/// The file's value of option `o` becomes `to`: written to the file at
/// once, and given to the title at once or at the next start.
fn change(s: &mut State, o: usize, to: Pick) {
    let opt = &mut s.opts[o];
    if opt.wanted == to && opt.custom_value.is_none() {
        return;
    }
    let (was, def) = (opt.text(opt.wanted), opt.def);
    opt.wanted = to;
    opt.custom_value = None;
    let text = to.map_or("default", |i| def.choices[i].text);
    s.file.set(def.key, text, def.page);
    let saved = match save(&s.path, &s.file.text()) {
        Ok(()) => format!("written to {}", s.path.display()),
        Err(e) => format!("not written to {} ({e})", s.path.display()),
    };
    let opt = &mut s.opts[o];
    let when = match opt.when(s.live) {
        w @ (When::Now | When::Reset) if !def.target.in_block() => {
            opt.running = to;
            super::ours(def.target, to.map(|i| def.choices[i].value));
            if w == When::Now { "at once, by the layer" } else { "at the title's frame reset, which the layer asks for" }
                .to_owned()
        }
        w @ (When::Now | When::Reset) => {
            opt.queued = Some(to);
            QUEUED.store(true, std::sync::atomic::Ordering::Release);
            if w == When::Now { "at once" } else { "at once, by the title's frame reset" }.to_owned()
        }
        When::Start(why) => format!("at the next start ({why})"),
    };
    println!(
        "settings       menu: {} {} -> {}, {when}; {saved}",
        def.key,
        was,
        opt.text(to)
    );
    if def.target == Target::Upscaler
        && s.live
        && let Some(taa) = s.opts.iter_mut().find(|opt| opt.def.key == "taa")
        && taa.wanted.is_none()
        && taa.running.is_none()
        && taa.env.is_none()
    {
        taa.queued = Some(None);
        QUEUED.store(true, std::sync::atomic::Ordering::Release);
    }
}

/// Words / characters of `text` in lines of at most `width` display columns.
fn wrap(text: &str, width: usize) -> Vec<String> {
    let mut lines = vec![String::new()];
    let mut col = 0usize;
    let mut is_first_word = true;
    for word in text.split_whitespace() {
        let word_w = larp_core::i18n::display_width(word);
        let need_space = usize::from(!is_first_word && col > 0);
        if col > 0 && col + need_space + word_w <= width {
            let line = lines.last_mut().expect("one line at least");
            if need_space > 0 {
                line.push(' ');
                col += 1;
            }
            line.push_str(word);
            col += word_w;
        } else if word_w <= width {
            if col > 0 {
                lines.push(String::new());
            }
            let line = lines.last_mut().expect("one line at least");
            line.push_str(word);
            col = word_w;
        } else {
            // Long CJK run or unspaced token: break on char boundaries by display width.
            if col > 0 && need_space > 0 {
                let first_cw = word.chars().next().map_or(1, larp_core::i18n::char_width);
                if col + 1 + first_cw <= width {
                    lines.last_mut().expect("one line at least").push(' ');
                    col += 1;
                } else {
                    lines.push(String::new());
                    col = 0;
                }
            }
            for ch in word.chars() {
                let cw = larp_core::i18n::char_width(ch);
                if col > 0 && col + cw > width {
                    lines.push(String::new());
                    col = 0;
                }
                lines.last_mut().expect("one line at least").push(ch);
                col += cw;
            }
        }
        is_first_word = false;
    }
    lines
}

/// Clips `text` so its display width is at most `max_cols`, appending `...` when truncated.
fn fit_ellipsis(text: &str, max_cols: usize) -> String {
    if larp_core::i18n::display_width(text) <= max_cols {
        return text.to_owned();
    }
    if max_cols <= 3 {
        let mut used = 0usize;
        return text
            .chars()
            .take_while(|&c| {
                let cw = larp_core::i18n::char_width(c);
                if used + cw <= max_cols {
                    used += cw;
                    true
                } else {
                    false
                }
            })
            .collect();
    }
    let limit = max_cols - 3;
    let mut used = 0usize;
    let mut out: String = text
        .chars()
        .take_while(|&c| {
            let cw = larp_core::i18n::char_width(c);
            if used + cw <= limit {
                used += cw;
                true
            } else {
                false
            }
        })
        .collect();
    out.push_str("...");
    out
}

fn span(column: u16, text: impl Into<String>, tone: Tone) -> Span {
    Span {
        column,
        text: text.into(),
        tone,
    }
}

fn row(band: Band, spans: Vec<Span>) -> Row {
    Row { band, spans }
}

fn rule() -> Row {
    row(Band::Rule, Vec::new())
}

fn cas_slider_text(text: &str) -> String {
    let val = text
        .trim_start_matches(|c: char| !c.is_ascii_digit() && c != '.')
        .trim_end_matches(')')
        .parse::<f32>()
        .unwrap_or(0.5)
        .clamp(0.0, 1.0);
    let filled = (val * 10.0).round() as usize;
    let empty = 10usize.saturating_sub(filled);
    format!("[{}{}] {:.1}", "|".repeat(filled), "-".repeat(empty), val)
}

fn format_option_value(opt: &super::Opt, text: String) -> String {
    if opt.def.target == Target::CasSharpness {
        cas_slider_text(&text)
    } else {
        text
    }
}

fn when_text(when: When) -> (&'static str, Tone) {
    match when {
        When::Now => (larp_core::i18n::text("menu.when.now"), Tone::Now),
        When::Reset => (larp_core::i18n::text("menu.when.reset"), Tone::Now),
        When::Start(_) => (larp_core::i18n::text("menu.when.start"), Tone::Later),
    }
}

fn setting_label(def: &larp_game::settings::Setting) -> &str {
    let key = format!("setting.{}.label", def.key);
    larp_core::i18n::lookup(&key).unwrap_or(def.label)
}

fn setting_about(def: &larp_game::settings::Setting) -> &str {
    let key = format!("setting.{}.about", def.key);
    larp_core::i18n::lookup(&key).unwrap_or(def.about)
}

/// The classic panel's tab names.
fn classic_tab_names() -> [&'static str; 3] {
    [
        larp_core::i18n::text("menu.page.picture"),
        larp_core::i18n::text("menu.page.controls"),
        larp_core::i18n::text("menu.page.untested"),
    ]
}

/// The columns each tab of the title row takes, from its first to past its last: right-aligned at the panel's
/// edge, for the title row and the mouse's hit-testing alike.
fn classic_tab_columns() -> Vec<(u16, u16)> {
    let page_names = classic_tab_names();
    let tabs_width: u16 = page_names
        .iter()
        .map(|name| larp_core::i18n::display_width(name) as u16 + 4)
        .sum();
    let mut column = (COLUMNS - 2).saturating_sub(tabs_width);
    let mut cols = Vec::with_capacity(page_names.len());
    for name in &page_names {
        let width = larp_core::i18n::display_width(name) as u16 + 4;
        cols.push((column, column + width));
        column += width;
    }
    cols
}

/// The panel for the menu as it stands, shown from the next present.
fn show(s: &State) {
    let page = s.menu.page;
    let is_controls = PAGES[page] == Page::Controls;
    let list = if is_controls { Vec::new() } else { on_page(s, page) };
    let list_len = if is_controls {
        controls_list_len(s.menu.controls_cat)
    } else {
        list.len()
    };
    let at = s.menu.cursor[page].min(list_len.saturating_sub(1));
    let top = s.menu.top[page];
    let mut rows = Vec::new();
    let mut title = vec![span(1, larp_core::i18n::text("menu.title"), Tone::Heading)];
    let page_names = classic_tab_names();
    let cols = classic_tab_columns();
    for (i, name) in page_names.iter().enumerate() {
        let tone = if i == page { Tone::Rgb(overlay::ACCENT_HOV) } else { Tone::Dim };
        let text = if i == page {
            format!("[{name}]")
        } else {
            format!(" {name} ")
        };
        title.push(span(cols[i].0, text, tone));
    }
    rows.push(row(Band::Title, title));
    let about_page = match PAGES[page] {
        Page::Picture => larp_core::i18n::text("menu.page_about.picture"),
        Page::Controls => larp_core::i18n::text("menu.page_about.controls"),
        Page::Untested => larp_core::i18n::text("menu.page_about.untested"),
    };
    let count = format!("{}/{}", at + 1, list_len);
    let count_col = (COLUMNS - 2).saturating_sub(larp_core::i18n::display_width(&count) as u16);
    let about_room = usize::from(count_col).saturating_sub(2);
    rows.push(row(
        Band::Plain,
        vec![
            span(1, fit_ellipsis(about_page, about_room), Tone::Dim),
            span(count_col, count, Tone::Dim),
        ],
    ));
    rows.push(rule());
    let has_scroll = list_len > VISIBLE;
    let (thumb_start, thumb_len) = if has_scroll {
        let len = ((VISIBLE * VISIBLE) / list_len).max(1).min(VISIBLE);
        let max_top = list_len.saturating_sub(VISIBLE).max(1);
        let start = (top * (VISIBLE - len) + max_top / 2) / max_top;
        (start, len)
    } else {
        (0, 0)
    };
    for slot in 0..VISIBLE {
        let scroll_thumb = has_scroll && slot >= thumb_start && slot < thumb_start + thumb_len;
        if is_controls {
            let idx = top + slot;
            let Some(ctrl_row) = controls_row(s.menu.controls_cat, idx) else {
                rows.push(row(Band::Plain, Vec::new()));
                continue;
            };
            let selected = idx == at;
            let label_tone = if selected { Tone::Heading } else { Tone::Text };
            let mut spans = Vec::with_capacity(4);
            if selected {
                spans.push(span(0, ">", Tone::Rgb(overlay::ACCENT)));
            }
            let mut row_editing = false;
            match ctrl_row {
                ControlsRow::Category => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.controls.category"), LABEL_W),
                        label_tone,
                    ));
                    if let Some(e) = s.menu.edit.filter(|_| selected) {
                        row_editing = true;
                        let inner = fit_ellipsis(controls_cat_label(e), VALUE_W.saturating_sub(4));
                        spans.push(span(VALUE_AT, format!("< {inner} >"), Tone::Heading));
                    } else {
                        spans.push(span(
                            VALUE_AT,
                            fit_ellipsis(controls_cat_label(s.menu.controls_cat), VALUE_W),
                            Tone::Value,
                        ));
                    }
                    let cat_count = format!("{}/{}", s.menu.controls_cat + 1, CONTROLS_CAT_COUNT);
                    spans.push(span(WHEN_AT, fit_ellipsis(&cat_count, WHEN_W), Tone::Dim));
                }
                ControlsRow::MouseSensitivity => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(
                            larp_core::i18n::text("menu.controls.mouse.sensitivity"),
                            LABEL_W,
                        ),
                        label_tone,
                    ));
                    if let Some(e) = s.menu.edit.filter(|_| selected) {
                        row_editing = true;
                        let inner = fit_ellipsis(
                            mnk::SENSITIVITY_PRESETS[e],
                            VALUE_W.saturating_sub(4),
                        );
                        spans.push(span(VALUE_AT, format!("< {inner} >"), Tone::Heading));
                    } else {
                        spans.push(span(
                            VALUE_AT,
                            fit_ellipsis(&mnk::mouse_sensitivity_setting(), VALUE_W),
                            Tone::Value,
                        ));
                    }
                    spans.push(span(
                        WHEN_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                        Tone::Now,
                    ));
                }
                ControlsRow::MouseInvertY => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(
                            larp_core::i18n::text("menu.controls.mouse.invert_y"),
                            LABEL_W,
                        ),
                        label_tone,
                    ));
                    spans.push(span(
                        VALUE_AT,
                        fit_ellipsis(bool_label(mnk::mouse_invert_y_setting()), VALUE_W),
                        Tone::Value,
                    ));
                    spans.push(span(
                        WHEN_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                        Tone::Now,
                    ));
                }
                ControlsRow::WheelInvert => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(
                            larp_core::i18n::text("menu.controls.mouse.wheel_invert"),
                            LABEL_W,
                        ),
                        label_tone,
                    ));
                    spans.push(span(
                        VALUE_AT,
                        fit_ellipsis(bool_label(mnk::wheel_invert_setting()), VALUE_W),
                        Tone::Value,
                    ));
                    spans.push(span(
                        WHEN_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                        Tone::Now,
                    ));
                }
                ControlsRow::VehicleAutoCenter => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(
                            larp_core::i18n::text("menu.controls.mouse.auto_center"),
                            LABEL_W,
                        ),
                        label_tone,
                    ));
                    spans.push(span(
                        VALUE_AT,
                        fit_ellipsis(bool_label(mnk::vehicle_auto_center_setting()), VALUE_W),
                        Tone::Value,
                    ));
                    spans.push(span(
                        WHEN_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                        Tone::Now,
                    ));
                }
                ControlsRow::Keybind { label, bind_index } => {
                    spans.push(span(LABEL_AT, fit_ellipsis(label, LABEL_W), label_tone));
                    if let Some((_, is_sec, _)) = s.menu.capturing.filter(|_| selected) {
                        row_editing = true;
                        let (p, sec) = mnk::control_pair(bind_index);
                        let p_disp = if p.is_empty() { "--" } else { p.as_str() };
                        let s_disp = if sec.is_empty() { "--" } else { sec.as_str() };
                        let cap_text = if is_sec {
                            format!("{} | <Press key>", fit_ellipsis(p_disp, 12))
                        } else {
                            format!("<Press key> | {}", fit_ellipsis(s_disp, 12))
                        };
                        spans.push(span(
                            VALUE_AT,
                            fit_ellipsis(&cap_text, VALUE_W),
                            Tone::Heading,
                        ));
                        spans.push(span(WHEN_AT, fit_ellipsis("Esc cancel", WHEN_W), Tone::Later));
                    } else {
                        spans.push(span(
                            VALUE_AT,
                            fit_ellipsis(&mnk::control_pair_display(bind_index), VALUE_W),
                            Tone::Value,
                        ));
                        spans.push(span(
                            WHEN_AT,
                            fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                            Tone::Now,
                        ));
                    }
                }
                ControlsRow::ResetAll => {
                    spans.push(span(
                        LABEL_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.controls.reset_all"), LABEL_W),
                        label_tone,
                    ));
                    spans.push(span(VALUE_AT, fit_ellipsis("Press Enter", VALUE_W), Tone::Value));
                    spans.push(span(
                        WHEN_AT,
                        fit_ellipsis(larp_core::i18n::text("menu.when.now"), WHEN_W),
                        Tone::Now,
                    ));
                }
            }
            rows.push(row(
                Band::Option {
                    selected,
                    editing: row_editing,
                    val_col: VALUE_AT,
                    val_end: WHEN_AT - 1,
                    scroll_track: has_scroll,
                    scroll_thumb,
                },
                spans,
            ));
            continue;
        }
        let Some(&o) = list.get(top + slot) else {
            rows.push(row(Band::Plain, Vec::new()));
            continue;
        };
        let opt = &s.opts[o];
        let selected = top + slot == at;
        let editing = selected && opt.env.is_none() && s.menu.edit.is_some();
        let label_tone = if selected { Tone::Heading } else { Tone::Text };
        let mut spans = Vec::with_capacity(4);
        if selected {
            spans.push(span(0, ">", Tone::Rgb(overlay::ACCENT)));
        }
        spans.push(span(LABEL_AT, fit_ellipsis(setting_label(opt.def), LABEL_W), label_tone));
        match (&opt.env, s.menu.edit.filter(|_| selected)) {
            (Some((text, _)), _) => {
                spans.push(span(
                    VALUE_AT,
                    fit_ellipsis(text, VALUE_W),
                    Tone::Rgb(overlay::ROSE_SOFT),
                ));
                spans.push(span(
                    WHEN_AT,
                    fit_ellipsis(larp_core::i18n::text("menu.when.env"), WHEN_W),
                    Tone::Rgb(overlay::ACCENT),
                ));
            }
            (None, Some(e)) => {
                let raw = format_option_value(opt, opt.display_text(pick(e)));
                let inner = fit_ellipsis(&raw, VALUE_W.saturating_sub(4));
                spans.push(span(VALUE_AT, format!("< {inner} >"), Tone::Heading));
                let (w, t) = when_text(opt.when(s.live));
                spans.push(span(WHEN_AT, fit_ellipsis(w, WHEN_W), t));
            }
            (None, None) => {
                let raw = format_option_value(opt, opt.display_current());
                spans.push(span(
                    VALUE_AT,
                    fit_ellipsis(&raw, VALUE_W),
                    Tone::Value,
                ));
                let (w, t) = when_text(opt.when(s.live));
                spans.push(span(WHEN_AT, fit_ellipsis(w, WHEN_W), t));
            }
        }
        rows.push(row(
            Band::Option {
                selected,
                editing,
                val_col: VALUE_AT,
                val_end: WHEN_AT - 1,
                scroll_track: has_scroll,
                scroll_thumb,
            },
            spans,
        ));
    }
    rows.push(rule());
    let (about_text, effect_str, effect_tone, state_line, show_no_hooks) = if is_controls {
        let about = match controls_row(s.menu.controls_cat, at) {
            Some(ControlsRow::Category) => {
                "Select Mouse & Camera or one of 8 keybind categories (Enter then Left/Right to choose, Space for next).".to_owned()
            }
            Some(ControlsRow::MouseSensitivity) => {
                "Adjust how fast the camera turns (controls.ini: sensitivity, default: 1.0). Enter chooses, Del resets.".to_owned()
            }
            Some(ControlsRow::MouseInvertY) => {
                "Flip up and down camera movement (controls.ini: invert_y, default: off). Enter toggles, Del resets.".to_owned()
            }
            Some(ControlsRow::WheelInvert) => {
                "Reverse scroll direction in menus and weapon wheels (controls.ini: wheel_invert, default: off). Enter toggles, Del resets.".to_owned()
            }
            Some(ControlsRow::VehicleAutoCenter) => {
                "Gently centers the camera behind you while driving (controls.ini: vehicle_auto_center, default: on). Enter toggles, Del resets.".to_owned()
            }
            Some(ControlsRow::Keybind { bind_index, .. }) => {
                let def = &mnk::CONTROL_BINDS[bind_index];
                format!(
                    "controls.ini: {} (default: {}). Enter rebinds Primary, Space rebinds Secondary, Del resets, Bksp clears.",
                    def.ini_key,
                    mnk::control_default_pair_display(bind_index)
                )
            }
            Some(ControlsRow::ResetAll) | None => {
                "Restores all 21 keybinds and 4 mouse/camera settings in controls.ini to default values immediately.".to_owned()
            }
        };
        (
            about,
            "Takes effect at once (controls.ini + live prompt icons).".to_owned(),
            Tone::Now,
            String::new(),
            false,
        )
    } else {
        let selected = list.get(at).map(|&o| &s.opts[o]);
        let about = selected.map_or_else(String::new, |o| setting_about(o.def).to_owned());
        let (effect, effect_tone, state_line) = match selected {
            Some(o) => match (&o.env, o.def.env) {
                (Some((text, _)), Some(var)) => (
                    larp_core::i18n::format("menu.effect.env", &[&var, text]),
                    Tone::Rgb(overlay::ROSE_SOFT),
                    String::new(),
                ),
                _ => {
                    let when = o.when(s.live);
                    let tone = if matches!(when, When::Now | When::Reset) {
                        Tone::Now
                    } else {
                        Tone::Later
                    };
                    let running = if o.wanted != o.running && !matches!(when, When::Now | When::Reset) {
                        larp_core::i18n::format("menu.status.this_run", &[&o.display_text(o.running)])
                    } else {
                        super::ours_status(o.def.target)
                    };
                    (file::when_localized(when), tone, running)
                }
            },
            None => (String::new(), Tone::Dim, String::new()),
        };
        let no_hooks = s.manager.is_none() && selected.is_some_and(|o| o.def.target.in_block());
        (about, effect, effect_tone, state_line, no_hooks)
    };
    let mut about = wrap(&about_text, (COLUMNS - 2) as usize);
    about.resize(ABOUT_ROWS, String::new());
    for line in about.into_iter().take(ABOUT_ROWS) {
        rows.push(row(Band::Card, vec![span(1, line, Tone::Text)]));
    }
    let mut effect = wrap(&effect_str, (COLUMNS - 2) as usize);
    effect.resize(EFFECT_ROWS, String::new());
    for line in effect.into_iter().take(EFFECT_ROWS) {
        rows.push(row(Band::Card, vec![span(1, line, effect_tone)]));
    }
    let line = s.menu.note.clone().unwrap_or(state_line);
    let note_tone = if is_controls && s.menu.note.is_some() {
        Tone::Rgb(overlay::ACCENT_HOV)
    } else {
        Tone::Rgb(overlay::ROSE_SOFT)
    };
    rows.push(row(Band::Card, vec![span(1, line, note_tone)]));
    if show_no_hooks {
        let last = rows.len() - 1;
        rows[last] = row(
            Band::Card,
            vec![span(
                1,
                larp_core::i18n::text("menu.status.no_hooks"),
                Tone::Rgb(overlay::ACCENT_HOV),
            )],
        );
    }
    rows.push(row(
        Band::Card,
        vec![span(
            1,
            fit_ellipsis(&larp_gpu::overlay::memory_rdna_status(), (COLUMNS - 2) as usize),
            Tone::Dim,
        )],
    ));
    rows.push(rule());
    let hints = if s.menu.capturing.is_some() {
        larp_core::i18n::text("menu.hints.controls_capture")
    } else if s.menu.edit.is_some() {
        larp_core::i18n::text("menu.hints.edit")
    } else if is_controls {
        larp_core::i18n::text("menu.hints.controls")
    } else {
        larp_core::i18n::text("menu.hints.browse")
    };
    rows.push(row(Band::Plain, vec![span(1, hints, Tone::Dim)]));
    overlay::show(Panel {
        columns: COLUMNS,
        rows,
    });
}
#[cfg(test)]
mod mouse_tests {
    use super::*;

    static MOUSE_TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn classic_tab_columns_are_ordered_and_fit_within_panel() {
        let cols = classic_tab_columns();
        assert_eq!(cols.len(), PAGES.len());
        for i in 0..cols.len() {
            assert!(cols[i].0 < cols[i].1);
            assert!(cols[i].1 <= COLUMNS);
            if i + 1 < cols.len() {
                assert!(cols[i].1 <= cols[i + 1].0);
            }
        }
    }

    fn test_state(menu: Menu) -> super::super::State {
        super::super::State {
            path: std::path::PathBuf::new(),
            file: super::super::file::File::parse(""),
            opts: larp_game::settings::SETTINGS
                .iter()
                .map(|def| super::super::Opt {
                    def,
                    wanted: None,
                    custom_value: None,
                    running: None,
                    queued: None,
                    title: None,
                    env: None,
                })
                .collect(),
            menu,
            manager: None,
            live: false,
            applied: false,
        }
    }

    #[test]
    fn right_click_cancels_subviews_without_closing_top_page() {
        let _guard = MOUSE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut menu = Menu::default();
        menu.open = true;
        let mut s = test_state(menu);
        clear_mouse_queue();
        on_mouse_right_click();
        assert!(!drain_mouse(&mut s), "top-page right click should not mutate menu");
        assert!(s.menu.open, "stray right click on top page must not close F10");

        let mut menu = Menu::default();
        menu.open = true;
        menu.edit = Some(1);
        let mut s = test_state(menu);
        clear_mouse_queue();
        on_mouse_right_click();
        assert!(drain_mouse(&mut s), "right click should cancel classic inline edit");
        assert!(s.menu.open, "cancelling edit must keep F10 open");
        assert!(s.menu.edit.is_none(), "right click must cancel classic inline edit");
    }

    #[test]
    fn click_between_state_change_and_redraw_misses_safely() {
        let _guard = MOUSE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut menu = Menu::default();
        menu.open = true;
        let mut s = test_state(menu);
        clear_mouse_queue();
        act_on(&mut s, NEXT_PAGE);
        invalidate_mouse_layout();
        on_mouse_click(0.25, 0.25);
        assert!(!drain_mouse(&mut s), "stale click before redraw must miss safely");
        assert!(s.menu.open);
        assert_eq!(s.menu.page, 1, "tab switched by keyboard");
        assert!(overlay::middle_layout().is_none(), "layout remains cleared until present redraws");
    }

    #[test]
    fn wheel_accumulates_partial_detents_before_stepping() {
        let _guard = MOUSE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut menu = Menu::default();
        menu.open = true;
        let mut s = test_state(menu);
        clear_mouse_queue();
        for _ in 0..3 {
            on_mouse_wheel(-30);
            assert!(!drain_mouse(&mut s), "partial detent must not step prematurely");
            assert_eq!(s.menu.cursor[0], 0);
        }
        assert_eq!(s.menu.wheel_rem, -90);
        on_mouse_wheel(-30);
        assert!(drain_mouse(&mut s), "accumulated -120 should step once");
        assert_eq!(s.menu.cursor[0], 1);
        assert_eq!(s.menu.wheel_rem, 0);
    }

    #[test]
    fn fit_ellipsis_clips_ascii_and_cjk_with_bounds() {
        assert_eq!(fit_ellipsis("Settings", 8), "Settings");
        assert_eq!(fit_ellipsis("Very long option label", 10), "Very lo...");
        assert_eq!(fit_ellipsis("abc", 3), "abc");
        assert_eq!(fit_ellipsis("abcd", 3), "abc");
        assert_eq!(fit_ellipsis("中文测试字符串", 7), "中文...");
        assert!(larp_core::i18n::display_width(&fit_ellipsis("中文测试字符串", 7)) <= 7);
    }

    #[test]
    fn option_columns_never_overlap_across_all_settings() {
        let s = test_state(Menu::default());
        for opt in &s.opts {
            let label = fit_ellipsis(setting_label(opt.def), LABEL_W);
            let value = fit_ellipsis(&opt.display_current(), VALUE_W);
            let editing = format!("< {} >", fit_ellipsis(&opt.display_current(), VALUE_W.saturating_sub(4)));
            let (when_str, _) = when_text(opt.when(true));
            let when_clipped = fit_ellipsis(when_str, WHEN_W);

            let label_end = usize::from(LABEL_AT) + larp_core::i18n::display_width(&label);
            let value_end = usize::from(VALUE_AT) + larp_core::i18n::display_width(&value);
            let edit_end = usize::from(VALUE_AT) + larp_core::i18n::display_width(&editing);
            let when_end = usize::from(WHEN_AT) + larp_core::i18n::display_width(&when_clipped);

            assert!(label_end + 2 <= usize::from(VALUE_AT), "label collided for {}", opt.def.key);
            assert!(value_end + 2 <= usize::from(WHEN_AT), "value collided for {}", opt.def.key);
            assert!(edit_end + 2 <= usize::from(WHEN_AT), "edit value collided for {}", opt.def.key);
            assert!(when_end <= usize::from(COLUMNS) - 2, "when overflowed for {}", opt.def.key);
        }
        let borderless = s.opts.iter().find(|o| o.def.key == "borderless").unwrap();
        assert_eq!(borderless.display_current(), "default (auto)");
    }

    #[test]
    fn controls_categories_switch_and_left_right_keeps_tab_navigation() {
        let _guard = MOUSE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut menu = Menu::default();
        menu.open = true;
        menu.page = 1; // Controls
        let mut s = test_state(menu);

        assert_eq!(controls_list_len(s.menu.controls_cat), 6);
        assert_eq!(s.menu.controls_cat, CONTROLS_CAT_MOUSE);

        // Right on Controls switches to Untested tab cleanly without getting stuck.
        act_on(&mut s, RIGHT);
        assert_eq!(s.menu.page, 2);
        act_on(&mut s, LEFT);
        assert_eq!(s.menu.page, 1);

        // Enter on Category row opens inline selector; Right chooses On Foot; Enter applies.
        act_on(&mut s, CONFIRM);
        assert_eq!(s.menu.edit, Some(0));
        act_on(&mut s, RIGHT);
        assert_eq!(s.menu.edit, Some(1));
        act_on(&mut s, CONFIRM);
        assert_eq!(s.menu.edit, None);
        assert_eq!(s.menu.controls_cat, 1);
        assert_eq!(controls_list_len(s.menu.controls_cat), 23);

        // Space on a Keybind row starts Secondary capture; F10/Esc are rejected safely.
        act_on(&mut s, DOWN);
        act_on(&mut s, REBIND_SECONDARY);
        assert_eq!(s.menu.capturing, Some((0, true, "Move Forward")));
        apply_captured_vk(&mut s, 0, true, "Move Forward", 0x79);
        assert!(s.menu.capturing.is_none());
        assert!(s.menu.note.as_deref().is_some_and(|n| n.contains("reserved")));
    }
}
