-- VISE Showcase Mod: Leonida Weather Director (`scripts/examples/dynamic_weather_cycle.luau`)
-- Playable dynamic atmosphere, clock, ocean wave, and slow-motion director for GTA VI 1.0.2.1.
-- Showcases:
--   - `require("world_helpers")` (clock, weather, ocean Beaufort, time-scale wrappers)
--   - `require("menu_bridge")` (custom vise-menu submenu, toggles, 1-click presets, command polling)
--   - `vise.storage` (persistent auto-cycle, freeze-time, HUD visibility, cycle interval, preset, slow-mo)
--   - `vise.input` (clean, non-overlapping hotkeys via MenuBridge.bind_key)
--
-- Controls:
--   ; (SEMICOLON)        : Next Atmosphere preset
--   Shift+;              : Toggle Auto-Cycle Atmospheres
--   Ctrl+;               : Toggle Freeze Time
--   Alt+;                : Toggle Weather HUD
--   ' (APOSTROPHE)       : Cycle Slow-Motion time scale (1.00x -> 0.50x -> 0.25x -> 0.10x)
--   Ctrl+'               : Reset Live Weather (restores weather, clock, ocean waves & 1.00x time)
--
-- Extensions & Custom Menus (`vise-menu` bridge):
--   Automatically mounts a "Leonida Weather Director" submenu inside `vise-menu`
--   with toggles (`Auto-Cycle Atmospheres`, `Freeze Time`, `Show Weather HUD`) and
--   1-click actions (`Next Atmosphere`, `Vice Sunset`, `Midnight Storm`,
--   `Tropical Hurricane`, `Reset Live Weather`).
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> resets weather, clock pause, ocean Beaufort, and time scale.

local World = require("world_helpers")
local MenuBridge = require("menu_bridge")

type AtmospherePreset = {
    id: string,
    name: string,
    weather: string,
    hour: number,
    minute: number,
    beaufort: number,
    lightning_interval_s: number,
    accent: { number }, -- { r, g, b }
}

local ATMOSPHERES: { AtmospherePreset } = {
    {
        id = "vice_sunset",
        name = "Vice Sunset",
        weather = "extrasunny",
        hour = 18,
        minute = 45,
        beaufort = 2,
        lightning_interval_s = 0.0,
        accent = { 0.98, 0.56, 0.34 },
    },
    {
        id = "neon_dusk",
        name = "Neon Dusk",
        weather = "clouds",
        hour = 20,
        minute = 30,
        beaufort = 3,
        lightning_interval_s = 0.0,
        accent = { 0.72, 0.48, 0.98 },
    },
    {
        id = "midnight_storm",
        name = "Midnight Storm",
        weather = "thunder",
        hour = 0,
        minute = 30,
        beaufort = 8,
        lightning_interval_s = 7.5,
        accent = { 0.36, 0.72, 0.98 },
    },
    {
        id = "tropical_hurricane",
        name = "Tropical Hurricane",
        weather = "hurricane",
        hour = 15,
        minute = 15,
        beaufort = 12,
        lightning_interval_s = 3.2,
        accent = { 0.96, 0.32, 0.38 },
    },
    {
        id = "keys_morning",
        name = "Keys Morning",
        weather = "sunny",
        hour = 8,
        minute = 0,
        beaufort = 1,
        lightning_interval_s = 0.0,
        accent = { 0.24, 0.88, 0.76 },
    },
    {
        id = "bayou_mist",
        name = "Bayou Mist",
        weather = "foggy",
        hour = 5,
        minute = 45,
        beaufort = 0,
        lightning_interval_s = 0.0,
        accent = { 0.68, 0.78, 0.86 },
    },
}

local TIME_SCALE_STEPS: { number } = { 1.0, 0.5, 0.25, 0.1 }
local MIN_CYCLE_INTERVAL_S = 10.0
local MAX_CYCLE_INTERVAL_S = 300.0

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function find_preset_index(id: string): number
    for i, preset in ipairs(ATMOSPHERES) do
        if preset.id == id then
            return i
        end
    end
    return 1
end

local VICE_SUNSET_IDX = find_preset_index("vice_sunset")
local MIDNIGHT_STORM_IDX = find_preset_index("midnight_storm")
local TROPICAL_HURRICANE_IDX = find_preset_index("tropical_hurricane")

-- ---------------------------------------------------------------------------
-- 1. Persistent preferences (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number, lo: number, hi: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" and v == v then
        return clamp(v, lo, hi)
    end
    return fallback
end

local auto_cycle: boolean = load_bool("auto_cycle", false)
local freeze_time: boolean = load_bool("freeze_time", false)
local show_hud: boolean = load_bool("show_hud", true)
local cycle_interval_s: number = load_number("cycle_interval_s", 45.0, MIN_CYCLE_INTERVAL_S, MAX_CYCLE_INTERVAL_S)
local preset_index: number = math.floor(load_number("preset_index", 1, 1, #ATMOSPHERES))
local time_scale: number = World.clamp_time_scale(load_number("time_scale", 1.0, World.MIN_TIME_SCALE, World.MAX_TIME_SCALE))

-- ---------------------------------------------------------------------------
-- 2. Live state & pending tick queue (UI never calls natives directly)
-- ---------------------------------------------------------------------------
local director_engaged = false
local live_hour = 12
local live_minute = 0
local live_second = 0
local active_beaufort = World.AUTO_BEAUFORT
local active_weather_label = "Live"
local active_preset_name = "Live Weather"
local active_accent: { number } = { 0.42, 0.76, 0.96 }
local status_note = "LIVE"

local cycle_elapsed_s = 0.0
local lightning_elapsed_s = 0.0
local clock_poll_s = 0.0
local last_menu_sync_s = 0.0

local pending_apply_preset: number? = nil
local pending_freeze_sync = false
local pending_time_scale: number? = nil
local pending_reset_live = false

local toast_text: string? = nil
local toast_timer_id: number? = nil

local function show_toast(msg: string, duration_ms: number?)
    toast_text = msg
    if toast_timer_id ~= nil then
        vise.timer.cancel(toast_timer_id)
        toast_timer_id = nil
    end
    toast_timer_id = vise.timer.after(duration_ms or 2400, function()
        toast_text = nil
        toast_timer_id = nil
    end)
end

-- ---------------------------------------------------------------------------
-- 3. vise-menu Extensions Bridge (`menu_bridge`)
-- ---------------------------------------------------------------------------
local bridge = MenuBridge.new()
local menu_page = bridge:add_menu(
    "leonida_weather_director",
    "Leonida Weather Director",
    "Auto-cycle Leonida atmospheres, freeze time, trigger storm presets, or restore live weather."
)

local function sync_menu_state()
    menu_page:set_toggle("auto_cycle", auto_cycle)
    menu_page:set_toggle("freeze_time", freeze_time)
    menu_page:set_toggle("show_hud", show_hud)
    menu_page:set_label("next_atmosphere", "Next Atmosphere (" .. active_preset_name .. ")")
end

local function queue_preset(idx: number)
    local wrapped = ((idx - 1) % #ATMOSPHERES) + 1
    preset_index = wrapped
    vise.storage.set("preset_index", preset_index)
    pending_apply_preset = wrapped
    pending_reset_live = false
    cycle_elapsed_s = 0.0
    local preset = ATMOSPHERES[wrapped]
    active_preset_name = preset.name
    active_weather_label = World.weather_label(preset.weather)
    active_beaufort = preset.beaufort
    active_accent = preset.accent
    sync_menu_state()
end

local function queue_next_preset()
    if not director_engaged then
        queue_preset(preset_index)
    else
        queue_preset(preset_index + 1)
    end
end

local function set_auto_cycle(enabled: boolean)
    auto_cycle = enabled
    vise.storage.set("auto_cycle", auto_cycle)
    cycle_elapsed_s = 0.0
    if auto_cycle and not director_engaged then
        queue_preset(preset_index)
    end
    sync_menu_state()
    show_toast(if auto_cycle then string.format("Auto-Cycle ON (%.0fs)", cycle_interval_s) else "Auto-Cycle OFF", 1800)
end

local function set_freeze_time(enabled: boolean)
    freeze_time = enabled
    vise.storage.set("freeze_time", freeze_time)
    pending_freeze_sync = true
    sync_menu_state()
    show_toast(if freeze_time then "Clock Frozen" else "Clock Running", 1600)
end

local function set_show_hud(enabled: boolean)
    show_hud = enabled
    vise.storage.set("show_hud", show_hud)
    sync_menu_state()
end

local function queue_time_scale(next_scale: number)
    time_scale = World.clamp_time_scale(next_scale)
    vise.storage.set("time_scale", time_scale)
    pending_time_scale = time_scale
    show_toast("Time Scale: " .. World.format_time_scale(time_scale), 1600)
end

local function cycle_time_scale()
    local next_idx = 1
    for i, step in ipairs(TIME_SCALE_STEPS) do
        if math.abs(time_scale - step) < 0.02 then
            next_idx = (i % #TIME_SCALE_STEPS) + 1
            break
        end
    end
    queue_time_scale(TIME_SCALE_STEPS[next_idx])
end

local function queue_reset_live()
    auto_cycle = false
    freeze_time = false
    time_scale = World.DEFAULT_TIME_SCALE
    vise.storage.set("auto_cycle", false)
    vise.storage.set("freeze_time", false)
    vise.storage.set("time_scale", time_scale)
    pending_apply_preset = nil
    pending_freeze_sync = false
    pending_time_scale = nil
    pending_reset_live = true
    director_engaged = false
    active_beaufort = World.AUTO_BEAUFORT
    active_weather_label = "Live"
    active_preset_name = "Live Weather"
    active_accent = { 0.42, 0.76, 0.96 }
    status_note = "LIVE"
    cycle_elapsed_s = 0.0
    lightning_elapsed_s = 0.0
    sync_menu_state()
    show_toast("Reset to Live Weather & Clock", 2200)
end

-- Register toggles
menu_page:add_toggle(
    "auto_cycle",
    "Auto-Cycle Atmospheres",
    "Automatically rotate through curated Leonida atmosphere presets.",
    auto_cycle,
    function(on: boolean)
        set_auto_cycle(on)
    end
)

menu_page:add_toggle(
    "freeze_time",
    "Freeze Time",
    "Pause the in-game clock at the current time of day.",
    freeze_time,
    function(on: boolean)
        set_freeze_time(on)
    end
)

menu_page:add_toggle(
    "show_hud",
    "Show Weather HUD",
    "Display the compact Leonida Weather Director HUD card.",
    show_hud,
    function(on: boolean)
        set_show_hud(on)
    end
)

-- Register 1-click actions
menu_page:add_action(
    "next_atmosphere",
    "Next Atmosphere",
    "Advance to the next curated Leonida atmosphere preset.",
    function()
        queue_next_preset()
    end
)

menu_page:add_action(
    "preset_vice_sunset",
    "Vice Sunset",
    "Apply golden-hour Vice Sunset (18:45, Extra Sunny, Beaufort 2).",
    function()
        queue_preset(VICE_SUNSET_IDX)
    end
)

menu_page:add_action(
    "preset_midnight_storm",
    "Midnight Storm",
    "Apply Midnight Storm (00:30, Thunder, Beaufort 8 + lightning).",
    function()
        queue_preset(MIDNIGHT_STORM_IDX)
    end
)

menu_page:add_action(
    "preset_tropical_hurricane",
    "Tropical Hurricane",
    "Apply Tropical Hurricane (15:15, Hurricane, Beaufort 12 + lightning).",
    function()
        queue_preset(TROPICAL_HURRICANE_IDX)
    end
)

menu_page:add_action(
    "reset_live_weather",
    "Reset Live Weather",
    "Clear scripted weather, unpause clock, reset ocean waves and 1.00x time.",
    function()
        queue_reset_live()
    end
)

sync_menu_state()
bridge:sync(true)

-- Non-overlapping rising-edge hotkeys via MenuBridge.bind_key + vise.input
local key_next_atmosphere = MenuBridge.bind_key("SEMICOLON")
local key_toggle_auto = MenuBridge.bind_key("SEMICOLON", { shift = true })
local key_toggle_freeze = MenuBridge.bind_key("SEMICOLON", { ctrl = true })
local key_toggle_hud = MenuBridge.bind_key("SEMICOLON", { alt = true })
local key_cycle_slowmo = MenuBridge.bind_key("APOSTROPHE")
local key_reset_live = MenuBridge.bind_key("APOSTROPHE", { ctrl = true })

if vise.events ~= nil and type(vise.events.on) == "function" then
    vise.events.on("vise.mods.restore_all", function()
        queue_reset_live()
    end)
end

-- Sync initial persisted freeze/time-scale/auto-cycle on first live tick
if freeze_time then
    pending_freeze_sync = true
end
if time_scale < World.DEFAULT_TIME_SCALE then
    pending_time_scale = time_scale
end
if auto_cycle then
    queue_preset(preset_index)
end

vise.log(string.format(
    "dynamic_weather_cycle: loaded (preset=%s, auto_cycle=%s, freeze=%s, interval=%.0fs)",
    ATMOSPHERES[preset_index].name,
    tostring(auto_cycle),
    tostring(freeze_time),
    cycle_interval_s
))

-- ---------------------------------------------------------------------------
-- 4. Tick loop (all World native calls live strictly here)
-- ---------------------------------------------------------------------------
local function apply_atmosphere_native(idx: number)
    local preset = ATMOSPHERES[idx]
    if preset == nil then
        return
    end
    local ok_w = World.set_weather(preset.weather, true)
    local ok_c = World.set_clock(preset.hour, preset.minute, 0, true)
    local ok_b = World.set_ocean_beaufort(preset.beaufort, true)
    World.pause_clock(freeze_time)

    director_engaged = true
    live_hour = preset.hour
    live_minute = preset.minute
    live_second = 0
    active_beaufort = preset.beaufort
    active_weather_label = World.weather_label(preset.weather)
    active_preset_name = preset.name
    active_accent = preset.accent
    lightning_elapsed_s = 0.0
    status_note = if auto_cycle then "AUTO" else "LOCKED"
    sync_menu_state()

    if ok_w or ok_c or ok_b then
        show_toast(
            string.format("%s (%s | %s)", preset.name, World.format_clock(preset.hour, preset.minute), active_weather_label),
            2400
        )
        vise.log(string.format(
            "dynamic_weather_cycle: applied %s (weather=%s, clock=%02d:%02d, beaufort=%d)",
            preset.name,
            preset.weather,
            preset.hour,
            preset.minute,
            preset.beaufort
        ))
    end
end

vise.on_tick(function(dt: number)
    local safe_dt = clamp(dt, 0.0, 0.25)

    -- Poll commands dispatched from vise-menu's Extensions bridge.
    bridge:poll()

    -- Hotkeys (modifiers checked first so Shift/Ctrl/Alt combos never double-fire base key)
    if key_toggle_hud() then
        set_show_hud(not show_hud)
    elseif key_toggle_freeze() then
        set_freeze_time(not freeze_time)
    elseif key_toggle_auto() then
        set_auto_cycle(not auto_cycle)
    elseif key_next_atmosphere() then
        queue_next_preset()
    end

    if key_reset_live() then
        queue_reset_live()
    elseif key_cycle_slowmo() then
        cycle_time_scale()
    end

    -- Sync dirty menu state to custom_menu.json at most 4 Hz.
    last_menu_sync_s += safe_dt
    if bridge:is_dirty() and last_menu_sync_s >= 0.25 then
        last_menu_sync_s = 0.0
        bridge:sync(false)
    end

    if not vise.native.available() then
        status_note = "OFFLINE"
        return
    end

    -- Flush queued native actions
    if pending_reset_live then
        pending_reset_live = false
        World.reset_weather()
        World.pause_clock(false)
        World.reset_ocean_beaufort()
        World.reset_time_scale()
        vise.log("dynamic_weather_cycle: restored live weather, clock, ocean waves, and 1.00x time")
    end

    if pending_apply_preset ~= nil then
        local idx = pending_apply_preset
        pending_apply_preset = nil
        apply_atmosphere_native(idx)
    end

    if pending_freeze_sync then
        pending_freeze_sync = false
        World.pause_clock(freeze_time)
    end

    if pending_time_scale ~= nil then
        local target_ts = pending_time_scale
        pending_time_scale = nil
        local _, applied = World.set_time_scale(target_ts)
        time_scale = applied
    end

    -- Auto-cycle progression
    if auto_cycle then
        cycle_elapsed_s += safe_dt
        status_note = "AUTO"
        if cycle_elapsed_s >= cycle_interval_s then
            cycle_elapsed_s = 0.0
            local next_idx = (preset_index % #ATMOSPHERES) + 1
            preset_index = next_idx
            vise.storage.set("preset_index", preset_index)
            apply_atmosphere_native(next_idx)
        end
    elseif director_engaged then
        status_note = "LOCKED"
    else
        status_note = "LIVE"
    end

    -- Periodic lightning flashes during stormy presets
    if director_engaged then
        local preset = ATMOSPHERES[preset_index]
        if preset ~= nil and preset.lightning_interval_s > 0.0 then
            lightning_elapsed_s += safe_dt
            if lightning_elapsed_s >= preset.lightning_interval_s then
                lightning_elapsed_s = 0.0
                World.trigger_lightning()
            end
        end
    end

    -- Poll live in-game clock at ~2 Hz
    clock_poll_s += safe_dt
    if clock_poll_s >= 0.5 then
        clock_poll_s = 0.0
        local ok_clk, h, m, s = World.get_clock()
        if ok_clk then
            live_hour = h
            live_minute = m
            live_second = s
        end
    end
end)

-- ---------------------------------------------------------------------------
-- 5. Overlay menu & HUD (render thread: cached state only, zero native calls)
-- ---------------------------------------------------------------------------
vise.ui.on_menu(function()
    vise.ui.window("Leonida Weather Director", function()
        vise.ui.text(string.format(
            "Atmosphere: %s (%s)  |  Clock: %s",
            active_preset_name,
            active_weather_label,
            World.format_clock(live_hour, live_minute)
        ))
        vise.ui.text(string.format(
            "Ocean: %s  |  Time Scale: %s  |  Mode: %s",
            World.beaufort_label(active_beaufort),
            World.format_time_scale(time_scale),
            status_note
        ))

        vise.ui.separator()
        local next_auto, auto_changed = vise.ui.checkbox("Auto-Cycle Atmospheres (Shift+;)", auto_cycle)
        if auto_changed then
            set_auto_cycle(next_auto)
        end

        local next_freeze, freeze_changed = vise.ui.checkbox("Freeze Time (Ctrl+;)", freeze_time)
        if freeze_changed then
            set_freeze_time(next_freeze)
        end

        local next_hud, hud_changed = vise.ui.checkbox("Show Weather HUD (Alt+;)", show_hud)
        if hud_changed then
            set_show_hud(next_hud)
        end

        local next_interval, interval_changed = vise.ui.slider_int(
            "Auto-Cycle Interval (sec)",
            math.floor(cycle_interval_s + 0.5),
            MIN_CYCLE_INTERVAL_S,
            MAX_CYCLE_INTERVAL_S
        )
        if interval_changed then
            cycle_interval_s = clamp(next_interval, MIN_CYCLE_INTERVAL_S, MAX_CYCLE_INTERVAL_S)
            vise.storage.set("cycle_interval_s", cycle_interval_s)
        end

        local next_scale, scale_changed = vise.ui.slider_float(
            "Time Scale (Slow-Mo)",
            time_scale,
            World.MIN_TIME_SCALE,
            World.MAX_TIME_SCALE
        )
        if scale_changed then
            queue_time_scale(next_scale)
        end

        vise.ui.separator()
        if vise.ui.button("Next Atmosphere (;)") then
            queue_next_preset()
        end
        vise.ui.same_line()
        if vise.ui.button("Reset Live Weather (Ctrl+')") then
            queue_reset_live()
        end

        if vise.ui.button("Vice Sunset") then
            queue_preset(VICE_SUNSET_IDX)
        end
        vise.ui.same_line()
        if vise.ui.button("Midnight Storm") then
            queue_preset(MIDNIGHT_STORM_IDX)
        end
        vise.ui.same_line()
        if vise.ui.button("Tropical Hurricane") then
            queue_preset(TROPICAL_HURRICANE_IDX)
        end
    end, { x = 440, y = 370, w = 410, h = 290 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 422, 320, 88
    local ar, ag, ab = active_accent[1], active_accent[2], active_accent[3]

    vise.ui.draw_rect(x, y, w, h, 0.05, 0.07, 0.12, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, ar, ag, ab, 0.95, 2.0)

    local freeze_tag = if freeze_time then " [FROZEN]" else ""
    vise.ui.draw_text(
        x + 14,
        y + 10,
        string.format("WEATHER DIRECTOR  |  %s%s", status_note, freeze_tag),
        ar,
        ag,
        ab,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 29,
        string.format(
            "%s  |  %s  |  %s",
            active_preset_name,
            World.format_clock(live_hour, live_minute, live_second),
            World.format_time_scale(time_scale)
        ),
        0.96,
        0.98,
        1.0,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 47,
        string.format("Sky: %s  |  Sea: %s", active_weather_label, World.beaufort_label(active_beaufort)),
        0.84,
        0.90,
        0.96,
        1.0
    )

    -- Auto-cycle progress bar when enabled
    if auto_cycle then
        local frac = clamp(cycle_elapsed_s / cycle_interval_s, 0.0, 1.0)
        vise.ui.draw_rect(x + 14, y + 66, w - 28, 4, 0.18, 0.22, 0.30, 0.90, 2.0)
        if frac > 0.01 then
            vise.ui.draw_rect(x + 14, y + 66, (w - 28) * frac, 4, ar, ag, ab, 0.95, 2.0)
        end
    else
        local footer = toast_text or "; Next  |  Shift+; Auto  |  Ctrl+; Freeze  |  ' SlowMo"
        vise.ui.draw_text(x + 14, y + 66, footer, 0.78, 0.85, 0.93, 1.0)
    end
end)
