-- VISE Showcase Mod: Auto Pit-Stop & Telemetry HUD (GTA VI 1.0.2.1)
-- Showcases:
--   - `require("math_helpers")` (clamp, lerp, remap, round)
--   - `require("vehicle_helpers")` (verified 1.0.2.1 vehicle handle, speed, boost, repair, heading telemetry)
--   - `require("menu_bridge")` (mounts "Pit-Stop & Telemetry" inside vise-menu's Extensions & Custom Menus)
--   - `vise.storage` (persists Auto-Repair, Speed Unit km/h vs mph, HUD visibility, Top Speed & Pit-Stop count)
--   - `vise.input` (non-overlapping hotkeys via MenuBridge.bind_key + direct modifier checks)
--
-- Controls:
--   K            : 1-Click Pit-Stop (instant full repair, wash, engine restart & upright flip)
--   Shift+K      : Toggle Auto-Repair (automatically repairs when engine/body drops below threshold)
--   Ctrl+K       : Toggle Speed Unit (KM/H vs MPH, persisted)
--   Alt+K        : Toggle Pit-Stop HUD overlay
--   J            : Pit-Exit Boost (+25 km/h safe forward burst)
--   Ctrl+J       : Reset Top-Speed Record
--
-- Extensions & Custom Menus (`vise-menu` bridge):
--   Mounts a "Pit-Stop & Telemetry" submenu inside `vise-menu` with live toggles
--   and 1-click Pit-Stop / Top-Speed Reset actions via `%LOCALAPPDATA%\VISE\custom_menu.json`.

local Math = require("math_helpers")
local Vehicle = require("vehicle_helpers")
local MenuBridge = require("menu_bridge")

local MIN_THRESHOLD_PCT = 25
local MAX_THRESHOLD_PCT = 90
local AUTO_REPAIR_COOLDOWN_S = 3.0
local PIT_BOOST_DELTA_MPS = Vehicle.kmh_to_mps(25.0)
local PIT_BOOST_MAX_MPS = Vehicle.kmh_to_mps(260.0)

-- ---------------------------------------------------------------------------
-- 1. Persistent settings & records (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number): number
    local v = vise.storage.get(key)
    return if type(v) == "number" then v else fallback
end

local auto_repair: boolean = load_bool("auto_repair", true)
local use_mph: boolean = load_bool("use_mph", false)
local show_hud: boolean = load_bool("show_hud", true)
local repair_threshold_pct: number = Math.clamp(Math.round(load_number("repair_threshold_pct", 65)), MIN_THRESHOLD_PCT, MAX_THRESHOLD_PCT)
local top_speed_mps: number = math.max(0.0, load_number("top_speed_mps", 0.0))
local pitstop_count: number = math.max(0, Math.round(load_number("pitstop_count", 0)))

-- ---------------------------------------------------------------------------
-- 2. Live state (written on tick, read on render)
-- ---------------------------------------------------------------------------
local in_vehicle = false
local engine_running = false
local on_all_wheels = false
local current_speed_mps = 0.0
local display_speed_mps = 0.0
local heading_rad = 0.0
local engine_pct = 100.0
local body_pct = 100.0
local dirt_level = 0.0
local status_badge = "STANDBY"

local auto_repair_cooldown_s = 0.0
local top_speed_dirty = false
local top_speed_flush_s = 0.0
local last_menu_sync_s = 0.0

-- Queued actions from UI / menu bridge (executed on tick thread)
local pending_pitstop = false
local pending_boost = false
local pending_reset_top = false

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

-- ---------------------------------------------------------------------------
-- 3. vise-menu Extensions Bridge (`menu_bridge`)
-- ---------------------------------------------------------------------------
local bridge = MenuBridge.new()
local menu_page = bridge:add_menu(
    "pitstop_telemetry",
    "Pit-Stop & Telemetry",
    "Auto-Repair, km/h vs mph toggle, 1-click Pit-Stop, Pit-Exit Boost, and Top-Speed Reset."
)

local function sync_menu_labels()
    menu_page:set_toggle("auto_repair", auto_repair)
    menu_page:set_toggle("use_mph", use_mph)
    menu_page:set_toggle("show_hud", show_hud)
    menu_page:set_label("pitstop_now", string.format("1-Click Pit-Stop (Stops: %d)", pitstop_count))
    menu_page:set_label(
        "reset_top_speed",
        "Reset Top-Speed (Best: " .. Vehicle.format_speed(top_speed_mps, use_mph, 1) .. ")"
    )
end

local function set_auto_repair(enabled: boolean)
    auto_repair = enabled == true
    vise.storage.set("auto_repair", auto_repair)
    sync_menu_labels()
    show_toast(
        if auto_repair
            then string.format("Auto-Repair ON (<%d%%)", repair_threshold_pct)
            else "Auto-Repair OFF",
        1800
    )
end

local function set_use_mph(enabled: boolean)
    use_mph = enabled == true
    vise.storage.set("use_mph", use_mph)
    sync_menu_labels()
    show_toast(if use_mph then "Speed units: MPH" else "Speed units: KM/H", 1600)
end

local function set_show_hud(enabled: boolean)
    show_hud = enabled == true
    vise.storage.set("show_hud", show_hud)
    sync_menu_labels()
end

local function reset_top_speed()
    top_speed_mps = 0.0
    top_speed_dirty = false
    vise.storage.set("top_speed_mps", 0.0)
    sync_menu_labels()
    show_toast("Top-Speed record reset", 1800)
    vise.log("auto_pitstop_hud: top-speed record reset")
end

local function execute_pitstop(veh: string, source: string)
    local fixed = Vehicle.repair(veh, true, true)
    if not Vehicle.is_on_all_wheels(veh) then
        Vehicle.flip_upright(veh)
    end
    if fixed then
        pitstop_count += 1
        vise.storage.set("pitstop_count", pitstop_count)
        engine_pct = 100.0
        body_pct = 100.0
        dirt_level = 0.0
        auto_repair_cooldown_s = AUTO_REPAIR_COOLDOWN_S
        sync_menu_labels()
        show_toast(string.format("Pit-Stop #%d complete (%s)", pitstop_count, source), 2200)
        vise.log(string.format("auto_pitstop_hud: pit-stop #%d (%s)", pitstop_count, source))
    else
        show_toast("Pit-Stop failed (no vehicle)", 1600)
    end
end

menu_page:add_toggle(
    "auto_repair",
    "Auto-Repair",
    "Automatically run a Pit-Stop when engine or body health drops below threshold.",
    auto_repair,
    function(on: boolean)
        set_auto_repair(on)
    end
)

menu_page:add_toggle(
    "use_mph",
    "Speed Unit: MPH",
    "Display speed and top-speed records in MPH instead of KM/H (persisted).",
    use_mph,
    function(on: boolean)
        set_use_mph(on)
    end
)

menu_page:add_toggle(
    "show_hud",
    "Show Pit-Stop HUD",
    "Toggle the compact Pit-Stop & Telemetry overlay card.",
    show_hud,
    function(on: boolean)
        set_show_hud(on)
    end
)

menu_page:add_action(
    "pitstop_now",
    "1-Click Pit-Stop",
    "Instantly repair, wash, restart engine, and flip vehicle upright if needed.",
    function()
        pending_pitstop = true
    end
)

menu_page:add_action(
    "pit_boost",
    "Pit-Exit Boost (+25 km/h)",
    "Apply a safe forward speed burst when on all wheels.",
    function()
        pending_boost = true
    end
)

menu_page:add_action(
    "reset_top_speed",
    "Reset Top-Speed",
    "Clear the persisted top-speed record back to 0.",
    function()
        pending_reset_top = true
    end
)

sync_menu_labels()
bridge:sync(true)

-- Non-overlapping rising-edge hotkeys via MenuBridge.bind_key
local key_pitstop = MenuBridge.bind_key("K")
local key_auto_repair = MenuBridge.bind_key("K", { shift = true })
local key_toggle_unit = MenuBridge.bind_key("K", { ctrl = true })
local key_toggle_hud = MenuBridge.bind_key("K", { alt = true })
local key_pit_boost = MenuBridge.bind_key("J")
local key_reset_top = MenuBridge.bind_key("J", { ctrl = true })

vise.log(string.format(
    "auto_pitstop_hud: loaded (auto_repair=%s@%d%%, unit=%s, top=%s, stops=%d)",
    tostring(auto_repair),
    repair_threshold_pct,
    if use_mph then "MPH" else "KM/H",
    Vehicle.format_speed(top_speed_mps, use_mph, 1),
    pitstop_count
))

-- ---------------------------------------------------------------------------
-- 4. Tick loop (all vise.native.* calls live here via Vehicle helpers)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = Math.clamp(dt, 0.0, 0.25)

    -- Poll commands dispatched from vise-menu's Extensions bridge.
    bridge:poll()

    -- Hotkey handling (vise.input via MenuBridge.bind_key)
    if key_toggle_hud() then
        set_show_hud(not show_hud)
        show_toast(if show_hud then "Pit-Stop HUD ON" else "Pit-Stop HUD OFF", 1500)
    elseif key_toggle_unit() then
        set_use_mph(not use_mph)
    elseif key_auto_repair() then
        set_auto_repair(not auto_repair)
    elseif key_pitstop() then
        pending_pitstop = true
    end

    if key_reset_top() then
        pending_reset_top = true
    elseif key_pit_boost() then
        pending_boost = true
    end

    -- Direct vise.input check: Shift+J clears dirt only without counting as a full pit-stop
    if vise.input.just_pressed("J") and vise.input.is_down("SHIFT") and not vise.input.is_down("CTRL") then
        local quick_veh = Vehicle.current_vehicle()
        if quick_veh ~= nil and Vehicle.clean(quick_veh) then
            dirt_level = 0.0
            show_toast("Quick Wash applied", 1500)
        end
    end

    if pending_reset_top then
        pending_reset_top = false
        reset_top_speed()
    end

    if auto_repair_cooldown_s > 0.0 then
        auto_repair_cooldown_s = math.max(0.0, auto_repair_cooldown_s - safe_dt)
    end

    -- Flush dirty top-speed record at most once per second to avoid storage churn.
    top_speed_flush_s += safe_dt
    if top_speed_dirty and top_speed_flush_s >= 1.0 then
        top_speed_flush_s = 0.0
        top_speed_dirty = false
        vise.storage.set("top_speed_mps", math.floor(top_speed_mps * 100.0 + 0.5) / 100.0)
        sync_menu_labels()
    end

    -- Sync dirty custom_menu.json state at most 4 Hz.
    last_menu_sync_s += safe_dt
    if bridge:is_dirty() and last_menu_sync_s >= 0.25 then
        last_menu_sync_s = 0.0
        bridge:sync(false)
    end

    if not vise.native.available() then
        in_vehicle = false
        engine_running = false
        on_all_wheels = false
        current_speed_mps = 0.0
        display_speed_mps = Math.lerp(display_speed_mps, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        status_badge = "OFFLINE"
        if pending_pitstop then
            pending_pitstop = false
            show_toast("Offline mode (natives unavailable)", 1600)
        end
        pending_boost = false
        return
    end

    local veh = Vehicle.current_vehicle()
    if veh == nil then
        in_vehicle = false
        engine_running = false
        on_all_wheels = false
        current_speed_mps = 0.0
        display_speed_mps = Math.lerp(display_speed_mps, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        status_badge = "ON FOOT"
        if pending_pitstop then
            pending_pitstop = false
            show_toast("Enter a vehicle for Pit-Stop", 1600)
        end
        if pending_boost then
            pending_boost = false
            show_toast("Enter a vehicle to Boost", 1600)
        end
        return
    end

    in_vehicle = true

    -- Read live telemetry through verified vehicle_helpers wrappers.
    local ok_spd, spd_mps = Vehicle.get_speed_mps(veh)
    if ok_spd then
        current_speed_mps = spd_mps
        display_speed_mps = Math.lerp(display_speed_mps, current_speed_mps, Math.clamp(safe_dt * 12.0, 0.0, 1.0))
        if current_speed_mps > top_speed_mps then
            top_speed_mps = current_speed_mps
            top_speed_dirty = true
        end
    end

    local ok_hdg, hdg_rad = Vehicle.get_heading_rad(veh)
    if ok_hdg then
        heading_rad = hdg_rad
    end

    engine_running = Vehicle.is_engine_running(veh)
    on_all_wheels = Vehicle.is_on_all_wheels(veh)

    local hp = Vehicle.get_health(veh)
    if hp.ok then
        engine_pct = hp.engine_pct
        body_pct = hp.body_pct
        dirt_level = hp.dirt
    end

    -- 1-Click Pit-Stop action
    if pending_pitstop then
        pending_pitstop = false
        execute_pitstop(veh, "MANUAL")
    elseif auto_repair and auto_repair_cooldown_s <= 0.0 then
        if engine_pct < repair_threshold_pct or body_pct < repair_threshold_pct then
            execute_pitstop(veh, "AUTO")
        end
    end

    -- Pit-Exit Boost action
    if pending_boost then
        pending_boost = false
        local ok_boost, applied_mps = Vehicle.apply_boost(veh, PIT_BOOST_DELTA_MPS, PIT_BOOST_MAX_MPS, true)
        if ok_boost then
            show_toast("Pit-Exit Boost -> " .. Vehicle.format_speed(applied_mps, use_mph, 0), 1600)
        else
            show_toast("Need all wheels on ground to boost", 1600)
        end
    end

    if not engine_running then
        status_badge = "ENGINE OFF"
    elseif auto_repair then
        status_badge = string.format("AUTO <%d%%", repair_threshold_pct)
    else
        status_badge = "MANUAL"
    end
end)

-- ---------------------------------------------------------------------------
-- 5. Overlay menu & HUD (render thread: cached state only, zero native calls)
-- ---------------------------------------------------------------------------
vise.ui.on_menu(function()
    vise.ui.window("Pit-Stop & Telemetry", function()
        vise.ui.text("Telemetry: " .. Vehicle.format_telemetry(display_speed_mps, heading_rad, use_mph))
        vise.ui.text(string.format(
            "Top Speed: %s  |  Pit-Stops: %d  |  %s",
            Vehicle.format_speed(top_speed_mps, use_mph, 1),
            pitstop_count,
            status_badge
        ))
        vise.ui.text(string.format(
            "Engine: %.0f%%  |  Body: %.0f%%  |  Dirt: %.1f",
            engine_pct,
            body_pct,
            dirt_level
        ))

        vise.ui.separator()
        if vise.ui.button("1-Click Pit-Stop (K)") then
            pending_pitstop = true
        end
        vise.ui.same_line()
        if vise.ui.button("Pit-Exit Boost (J)") then
            pending_boost = true
        end
        vise.ui.same_line()
        if vise.ui.button("Reset Top (Ctrl+J)") then
            pending_reset_top = true
        end

        vise.ui.separator()
        local next_auto, auto_changed = vise.ui.checkbox("Auto-Repair (Shift+K)", auto_repair)
        if auto_changed then
            set_auto_repair(next_auto)
        end

        local next_thr, thr_changed = vise.ui.slider_int(
            "Auto-Repair Threshold (%)",
            repair_threshold_pct,
            MIN_THRESHOLD_PCT,
            MAX_THRESHOLD_PCT
        )
        if thr_changed then
            repair_threshold_pct = Math.clamp(next_thr, MIN_THRESHOLD_PCT, MAX_THRESHOLD_PCT)
            vise.storage.set("repair_threshold_pct", repair_threshold_pct)
        end

        local next_mph, mph_changed = vise.ui.checkbox("Speed Unit: MPH (Ctrl+K)", use_mph)
        if mph_changed then
            set_use_mph(next_mph)
        end

        local next_hud, hud_changed = vise.ui.checkbox("Show Pit-Stop HUD (Alt+K)", show_hud)
        if hud_changed then
            set_show_hud(next_hud)
        end
    end, { x = 436, y = 56, w = 390, h = 250 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 424, 316, 102
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.07, 0.11, 0.85, 8.0)

    local ar, ag, ab = 0.24, 0.86, 0.62
    if not in_vehicle then
        ar, ag, ab = 0.48, 0.66, 0.90
    elseif engine_pct < repair_threshold_pct or body_pct < repair_threshold_pct then
        ar, ag, ab = 0.96, 0.36, 0.28
    elseif auto_repair then
        ar, ag, ab = 0.24, 0.90, 0.56
    end
    vise.ui.draw_rect(x, y, 4, h, ar, ag, ab, 0.96, 2.0)

    vise.ui.draw_text(
        x + 14,
        y + 8,
        string.format("PIT-STOP  |  %s  |  STOPS %d", status_badge, pitstop_count),
        ar,
        ag,
        ab,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 28,
        Vehicle.format_telemetry(display_speed_mps, heading_rad, use_mph),
        0.96,
        0.98,
        1.0,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 46,
        string.format(
            "TOP %s  |  ENG %.0f%%  BODY %.0f%%",
            Vehicle.format_speed(top_speed_mps, use_mph, 1),
            engine_pct,
            body_pct
        ),
        0.84,
        0.90,
        0.96,
        1.0
    )

    -- Dual compact health bars (Engine left, Body right)
    local bar_w = math.floor((w - 36) / 2)
    local eng_fill = Math.remap(engine_pct, 0.0, 100.0, 0.0, bar_w, true)
    local body_fill = Math.remap(body_pct, 0.0, 100.0, 0.0, bar_w, true)

    vise.ui.draw_rect(x + 14, y + 66, bar_w, 6, 0.16, 0.20, 0.28, 0.90, 3.0)
    if eng_fill > 1.0 then
        local er = if engine_pct < 50.0 then 0.96 else 0.24
        local eg = if engine_pct < 50.0 then 0.38 else 0.88
        local eb = if engine_pct < 50.0 then 0.26 else 0.56
        vise.ui.draw_rect(x + 14, y + 66, eng_fill, 6, er, eg, eb, 0.95, 3.0)
    end

    local body_x = x + 22 + bar_w
    vise.ui.draw_rect(body_x, y + 66, bar_w, 6, 0.16, 0.20, 0.28, 0.90, 3.0)
    if body_fill > 1.0 then
        local br = if body_pct < 50.0 then 0.96 else 0.30
        local bg = if body_pct < 50.0 then 0.52 else 0.78
        local bb = if body_pct < 50.0 then 0.24 else 0.96
        vise.ui.draw_rect(body_x, y + 66, body_fill, 6, br, bg, bb, 0.95, 3.0)
    end

    local footer = toast_text or "K Pit-Stop  |  Shift+K Auto  |  J Boost  |  Ctrl+K Unit"
    vise.ui.draw_text(x + 14, y + 80, footer, 0.82, 0.88, 0.95, 1.0)
end)
