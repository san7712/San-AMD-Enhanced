-- VISE Showcase Mod: Vehicle Cruise Control & Speed Limiter (GTA VI 1.0.2.1)
-- Showcases:
--   - `require("math_helpers")` (clamp, lerp, remap, round)
--   - `require("menu_bridge")` (custom vise-menu submenu, toggles, actions, key-bindings, command polling)
--   - `vise.storage` (persistent preferred unit km/h vs mph, target speed, HUD visibility)
--   - `vise.input` (non-overlapping hotkeys + brake/handbrake auto-disengage)
--   - Verified 1.0.2.1 vehicle natives (exact 4-cell `VEHICLE::SET_VEHICLE_FORWARD_SPEED` "h,f32,b->")
--
-- Controls:
--   \ (BACKSLASH)       : Engage / disengage Cruise Control (locks current speed)
--   ] (RBRACKET)        : Increase target speed (+10 km/h or +5 mph)
--   [ (LBRACKET)        : Decrease target speed (-10 km/h or -5 mph)
--   Shift+\             : Toggle Speed Limiter mode
--   Ctrl+\              : Toggle display unit (KM/H vs MPH, persisted)
--   S / SPACE           : Brake / handbrake auto-disengages Cruise Control
--
-- Extensions & Custom Menus (`vise-menu` bridge):
--   Automatically mounts a "Cruise Control" submenu inside `vise-menu` with live
--   toggles and speed step actions via `%LOCALAPPDATA%\VISE\custom_menu.json`.

local Math = require("math_helpers")
local MenuBridge = require("menu_bridge")

local MPS_TO_KMH = 3.6
local KMH_TO_MPH = 0.621371
local MIN_TARGET_KMH = 20.0
local MAX_TARGET_KMH = 280.0
local STEP_KMH = 10.0
local STEP_MPH_IN_KMH = 5.0 / KMH_TO_MPH

-- ---------------------------------------------------------------------------
-- 1. Persistent settings (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number): number
    local v = vise.storage.get(key)
    return if type(v) == "number" then v else fallback
end

local use_mph: boolean = load_bool("use_mph", false)
local show_hud: boolean = load_bool("show_hud", true)
local limiter_enabled: boolean = load_bool("limiter_enabled", false)
local target_kmh: number = Math.clamp(load_number("target_kmh", 80.0), MIN_TARGET_KMH, MAX_TARGET_KMH)

-- ---------------------------------------------------------------------------
-- 2. Live state (written on tick, read on render)
-- ---------------------------------------------------------------------------
local in_vehicle = false
local engine_running = false
local on_all_wheels = false
local cruise_active = false
local current_speed_kmh = 0.0
local display_speed_kmh = 0.0
local status_note = "READY"
local toast_text: string? = nil
local toast_timer_id: number? = nil
local last_menu_sync_s = 0.0

local function format_speed(kmh: number): string
    if use_mph then
        return string.format("%.0f MPH", Math.round(kmh * KMH_TO_MPH))
    end
    return string.format("%.0f KM/H", Math.round(kmh))
end

local function format_speed_precise(kmh: number): string
    if use_mph then
        return string.format("%.1f MPH", kmh * KMH_TO_MPH)
    end
    return string.format("%.1f KM/H", kmh)
end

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
    "cruise_control",
    "Cruise Control",
    "Lock vehicle speed, adjust target km/h or mph, and toggle speed limiter."
)

local function sync_menu_labels()
    menu_page:set_toggle("cruise_engaged", cruise_active)
    menu_page:set_toggle("speed_limiter", limiter_enabled)
    menu_page:set_toggle("use_mph", use_mph)
    menu_page:set_toggle("show_hud", show_hud)
    menu_page:set_label("lock_current", "Lock Current Speed (Target: " .. format_speed(target_kmh) .. ")")
end

local function set_target_kmh(next_kmh: number)
    target_kmh = Math.clamp(Math.round(next_kmh), MIN_TARGET_KMH, MAX_TARGET_KMH)
    vise.storage.set("target_kmh", target_kmh)
    sync_menu_labels()
end

local function disengage_cruise(reason: string)
    if cruise_active then
        cruise_active = false
        status_note = reason
        sync_menu_labels()
        show_toast("Cruise OFF: " .. reason, 1800)
    end
end

local function engage_cruise(lock_current: boolean)
    if not in_vehicle then
        show_toast("Enter a vehicle to engage cruise", 1800)
        sync_menu_labels()
        return
    end
    if lock_current and current_speed_kmh >= MIN_TARGET_KMH then
        set_target_kmh(current_speed_kmh)
    end
    cruise_active = true
    status_note = "LOCKED " .. format_speed(target_kmh)
    sync_menu_labels()
    show_toast("Cruise ON: " .. format_speed(target_kmh), 1800)
end

local function adjust_target(direction: number)
    local delta = if use_mph then STEP_MPH_IN_KMH else STEP_KMH
    set_target_kmh(target_kmh + delta * direction)
    if cruise_active then
        status_note = "LOCKED " .. format_speed(target_kmh)
    end
    show_toast("Target speed: " .. format_speed(target_kmh), 1500)
end

local function toggle_units(next_mph: boolean)
    use_mph = next_mph
    vise.storage.set("use_mph", use_mph)
    sync_menu_labels()
    show_toast(if use_mph then "Cruise units: MPH" else "Cruise units: KM/H", 1600)
end

menu_page:add_toggle("cruise_engaged", "Cruise Control", "Maintain target speed automatically (disengages on brake/exit).", false, function(on: boolean)
    if on then
        engage_cruise(true)
    else
        disengage_cruise("MANUAL")
    end
end)

menu_page:add_toggle("speed_limiter", "Speed Limiter", "Cap maximum vehicle speed at target without forcing throttle.", limiter_enabled, function(on: boolean)
    limiter_enabled = on
    vise.storage.set("limiter_enabled", limiter_enabled)
    sync_menu_labels()
    show_toast(if limiter_enabled then ("Limiter ON: " .. format_speed(target_kmh)) else "Limiter OFF", 1800)
end)

menu_page:add_action("lock_current", "Lock Current Speed", "Set target speed to current vehicle speed and engage cruise.", function()
    engage_cruise(true)
end)

menu_page:add_action("speed_up", "Increase Target Speed", "Step target speed up (+10 km/h or +5 mph).", function()
    adjust_target(1)
end)

menu_page:add_action("speed_down", "Decrease Target Speed", "Step target speed down (-10 km/h or -5 mph).", function()
    adjust_target(-1)
end)

menu_page:add_toggle("use_mph", "Imperial Units (MPH)", "Display and persist speed targets in MPH instead of KM/H.", use_mph, function(on: boolean)
    toggle_units(on)
end)

menu_page:add_toggle("show_hud", "Show Cruise HUD", "Toggle the compact speed & cruise indicator overlay.", show_hud, function(on: boolean)
    show_hud = on
    vise.storage.set("show_hud", show_hud)
    sync_menu_labels()
end)

sync_menu_labels()
bridge:sync(true)

-- Non-overlapping rising-edge hotkeys via MenuBridge.bind_key
local key_toggle_cruise = MenuBridge.bind_key("BACKSLASH")
local key_toggle_limiter = MenuBridge.bind_key("BACKSLASH", { shift = true })
local key_toggle_units = MenuBridge.bind_key("BACKSLASH", { ctrl = true })
local key_speed_up = MenuBridge.bind_key("RBRACKET")
local key_speed_down = MenuBridge.bind_key("LBRACKET")

vise.log(string.format(
    "vehicle_cruise_control: loaded (target=%s, limiter=%s, unit=%s)",
    format_speed(target_kmh),
    tostring(limiter_enabled),
    if use_mph then "MPH" else "KM/H"
))

-- ---------------------------------------------------------------------------
-- 4. Tick loop (all vise.native.* calls live here)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = Math.clamp(dt, 0.0, 0.25)

    -- Poll commands dispatched from vise-menu's Extensions bridge.
    bridge:poll()

    -- Hotkey handling
    if key_toggle_units() then
        toggle_units(not use_mph)
    elseif key_toggle_limiter() then
        limiter_enabled = not limiter_enabled
        vise.storage.set("limiter_enabled", limiter_enabled)
        sync_menu_labels()
        show_toast(if limiter_enabled then ("Limiter ON: " .. format_speed(target_kmh)) else "Limiter OFF", 1800)
    elseif key_toggle_cruise() then
        if cruise_active then
            disengage_cruise("MANUAL")
        else
            engage_cruise(true)
        end
    end

    if key_speed_up() then
        adjust_target(1)
    elseif key_speed_down() then
        adjust_target(-1)
    end

    -- Sync dirty menu state to custom_menu.json at most 4 Hz to avoid disk churn.
    last_menu_sync_s += safe_dt
    if bridge:is_dirty() and last_menu_sync_s >= 0.25 then
        last_menu_sync_s = 0.0
        bridge:sync(false)
    end

    if not vise.native.available() then
        in_vehicle = false
        current_speed_kmh = 0.0
        display_speed_kmh = Math.lerp(display_speed_kmh, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        status_note = "OFFLINE"
        return
    end

    local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_ped or not vise.native.handle_valid(ped) then
        if cruise_active then
            disengage_cruise("NO PED")
        end
        in_vehicle = false
        return
    end

    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    local valid_veh = false
    if ok_veh and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        valid_veh = ok_ex and exists == true
    end

    if not valid_veh then
        if cruise_active then
            disengage_cruise("EXITED VEHICLE")
        end
        in_vehicle = false
        engine_running = false
        on_all_wheels = false
        current_speed_kmh = 0.0
        display_speed_kmh = Math.lerp(display_speed_kmh, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        status_note = "ON FOOT"
        return
    end

    in_vehicle = true

    local ok_spd, speed_mps = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if ok_spd and type(speed_mps) == "number" then
        current_speed_kmh = math.max(0.0, speed_mps * MPS_TO_KMH)
        display_speed_kmh = Math.lerp(display_speed_kmh, current_speed_kmh, Math.clamp(safe_dt * 12.0, 0.0, 1.0))
    else
        speed_mps = 0.0
    end

    local ok_eng, eng = pcall(vise.native.call, "VEHICLE::GET_IS_VEHICLE_ENGINE_RUNNING", "h->b", veh)
    engine_running = ok_eng and eng == true

    local ok_whl, wheels = pcall(vise.native.call, "VEHICLE::IS_VEHICLE_ON_ALL_WHEELS", "h->b", veh)
    on_all_wheels = ok_whl and wheels == true

    -- Auto-disengage cruise on brake/handbrake or engine shutdown.
    if cruise_active then
        if not engine_running then
            disengage_cruise("ENGINE OFF")
        elseif vise.input.is_down("S") or vise.input.is_down("SPACE") then
            disengage_cruise("BRAKE")
        end
    end

    local target_mps = target_kmh / MPS_TO_KMH

    if cruise_active and engine_running and on_all_wheels then
        -- Smoothly approach target forward speed using exact 4-cell 1.0.2.1 ABI.
        local blend = Math.clamp(safe_dt * 3.5, 0.02, 0.25)
        local next_mps = Math.lerp(speed_mps, target_mps, blend)
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FORWARD_SPEED", "h,f32,b->", veh, next_mps, false)
        status_note = "CRUISE " .. format_speed(target_kmh)
    elseif limiter_enabled and engine_running and on_all_wheels and speed_mps > target_mps then
        local capped_mps = Math.lerp(speed_mps, target_mps, Math.clamp(safe_dt * 8.0, 0.1, 0.6))
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FORWARD_SPEED", "h,f32,b->", veh, capped_mps, false)
        status_note = "LIMITED " .. format_speed(target_kmh)
    elseif limiter_enabled then
        status_note = "LIMITER ARMED (" .. format_speed(target_kmh) .. ")"
    else
        status_note = "STANDBY"
    end
end)

-- ---------------------------------------------------------------------------
-- 5. Overlay menu & HUD (render thread: cached state only, zero native calls)
-- ---------------------------------------------------------------------------
vise.ui.on_menu(function()
    vise.ui.window("Vehicle Cruise Control", function()
        vise.ui.text(string.format("Live Speed: %s  |  State: %s", format_speed_precise(display_speed_kmh), status_note))
        vise.ui.text(string.format("Target Speed: %s", format_speed(target_kmh)))

        vise.ui.separator()
        local next_cruise, cruise_changed = vise.ui.checkbox("Engage Cruise Control (\\)", cruise_active)
        if cruise_changed then
            if next_cruise then
                engage_cruise(true)
            else
                disengage_cruise("MANUAL")
            end
        end

        local next_lim, lim_changed = vise.ui.checkbox("Speed Limiter Mode (Shift+\\)", limiter_enabled)
        if lim_changed then
            limiter_enabled = next_lim
            vise.storage.set("limiter_enabled", limiter_enabled)
            sync_menu_labels()
        end

        local next_target, target_changed = vise.ui.slider_int("Target Speed (KM/H)", Math.round(target_kmh), MIN_TARGET_KMH, MAX_TARGET_KMH)
        if target_changed then
            set_target_kmh(next_target)
        end

        if vise.ui.button("- Step ([)") then
            adjust_target(-1)
        end
        vise.ui.same_line()
        if vise.ui.button("+ Step (])") then
            adjust_target(1)
        end

        vise.ui.separator()
        local next_mph, mph_changed = vise.ui.checkbox("Imperial Units: MPH (Ctrl+\\)", use_mph)
        if mph_changed then
            toggle_units(next_mph)
        end
        local next_hud, hud_changed = vise.ui.checkbox("Show Cruise HUD", show_hud)
        if hud_changed then
            show_hud = next_hud
            vise.storage.set("show_hud", show_hud)
            sync_menu_labels()
        end
    end, { x = 56, y = 370, w = 360, h = 250 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 326, 296, 84
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.07, 0.12, 0.84, 8.0)

    local ar, ag, ab = 0.42, 0.72, 0.96
    if cruise_active then
        ar, ag, ab = 0.22, 0.90, 0.54
    elseif limiter_enabled then
        ar, ag, ab = 0.96, 0.70, 0.22
    end
    vise.ui.draw_rect(x, y, 4, h, ar, ag, ab, 0.95, 2.0)

    vise.ui.draw_text(x + 14, y + 10, "CRUISE  |  " .. status_note, ar, ag, ab, 1.0)
    vise.ui.draw_text(
        x + 14,
        y + 30,
        string.format("%s  ->  SET %s", format_speed_precise(display_speed_kmh), format_speed(target_kmh)),
        0.96,
        0.98,
        1.0,
        1.0
    )

    local fill = Math.remap(display_speed_kmh, 0.0, MAX_TARGET_KMH, 0.0, w - 28, true)
    local target_x = x + 14 + Math.remap(target_kmh, 0.0, MAX_TARGET_KMH, 0.0, w - 28, true)
    vise.ui.draw_rect(x + 14, y + 52, w - 28, 6, 0.18, 0.22, 0.30, 0.90, 3.0)
    if fill > 1.0 then
        vise.ui.draw_rect(x + 14, y + 52, fill, 6, ar, ag, ab, 0.95, 3.0)
    end
    vise.ui.draw_line(target_x, y + 49, target_x, y + 61, 1.0, 1.0, 1.0, 0.95, 2.0)

    local footer = toast_text or "\\ Cruise  |  [ / ] Step  |  Shift+\\ Limiter"
    vise.ui.draw_text(x + 14, y + 64, footer, 0.82, 0.88, 0.95, 1.0)
end)
