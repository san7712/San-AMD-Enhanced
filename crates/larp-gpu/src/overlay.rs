//! Panels of text the layer draws over the frame it presents: the settings
//! menu (`larp_hle::settings`) in the middle, the performance panel
//! ([`perf`]) in the top left corner, and the pipelines' progress
//! (`crate::pipeline`) in the middle of the top, each shown and hidden on
//! its own.
//! Drawn on the host side, at the output size, after the title's frame is
//! copied into the swap chain's buffer.
//!
//! A panel is opaque. It is drawn into pixels on the processor once per
//! change of its content, into an upload buffer of its own, and each
//! present while it shows copies that buffer into the back buffer
//! (`CopyTextureRegion`), on either path a picture reaches the swap chain
//! by (`Host::present`, and frame generation's own presents). With none
//! shown, the present reads one flag and nothing else is done; nothing runs
//! on the recording threads.

mod font;
pub mod perf;

use std::sync::{Mutex, OnceLock};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;

/// The colour of a span of text.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Tone {
    Heading,
    Text,
    Dim,
    /// A value as it stands.
    Value,
    /// A value fixed elsewhere (by the environment).
    Fixed,
    /// "Takes effect at once".
    Now,
    /// "Takes effect at the next start".
    Later,
    /// A colour of its own (the performance panel's memory pools).
    Rgb([u8; 3]),
}

/// What a row is, which sets its height and its background.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Band {
    Plain,
    /// A card-styled row (`BgCard` surface with subtle `BorderSub` edges).
    Card,
    /// The panel's title row.
    Title,
    /// The row the cursor is on.
    Selected,
    /// An interactive option row with an optional value badge and scrollbar.
    Option {
        selected: bool,
        editing: bool,
        val_col: u16,
        val_end: u16,
        scroll_track: bool,
        scroll_thumb: bool,
    },
    /// A thin row with a line across.
    Rule,
    /// A bar graph across the row, oldest bar first, the newest against
    /// the right margin: each bar's height (255 the row's) and colour.
    /// Its spans are not drawn.
    Bars(Vec<(u8, Tone)>),
    /// A row of two lines' height whose first span is drawn at twice the
    /// size (each of its characters takes two columns); the other spans
    /// stand on its baseline.
    Head,
    /// A thin bar across the row, `thick` pixels high before scaling, a
    /// pixel below the row's top: a dim track, the parts laid on it from
    /// the left (each's length in 65,535ths of the track, and its colour),
    /// and a light mark across the row's height at `mark` (the same
    /// scale). The row is three pixels higher than the bar. Its spans are
    /// not drawn.
    Meter { parts: Vec<(u16, [u8; 3])>, mark: Option<u16>, thick: u8 },
}

/// Text at a column of the panel's grid.
#[derive(Debug, Clone, PartialEq)]
pub struct Span {
    pub column: u16,
    pub text: String,
    pub tone: Tone,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Row {
    pub band: Band,
    pub spans: Vec<Span>,
}

/// A panel: rows of spans on a grid `columns` characters wide (what is
/// past the edge is cut).
#[derive(Debug, Clone, PartialEq)]
pub struct Panel {
    pub columns: u16,
    pub rows: Vec<Row>,
}

/// A place a panel is drawn at, each with a panel of its own: the middle
/// of the output (the menu's, [`show`]), its top left corner
/// ([`show_in_corner`]) and the middle of its top ([`show_at_top`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Place {
    Middle = 0,
    Corner = 1,
    Top = 2,
}

const PLACES: [Place; 3] = [Place::Middle, Place::Corner, Place::Top];

/// A place's panel: whether it shows, its latest revision number, and the
/// panel with its number (one more at each content change, over all places).
struct Slot {
    shown: AtomicBool,
    number: AtomicU64,
    panel: Mutex<Option<(u64, Panel)>>,
}

static SLOTS: [Slot; 3] = [const {
    Slot {
        shown: AtomicBool::new(false),
        number: AtomicU64::new(0),
        panel: Mutex::new(None),
    }
}; 3];
/// Whether any panel shows: the one thing the present reads while none does.
static SHOWN: AtomicBool = AtomicBool::new(false);
/// Held while a place's flag and [`SHOWN`] change together, so that one
/// place hiding does not clear [`SHOWN`] while the other is being shown.
static CHANGING: Mutex<()> = Mutex::new(());
static NUMBER: AtomicU64 = AtomicU64::new(0);

fn put(place: Place, panel: Panel) {
    if place == Place::Middle {
        clear_middle_layout();
    }
    let slot = &SLOTS[place as usize];
    {
        let mut held = slot.panel.lock().unwrap_or_else(|e| e.into_inner());
        let unchanged = held.as_ref().is_some_and(|(_, existing)| *existing == panel);
        if !unchanged {
            let number = NUMBER.fetch_add(1, Ordering::Relaxed) + 1;
            *held = Some((number, panel));
            slot.number.store(number, Ordering::Release);
        }
    }
    if !slot.shown.load(Ordering::Acquire) {
        let _changing = CHANGING.lock().unwrap_or_else(|e| e.into_inner());
        slot.shown.store(true, Ordering::Release);
        SHOWN.store(true, Ordering::Release);
    }
}

fn take_away(place: Place) {
    let _changing = CHANGING.lock().unwrap_or_else(|e| e.into_inner());
    SLOTS[place as usize].shown.store(false, Ordering::Release);
    SHOWN.store(SLOTS.iter().any(|s| s.shown.load(Ordering::Acquire)), Ordering::Release);
}

/// Shows `panel` in the middle from the next present on, in place of the
/// one shown there.
pub fn show(panel: Panel) {
    put(Place::Middle, panel);
}

/// Normalized layout of the currently shown middle overlay (`Place::Middle`) in
/// output coordinates `[0..=1]`, updated whenever the middle panel redraws so
/// mouse hit-testing matches the rendered pixels across all resolutions and
/// ultrawide aspect-squeeze ratios.
///
/// The swap chain uses `DXGI_SCALING_STRETCH` (`host.rs`), stretching the full
/// output buffer onto the full window client rectangle independently on X and Y.
/// Aspect-mismatched monitors (`16:10`, `21:9`, `32:9`) are compensated by
/// pre-squeezing the overlay inside the output buffer (`squeeze_of` / `squeeze`)
/// and centering it there. Because [`record_middle_layout`] records the squeezed
/// bounds, normalized output coordinates `[0..=1]` equal normalized window client
/// coordinates `[0..=1]`.
#[derive(Debug, Clone, PartialEq)]
pub struct MiddleLayout {
    /// `[x0, y0, x1, y1]` of the drawn panel/picture inside the output (`0..=1`).
    pub rect: [f32; 4],
    /// Grid metrics for a text `Panel` (classic menu); `None` for painted overlays.
    pub grid: Option<PanelGrid>,
}

/// Normalized row/column geometry of a classic text `Panel` inside `MiddleLayout::rect`.
#[derive(Debug, Clone, PartialEq)]
pub struct PanelGrid {
    pub columns: u16,
    pub margin_u: f32,
    pub col_w_u: f32,
    pub rows: Vec<(f32, f32)>,
}

static MIDDLE_LAYOUT: Mutex<Option<MiddleLayout>> = Mutex::new(None);

/// Layout of the currently visible middle overlay, if one has been drawn.
pub fn middle_layout() -> Option<MiddleLayout> {
    MIDDLE_LAYOUT.lock().unwrap_or_else(|e| e.into_inner()).clone()
}

/// Clears the cached middle layout so clicks arriving between a menu state
/// transition and the next present redraw miss safely instead of hitting stale rows.
pub fn clear_middle_layout() {
    *MIDDLE_LAYOUT.lock().unwrap_or_else(|e| e.into_inner()) = None;
}

fn compute_panel_grid(panel: &Panel, look: &Look) -> PanelGrid {
    let (w, h) = size(panel, look);
    let fw = (w.max(1)) as f32;
    let fh = (h.max(1)) as f32;
    let mut y = top(panel, look);
    let mut rows = Vec::with_capacity(panel.rows.len());
    for row in &panel.rows {
        let rh = row_height(&row.band, look);
        rows.push((y as f32 / fh, (y + rh) as f32 / fh));
        y += rh;
    }
    PanelGrid {
        columns: panel.columns,
        margin_u: look.margin as f32 / fw,
        col_w_u: CELL_W as f32 / fw,
        rows,
    }
}

fn record_middle_layout(output: (u32, u32), pic: (u32, u32), grid: Option<PanelGrid>) {
    if output.0 == 0 || output.1 == 0 || pic.0 > output.0 || pic.1 > output.1 {
        clear_middle_layout();
        return;
    }
    let x = (output.0 - pic.0) / 2;
    let y = (output.1 - pic.1) / 2;
    let ow = output.0 as f32;
    let oh = output.1 as f32;
    *MIDDLE_LAYOUT.lock().unwrap_or_else(|e| e.into_inner()) = Some(MiddleLayout {
        rect: [
            x as f32 / ow,
            y as f32 / oh,
            (x + pic.0) as f32 / ow,
            (y + pic.1) as f32 / oh,
        ],
        grid,
    });
}

/// Shows no panel in the middle from the next present on.
pub fn hide() {
    clear_middle_layout();
    take_away(Place::Middle);
}

/// Shows `panel` in the top left corner from the next present on, in place
/// of the one shown there.
pub(crate) fn show_in_corner(panel: Panel) {
    put(Place::Corner, panel);
}

/// Shows no panel in the corner from the next present on.
pub(crate) fn hide_corner() {
    take_away(Place::Corner);
}

/// Shows `panel` in the middle of the top from the next present on, in
/// place of the one shown there.
pub(crate) fn show_at_top(panel: Panel) {
    put(Place::Top, panel);
}

/// Shows no panel at the top from the next present on.
pub(crate) fn hide_top() {
    take_away(Place::Top);
}

/// Whether a panel is to be drawn.
pub(crate) fn shown() -> bool {
    SHOWN.load(Ordering::Acquire)
}

/// Compact read-only Memory & RDNA status summary for the F10 settings overlay.
pub fn memory_rdna_status() -> String {
    let gpu_upload = match crate::gpu_upload::active() {
        Some(true) => "On",
        Some(false) => "Off",
        None => "Pending",
    };
    let direct_reads = crate::direct_reads::status_short();
    let d3d12ma = crate::texheap::status_short();
    let heap_first = if larp_shader::emit::amd_profile().scalar() {
        "On"
    } else {
        "Off"
    };
    format!("GPU_UPLOAD: {gpu_upload} | Direct Reads: {direct_reads} | 5-Pool D3D12MA: {d3d12ma} | AmdHeapFirst: {heap_first}")
}

/// A cell of the grid before scaling: the smoothed glyph (10 x 18) and a
/// pixel of space on either side and below it.
const CELL_W: u32 = 12;
const GLYPH_H: u32 = 18;
/// Rows' heights before scaling, and the panel's margin.
const ROW_H: u32 = 26;
const TITLE_H: u32 = 34;
const RULE_H: u32 = 12;
const MARGIN: u32 = 20;

/// How a panel is drawn: the scale of its pixels, and its spacing before
/// scaling.
#[derive(Debug, Clone, Copy, PartialEq)]
struct Look {
    /// Pixels of the picture for one before scaling; need not be whole.
    scale: f32,
    /// Around the rows, and between the panel's sides and its text.
    margin: u32,
    /// A plain row's height.
    row: u32,
    /// A line around the panel.
    border: bool,
}

impl Look {
    /// The settings menu's, at a whole scale.
    fn menu(scale: u32) -> Look {
        Look { scale: scale as f32, margin: MARGIN, row: ROW_H, border: true }
    }

    /// The corner panel's: closer set, with a subtle dark-theme border.
    fn corner(scale: f32) -> Look {
        Look { scale, margin: 12, row: 22, border: true }
    }

    /// A length before scaling, in the picture's pixels.
    fn px(&self, v: u32) -> u32 {
        (v as f32 * self.scale).round() as u32
    }
}

// Dark-theme palette matched 1:1 to launcher/SanLauncher.cs (Obsidian Studio dark mode).
pub const BG_APP: [u8; 3] = [13, 16, 22];             // BgApp #0D1016
pub const BG_SIDEBAR: [u8; 3] = [18, 22, 31];         // BgSidebar #12161F
pub const BG_CARD: [u8; 3] = [23, 28, 38];            // BgCard #171C26
pub const BG_INPUT: [u8; 3] = [16, 20, 29];           // BgInput #10141D
pub const BG_PILL: [u8; 3] = [27, 33, 46];            // BgPill #1B212E
pub const BORDER_SUB: [u8; 3] = [38, 46, 61];         // BorderSub #262E3D
pub const BORDER_STRONG: [u8; 3] = [54, 65, 86];      // BorderStrong #364156
pub const DIVIDER: [u8; 3] = [34, 41, 56];            // Divider #222938
pub const FG_PRIMARY: [u8; 3] = [243, 245, 248];      // FgPrimary #F3F5F8
pub const FG_SECONDARY: [u8; 3] = [152, 162, 179];    // FgSecondary/FgMuted #98A2B3
pub const ACCENT: [u8; 3] = [229, 72, 77];            // Accent #E5484D
pub const ACCENT_HOV: [u8; 3] = [240, 90, 95];        // AccentHov #F05A5F
pub const ACCENT_FG: [u8; 3] = [255, 255, 255];       // AccentFg #FFFFFF
pub const ACCENT_SOFT: [u8; 3] = [43, 24, 28];        // AccentSoft #2B181C
pub const SWITCH_TRACK_OFF: [u8; 3] = [37, 45, 61];   // SwitchTrackOff #252D3D
pub const SCROLL_TRACK: [u8; 3] = [15, 19, 27];       // ScrollTrack #0F131B
pub const SCROLL_THUMB: [u8; 3] = [46, 55, 72];       // ScrollThumb #2E3748
pub const SCROLL_THUMB_HOVER: [u8; 3] = [67, 80, 104]; // ScrollThumbHover #435068
pub const FG_SILVER: [u8; 3] = [214, 220, 230];       // Crisp silver-white status text
pub const ROSE_MID: [u8; 3] = [242, 139, 144];        // Soft rose (moderate spikes)
pub const ROSE_SOFT: [u8; 3] = [248, 198, 200];       // Soft rose-white (overridden values / notes)
pub const ERR_RED: [u8; 3] = [255, 107, 107];         // ErrRed #FF6B6B

const BACKGROUND: [u8; 3] = BG_APP;
const BORDER: [u8; 3] = BORDER_STRONG;
const TITLE_BAND: [u8; 3] = BG_CARD;
const SELECTED_BAND: [u8; 3] = ACCENT_SOFT;
const RULE: [u8; 3] = DIVIDER;
const MARK: [u8; 3] = FG_PRIMARY;

fn tone(tone: Tone) -> [u8; 3] {
    match tone {
        Tone::Heading => FG_PRIMARY,
        Tone::Text => FG_PRIMARY,
        Tone::Dim => FG_SECONDARY,
        Tone::Value => FG_PRIMARY,
        Tone::Fixed => ACCENT,
        Tone::Now => FG_SILVER,
        Tone::Later => ACCENT,
        Tone::Rgb(colour) => colour,
    }
}

fn row_height(band: &Band, look: &Look) -> u32 {
    match band {
        Band::Title => TITLE_H,
        Band::Rule => RULE_H,
        Band::Bars(_) | Band::Head => 2 * look.row,
        Band::Meter { thick, .. } => u32::from(*thick) + 3,
        Band::Plain | Band::Card | Band::Selected | Band::Option { .. } => look.row,
    }
}

/// Where the first row starts before scaling: a title row against the
/// border, any other a margin below it.
fn top(panel: &Panel, look: &Look) -> u32 {
    if panel.rows.first().is_some_and(|r| r.band == Band::Title) { 1 } else { look.margin }
}

/// The panel's size in pixels before scaling.
fn size(panel: &Panel, look: &Look) -> (u32, u32) {
    let width = 2 * look.margin + u32::from(panel.columns) * CELL_W;
    let height = top(panel, look) + look.margin + panel.rows.iter().map(|r| row_height(&r.band, look)).sum::<u32>();
    (width, height)
}

/// The largest whole scale at which the menu's panel fits the output, from
/// one for each 1080 rows of it; 0 if it does not fit at 1.
fn scale(panel: &Panel, width: u32, height: u32) -> u32 {
    let (w, h) = size(panel, &Look::menu(1));
    let mut s = (height / 1080).max(1);
    while s > 0 && (w * s > width || h * s > height) {
        s -= 1;
    }
    s
}

/// A panel drawn: `width` x `height` pixels, RGB, rows top to bottom.
pub(crate) struct Picture {
    pub(crate) width: u32,
    pub(crate) height: u32,
    pub(crate) pixels: Vec<[u8; 3]>,
}

fn fill_rounded_rect(
    pixels: &mut [[u8; 3]],
    width: u32,
    height: u32,
    x0: u32,
    y0: u32,
    x1: u32,
    y1: u32,
    radius: u32,
    fill_col: [u8; 3],
    border_col: Option<[u8; 3]>,
) {
    let x0 = x0.min(width);
    let x1 = x1.min(width);
    let y0 = y0.min(height);
    let y1 = y1.min(height);
    if x1 <= x0 || y1 <= y0 {
        return;
    }
    let rw = x1 - x0;
    let rh = y1 - y0;
    let r = radius.min(rw / 2).min(rh / 2);
    if r == 0 {
        for y in y0..y1 {
            let row = (y * width) as usize;
            if let Some(bc) = border_col {
                if y == y0 || y == y1 - 1 || x1 - x0 <= 2 {
                    pixels[row + x0 as usize..row + x1 as usize].fill(bc);
                } else {
                    pixels[row + x0 as usize] = bc;
                    pixels[row + x0 as usize + 1..row + x1 as usize - 1].fill(fill_col);
                    pixels[row + x1 as usize - 1] = bc;
                }
            } else {
                pixels[row + x0 as usize..row + x1 as usize].fill(fill_col);
            }
        }
        return;
    }
    let inset_for = |y: u32| -> u32 {
        let dy = if y - y0 < r {
            r - (y - y0)
        } else if y1 - 1 - y < r {
            r - (y1 - 1 - y)
        } else {
            return 0;
        };
        let root = ((r * r).saturating_sub(dy * dy) as f32).sqrt().round() as u32;
        r.saturating_sub(root)
    };
    let mid_y0 = (y0 + r).min(y1);
    let mid_y1 = y1.saturating_sub(r).max(mid_y0);
    let paint_edge_row = |pixels: &mut [[u8; 3]], y: u32| {
        let inset = inset_for(y);
        let lx0 = (x0 + inset).min(x1);
        let lx1 = x1.saturating_sub(inset).max(lx0);
        if lx0 >= lx1 {
            return;
        }
        let row = (y * width) as usize;
        if let Some(bc) = border_col {
            if y == y0 || y == y1 - 1 {
                pixels[row + lx0 as usize..row + lx1 as usize].fill(bc);
            } else {
                let prev = inset_for(y.saturating_sub(1));
                let next = inset_for(y + 1);
                let edge_w = 1 + inset.abs_diff(prev).max(inset.abs_diff(next));
                let inner_l = (lx0 + edge_w).min(lx1);
                let inner_r = lx1.saturating_sub(edge_w).max(inner_l);
                pixels[row + lx0 as usize..row + inner_l as usize].fill(bc);
                if inner_l < inner_r {
                    pixels[row + inner_l as usize..row + inner_r as usize].fill(fill_col);
                }
                pixels[row + inner_r as usize..row + lx1 as usize].fill(bc);
            }
        } else {
            pixels[row + lx0 as usize..row + lx1 as usize].fill(fill_col);
        }
    };
    for y in y0..mid_y0 {
        paint_edge_row(pixels, y);
    }
    for y in mid_y0..mid_y1 {
        let row = (y * width) as usize;
        if let Some(bc) = border_col {
            if x1 - x0 <= 2 {
                pixels[row + x0 as usize..row + x1 as usize].fill(bc);
            } else {
                pixels[row + x0 as usize] = bc;
                pixels[row + x0 as usize + 1..row + x1 as usize - 1].fill(fill_col);
                pixels[row + x1 as usize - 1] = bc;
            }
        } else {
            pixels[row + x0 as usize..row + x1 as usize].fill(fill_col);
        }
    }
    for y in mid_y1..y1 {
        paint_edge_row(pixels, y);
    }
}

struct AsciiGlyphMask {
    w: usize,
    h: usize,
    /// Coverage in `0..=256` per pixel `(dy * w + dx)`.
    alpha: Vec<u16>,
}

struct AsciiMaskSet {
    k_bits: u32,
    glyphs: Box<[Option<AsciiGlyphMask>; 95]>,
}

fn build_ascii_mask(c: char, k: f32) -> AsciiGlyphMask {
    let glyph = font::glyph(c);
    let gw = glyph[0].len();
    let gh = glyph.len();
    let w = (gw as f32 * k).ceil() as usize + 1;
    let h = (gh as f32 * k).ceil() as usize + 1;
    let inv_k = 1.0 / k;
    let mut alpha = vec![0u16; w * h];
    for dy in 0..h {
        let (v0, v1) = (dy as f32 * inv_k, (dy + 1) as f32 * inv_k);
        let gy0 = v0 as usize;
        let gy1 = gh.min(v1.ceil() as usize);
        if gy0 >= gy1 {
            continue;
        }
        let inv_area = 1.0 / (inv_k * (v1 - v0));
        for dx in 0..w {
            let (u0, u1) = (dx as f32 * inv_k, (dx + 1) as f32 * inv_k);
            let gx0 = u0 as usize;
            let gx1 = gw.min(u1.ceil() as usize);
            if gx0 >= gx1 {
                continue;
            }
            let mut cover = 0.0f32;
            for gy in gy0..gy1 {
                let tall = v1.min(gy as f32 + 1.0) - v0.max(gy as f32);
                let grow = &glyph[gy];
                for gx in gx0..gx1 {
                    if grow[gx] {
                        cover += tall * (u1.min(gx as f32 + 1.0) - u0.max(gx as f32));
                    }
                }
            }
            let cover = (cover * inv_area).clamp(0.0, 1.0);
            if cover > 0.0 {
                alpha[dy * w + dx] = ((cover * 256.0 + 0.5) as u16).min(256);
            }
        }
    }
    AsciiGlyphMask { w, h, alpha }
}

fn ascii_mask_set(k: f32) -> std::sync::Arc<AsciiMaskSet> {
    use std::sync::Arc;
    static CACHE: Mutex<Vec<Arc<AsciiMaskSet>>> = Mutex::new(Vec::new());
    let k_bits = k.to_bits();
    let mut cache = CACHE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(found) = cache.iter().find(|s| s.k_bits == k_bits) {
        return Arc::clone(found);
    }
    let glyphs = Box::new(std::array::from_fn(|i| {
        let b = (i + 0x20) as u8;
        (b > b' ').then(|| build_ascii_mask(char::from(b), k))
    }));
    let set = Arc::new(AsciiMaskSet { k_bits, glyphs });
    if cache.len() >= 8 {
        cache.remove(0);
    }
    cache.push(Arc::clone(&set));
    set
}

/// Draws `panel` as `look` has it. An edge is its place before scaling
/// times the look's scale, rounded to a pixel. A glyph's pixels are laid
/// over the picture by how much of each of the picture's they cover, so
/// text keeps its shape at a scale that is not whole; at a whole scale
/// every pixel is covered wholly or not at all.
fn raster(panel: &Panel, look: Look) -> Picture {
    let mut pixels = Vec::new();
    let (w, h) = size(panel, &look);
    let width = look.px(w).max(1);
    let height = look.px(h).max(1);
    let _ = raster_into(panel, look, None, &mut pixels);
    Picture { width, height, pixels }
}

/// Rasterizes `panel` into `pixels` (which must hold `width * height` pixels when
/// `prev` is `Some`), repainting ONLY dirty rows when layout and dimensions match
/// `prev`. Returns the bounding dirty pixel Y range `Some((y0, y1))`, or `None`
/// if no rows changed.
fn raster_into(
    panel: &Panel,
    look: Look,
    prev: Option<&Panel>,
    pixels: &mut Vec<[u8; 3]>,
) -> Option<(u32, u32)> {
    let (w, h) = size(panel, &look);
    let px = |v: u32| look.px(v);
    let (width, height) = (px(w).max(1), px(h).max(1));
    let one = px(1).max(1);
    let total_px = (width * height) as usize;
    let fill = |pixels: &mut [[u8; 3]], x0: u32, y0: u32, x1: u32, y1: u32, colour: [u8; 3]| {
        let (x0, x1) = (x0.min(width), x1.min(width));
        for y in y0..y1.min(height) {
            let row = (y * width) as usize;
            if x0 < x1 {
                pixels[row + x0 as usize..row + x1 as usize].fill(colour);
            }
        }
    };
    let incremental = prev.is_some_and(|p| {
        pixels.len() == total_px
            && p.columns == panel.columns
            && p.rows.len() == panel.rows.len()
            && top(p, &look) == top(panel, &look)
            && p.rows
                .iter()
                .zip(&panel.rows)
                .all(|(a, b)| row_height(&a.band, &look) == row_height(&b.band, &look))
    });
    if !incremental {
        pixels.resize(total_px, BACKGROUND);
        pixels.fill(BACKGROUND);
        if look.border {
            fill(pixels, 0, 0, width, one, BORDER);
            fill(pixels, 0, height - one, width, height, BORDER);
            fill(pixels, 0, 0, one, height, BORDER);
            fill(pixels, width - one, 0, width, height, BORDER);
            // Subtle 1px inner corner bevel matching SanLauncher's rounded outer border.
            let bevel = px(2).min(width / 4).min(height / 4);
            if bevel > one {
                fill(pixels, one, one, one + bevel, one + bevel, BORDER_SUB);
                fill(pixels, width - one - bevel, one, width - one, one + bevel, BORDER_SUB);
                fill(pixels, one, height - one - bevel, one + bevel, height - one, BORDER_SUB);
                fill(pixels, width - one - bevel, height - one - bevel, width - one, height - one, BORDER_SUB);
            }
        }
    }
    let mut y = top(panel, &look);
    // Text, drawn once the bands are down: column, top before scaling, the
    // glyphs' size (1, or 2 for a head row's first span), text, colour.
    let mut texts: Vec<(u32, u32, u32, &str, [u8; 3])> = Vec::new();
    let rad_sm = px(4).max(1);
    let rad_md = px(6).max(1);
    let mut dirty_y0 = u32::MAX;
    let mut dirty_y1 = 0u32;
    for (row_idx, row) in panel.rows.iter().enumerate() {
        let rh = row_height(&row.band, &look);
        let (y0, y1) = (px(y), px(y + rh).min(height));
        let prev_is_card = row_idx > 0 && panel.rows[row_idx - 1].band == Band::Card;
        let next_is_card = panel.rows.get(row_idx + 1).is_some_and(|r| r.band == Band::Card);
        if incremental && let Some(prev_panel) = prev {
            let old_prev_card = row_idx > 0 && prev_panel.rows[row_idx - 1].band == Band::Card;
            let old_next_card = prev_panel.rows.get(row_idx + 1).is_some_and(|r| r.band == Band::Card);
            let card_edge_changed =
                row.band == Band::Card && (prev_is_card != old_prev_card || next_is_card != old_next_card);
            if *row == prev_panel.rows[row_idx] && !card_edge_changed {
                y += rh;
                continue;
            }
            if y0 < y1 {
                fill(pixels, 0, y0, width, y1, BACKGROUND);
                if look.border {
                    fill(pixels, 0, y0, one, y1, BORDER);
                    fill(pixels, width - one, y0, width, y1, BORDER);
                }
            }
        }
        if y0 < y1 {
            dirty_y0 = dirty_y0.min(y0);
            dirty_y1 = dirty_y1.max(y1);
        }
        match &row.band {
            Band::Title => {
                fill(pixels, one, y0, width - one, y1, TITLE_BAND);
                let accent_h = px(2).max(1);
                fill(pixels, one, y0, width - one, (y0 + accent_h).min(y1), ACCENT);
                fill(pixels, one, y1.saturating_sub(one), width - one, y1, RULE);
                // Render tab pills in the title bar when present (F10 menu tabs).
                let pad_y = px(5).max(2);
                let pill_y0 = (y0 + pad_y).min(y1);
                let pill_y1 = y1.saturating_sub(pad_y).max(pill_y0);
                let mut tab_overrides: Vec<(usize, [u8; 3])> = Vec::new();
                for (n, span) in row.spans.iter().enumerate() {
                    if span.column > 1 && span.text.len() >= 3 {
                        let is_active = span.text.starts_with('[') && span.text.ends_with(']');
                        let is_inactive = span.text.starts_with(' ') && span.text.ends_with(' ');
                        if is_active || is_inactive {
                            let sx0 = px(look.margin + u32::from(span.column) * CELL_W).saturating_sub(px(2));
                            let chars = larp_core::i18n::display_width(&span.text) as u32;
                            let sx1 = (px(look.margin + (u32::from(span.column) + chars) * CELL_W) + px(2)).min(width - one);
                            if is_active {
                                fill_rounded_rect(pixels, width, height, sx0, pill_y0, sx1, pill_y1, rad_sm, ACCENT, None);
                                tab_overrides.push((n, ACCENT_FG));
                            } else {
                                fill_rounded_rect(pixels, width, height, sx0, pill_y0, sx1, pill_y1, rad_sm, BG_PILL, Some(BORDER_SUB));
                                tab_overrides.push((n, FG_SECONDARY));
                            }
                        }
                    }
                }
                let first = y + rh.saturating_sub(GLYPH_H) / 2;
                for (n, span) in row.spans.iter().enumerate() {
                    let col = tab_overrides
                        .iter()
                        .find(|&&(idx, _)| idx == n)
                        .map_or_else(|| tone(span.tone), |&(_, c)| c);
                    texts.push((u32::from(span.column), first, 1, span.text.as_str(), col));
                }
                y += rh;
                continue;
            }
            Band::Card => {
                let left = px(look.margin / 2);
                let right = width - left;
                fill(pixels, left, y0, right, y1, BG_CARD);
                fill(pixels, left, y0, (left + one).min(right), y1, BORDER_SUB);
                fill(pixels, right.saturating_sub(one), y0, right, y1, BORDER_SUB);
                if !prev_is_card {
                    fill(pixels, left, y0, right, (y0 + one).min(y1), BORDER_SUB);
                }
                if !next_is_card {
                    fill(pixels, left, y1.saturating_sub(one), right, y1, BORDER_SUB);
                }
            }
            Band::Selected => {
                let left = px(look.margin / 2);
                let right = width - left;
                fill_rounded_rect(pixels, width, height, left, y0, right, y1, rad_sm, SELECTED_BAND, Some(BORDER_SUB));
                let bar_w = px(3).max(2);
                fill(pixels, left + one, y0 + one, (left + one + bar_w).min(right), y1.saturating_sub(one), ACCENT);
            }
            Band::Option {
                selected,
                editing,
                val_col,
                val_end,
                scroll_track,
                scroll_thumb,
            } => {
                let left = px(look.margin / 2);
                let scroll_space = if *scroll_track { px(8) } else { 0 };
                let right = width - left - scroll_space;
                if *selected {
                    fill_rounded_rect(pixels, width, height, left, y0, right, y1, rad_sm, SELECTED_BAND, Some(BORDER_SUB));
                    let bar_w = px(3).max(2);
                    fill(pixels, left + one, y0 + one, (left + one + bar_w).min(right), y1.saturating_sub(one), ACCENT);
                }
                let vx0 = px(look.margin + u32::from(*val_col) * CELL_W).saturating_sub(px(4));
                let vx1 = px(look.margin + u32::from(*val_end) * CELL_W).min(right.saturating_sub(px(4)));
                let vy0 = y0 + px(2).max(1);
                let vy1 = y1.saturating_sub(px(2).max(1)).max(vy0);
                if vx1 > vx0 + px(4) && vy1 > vy0 + px(4) {
                    if *editing {
                        fill_rounded_rect(pixels, width, height, vx0, vy0, vx1, vy1, rad_sm, ACCENT_SOFT, Some(ACCENT));
                    } else {
                        fill_rounded_rect(pixels, width, height, vx0, vy0, vx1, vy1, rad_sm, BG_INPUT, Some(BORDER_SUB));
                    }
                }
                if *scroll_track {
                    let sx0 = (right + px(3)).min(width - one);
                    let sx1 = (sx0 + px(4).max(2)).min(width - one);
                    fill(pixels, sx0, y0, sx1, y1, SCROLL_TRACK);
                    if *scroll_thumb {
                        let thumb_col = if *selected { SCROLL_THUMB_HOVER } else { SCROLL_THUMB };
                        fill_rounded_rect(pixels, width, height, sx0, y0, sx1, y1, px(2), thumb_col, None);
                    }
                }
            }
            Band::Rule => {
                let line = px(y + rh / 2);
                fill(pixels, px(look.margin), line, width - px(look.margin), line + one, RULE);
            }
            Band::Bars(bars) => {
                // Rounded input frame, baseline, and the frame-time bars in slots of three
                // (two of bar, one of gap) before scaling.
                let (left, right) = (look.margin, w - look.margin);
                let frame_pad = px(4).max(1);
                fill_rounded_rect(
                    pixels,
                    width,
                    height,
                    px(left).saturating_sub(frame_pad),
                    y0,
                    (px(right) + frame_pad).min(width - one),
                    y1,
                    rad_md,
                    BG_INPUT,
                    Some(BORDER_SUB),
                );
                let base = y + rh - 2;
                fill(pixels, px(left), px(base), px(right), (px(base) + one).min(y1), RULE);
                let shown = bars.len().min(((right - left) / 3) as usize);
                let mut x = right - shown as u32 * 3;
                for &(tall, tone_of) in &bars[bars.len() - shown..] {
                    let bar = (u32::from(tall) * (rh - 4) / 255).max(u32::from(tall > 0));
                    fill(pixels, px(x), px(base - bar), px(x + 2), px(base), tone(tone_of));
                    x += 3;
                }
                y += rh;
                continue;
            }
            Band::Meter { parts, mark, thick } => {
                let (left, right) = (px(look.margin), px(w - look.margin));
                let (top, bottom) = (px(y + 1), px(y + 1 + u32::from(*thick)));
                let bottom = bottom.max(top + 1);
                fill_rounded_rect(pixels, width, height, left, top, right, bottom, px(2), SWITCH_TRACK_OFF, None);
                let along = |at: u64| left + (at * u64::from(right - left) / u64::from(u16::MAX)) as u32;
                let mut at = 0u64;
                for &(len, colour) in parts {
                    let next = (at + u64::from(len)).min(u64::from(u16::MAX));
                    fill(pixels, along(at), top, along(next), bottom, colour);
                    at = next;
                }
                if let Some(mark) = mark {
                    let x = along(u64::from(*mark)).min(right - one);
                    fill(pixels, x, y0, x + one, y1, MARK);
                }
                y += rh;
                continue;
            }
            Band::Plain | Band::Head => {}
        }
        // Glyphs sit in the middle of their row. In a head row the first
        // span's are twice the size and the others stand on its baseline (a
        // glyph's is 14 of its 18 rows down).
        let head = row.band == Band::Head;
        let first = y + rh.saturating_sub(GLYPH_H * if head { 2 } else { 1 }) / 2;
        for (n, span) in row.spans.iter().enumerate() {
            let (big, at) = match (head, n) {
                (true, 0) => (2, first),
                (true, _) => (1, first + 14),
                (false, _) => (1, first),
            };
            texts.push((u32::from(span.column), at, big, span.text.as_str(), tone(span.tone)));
        }
        y += rh;
    }
    let is_zh_tw = larp_core::i18n::language() == "zh-TW";
    let mut masks_1x: Option<std::sync::Arc<AsciiMaskSet>> = None;
    let mut masks_2x: Option<std::sync::Arc<AsciiMaskSet>> = None;
    for (column, top, big, text, colour) in texts {
        let mut col = column;
        for c in text.chars() {
            let cw = larp_core::i18n::char_width(c) as u32 * big;
            if col + cw > u32::from(panel.columns) {
                break;
            }
            if c == ' ' {
                col += cw;
                continue;
            }
            if c.is_ascii() {
                let glyph = font::glyph(c);
                let left = look.margin + col * CELL_W + big;
                // The picture's pixels for one of the glyph's.
                let k = look.scale * big as f32;
                let (x0, y0) = (px(left), px(top));
                let x1 = px(left + glyph[0].len() as u32 * big).min(width);
                let y1 = px(top + GLYPH_H * big).min(height);
                let k_round = k.round();
                if (k - k_round).abs() < 1e-4 && k_round >= 1.0 {
                    // Exact integer scale: every glyph pixel maps cleanly to a `ki x ki` block.
                    let ki = k_round as u32;
                    for (gy, grow) in glyph.iter().enumerate() {
                        let py0 = y0 + gy as u32 * ki;
                        if py0 >= y1 {
                            break;
                        }
                        let py1 = (py0 + ki).min(y1);
                        for (gx, &on) in grow.iter().enumerate() {
                            if !on {
                                continue;
                            }
                            let px0 = x0 + gx as u32 * ki;
                            if px0 >= x1 {
                                break;
                            }
                            let px1 = (px0 + ki).min(x1);
                            for py in py0..py1 {
                                let row = (py * width) as usize;
                                pixels[row + px0 as usize..row + px1 as usize].fill(colour);
                            }
                        }
                    }
                } else {
                    let set = if big == 1 {
                        masks_1x.get_or_insert_with(|| ascii_mask_set(k))
                    } else {
                        masks_2x.get_or_insert_with(|| ascii_mask_set(k))
                    };
                    if let Some(mask) = &set.glyphs[(c as usize).saturating_sub(0x20)] {
                        let ch = (y1.saturating_sub(y0) as usize).min(mask.h);
                        let cw_px = (x1.saturating_sub(x0) as usize).min(mask.w);
                        let w_usize = width as usize;
                        for dy in 0..ch {
                            let mrow = &mask.alpha[dy * mask.w..dy * mask.w + cw_px];
                            let prow = &mut pixels[(y0 as usize + dy) * w_usize + x0 as usize..];
                            for (dx, &a_u16) in mrow.iter().enumerate() {
                                let a = u32::from(a_u16);
                                if a == 0 {
                                    continue;
                                }
                                if a >= 256 {
                                    prow[dx] = colour;
                                } else {
                                    let under = prow[dx];
                                    let inv = 256 - a;
                                    prow[dx] = [
                                        ((u32::from(under[0]) * inv + u32::from(colour[0]) * a + 128) >> 8) as u8,
                                        ((u32::from(under[1]) * inv + u32::from(colour[1]) * a + 128) >> 8) as u8,
                                        ((u32::from(under[2]) * inv + u32::from(colour[2]) * a + 128) >> 8) as u8,
                                    ];
                                }
                            }
                        }
                    }
                }
            } else {
                let left = look.margin + col * CELL_W;
                let (x0, y0) = (px(left), px(top));
                let cell_w_px = px(cw * CELL_W).max(1);
                let cell_h_px = px(GLYPH_H * big).max(1);
                if let Some(mask) = font::rasterize_unicode(c, cell_w_px, cell_h_px, is_zh_tw) {
                    let x1 = (x0 + cell_w_px).min(width);
                    let y1 = (y0 + cell_h_px).min(height);
                    for y in y0..y1 {
                        let my = (y - y0) as usize;
                        for x in x0..x1 {
                            let mx = (x - x0) as usize;
                            let alpha = mask[my * cell_w_px as usize + mx];
                            if alpha > 0 {
                                let cover = f32::from(alpha) / 255.0;
                                let at = (y * width + x) as usize;
                                let under = pixels[at];
                                pixels[at] = std::array::from_fn(|n| {
                                    (f32::from(under[n]) + (f32::from(colour[n]) - f32::from(under[n])) * cover).round()
                                        as u8
                                });
                            }
                        }
                    }
                }
            }
            col += cw;
        }
    }
    if !incremental {
        Some((0, height))
    } else if dirty_y0 < dirty_y1 {
        Some((dirty_y0, dirty_y1))
    } else {
        None
    }
}

/// How a back buffer's texel is laid out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Texel {
    Rgba8,
    Bgra8,
    Rgb10a2,
    /// Four half floats; the colours are made linear.
    Rgba16f,
}

impl Texel {
    pub(crate) fn bytes(self) -> usize {
        if self == Texel::Rgba16f { 8 } else { 4 }
    }
}

/// Single-frame overlay duration threshold above which a diagnostic breakdown
/// is emitted to `play.log`.
pub(crate) const SLOW_OVERLAY_THRESHOLD_NS: u64 = 15_000_000;
const SLOW_OVERLAY_THROTTLE_MS: u64 = 2_000;

fn should_log_slow(now_ms: u64, last_logged_plus_one: &AtomicU64) -> bool {
    let tag = now_ms.saturating_add(1);
    loop {
        let prev = last_logged_plus_one.load(Ordering::Relaxed);
        if prev != 0 && now_ms.saturating_sub(prev - 1) < SLOW_OVERLAY_THROTTLE_MS {
            return false;
        }
        if last_logged_plus_one
            .compare_exchange_weak(prev, tag, Ordering::Relaxed, Ordering::Relaxed)
            .is_ok()
        {
            return true;
        }
    }
}

/// Logs a throttled (max once per 2s) breakdown to `play.log` whenever the
/// overlay path exceeds 15 ms on a single frame.
pub(crate) fn report_slow_overlay(
    gather_ns: u64,
    paint_encode_ns: u64,
    upload_copy_ns: u64,
    d3d12_record_submit_ns: u64,
    fence_wait_ns: u64,
) {
    let total_ns = gather_ns
        .saturating_add(paint_encode_ns)
        .saturating_add(upload_copy_ns)
        .saturating_add(d3d12_record_submit_ns)
        .saturating_add(fence_wait_ns);
    if total_ns <= SLOW_OVERLAY_THRESHOLD_NS {
        return;
    }
    static START: OnceLock<Instant> = OnceLock::new();
    static LAST_LOGGED: AtomicU64 = AtomicU64::new(0);
    let now_ms = START.get_or_init(Instant::now).elapsed().as_millis().min(u128::from(u64::MAX - 1)) as u64;
    if !should_log_slow(now_ms, &LAST_LOGGED) {
        return;
    }
    let ms = |ns: u64| ns as f64 / 1_000_000.0;
    let total_ms = ms(total_ns);
    let gather_ms = ms(gather_ns);
    let paint_encode_ms = ms(paint_encode_ns);
    let upload_copy_ms = ms(upload_copy_ns);
    let record_submit_ms = ms(d3d12_record_submit_ns);
    let fence_wait_ms = ms(fence_wait_ns);
    tracing::warn!(
        "slow overlay frame ({total_ms:.2} ms > 15 ms): \
         state_gather={gather_ms:.2} ms, \
         cpu_paint_encode={paint_encode_ms:.2} ms, \
         upload_copy={upload_copy_ms:.2} ms, \
         d3d12_record_submit={record_submit_ms:.2} ms, \
         fence_wait={fence_wait_ms:.2} ms"
    );
}

/// An f32 in [0, 1] as an IEEE half (normal values and zero only).
fn half(v: f32) -> u16 {
    if v <= 0.0 {
        return 0;
    }
    let bits = v.to_bits();
    let exp = ((bits >> 23) & 0xFF) as i32 - 127 + 15;
    if exp <= 0 {
        return 0;
    }
    ((exp as u16) << 10) | ((bits >> 13) & 0x3FF) as u16
}

fn srgb_to_linear_u8(v: u8) -> f32 {
    let c = f32::from(v) / 255.0;
    if c <= 0.04045 {
        c / 12.92
    } else {
        ((c + 0.055) / 1.055).powf(2.4)
    }
}

fn srgb_linear_lut() -> &'static [f32; 256] {
    static LUT: OnceLock<[f32; 256]> = OnceLock::new();
    LUT.get_or_init(|| std::array::from_fn(|i| srgb_to_linear_u8(i as u8)))
}

fn rgba16f_lut() -> &'static [u16; 256] {
    static LUT: OnceLock<[u16; 256]> = OnceLock::new();
    LUT.get_or_init(|| {
        let lin = srgb_linear_lut();
        std::array::from_fn(|i| half(lin[i]))
    })
}

/// Precomputed ST.2084 (PQ) 10-bit LUT indexed by `sqrt(nits / 10_000) * 4096`.
/// Eliminates per-pixel `powf()` calls in HDR PQ overlay encoding (< 0.5 LSB error).
fn pq_sqrt_lut() -> &'static [u16; 4097] {
    static LUT: OnceLock<[u16; 4097]> = OnceLock::new();
    LUT.get_or_init(|| {
        std::array::from_fn(|i| {
            let s = i as f32 / 4096.0;
            let y = s * s;
            if y <= 0.0 {
                0
            } else {
                let p = y.powf(0.159_301_76);
                let pq = ((0.835_937_5 + 18.851_562 * p) / (1.0 + 18.6875 * p)).powf(78.843_75);
                (pq.clamp(0.0, 1.0) * 1023.0).round() as u16
            }
        })
    })
}

/// Encodes `picture` into a cached CPU byte buffer `dst`, rows `pitch` bytes
/// apart, as `texel`s. Never touches write-combined GPU upload memory directly.
pub(crate) fn encode_to_vec(picture: &Picture, texel: Texel, dst: &mut Vec<u8>, pitch: usize) {
    let row_bytes = picture.width as usize * texel.bytes();
    assert!(pitch >= row_bytes, "overlay pitch {pitch} smaller than row bytes {row_bytes}");
    let total = pitch * picture.height as usize;
    dst.resize(total, 0);
    encode_rows(&picture.pixels, picture.width, picture.height, 0, picture.height, texel, dst, pitch);
}

/// Encodes rows `[y_start..y_end)` of `pixels` (`width x height`) into `dst`.
fn encode_rows(
    pixels: &[[u8; 3]],
    width: u32,
    height: u32,
    y_start: u32,
    y_end: u32,
    texel: Texel,
    dst: &mut [u8],
    pitch: usize,
) {
    let w = width as usize;
    let row_bytes = w * texel.bytes();
    let ys = y_start.min(height) as usize;
    let ye = y_end.min(height) as usize;
    if ys >= ye {
        return;
    }
    match texel {
        Texel::Rgba8 => {
            for y in ys..ye {
                let row = &pixels[y * w..(y + 1) * w];
                let out = &mut dst[y * pitch..y * pitch + row_bytes];
                for (&[r, g, b], px) in row.iter().zip(out.chunks_exact_mut(4)) {
                    px.copy_from_slice(&[r, g, b, 255]);
                }
            }
        }
        Texel::Bgra8 => {
            for y in ys..ye {
                let row = &pixels[y * w..(y + 1) * w];
                let out = &mut dst[y * pitch..y * pitch + row_bytes];
                for (&[r, g, b], px) in row.iter().zip(out.chunks_exact_mut(4)) {
                    px.copy_from_slice(&[b, g, r, 255]);
                }
            }
        }
        Texel::Rgb10a2 => {
            if crate::hdr::hdr_mode() == crate::hdr::HDR_MODE_PQ {
                let lin = srgb_linear_lut();
                let pq_lut = pq_sqrt_lut();
                let pw = crate::hdr::paper_white() / 10_000.0;
                let to_pq = |y: f32| -> u32 {
                    if y <= 0.0 {
                        0
                    } else {
                        let idx = (y.min(1.0).sqrt() * 4096.0 + 0.5) as usize;
                        u32::from(pq_lut[idx.min(4096)])
                    }
                };
                // 1-entry run-length cache + 256-entry direct-mapped cache for solid/anti-aliased text.
                let mut cache = [(u32::MAX, 0u32); 256];
                let mut last_key = u32::MAX;
                let mut last_bytes = [0u8; 4];
                for y in ys..ye {
                    let row = &pixels[y * w..(y + 1) * w];
                    let out = &mut dst[y * pitch..y * pitch + row_bytes];
                    for (&[r, g, b], px) in row.iter().zip(out.chunks_exact_mut(4)) {
                        let key = (u32::from(r) << 16) | (u32::from(g) << 8) | u32::from(b);
                        if key == last_key {
                            px.copy_from_slice(&last_bytes);
                            continue;
                        }
                        let slot = (usize::from(r).wrapping_mul(37)
                            ^ usize::from(g).wrapping_mul(17)
                            ^ usize::from(b))
                            & 255;
                        let v = if cache[slot].0 == key {
                            cache[slot].1
                        } else {
                            let lr = lin[usize::from(r)];
                            let lg = lin[usize::from(g)];
                            let lb = lin[usize::from(b)];
                            let y_r = (0.6274039 * lr + 0.3292830 * lg + 0.0433131 * lb) * pw;
                            let y_g = (0.0690973 * lr + 0.9195404 * lg + 0.0113623 * lb) * pw;
                            let y_b = (0.0163914 * lr + 0.0880133 * lg + 0.8955953 * lb) * pw;
                            let packed = to_pq(y_r) | (to_pq(y_g) << 10) | (to_pq(y_b) << 20) | (3 << 30);
                            cache[slot] = (key, packed);
                            packed
                        };
                        last_key = key;
                        last_bytes = v.to_ne_bytes();
                        px.copy_from_slice(&last_bytes);
                    }
                }
            } else {
                let mut last_key = u32::MAX;
                let mut last_bytes = [0u8; 4];
                for y in ys..ye {
                    let row = &pixels[y * w..(y + 1) * w];
                    let out = &mut dst[y * pitch..y * pitch + row_bytes];
                    for (&[r, g, b], px) in row.iter().zip(out.chunks_exact_mut(4)) {
                        let key = (u32::from(r) << 16) | (u32::from(g) << 8) | u32::from(b);
                        if key != last_key {
                            let ten = |v: u8| u32::from(v) * 1023 / 255;
                            let v = ten(r) | (ten(g) << 10) | (ten(b) << 20) | (3 << 30);
                            last_key = key;
                            last_bytes = v.to_ne_bytes();
                        }
                        px.copy_from_slice(&last_bytes);
                    }
                }
            }
        }
        Texel::Rgba16f => {
            let lut = rgba16f_lut();
            let alpha = half(1.0);
            let mut last_key = u32::MAX;
            let mut last_bytes = [0u8; 8];
            for y in ys..ye {
                let row = &pixels[y * w..(y + 1) * w];
                let out = &mut dst[y * pitch..y * pitch + row_bytes];
                for (&[r, g, b], px) in row.iter().zip(out.chunks_exact_mut(8)) {
                    let key = (u32::from(r) << 16) | (u32::from(g) << 8) | u32::from(b);
                    if key != last_key {
                        let packed = u64::from(lut[usize::from(r)])
                            | (u64::from(lut[usize::from(g)]) << 16)
                            | (u64::from(lut[usize::from(b)]) << 32)
                            | (u64::from(alpha) << 48);
                        last_key = key;
                        last_bytes = packed.to_ne_bytes();
                    }
                    px.copy_from_slice(&last_bytes);
                }
            }
        }
    }
}

/// Fetches the latest panel if newer than `drawn` and computes its `Look` and
/// middle grid without rasterizing yet.
fn panel_timed(
    place: Place,
    drawn: u64,
    look_of: impl FnOnce(&Panel) -> Option<Look>,
) -> Option<(u64, Panel, Look, Option<PanelGrid>, u64)> {
    let gather_start = Instant::now();
    let (number, panel) = {
        let panel = SLOTS[place as usize].panel.lock().unwrap_or_else(|e| e.into_inner());
        let Some((number, panel)) = panel.as_ref() else {
            if place == Place::Middle {
                clear_middle_layout();
            }
            return None;
        };
        if *number == drawn {
            return None;
        }
        (*number, panel.clone())
    };
    if place == Place::Middle {
        clear_middle_layout();
    }
    let look = look_of(&panel)?;
    let grid = (place == Place::Middle).then(|| compute_panel_grid(&panel, &Look::menu(1)));
    let gather_ns = gather_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64;
    Some((number, panel, look, grid, gather_ns))
}

/// The panel to draw at `place`: its number, its picture and the look it
/// was drawn with (`look_of` gives it, or none if the panel does not fit),
/// unless it is the one numbered `drawn`. Drawn outside the place's lock,
/// which [`show`] takes.
#[cfg_attr(not(test), allow(dead_code))]
fn picture_timed(
    place: Place,
    drawn: u64,
    look_of: impl FnOnce(&Panel) -> Option<Look>,
) -> Option<(u64, Picture, Look, Option<PanelGrid>, u64, u64)> {
    let (number, panel, look, grid, gather_ns) = panel_timed(place, drawn, look_of)?;
    let paint_start = Instant::now();
    let pic = raster(&panel, look);
    let paint_ns = paint_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64;
    Some((number, pic, look, grid, gather_ns, paint_ns))
}

pub(crate) use copy::{record, record_timed};

fn squeeze_weights(from: usize, to: usize) -> Vec<Vec<(usize, f32)>> {
    let step = from as f32 / to as f32;
    (0..to)
        .map(|i| {
            let (a, b) = (i as f32 * step, (i + 1) as f32 * step);
            (a.floor() as usize..(b.ceil() as usize).min(from))
                .map(|j| (j, ((j + 1) as f32).min(b) - (j as f32).max(a)))
                .filter(|&(_, wt)| wt > 0.0)
                .map(|(j, wt)| (j, wt / step))
                .collect()
        })
        .collect()
}

/// Rescales `src` (`src_w` x `src_h`) by `(fx, fy)` into `dst`, updating only the
/// output rows affected by `dirty_src_y` when `dst` already holds the matching size.
/// Returns `(out_w, out_h, dirty_out_y0, dirty_out_y1)`.
fn squeeze_into(
    src: &[[u8; 3]],
    src_w: u32,
    src_h: u32,
    fx: f32,
    fy: f32,
    dirty_src_y: (u32, u32),
    dst: &mut Vec<[u8; 3]>,
) -> (u32, u32, u32, u32) {
    let (w, h) = (src_w as usize, src_h as usize);
    let nw = ((w as f32 * fx).round() as usize).clamp(1, w.max(1));
    let nh = ((h as f32 * fy).round() as usize).clamp(1, h.max(1));
    if nw == w && nh == h {
        return (src_w, src_h, dirty_src_y.0, dirty_src_y.1);
    }
    let full = dst.len() != nw * nh || (dirty_src_y.0 == 0 && dirty_src_y.1 >= src_h);
    let (wx, wy) = (squeeze_weights(w, nw), squeeze_weights(h, nh));
    let (oy0, oy1) = if full {
        dst.resize(nw * nh, [0u8; 3]);
        (0, nh)
    } else {
        let sy0 = dirty_src_y.0 as usize;
        let sy1 = dirty_src_y.1 as usize;
        let mut first = nh;
        let mut last = 0;
        for (oy, taps) in wy.iter().enumerate() {
            if taps.iter().any(|&(j, _)| j >= sy0 && j < sy1) {
                first = first.min(oy);
                last = last.max(oy + 1);
            }
        }
        if first >= last {
            return (nw as u32, nh as u32, 0, 0);
        }
        (first, last)
    };
    let (ay0, ay1) = if full {
        (0, h)
    } else {
        let mut first = h;
        let mut last = 0;
        for taps in &wy[oy0..oy1] {
            for &(j, _) in taps {
                first = first.min(j);
                last = last.max(j + 1);
            }
        }
        (first, last.min(h))
    };
    if ay0 >= ay1 {
        return (nw as u32, nh as u32, 0, 0);
    }
    let mut across = vec![[0f32; 3]; nw * (ay1 - ay0)];
    for y in ay0..ay1 {
        let ay = y - ay0;
        for (x, taps) in wx.iter().enumerate() {
            let mut sum = [0f32; 3];
            for &(j, wt) in taps {
                let p = src[y * w + j];
                for n in 0..3 {
                    sum[n] += f32::from(p[n]) * wt;
                }
            }
            across[ay * nw + x] = sum;
        }
    }
    for (rel_y, taps) in wy[oy0..oy1].iter().enumerate() {
        let oy = oy0 + rel_y;
        for x in 0..nw {
            let mut sum = [0f32; 3];
            for &(j, wt) in taps {
                let p = across[(j - ay0) * nw + x];
                for n in 0..3 {
                    sum[n] += p[n] * wt;
                }
            }
            dst[oy * nw + x] = sum.map(|v| v.round().clamp(0.0, 255.0) as u8);
        }
    }
    (nw as u32, nh as u32, oy0 as u32, oy1 as u32)
}

/// How much narrower (or shorter) an overlay panel is drawn on an output `width` x `height`,
/// in 4096ths: `(4096, 4096)` when no squeeze is needed.
fn squeeze_of(width: u32, height: u32) -> (u32, u32) {
    match crate::planes::aspect_viewport([width, height]) {
        Some(vp) if width > 0 && height > 0 => (
            ((vp.Width / width as f32) * 4096.0).round().clamp(256.0, 4096.0) as u32,
            ((vp.Height / height as f32) * 4096.0).round().clamp(256.0, 4096.0) as u32,
        ),
        _ => (4096, 4096),
    }
}

/// The copy of the drawn panel into the back buffer (D3D12).
mod copy {
    use std::sync::{Arc, Mutex};
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::Instant;

    use windows::Win32::Graphics::Direct3D12::*;
    use windows::Win32::Graphics::Dxgi::Common::*;

    use super::{
        Look, PLACES, Panel, Place, SLOTS, Texel, encode_rows, panel_timed, raster_into, report_slow_overlay, scale,
        size, squeeze_into, squeeze_of,
    };

    const UPLOAD_RING: usize = 4;

    struct MappedPtr(*mut u8);
    // SAFETY: D3D12 upload heap mappings stay valid until the owning ID3D12Resource is dropped;
    // CPU writes are serialized by `DRAWN` and `in_flight` submission fence tracking.
    unsafe impl Send for MappedPtr {}
    unsafe impl Sync for MappedPtr {}

    struct UploadSlot {
        resource: ID3D12Resource,
        data: MappedPtr,
        capacity: u64,
        /// Submission number (`host::submissions().0`) that last read this buffer,
        /// `0` when idle/finished, or `u64::MAX` while recording before submission.
        in_flight: Arc<AtomicU64>,
    }

    struct CachedPanel {
        panel: Panel,
        look: Look,
        src_w: u32,
        src_h: u32,
        unsqueezed: Vec<[u8; 3]>,
        out_w: u32,
        out_h: u32,
        squeezed: Vec<[u8; 3]>,
        pitch: usize,
    }

    struct GpuTexture {
        resource: ID3D12Resource,
        width: u32,
        height: u32,
        format: DXGI_FORMAT,
        state: D3D12_RESOURCE_STATES,
    }

    /// A place's drawn panel: a persistent GPU `DEFAULT`-heap texture, an
    /// N-buffered ring of upload buffers for dirty sub-region uploads, a cached
    /// CPU staging/pixel buffer, and the number of the panel currently encoded.
    struct Drawn {
        output: (u32, u32, i32, (u32, u32)),
        ring: Vec<UploadSlot>,
        tex: Option<GpuTexture>,
        tex_dirty_y: Option<(u32, u32)>,
        fallback: Option<(ID3D12Resource, D3D12_PLACED_SUBRESOURCE_FOOTPRINT)>,
        fallback_number: u64,
        cached: Option<CachedPanel>,
        staging: Vec<u8>,
        number: u64,
        /// How far the picture stands in from the output's edges (the
        /// corner's panel).
        inset: u32,
    }

    /// Overlay buffers recorded into a command list, along with per-stage
    /// timings and ring-slot completion tokens.
    pub(crate) struct Recorded {
        buffers: Vec<ID3D12Resource>,
        tokens: Vec<(Arc<AtomicU64>, u64)>,
        gather_ns: u64,
        paint_encode_ns: u64,
        upload_copy_ns: u64,
        record_ns: u64,
    }

    impl Recorded {
        /// Marks the ring-buffered upload slots used by this frame with the
        /// submission number returned by `Host::execute_own` (or `0` after
        /// synchronous `Host::execute`).
        pub(crate) fn submitted(&mut self, flown: u64) {
            for (token, _) in self.tokens.drain(..) {
                token.store(flown, Ordering::Release);
            }
        }

        /// Finalizes timing diagnostics (logging to `play.log` if total overlay
        /// time exceeded 15 ms, throttled to max once per 2s) and returns the
        /// upload buffers to retire until the GPU completes.
        pub(crate) fn finish(mut self, submit_ns: u64, fence_wait_ns: u64) -> Vec<ID3D12Resource> {
            report_slow_overlay(
                self.gather_ns,
                self.paint_encode_ns,
                self.upload_copy_ns,
                self.record_ns.saturating_add(submit_ns),
                fence_wait_ns,
            );
            std::mem::take(&mut self.buffers)
        }
    }

    impl Drop for Recorded {
        fn drop(&mut self) {
            for (token, prev) in self.tokens.drain(..) {
                token.store(prev, Ordering::Release);
            }
        }
    }

    /// Between the corner's panel and the output's edges, before scaling.
    const CORNER_INSET: u32 = 16;

    /// The scale the corner's panel is drawn at: the monitor's scale for
    /// text (its DPI over 96) times how much the picture is stretched into
    /// the window, so that the panel is as large on the screen as the
    /// system's setting asks of text. At 96 DPI it is 3/4: the font's lines
    /// are 18 pixels, a little above the system's own text. In eighths, so
    /// that the panel's edges fall the same from one drawing to the next.
    fn corner_scale(back_height: u32) -> f32 {
        const AT_96_DPI: f32 = 0.75;
        let (dpi, client_height) = crate::host::shown_dpi().unwrap_or((96, back_height));
        let stretch = if client_height > 0 { back_height as f32 / client_height as f32 } else { 1.0 };
        ((dpi as f32 / 96.0 * AT_96_DPI * stretch * 8.0).round() / 8.0).clamp(0.5, 4.0)
    }

    static DRAWN: [Mutex<Option<Drawn>>; 3] = [const { Mutex::new(None) }; 3];

    fn texel(format: DXGI_FORMAT) -> Option<Texel> {
        Some(match format {
            DXGI_FORMAT_R8G8B8A8_UNORM => Texel::Rgba8,
            DXGI_FORMAT_B8G8R8A8_UNORM => Texel::Bgra8,
            DXGI_FORMAT_R10G10B10A2_UNORM => Texel::Rgb10a2,
            DXGI_FORMAT_R16G16B16A16_FLOAT => Texel::Rgba16f,
            _ => return None,
        })
    }

    /// Records into `list` the copies of the panels shown into `back` (in
    /// the copy-destination state, `width` x `height` of `format`), drawing
    /// a panel first if it changed. Returns the buffers copied from, which
    /// the caller keeps until the list has run; `None` if nothing was
    /// recorded.
    pub(crate) fn record(
        host: &crate::host::Host,
        list: &ID3D12GraphicsCommandList,
        back: &ID3D12Resource,
        format: DXGI_FORMAT,
        width: u32,
        height: u32,
    ) -> Option<Vec<ID3D12Resource>> {
        let rec = record_impl(host, list, back, format, width, height, false)?;
        let buffers = rec.finish(0, 0);
        (!buffers.is_empty()).then_some(buffers)
    }

    /// Variant of [`record`] for `Host::present` that tracks ring-buffer
    /// submission tokens and collects full per-stage timing breakdown.
    pub(crate) fn record_timed(
        host: &crate::host::Host,
        list: &ID3D12GraphicsCommandList,
        back: &ID3D12Resource,
        format: DXGI_FORMAT,
        width: u32,
        height: u32,
    ) -> Option<Recorded> {
        let rec = record_impl(host, list, back, format, width, height, true)?;
        (!rec.buffers.is_empty()).then_some(rec)
    }

    fn record_impl(
        host: &crate::host::Host,
        list: &ID3D12GraphicsCommandList,
        back: &ID3D12Resource,
        format: DXGI_FORMAT,
        width: u32,
        height: u32,
        track_ring: bool,
    ) -> Option<Recorded> {
        if !super::SHOWN.load(Ordering::Acquire) {
            return None;
        }
        let texel = texel(format)?;
        let mut gather_ns = if SLOTS[Place::Corner as usize].shown.load(Ordering::Acquire) {
            super::perf::take_gather_ns()
        } else {
            0
        };
        let mut paint_encode_ns = 0u64;
        let mut upload_copy_ns = 0u64;
        let mut record_ns = 0u64;
        let mut buffers = Vec::new();
        let mut tokens = Vec::new();
        let mut sq: Option<(u32, u32)> = None;

        for &place in &PLACES {
            if !SLOTS[place as usize].shown.load(Ordering::Acquire) {
                continue;
            }
            let sq = *sq.get_or_insert_with(|| squeeze_of(width, height));
            if let Some((buf, extra_buf, token)) = record_one(
                host,
                list,
                back,
                format,
                texel,
                width,
                height,
                sq,
                place,
                track_ring,
                &mut gather_ns,
                &mut paint_encode_ns,
                &mut upload_copy_ns,
                &mut record_ns,
            ) {
                buffers.push(buf);
                if let Some(extra) = extra_buf {
                    buffers.push(extra);
                }
                if let Some(t) = token {
                    tokens.push(t);
                }
            }
        }
        if buffers.is_empty() {
            return None;
        }
        Some(Recorded {
            buffers,
            tokens,
            gather_ns,
            paint_encode_ns,
            upload_copy_ns,
            record_ns,
        })
    }

    fn create_gpu_texture(
        list: &ID3D12GraphicsCommandList,
        width: u32,
        height: u32,
        format: DXGI_FORMAT,
    ) -> Option<GpuTexture> {
        let mut device: Option<ID3D12Device> = None;
        // SAFETY: `list` is an open command list whose owning device stays alive for the host lifetime.
        unsafe { list.GetDevice(&mut device) }.ok()?;
        let device = device?;
        let heap = D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_DEFAULT,
            CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_UNKNOWN,
            MemoryPoolPreference: D3D12_MEMORY_POOL_UNKNOWN,
            CreationNodeMask: 0,
            VisibleNodeMask: 0,
        };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Alignment: 0,
            Width: u64::from(width),
            Height: height,
            DepthOrArraySize: 1,
            MipLevels: 1,
            Format: format,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags: D3D12_RESOURCE_FLAG_NONE,
        };
        let mut resource: Option<ID3D12Resource> = None;
        // SAFETY: valid heap properties and texture descriptor.
        unsafe {
            device.CreateCommittedResource(
                &heap,
                D3D12_HEAP_FLAG_NONE,
                &desc,
                D3D12_RESOURCE_STATE_COPY_DEST,
                None,
                &mut resource,
            )
        }
        .ok()?;
        Some(GpuTexture {
            resource: resource?,
            width,
            height,
            format,
            state: D3D12_RESOURCE_STATE_COPY_DEST,
        })
    }

    fn transition_tex(
        list: &ID3D12GraphicsCommandList,
        tex: &mut GpuTexture,
        after: D3D12_RESOURCE_STATES,
    ) {
        if tex.state == after {
            return;
        }
        let barrier = D3D12_RESOURCE_BARRIER {
            Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
            Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
            Anonymous: D3D12_RESOURCE_BARRIER_0 {
                Transition: std::mem::ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                    // SAFETY: borrowed pointer never released by ManuallyDrop.
                    pResource: unsafe { std::mem::transmute_copy(&tex.resource) },
                    Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                    StateBefore: tex.state,
                    StateAfter: after,
                }),
            },
        };
        // SAFETY: `list` is an open graphics command list and `tex.state` matches current GPU state.
        unsafe { list.ResourceBarrier(&[barrier]) };
        tex.state = after;
    }

    fn acquire_upload_slot<'a>(
        host: &crate::host::Host,
        ring: &'a mut Vec<UploadSlot>,
        needed: u64,
        alloc_hint: u64,
    ) -> Option<(usize, &'a mut UploadSlot)> {
        let (_, finished) = crate::host::submissions();
        let alloc_bytes = (alloc_hint + alloc_hint / 4).max(needed).next_multiple_of(65_536);
        let mut chosen = ring
            .iter()
            .position(|s| s.in_flight.load(Ordering::Acquire) <= finished && s.capacity >= needed);
        if chosen.is_none()
            && let Some(idx) = ring.iter().position(|s| s.in_flight.load(Ordering::Acquire) <= finished)
        {
            let (resource, data) = host.upload_buffer(crate::hostmem::Pool::Upload, alloc_bytes)?;
            ring[idx] = UploadSlot {
                resource,
                data: MappedPtr(data),
                capacity: alloc_bytes,
                in_flight: Arc::new(AtomicU64::new(0)),
            };
            chosen = Some(idx);
        }
        if chosen.is_none() && ring.len() < UPLOAD_RING {
            let (resource, data) = host.upload_buffer(crate::hostmem::Pool::Upload, alloc_bytes)?;
            ring.push(UploadSlot {
                resource,
                data: MappedPtr(data),
                capacity: alloc_bytes,
                in_flight: Arc::new(AtomicU64::new(0)),
            });
            chosen = Some(ring.len() - 1);
        }
        let idx = chosen?;
        Some((idx, &mut ring[idx]))
    }

    /// [`record`] for the panel at `place`.
    #[allow(clippy::too_many_arguments)]
    fn record_one(
        host: &crate::host::Host,
        list: &ID3D12GraphicsCommandList,
        back: &ID3D12Resource,
        format: DXGI_FORMAT,
        texel: Texel,
        width: u32,
        height: u32,
        sq: (u32, u32),
        place: Place,
        track_ring: bool,
        gather_ns: &mut u64,
        paint_encode_ns: &mut u64,
        upload_copy_ns: &mut u64,
        record_ns: &mut u64,
    ) -> Option<(ID3D12Resource, Option<ID3D12Resource>, Option<(Arc<AtomicU64>, u64)>)> {
        let lock_start = Instant::now();
        let mut drawn = DRAWN[place as usize].lock().unwrap_or_else(|e| e.into_inner());
        let output = (width, height, format.0, sq);
        let d = drawn.get_or_insert_with(|| Drawn {
            output,
            ring: Vec::new(),
            tex: None,
            tex_dirty_y: None,
            fallback: None,
            fallback_number: 0,
            cached: None,
            staging: Vec::new(),
            number: 0,
            inset: 0,
        });
        if d.output != output {
            if place == Place::Middle {
                super::clear_middle_layout();
            }
            d.output = output;
            d.tex = None;
            d.tex_dirty_y = None;
            d.fallback = None;
            d.fallback_number = 0;
            d.cached = None;
            d.number = 0;
            d.inset = 0;
        }
        let slot_num = SLOTS[place as usize].number.load(Ordering::Acquire);
        let unchanged = slot_num != 0 && slot_num == d.number && d.cached.is_some();
        let next = if unchanged {
            None
        } else {
            let look_of = |panel: &Panel| match place {
                Place::Middle => {
                    let s = scale(panel, width, height);
                    (s > 0).then(|| Look::menu(s))
                }
                Place::Corner | Place::Top => {
                    let look = Look::corner(corner_scale(height));
                    let (w, h) = size(panel, &look);
                    (look.px(w + 2 * CORNER_INSET) <= width && look.px(h + 2 * CORNER_INSET) <= height).then_some(look)
                }
            };
            let p = panel_timed(place, d.number, look_of);
            *gather_ns = gather_ns.saturating_add(lock_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);
            p
        };

        if let Some((number, panel, look, grid, _pic_gather_ns)) = next {
            let paint_start = Instant::now();
            let (raw_w, raw_h) = size(&panel, &look);
            let src_w = look.px(raw_w).max(1);
            let src_h = look.px(raw_h).max(1);
            let mut prev_cached = d.cached.take();
            let mut unsqueezed = prev_cached.as_mut().map_or_else(Vec::new, |c| std::mem::take(&mut c.unsqueezed));
            let mut squeezed = prev_cached.as_mut().map_or_else(Vec::new, |c| std::mem::take(&mut c.squeezed));
            let prev_panel = prev_cached.as_ref().filter(|c| c.look == look).map(|c| &c.panel);
            let dirty_src = raster_into(&panel, look, prev_panel, &mut unsqueezed);

            let (fx, fy) = (sq.0 as f32 / 4096.0, sq.1 as f32 / 4096.0);
            let (out_w, out_h, dirty_y0, dirty_y1) = if let Some((sy0, sy1)) = dirty_src {
                let is_full = prev_panel.is_none() || (sy0 == 0 && sy1 >= src_h);
                let src_range = if is_full { (0, src_h) } else { (sy0, sy1) };
                if sq == (4096, 4096) {
                    squeezed.clear();
                    (src_w, src_h, src_range.0, src_range.1)
                } else {
                    if is_full {
                        squeezed.clear();
                    }
                    squeeze_into(&unsqueezed, src_w, src_h, fx, fy, src_range, &mut squeezed)
                }
            } else if let Some(prev) = prev_cached.as_ref() {
                (prev.out_w, prev.out_h, 0, 0)
            } else {
                (src_w, src_h, 0, 0)
            };

            let pitch = (out_w as usize * texel.bytes())
                .next_multiple_of(D3D12_TEXTURE_DATA_PITCH_ALIGNMENT as usize);
            let needed = pitch * out_h as usize;
            let resized_staging = d.staging.len() != needed;
            if resized_staging {
                d.staging.resize(needed, 0);
            }
            let (enc_y0, enc_y1) = if resized_staging { (0, out_h) } else { (dirty_y0, dirty_y1) };
            if enc_y0 < enc_y1 {
                let enc_pixels = if squeezed.is_empty() { &unsqueezed } else { &squeezed };
                encode_rows(enc_pixels, out_w, out_h, enc_y0, enc_y1, texel, &mut d.staging, pitch);
                d.tex_dirty_y = Some(match d.tex_dirty_y {
                    Some((a, b)) if !resized_staging => (a.min(enc_y0), b.max(enc_y1)),
                    _ => (0, out_h),
                });
                d.fallback_number = 0;
            }
            *paint_encode_ns = paint_encode_ns
                .saturating_add(paint_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);

            d.cached = Some(CachedPanel {
                panel,
                look,
                src_w,
                src_h,
                unsqueezed,
                out_w,
                out_h,
                squeezed,
                pitch,
            });
            if place == Place::Middle {
                super::record_middle_layout((width, height), (out_w, out_h), grid);
            }
            d.number = number;
            d.inset = if place == Place::Middle { 0 } else { look.px(CORNER_INSET) };
        }

        let cached = d.cached.as_ref()?;
        let (pic_w, pic_h, pitch) = (cached.out_w, cached.out_h, cached.pitch);
        let inset = d.inset;
        if pic_w + inset > width || pic_h + inset > height {
            if place == Place::Middle {
                super::clear_middle_layout();
            }
            return None;
        }
        let (x, y) = match place {
            Place::Middle => ((width - pic_w) / 2, (height - pic_h) / 2),
            Place::Corner => (inset, inset),
            Place::Top => ((width - pic_w) / 2, inset),
        };

        if track_ring {
            let need_new_tex = d
                .tex
                .as_ref()
                .is_none_or(|t| t.width != pic_w || t.height < pic_h || t.format != format);
            if need_new_tex {
                let tex_h = pic_h.next_multiple_of(64).max(pic_h);
                if let Some(new_tex) = create_gpu_texture(list, pic_w, tex_h, format) {
                    d.tex = Some(new_tex);
                    d.tex_dirty_y = Some((0, pic_h));
                } else {
                    d.tex = None;
                }
            }

            if d.tex.is_some() {
                let mut token = None;
                let mut used_upload: Option<ID3D12Resource> = None;
                if let Some((dy0, dy1)) = d.tex_dirty_y.take() {
                    let dy0 = dy0.min(pic_h);
                    let dy1 = dy1.min(pic_h);
                    if dy0 < dy1 {
                        let dirty_h = dy1 - dy0;
                        let dirty_bytes = (pitch as u64) * u64::from(dirty_h);
                        let full_bytes = (pitch as u64) * u64::from(pic_h);
                        let upload_start = Instant::now();
                        let copied_slot =
                            acquire_upload_slot(host, &mut d.ring, dirty_bytes, full_bytes).map(|(_idx, slot)| {
                                let src_off = dy0 as usize * pitch;
                                let copy_len = dirty_h as usize * pitch;
                                // SAFETY: slot is idle (`in_flight <= finished`) and `copy_len <= slot.capacity`.
                                unsafe {
                                    std::ptr::copy_nonoverlapping(
                                        d.staging[src_off..src_off + copy_len].as_ptr(),
                                        slot.data.0,
                                        copy_len,
                                    );
                                }
                                let prev = slot.in_flight.swap(u64::MAX, Ordering::AcqRel);
                                (slot.resource.clone(), (slot.in_flight.clone(), prev))
                            });
                        let (upload_res, tok) = if let Some((res, tok)) = copied_slot {
                            (res, Some(tok))
                        } else if let Some((res, data)) = host.upload_buffer(crate::hostmem::Pool::Upload, dirty_bytes)
                        {
                            let src_off = dy0 as usize * pitch;
                            let copy_len = dirty_h as usize * pitch;
                            // SAFETY: newly allocated upload buffer of `dirty_bytes`.
                            unsafe {
                                std::ptr::copy_nonoverlapping(
                                    d.staging[src_off..src_off + copy_len].as_ptr(),
                                    data,
                                    copy_len,
                                );
                            }
                            (res, None)
                        } else {
                            d.tex_dirty_y = Some((dy0, dy1));
                            return None;
                        };
                        token = tok;
                        *upload_copy_ns =
                            upload_copy_ns.saturating_add(upload_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);

                        let rec_start = Instant::now();
                        let tex = d.tex.as_mut().expect("checked is_some");
                        transition_tex(list, tex, D3D12_RESOURCE_STATE_COPY_DEST);
                        let footprint = D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                            Offset: 0,
                            Footprint: D3D12_SUBRESOURCE_FOOTPRINT {
                                Format: format,
                                Width: pic_w,
                                Height: dirty_h,
                                Depth: 1,
                                RowPitch: pitch as u32,
                            },
                        };
                        let from_upload = D3D12_TEXTURE_COPY_LOCATION {
                            // SAFETY: borrowed pointer never released; `upload_res` returned in `Recorded.buffers`.
                            pResource: unsafe { std::mem::transmute_copy(&upload_res) },
                            Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { PlacedFootprint: footprint },
                        };
                        let to_tex = D3D12_TEXTURE_COPY_LOCATION {
                            // SAFETY: borrowed pointer never released.
                            pResource: unsafe { std::mem::transmute_copy(&tex.resource) },
                            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
                        };
                        // SAFETY: `to_tex` is in `COPY_DEST` and fits `(0..pic_w, dy0..dy1)`.
                        unsafe { list.CopyTextureRegion(&to_tex, 0, dy0, 0, &from_upload, None) };
                        used_upload = Some(upload_res);
                        *record_ns =
                            record_ns.saturating_add(rec_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);
                    }
                }

                let rec_start = Instant::now();
                let tex = d.tex.as_mut().expect("checked is_some");
                transition_tex(list, tex, D3D12_RESOURCE_STATE_COPY_SOURCE);
                let src_box = D3D12_BOX {
                    left: 0,
                    top: 0,
                    front: 0,
                    right: pic_w,
                    bottom: pic_h,
                    back: 1,
                };
                let from_tex = D3D12_TEXTURE_COPY_LOCATION {
                    // SAFETY: borrowed pointer never released.
                    pResource: unsafe { std::mem::transmute_copy(&tex.resource) },
                    Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                    Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
                };
                let to_back = D3D12_TEXTURE_COPY_LOCATION {
                    // SAFETY: borrowed pointer never released.
                    pResource: unsafe { std::mem::transmute_copy(back) },
                    Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                    Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
                };
                // SAFETY: `tex` is in `COPY_SOURCE`, `back` is in `COPY_DEST`, and `(x, y, pic_w, pic_h)` fits.
                unsafe { list.CopyTextureRegion(&to_back, x, y, 0, &from_tex, Some(&src_box)) };
                *record_ns = record_ns.saturating_add(rec_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);
                return Some((tex.resource.clone(), used_upload, token));
            }
        }

        // Fallback path (`!track_ring` FG presents, or if `DEFAULT` texture creation failed).
        if d.fallback.is_none() || d.fallback_number != d.number {
            let upload_start = Instant::now();
            let needed = d.staging.len() as u64;
            let (resource, data) = host.upload_buffer(crate::hostmem::Pool::Upload, needed)?;
            // SAFETY: newly allocated upload buffer of `needed` bytes.
            unsafe {
                std::ptr::copy_nonoverlapping(d.staging.as_ptr(), data, d.staging.len());
            }
            let footprint = D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                Offset: 0,
                Footprint: D3D12_SUBRESOURCE_FOOTPRINT {
                    Format: format,
                    Width: pic_w,
                    Height: pic_h,
                    Depth: 1,
                    RowPitch: pitch as u32,
                },
            };
            d.fallback = Some((resource, footprint));
            d.fallback_number = d.number;
            *upload_copy_ns =
                upload_copy_ns.saturating_add(upload_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);
        }
        let rec_start = Instant::now();
        let (buffer, footprint) = d.fallback.as_ref()?;
        let from = D3D12_TEXTURE_COPY_LOCATION {
            // SAFETY: a borrowed pointer the location never releases.
            pResource: unsafe { std::mem::transmute_copy(buffer) },
            Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { PlacedFootprint: *footprint },
        };
        let to = D3D12_TEXTURE_COPY_LOCATION {
            // SAFETY: as above.
            pResource: unsafe { std::mem::transmute_copy(back) },
            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
        };
        // SAFETY: an open list; the back buffer is a copy destination and holds the footprint at (x, y).
        unsafe { list.CopyTextureRegion(&to, x, y, 0, &from, None) };
        *record_ns = record_ns.saturating_add(rec_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64);
        Some((buffer.clone(), None, None))
    }
}

#[cfg(test)]
mod tests {
    use std::sync::atomic::AtomicU64;

    use super::{
        Band, Look, Panel, Picture, Place, Row, SLOW_OVERLAY_THRESHOLD_NS, Span, Texel, Tone,
        encode_to_vec, should_log_slow,
    };

    fn row(spans: &[(u16, &str)]) -> Row {
        Row {
            band: Band::Plain,
            spans: spans
                .iter()
                .map(|&(column, text)| Span {
                    column,
                    text: text.to_owned(),
                    tone: Tone::Text,
                })
                .collect(),
        }
    }

    #[test]
    fn encode_to_vec_writes_aligned_rows_into_cpu_staging() {
        let pic = Picture {
            width: 2,
            height: 2,
            pixels: vec![[10, 20, 30], [40, 50, 60], [70, 80, 90], [100, 110, 120]],
        };
        let mut buf = Vec::new();
        encode_to_vec(&pic, Texel::Rgba8, &mut buf, 256);
        assert_eq!(buf.len(), 512);
        assert_eq!(&buf[0..8], &[10, 20, 30, 255, 40, 50, 60, 255]);
        assert_eq!(&buf[256..264], &[70, 80, 90, 255, 100, 110, 120, 255]);

        encode_to_vec(&pic, Texel::Bgra8, &mut buf, 256);
        assert_eq!(&buf[0..8], &[30, 20, 10, 255, 60, 50, 40, 255]);

        encode_to_vec(&pic, Texel::Rgba16f, &mut buf, 256);
        assert_eq!(buf.len(), 512);
        let alpha = u16::from_ne_bytes([buf[6], buf[7]]);
        assert_eq!(alpha, 0x3C00); // 1.0 in IEEE half-float
    }

    #[test]
    fn slow_overlay_throttle_allows_first_then_2s_interval() {
        let last = AtomicU64::new(0);
        assert!(should_log_slow(0, &last));
        assert!(!should_log_slow(500, &last));
        assert!(!should_log_slow(1999, &last));
        assert!(should_log_slow(2000, &last));
        assert!(!should_log_slow(2500, &last));
        assert_eq!(SLOW_OVERLAY_THRESHOLD_NS, 15_000_000);
    }

    static MIDDLE_LAYOUT_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

    #[test]
    fn show_and_hide_clear_stale_middle_layout() {
        let _guard = MIDDLE_LAYOUT_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        super::record_middle_layout((1920, 1080), (1920, 1080), None);
        assert!(super::middle_layout().is_some());
        super::show(Panel { columns: 20, rows: vec![row(&[(0, "menu")])] });
        assert!(super::middle_layout().is_none(), "show() must clear stale middle layout until redraw");
        super::record_middle_layout((1920, 1080), (1920, 1080), None);
        assert!(super::middle_layout().is_some());
        super::hide();
        assert!(super::middle_layout().is_none(), "hide() must clear middle layout");
    }

    #[test]
    fn middle_layout_accounts_for_ultrawide_and_letterbox_squeeze() {
        let _guard = MIDDLE_LAYOUT_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        // 3840x2160 swap chain stretched onto 5120x1440 (32:9): squeeze fx = 0.5 -> 1920x2160 centered.
        super::record_middle_layout((3840, 2160), (1920, 2160), None);
        let uw = super::middle_layout().expect("ultrawide layout");
        assert!((uw.rect[0] - 0.25).abs() < 1e-5);
        assert!((uw.rect[1] - 0.0).abs() < 1e-5);
        assert!((uw.rect[2] - 0.75).abs() < 1e-5);
        assert!((uw.rect[3] - 1.0).abs() < 1e-5);

        // 3840x2160 swap chain stretched onto 1920x1200 (16:10): squeeze fy = 0.9 -> 3840x1944 centered.
        super::record_middle_layout((3840, 2160), (3840, 1944), None);
        let lb = super::middle_layout().expect("letterbox layout");
        assert!((lb.rect[0] - 0.0).abs() < 1e-5);
        assert!((lb.rect[1] - 0.05).abs() < 1e-5);
        assert!((lb.rect[2] - 1.0).abs() < 1e-5);
        assert!((lb.rect[3] - 0.95).abs() < 1e-5);
        super::clear_middle_layout();
    }

    #[test]
    fn failed_middle_redraw_clears_stale_middle_layout() {
        let _guard = MIDDLE_LAYOUT_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let panel = Panel {
            columns: 40,
            rows: vec![row(&[(0, "Settings"), (30, "Value")]), row(&[(0, "Row 1"), (30, "On")])],
        };
        super::show(panel);
        let look_for = |w: u32, h: u32| {
            move |p: &Panel| {
                let s = super::scale(p, w, h);
                (s > 0).then(|| Look::menu(s))
            }
        };
        // Valid panel at 1920x1080 renders and records MIDDLE_LAYOUT.
        let drawn = super::picture_timed(Place::Middle, 0, look_for(1920, 1080));
        let (_, pic, _, grid, _, _) = drawn.expect("panel fits at 1920x1080");
        super::record_middle_layout((1920, 1080), (pic.width, pic.height), grid);
        assert!(super::middle_layout().is_some(), "valid redraw must record MIDDLE_LAYOUT");

        // Same panel at an output size where it no longer fits (scale == 0):
        // redraw fails and MUST clear the stale MIDDLE_LAYOUT instead of leaving it behind.
        let failed = super::picture_timed(Place::Middle, 0, look_for(100, 60));
        assert!(failed.is_none(), "panel must not fit at 100x60");
        assert!(
            super::middle_layout().is_none(),
            "failed middle redraw must clear stale MIDDLE_LAYOUT"
        );
        super::hide();
    }

    #[test]
    fn incremental_raster_and_squeeze_match_full_render() {
        let p1 = Panel {
            columns: 36,
            rows: vec![
                Row {
                    band: Band::Title,
                    spans: vec![Span { column: 0, text: "Performance".into(), tone: Tone::Heading }],
                },
                Row {
                    band: Band::Head,
                    spans: vec![
                        Span { column: 0, text: "60".into(), tone: Tone::Heading },
                        Span { column: 5, text: "fps".into(), tone: Tone::Dim },
                    ],
                },
                Row { band: Band::Card, spans: vec![Span { column: 0, text: "CPU".into(), tone: Tone::Text }] },
                Row { band: Band::Card, spans: vec![Span { column: 0, text: "GPU".into(), tone: Tone::Text }] },
                Row {
                    band: Band::Meter { parts: vec![(32768, [229, 72, 77])], mark: Some(50000), thick: 4 },
                    spans: Vec::new(),
                },
                Row {
                    band: Band::Bars(vec![(100, Tone::Dim), (200, Tone::Rgb([229, 72, 77]))]),
                    spans: Vec::new(),
                },
            ],
        };
        let mut p2 = p1.clone();
        p2.rows[1].spans[0].text = "59".into();
        p2.rows[4].band = Band::Meter { parts: vec![(40000, [229, 72, 77])], mark: Some(50000), thick: 4 };

        for look in [Look::corner(1.125), Look::menu(2)] {
            let mut inc_pixels = Vec::new();
            let first = super::raster_into(&p1, look, None, &mut inc_pixels);
            assert!(first.is_some());
            let dirty = super::raster_into(&p2, look, Some(&p1), &mut inc_pixels);
            assert!(dirty.is_some());
            let full = super::raster(&p2, look);
            assert_eq!(inc_pixels, full.pixels, "incremental raster mismatch for {look:?}");

            // Verify incremental squeeze matches full squeeze.
            let (raw_w, raw_h) = super::size(&p2, &look);
            let (sw, sh) = (look.px(raw_w).max(1), look.px(raw_h).max(1));
            let mut inc_sq = Vec::new();
            let full1 = super::raster(&p1, look);
            super::squeeze_into(&full1.pixels, sw, sh, 0.75, 1.0, (0, sh), &mut inc_sq);
            let sy = dirty.unwrap();
            let (_, _, oy0, oy1) = super::squeeze_into(&inc_pixels, sw, sh, 0.75, 1.0, sy, &mut inc_sq);
            assert!(oy0 < oy1);
            let mut full_sq = Vec::new();
            super::squeeze_into(&full.pixels, sw, sh, 0.75, 1.0, (0, sh), &mut full_sq);
            assert_eq!(inc_sq, full_sq, "incremental squeeze mismatch for {look:?}");
        }
    }
}
