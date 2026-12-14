-- VISE Showcase Mod: Photo Mode & Cinematic Director (GTA VI 1.0.2.1)
-- Hot-reloadable Photo Mode controller integrating directly with `vise-menu`'s
-- "Extensions & Custom Menus" bridge (`scripts/lib/menu_bridge.luau`).
--
-- Features:
--   - Time-of-Day & atmosphere presets: Golden Hour, Neon Midnight, Sunrise, Noon
--   - Freeze Time toggle (`CLOCK::PAUSE_CLOCK`)
--   - Slow-Motion presets: 1.00x, 0.50x, 0.25x, 0.10x (safe clamp avoids 0.0 lock)
--   - Clean Hide HUD toggle (global HUD + minimap + Photo Mode overlay pill)
--   - Clean Camera Reset & Restore All (releases scripted cams, resets gameplay cam,
--     clears streaming focus, restores 1.00x time scale, unfreezes clock, shows HUD)
--
-- Controls (non-overlapping Alt shortcuts via MenuBridge.bind_key):
--   Alt+G          : Cycle Time-of-Day preset (Golden Hour -> Neon Midnight -> Sunrise -> Noon)
--   Alt+T          : Toggle Freeze Time
--   Alt+M          : Cycle Slow-Motion preset (1.00x -> 0.50x -> 0.25x -> 0.10x)
--   Alt+H          : Toggle Clean Hide HUD (game HUD, minimap, and Photo Mode pill)
--   Alt+R          : Clean Camera Reset & Restore All
--
-- Extensions & Custom Menus (`vise-menu` bridge):
--   Mounts a "Photo Mode Director" submenu inside `vise-menu` via
--   `%LOCALAPPDATA%\VISE\custom_menu.json` with live toggles and 1-click presets.
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> cleanly resets camera, HUD, clock, weather, and 1.00x time.
--   Emits      "photo_mode:preset"     -> { id, name, hour, minute, weather }
--   Emits      "photo_mode:restored"   -> { reason }

local MenuBridge = require("menu_bridge")

-- Binary-verified GTA VI 1.0.2.1 global HUD enable flag (docs/natives-verified-1.0.2.1.md).
-- Signature: "b->" (true = show game HUD, false = hide game HUD).
local HASH_SET_HUD_ENABLED = "0xE51744387071BD00"

type LightingPreset = {
    id: string,
    name: string,
    hour: number,
    minute: number,
    weather: string,
    accent: { number }, -- { r, g, b }
}

local LIGHTING_PRESETS: { LightingPreset } = {
    {
        id = "golden_hour",
        name = "Golden Hour",
        hour = 18,
        minute = 45,
        weather = "extrasunny",
        accent = { 0.98, 0.62, 0.26 },
    },
    {
        id = "neon_midnight",
        name = "Neon Midnight",
        hour = 23,
        minute = 30,
        weather = "clouds",
        accent = { 0.86, 0.34, 0.96 },
    },
    {
        id = "sunrise",
        name = "Sunrise",
        hour = 6,
        minute = 15,
        weather = "clear",
        accent = { 0.98, 0.78, 0.42 },
    },
    {
        id = "noon",
        name = "Noon",
        hour = 12,
        minute = 30,
        weather = "sunny",
        accent = { 0.32, 0.84, 0.98 },
    },
}

local SLOWMO_PRESETS: { number } = { 1.0, 0.5, 0.25, 0.1 }

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function clamp_int(v: number, lo: number, hi: number): number
    return math.floor(clamp(v, lo, hi))
end

local function format_scale(scale: number): string
    return string.format("%.2fx", clamp(scale, 0.05, 1.0))
end

-- ---------------------------------------------------------------------------
-- 1. Persistent preferences (`vise.storage`)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_int(key: string, fallback: number, lo: number, hi: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" and v == v then
        return clamp_int(v, lo, hi)
    end
    return fallback
end

local preset_index: number = load_int("preset_index", 1, 1, #LIGHTING_PRESETS)
local slowmo_index: number = load_int("slowmo_index", 1, 1, #SLOWMO_PRESETS)
local freeze_time: boolean = load_bool("freeze_time", false)
local hide_game_hud: boolean = load_bool("hide_game_hud", false)
local show_badge: boolean = load_bool("show_badge", true)

-- ---------------------------------------------------------------------------
-- 2. Live state & queued tick actions (render thread never calls natives)
-- ---------------------------------------------------------------------------
local live_hour = LIGHTING_PRESETS[preset_index].hour
local live_minute = LIGHTING_PRESETS[preset_index].minute
local active_preset_name = "Live"
local active_time_scale = SLOWMO_PRESETS[slowmo_index]
local active_accent: { number } = LIGHTING_PRESETS[preset_index].accent
local has_live_clock = false
local last_menu_sync_s = 0.0

local pending_preset_idx: number? = nil
local pending_slowmo_idx: number? = nil
local pending_freeze_sync = false
local pending_hud_sync = false
local pending_camera_reset = false
local pending_restore_reason: string? = nil
local poll_clock_due = true

local toast_text: string? = nil
local toast_timer_id: number? = nil

local function show_toast(msg: string, duration_ms: number?)
    toast_text = msg
    if toast_timer_id ~= nil then
        vise.timer.cancel(toast_timer_id)
        toast_timer_id = nil
    end
    toast_timer_id = vise.timer.after(duration_ms or 2200, function()
        toast_text = nil
        toast_timer_id = nil
    end)
end

-- Periodic 500 ms timer flag so clock natives are polled at 2 Hz instead of every tick.
local clock_poll_timer_id: number? = vise.timer.every(500, function()
    poll_clock_due = true
end)

-- ---------------------------------------------------------------------------
-- 3. `vise-menu` Extensions & Custom Menus bridge (`menu_bridge`)
-- ---------------------------------------------------------------------------
local bridge = MenuBridge.new()
local menu_page = bridge:add_menu(
    "photo_mode_director",
    "Photo Mode Director",
    "Time-of-day lighting presets, freeze time, slow-motion, clean HUD toggle, and camera reset."
)

local function sync_menu_state()
    menu_page:set_toggle("freeze_time", freeze_time)
    menu_page:set_toggle("hide_hud", hide_game_hud)
    menu_page:set_toggle("show_badge", show_badge)
    menu_page:set_label("cycle_tod", "Cycle Time-of-Day (" .. active_preset_name .. ")")
    menu_page:set_label("cycle_slowmo", "Cycle Slow-Motion (" .. format_scale(active_time_scale) .. ")")
end

local function queue_preset(idx: number)
    local wrapped = ((idx - 1) % #LIGHTING_PRESETS) + 1
    preset_index = wrapped
    vise.storage.set("preset_index", preset_index)
    local preset = LIGHTING_PRESETS[wrapped]
    active_preset_name = preset.name
    active_accent = preset.accent
    pending_preset_idx = wrapped
    sync_menu_state()
    show_toast(string.format("%s (%02d:%02d)", preset.name, preset.hour, preset.minute), 2000)
end

local function queue_slowmo(idx: number)
    local wrapped = ((idx - 1) % #SLOWMO_PRESETS) + 1
    slowmo_index = wrapped
    active_time_scale = SLOWMO_PRESETS[wrapped]
    vise.storage.set("slowmo_index", slowmo_index)
    pending_slowmo_idx = wrapped
    sync_menu_state()
    show_toast("Time Scale: " .. format_scale(active_time_scale), 1800)
end

local function set_freeze_time(enabled: boolean)
    freeze_time = enabled
    vise.storage.set("freeze_time", freeze_time)
    pending_freeze_sync = true
    sync_menu_state()
    show_toast(if freeze_time then "Clock Frozen" else "Clock Running", 1600)
end

local function set_hide_hud(enabled: boolean)
    hide_game_hud = enabled
    vise.storage.set("hide_game_hud", hide_game_hud)
    pending_hud_sync = true
    sync_menu_state()
    if not hide_game_hud then
        show_toast("Game HUD Restored", 1600)
    end
end

menu_page:add_toggle("freeze_time", "Freeze Time", "Pause or resume the sun & world clock (Alt+T).", freeze_time, set_freeze_time)
menu_page:add_toggle("hide_hud", "Clean Hide HUD", "Hide game HUD, minimap, and overlay pill (Alt+H).", hide_game_hud, set_hide_hud)
menu_page:add_action("cycle_tod", "Cycle Time-of-Day (Live)", "Step through Golden Hour, Neon Midnight, Sunrise, and Noon (Alt+G).", function()
    queue_preset(preset_index + 1)
end)
menu_page:add_action("preset_golden_hour", "Preset: Golden Hour (18:45)", "Warm late-afternoon Leonida sunset.", function()
    queue_preset(1)
end)
menu_page:add_action("preset_neon_midnight", "Preset: Neon Midnight (23:30)", "Deep midnight sky for Vice City neon.", function()
    queue_preset(2)
end)
menu_page:add_action("preset_sunrise", "Preset: Sunrise (06:15)", "Clear early-morning dawn lighting.", function()
    queue_preset(3)
end)
menu_page:add_action("preset_noon", "Preset: Noon (12:30)", "Bright midday sun.", function()
    queue_preset(4)
end)
menu_page:add_action("cycle_slowmo", "Cycle Slow-Motion (1.00x)", "Step time scale across 1.00x, 0.50x, 0.25x, and 0.10x (Alt+M).", function()
    queue_slowmo(slowmo_index + 1)
end)
menu_page:add_action("slowmo_100", "Slow-Mo: 1.00x (Real-Time)", "Restore normal simulation speed.", function()
    queue_slowmo(1)
end)
menu_page:add_action("slowmo_050", "Slow-Mo: 0.50x (Cinematic)", "Half-speed cinematic action.", function()
    queue_slowmo(2)
end)
menu_page:add_action("slowmo_025", "Slow-Mo: 0.25x (Bullet Time)", "Quarter-speed slow motion.", function()
    queue_slowmo(3)
end)
menu_page:add_action("slowmo_010", "Slow-Mo: 0.10x (Ultra Slow)", "Ultra slow-motion without 0.0 lock.", function()
    queue_slowmo(4)
end)
menu_page:add_toggle("show_badge", "Show Photo Mode Pill", "Toggle top-left status pill (auto-hides when Hide HUD is ON).", show_badge, function(on: boolean)
    show_badge = on
    vise.storage.set("show_badge", show_badge)
    sync_menu_state()
end)
menu_page:add_action("reset_camera_all", "Reset Camera & Restore All", "Release scripted cams, reset gameplay cam, show HUD, restore 1.00x time (Alt+R).", function()
    pending_restore_reason = "menu_reset"
end)

sync_menu_state()
bridge:sync(true)

-- Rising-edge Alt hotkeys via MenuBridge.bind_key
local key_cycle_tod = MenuBridge.bind_key("G", { alt = true })
local key_freeze_time = MenuBridge.bind_key("T", { alt = true })
local key_cycle_slowmo = MenuBridge.bind_key("M", { alt = true })
local key_toggle_hud = MenuBridge.bind_key("H", { alt = true })
local key_reset_all = MenuBridge.bind_key("R", { alt = true })

-- Cross-script clean restore event (automatically unsubscribed on script reload/unload).
vise.events.on("vise.mods.restore_all", function()
    pending_restore_reason = "restore_all"
end)

-- ---------------------------------------------------------------------------
-- 4. Native action executors (strictly called inside `vise.on_tick`)
-- ---------------------------------------------------------------------------
local function apply_hud_visibility(hidden: boolean)
    local visible = not hidden
    pcall(vise.native.call, HASH_SET_HUD_ENABLED, "b->", visible)
    pcall(vise.native.call, "MAP::_SET_SHOW_MINIMAP_OVERRIDE", "b->", visible)
    vise.log("photo_mode_director: game HUD -> " .. (if visible then "VISIBLE" else "HIDDEN"))
end

local function apply_camera_reset()
    -- Release any active scripted camera smoothly and reset gameplay camera orientation.
    pcall(vise.native.call, "CAMERA::RENDER_SCRIPT_CAMS", "b,b,i32,b,b,i32->", false, true, 250, true, false, 0)
    pcall(vise.native.call, "CAMERA::_RESET_GAMEPLAY_CAM_HEADING_AND_PITCH", "->")
    pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
end

local function apply_time_scale_now(scale: number)
    -- Clamp to [0.05, 1.0] to avoid the GTA VI 1.0.2.1 0.0 g_TimeScaleLocked trap.
    local safe_scale = clamp(scale, 0.05, 1.0)
    local ok = pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", safe_scale)
    if ok then
        active_time_scale = safe_scale
    end
end

local function apply_preset_now(idx: number)
    local preset = LIGHTING_PRESETS[idx]
    -- Exact 4-cell 1.0.2.1 CLOCK::SET_CLOCK_TIME ABI ("i32,i32,i32,b->").
    pcall(vise.native.call, "CLOCK::SET_CLOCK_TIME", "i32,i32,i32,b->", preset.hour, preset.minute, 0, true)
    -- Exact 4-cell 1.0.2.1 MISC::SET_CURR_WEATHER_STATE ABI ("u32,u32,f32,b->").
    local w_hash = vise.joaat(preset.weather)
    pcall(vise.native.call, "MISC::SET_CURR_WEATHER_STATE", "u32,u32,f32,b->", w_hash, w_hash, 0.0, true)

    live_hour = preset.hour
    live_minute = preset.minute
    has_live_clock = true

    vise.log(string.format(
        "photo_mode_director: preset '%s' (%02d:%02d, %s)",
        preset.name,
        preset.hour,
        preset.minute,
        preset.weather
    ))
    vise.events.emit("photo_mode:preset", {
        id = preset.id,
        name = preset.name,
        hour = preset.hour,
        minute = preset.minute,
        weather = preset.weather,
    })
end

local function cancel_timers()
    if toast_timer_id ~= nil then
        pcall(vise.timer.cancel, toast_timer_id)
        toast_timer_id = nil
    end
    toast_text = nil
    if clock_poll_timer_id ~= nil then
        pcall(vise.timer.cancel, clock_poll_timer_id)
        clock_poll_timer_id = nil
    end
end

local function restore_everything(reason: string, is_unload: boolean?)
    freeze_time = false
    hide_game_hud = false
    slowmo_index = 1
    active_time_scale = 1.0
    active_preset_name = "Live"

    if not is_unload then
        vise.storage.set("freeze_time", false)
        vise.storage.set("hide_game_hud", false)
        vise.storage.set("slowmo_index", 1)
    else
        cancel_timers()
    end

    pending_preset_idx = nil
    pending_slowmo_idx = nil
    pending_freeze_sync = false
    pending_hud_sync = false
    pending_camera_reset = false
    pending_restore_reason = nil

    if vise.native.available() then
        apply_camera_reset()
        apply_hud_visibility(false)
        apply_time_scale_now(1.0)
        pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", false)
        pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
        pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
        pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
    end

    sync_menu_state()
    if not is_unload then
        bridge:sync(true)
        show_toast("Camera, HUD & World Restored", 2000)
    elseif reason ~= "reload" then
        pcall(function()
            bridge:sync(true)
        end)
    end
    vise.log("photo_mode_director: clean restore complete (" .. reason .. ")")
    pcall(vise.events.emit, "photo_mode:restored", { reason = reason })
end

if type(vise.on_unload) == "function" then
    pcall(vise.on_unload, function(reason: string?)
        restore_everything(reason or "unload", true)
    end)
end

if not vise.native.available() then
    vise.log("photo_mode_director: loaded in offline mode (natives unavailable)")
else
    vise.log("photo_mode_director: ready (Alt+G ToD | Alt+T Freeze | Alt+M SlowMo | Alt+H HUD | Alt+R Reset)")
end

-- ---------------------------------------------------------------------------
-- 5. Main tick loop (all `vise.native.*` calls live here)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = if dt > 0.0 and dt < 0.25 then dt else (1.0 / 60.0)

    -- Poll vise-menu Extensions commands
    bridge:poll()

    -- Hotkey handling
    if key_reset_all() then
        pending_restore_reason = "hotkey"
    elseif key_cycle_tod() then
        queue_preset(preset_index + 1)
    elseif key_freeze_time() then
        set_freeze_time(not freeze_time)
    elseif key_cycle_slowmo() then
        queue_slowmo(slowmo_index + 1)
    elseif key_toggle_hud() then
        set_hide_hud(not hide_game_hud)
    end

    -- Sync dirty custom_menu.json state at most 4 Hz to avoid disk churn
    last_menu_sync_s += safe_dt
    if bridge:is_dirty() and last_menu_sync_s >= 0.25 then
        last_menu_sync_s = 0.0
        bridge:sync(false)
    end

    if pending_restore_reason ~= nil then
        local reason = pending_restore_reason
        pending_restore_reason = nil
        restore_everything(reason)
        return
    end

    if not vise.native.available() then
        pending_preset_idx = nil
        pending_slowmo_idx = nil
        pending_freeze_sync = false
        pending_hud_sync = false
        pending_camera_reset = false
        return
    end

    if pending_preset_idx ~= nil then
        local idx = pending_preset_idx
        pending_preset_idx = nil
        apply_preset_now(idx)
    end

    if pending_slowmo_idx ~= nil then
        local idx = pending_slowmo_idx
        pending_slowmo_idx = nil
        apply_time_scale_now(SLOWMO_PRESETS[idx])
    end

    if pending_freeze_sync then
        pending_freeze_sync = false
        pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", freeze_time)
    end

    if pending_hud_sync then
        pending_hud_sync = false
        apply_hud_visibility(hide_game_hud)
    end

    if pending_camera_reset then
        pending_camera_reset = false
        apply_camera_reset()
        show_toast("Camera Reset", 1600)
    end

    if poll_clock_due then
        poll_clock_due = false
        local ok_h, h = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
        local ok_m, m = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
        if ok_h and ok_m and type(h) == "number" and type(m) == "number" then
            live_hour = clamp_int(h, 0, 23)
            live_minute = clamp_int(m, 0, 59)
            has_live_clock = true
        end
    end
end)

-- ---------------------------------------------------------------------------
-- 6. Overlay studio menu & compact HUD pill (render thread: zero native calls)
-- ---------------------------------------------------------------------------
vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.14, 0.10, 0.22, 0.96)
    vise.ui.push_color("border", active_accent[1], active_accent[2], active_accent[3], 0.90)
    vise.ui.push_color("button", 0.20, 0.15, 0.30, 0.92)
    vise.ui.push_color("button_hover", active_accent[1], active_accent[2], active_accent[3], 0.92)

    vise.ui.window("Photo Mode Director", function()
        local clk = if has_live_clock then string.format("%02d:%02d", live_hour, live_minute) else "OFFLINE"
        vise.ui.text(string.format(
            "Preset: %s  |  Clock: %s%s",
            active_preset_name,
            clk,
            if freeze_time then " [FROZEN]" else ""
        ))
        vise.ui.text(string.format(
            "Slow-Mo: %s  |  Game HUD: %s",
            format_scale(active_time_scale),
            if hide_game_hud then "HIDDEN" else "VISIBLE"
        ))
        vise.ui.separator()

        if vise.ui.button("Golden Hour") then
            queue_preset(1)
        end
        vise.ui.same_line()
        if vise.ui.button("Neon Midnight") then
            queue_preset(2)
        end
        vise.ui.same_line()
        if vise.ui.button("Sunrise") then
            queue_preset(3)
        end
        vise.ui.same_line()
        if vise.ui.button("Noon") then
            queue_preset(4)
        end

        if vise.ui.button("1.00x") then
            queue_slowmo(1)
        end
        vise.ui.same_line()
        if vise.ui.button("0.50x") then
            queue_slowmo(2)
        end
        vise.ui.same_line()
        if vise.ui.button("0.25x") then
            queue_slowmo(3)
        end
        vise.ui.same_line()
        if vise.ui.button("0.10x") then
            queue_slowmo(4)
        end

        vise.ui.separator()

        local next_freeze, freeze_changed = vise.ui.checkbox("Freeze Time (Alt+T)", freeze_time)
        if freeze_changed then
            set_freeze_time(next_freeze)
        end

        local next_hud, hud_changed = vise.ui.checkbox("Clean Hide Game HUD (Alt+H)", hide_game_hud)
        if hud_changed then
            set_hide_hud(next_hud)
        end

        local next_badge, badge_changed = vise.ui.checkbox("Show Photo Mode Pill", show_badge)
        if badge_changed then
            show_badge = next_badge
            vise.storage.set("show_badge", show_badge)
            sync_menu_state()
        end

        if vise.ui.button("Reset Camera Only") then
            pending_camera_reset = true
        end
        vise.ui.same_line()
        if vise.ui.button("Restore All (Alt+R)") then
            pending_restore_reason = "studio_reset"
        end
    end, {
        x = 52,
        y = 52,
        w = 380,
        auto_resize = true,
        bg = { 0.06, 0.05, 0.10, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    -- Hide our own pill whenever Clean Hide HUD is enabled so captures stay spotless.
    if not show_badge or hide_game_hud then
        return
    end

    local x, y, w, h = 24, 24, 336, 68
    vise.ui.draw_rect(x, y, w, h, 0.06, 0.05, 0.10, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, active_accent[1], active_accent[2], active_accent[3], 0.96, 2.0)

    local clk = if has_live_clock then string.format("%02d:%02d", live_hour, live_minute) else "OFFLINE"
    local header = string.format(
        "PHOTO DIRECTOR  |  %s  |  %s%s",
        active_preset_name,
        clk,
        if freeze_time then " *" else ""
    )
    vise.ui.draw_text(x + 14, y + 8, header, active_accent[1], active_accent[2], active_accent[3], 1.0)

    local line2 = if toast_text ~= nil
        then toast_text
        else string.format(
            "Scale %s  |  Alt+G ToD | Alt+T Freeze | Alt+M SlowMo",
            format_scale(active_time_scale)
        )
    vise.ui.draw_text(x + 14, y + 30, line2, 0.94, 0.95, 0.98, 1.0)
    vise.ui.draw_text(x + 14, y + 48, "Alt+H Clean Hide HUD  |  Alt+R Camera & World Reset", 0.72, 0.76, 0.86, 0.92)
end)
